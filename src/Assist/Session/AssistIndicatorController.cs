using System;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Helper.Domains;

namespace Nexus.Service.Assist.Session;

/// <summary>
/// Drives the always-visible Windows session indicator bar and tray active state from
/// <see cref="AssistSessionCoordinator"/> lifecycle transitions, and routes End session
/// clicks from either surface back into <see cref="AssistSessionCoordinator.EndSessionByCustomerAsync"/>
/// after verifying the helper's OS identity matches the session owner.
/// </summary>
public sealed class AssistIndicatorController : ISupportHostUiSink, IDisposable
{
    private readonly IAssistHelperPipeBridge _bridge;
    private readonly object _gate = new();
    private AssistSessionCoordinator? _coordinator;
    private Timer? _syncTimer;
    private bool _indicatorActive;
    private int _disposed;

    public AssistIndicatorController(IAssistHelperPipeBridge bridge)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _bridge.EndSessionReceived += OnEndSessionReceived;
        _bridge.HelperConnected += OnHelperConnected;
    }

    public void AttachCoordinator(AssistSessionCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        lock (_gate)
        {
            _coordinator = coordinator;
        }
    }

    public void OnOfferCodeShown(SupportCodeDisplayData code)
    {
        // Offer open does not show the active session indicator yet.
    }

    public void OnOfferBurned(string sessionId, string message)
    {
        DeactivateIndicator();
    }

    public void OnSessionStateChanged(AssistProtocolState state, string? sessionId)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (state is AssistProtocolState.ActiveConnected or AssistProtocolState.FrozenForResumption)
        {
            ActivateAndPushIndicator();
        }
        else
        {
            DeactivateIndicator();
        }
    }

    public void OnSessionEnded(string? sessionId, string reason)
    {
        DeactivateIndicator();
    }

    /// <summary>
    /// Validates and dispatches an End session request from the indicator bar or tray menu.
    /// Returns true only when the helper is verified and owns the active session.
    /// </summary>
    internal bool TryAcceptEndSession(AssistHelperPeer sender, AssistEndSessionPayload payload, out Task? endTask)
    {
        endTask = null;
        if (sender is null || payload is null)
            return false;
        if (!sender.IsVerifiedOwnBinary || sender.SessionId < 0 || string.IsNullOrWhiteSpace(sender.UserSid))
            return false;

        AssistSessionCoordinator? coordinator;
        lock (_gate)
        {
            coordinator = _coordinator;
        }
        if (coordinator is null || Volatile.Read(ref _disposed) != 0)
            return false;

        if (!coordinator.TryGetActiveSessionOwner(out var ownerSid, out var ownerSessionId)
            || string.IsNullOrWhiteSpace(ownerSid)
            || !ownerSessionId.HasValue
            || ownerSessionId.Value < 0)
        {
            return false;
        }

        if (sender.SessionId != ownerSessionId.Value
            || !string.Equals(sender.UserSid, ownerSid, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        endTask = Task.Run(async () =>
        {
            try { await coordinator.EndSessionByCustomerAsync().ConfigureAwait(false); }
            catch { /* best-effort */ }
        });
        return true;
    }

    /// <summary>Forces an immediate indicator push for the current coordinator snapshot.</summary>
    internal void PushSnapshotNow()
    {
        AssistSessionCoordinator? coordinator;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_indicatorActive)
                return;
            coordinator = _coordinator;
        }

        if (coordinator is null)
            return;

        var snap = coordinator.GetHostStatusSnapshot();
        if (snap.State is not (AssistProtocolState.ActiveConnected or AssistProtocolState.FrozenForResumption))
        {
            DeactivateIndicator();
            return;
        }

        if (!coordinator.TryGetActiveSessionOwner(out var ownerSid, out var ownerSessionId)
            || string.IsNullOrWhiteSpace(ownerSid)
            || !ownerSessionId.HasValue
            || ownerSessionId.Value < 0)
        {
            return;
        }

        var payload = BuildActivePayload(snap);
        _bridge.TrySendIndicatorState(ownerSid, ownerSessionId.Value, payload);
    }

    private void ActivateAndPushIndicator()
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            _indicatorActive = true;
            _syncTimer ??= new Timer(_ => PushSnapshotNow(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
            _syncTimer.Change(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        }

        PushSnapshotNow();
    }

    private void DeactivateIndicator()
    {
        bool wasActive;
        lock (_gate)
        {
            wasActive = _indicatorActive;
            _indicatorActive = false;
            _syncTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }

        if (wasActive || Volatile.Read(ref _disposed) == 0)
        {
            _bridge.BroadcastIndicatorOff();
        }
    }

    private void OnEndSessionReceived(AssistHelperPeer sender, AssistEndSessionPayload payload)
    {
        _ = TryAcceptEndSession(sender, payload, out _);
    }

    private void OnHelperConnected(AssistHelperPeer peer)
    {
        if (peer is null || !peer.IsVerifiedOwnBinary)
            return;

        AssistSessionCoordinator? coordinator;
        bool active;
        lock (_gate)
        {
            active = _indicatorActive;
            coordinator = _coordinator;
        }

        if (!active || coordinator is null)
            return;

        if (!coordinator.TryGetActiveSessionOwner(out var ownerSid, out var ownerSessionId)
            || !ownerSessionId.HasValue
            || peer.SessionId != ownerSessionId.Value
            || !string.Equals(peer.UserSid, ownerSid, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        PushSnapshotNow();
    }

    internal static AssistIndicatorStatePayload BuildActivePayload(AssistHostStatusSnapshot snap) => new()
    {
        Active = true,
        State = snap.State switch
        {
            AssistProtocolState.ActiveConnected => "active_connected",
            AssistProtocolState.FrozenForResumption => "frozen_for_resumption",
            _ => "off",
        },
        SessionId = snap.SessionId ?? "",
        BrandName = PipeNativeApprovalService.SanitizeDisplayText(snap.BrandName),
        RepDisplayName = PipeNativeApprovalService.SanitizeDisplayText(snap.RepDisplayName),
        Mode = snap.Mode,
        ElapsedSeconds = Math.Max(0, snap.ElapsedSeconds),
        RemainingSessionSeconds = Math.Max(0, snap.RemainingSessionSeconds),
        ActiveExportKind = snap.ActiveExport?.Kind ?? "",
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _bridge.EndSessionReceived -= OnEndSessionReceived;
        _bridge.HelperConnected -= OnHelperConnected;
        Timer? timer;
        lock (_gate)
        {
            _indicatorActive = false;
            timer = _syncTimer;
            _syncTimer = null;
        }
        timer?.Dispose();
    }
}
