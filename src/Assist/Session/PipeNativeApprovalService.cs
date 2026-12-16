using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Assist.Envelope;
using Nexus.Service.Helper.Domains;
using Nexus.Service.Localization;

namespace Nexus.Service.Assist.Session;

/// <summary>
/// <see cref="INativeApprovalService"/> backed by the hardened Windows helper named pipe
/// (Spec Sections 7.3 and 7.4). Routes prompts strictly to the OS-verified helper running
/// in the exact interactive session and user SID that opened the offer, enforces single-use
/// <c>approval_id</c> consumption and monotonic deadlines, and fails closed whenever no
/// verified helper is available.
/// </summary>
public sealed class PipeNativeApprovalService : INativeApprovalService, IDisposable
{
    private sealed record PendingPrompt(
        string Kind,
        string ApprovalId,
        string SessionId,
        string OwnerUserSid,
        int OwnerSessionId,
        long ExpiresAtMonoSeconds);

    private readonly IAssistHelperPipeBridge _bridge;
    private readonly IAssistClock _clock;
    private readonly object _gate = new();
    private PendingPrompt? _pendingIdentity;
    private PendingPrompt? _pendingExtension;
    private AssistSessionCoordinator? _coordinator;
    private int _disposed;

    public PipeNativeApprovalService(IAssistHelperPipeBridge bridge, IAssistClock clock)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));

        _bridge.PromptDecisionReceived += OnPromptDecisionReceived;
        _bridge.HelperDisconnected += OnHelperDisconnected;
    }

    public void AttachCoordinator(AssistSessionCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        lock (_gate)
        {
            _coordinator = coordinator;
        }
    }

    public void ShowIdentityPrompt(NativeIdentityPromptRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        AssistSessionCoordinator? coordinator;
        string? ownerSid;
        int? ownerSessionId;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            coordinator = _coordinator;
        }

        if (coordinator is null
            || !coordinator.TryGetActiveSessionOwner(out ownerSid, out ownerSessionId)
            || string.IsNullOrWhiteSpace(ownerSid)
            || !ownerSessionId.HasValue
            || ownerSessionId.Value < 0)
        {
            FailClosedIdentity(coordinator, request.ApprovalId);
            return;
        }

        var sanitizedBrand = SanitizeDisplayText(request.BrandName, 64);
        var sanitizedRepName = SanitizeDisplayText(request.RepDisplayName, 64);
        var sanitizedRepId = SanitizeDisplayText(request.RepId, 128);

        var payload = new AssistShowPromptPayload
        {
            Kind = AssistPipeMessages.KindIdentity,
            ApprovalId = request.ApprovalId,
            SessionId = request.SessionId,
            BrandName = sanitizedBrand,
            RepDisplayName = sanitizedRepName,
            RepId = sanitizedRepId,
            PcProofWording = ServiceText.Get("assist.pcProofSelfReported"),
            ScopeSummary = ServiceText.Get("assist.identityScope"),
            ExtensionMinutes = 0,
            TimeoutSeconds = request.TimeoutSeconds,
        };

        var expiresAtMono = checked(_clock.MonotonicNowSeconds + Math.Max(1, request.TimeoutSeconds));
        var pending = new PendingPrompt(
            Kind: AssistPipeMessages.KindIdentity,
            ApprovalId: request.ApprovalId,
            SessionId: request.SessionId,
            OwnerUserSid: ownerSid,
            OwnerSessionId: ownerSessionId.Value,
            ExpiresAtMonoSeconds: expiresAtMono);

        lock (_gate)
        {
            _pendingIdentity = pending;
        }

        if (!_bridge.TrySendShowPrompt(ownerSid, ownerSessionId.Value, payload, _ => OnPromptSendFaulted(pending)))
        {
            lock (_gate)
            {
                if (ReferenceEquals(_pendingIdentity, pending))
                    _pendingIdentity = null;
            }
            FailClosedIdentity(coordinator, request.ApprovalId);
        }
    }

    public bool ShowExtensionPrompt(NativeExtensionPromptRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        AssistSessionCoordinator? coordinator;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;
            coordinator = _coordinator;
        }

        if (coordinator is null
            || !coordinator.TryGetActiveSessionOwner(out var ownerSid, out var ownerSessionId)
            || string.IsNullOrWhiteSpace(ownerSid)
            || !ownerSessionId.HasValue
            || ownerSessionId.Value < 0)
        {
            return false;
        }

        var sanitizedBrand = SanitizeDisplayText(request.BrandName, 64);
        var sanitizedRepName = SanitizeDisplayText(request.RepDisplayName, 64);
        var sanitizedRepId = SanitizeDisplayText(request.RepId, 128);

        var payload = new AssistShowPromptPayload
        {
            Kind = AssistPipeMessages.KindExtension,
            ApprovalId = request.ApprovalId,
            SessionId = request.SessionId,
            BrandName = sanitizedBrand,
            RepDisplayName = sanitizedRepName,
            RepId = sanitizedRepId,
            PcProofWording = ServiceText.Get("assist.pcProofSelfReported"),
            ScopeSummary = ServiceText.Get("assist.extensionScope", request.ExtensionMinutes),
            ExtensionMinutes = request.ExtensionMinutes,
            TimeoutSeconds = request.TimeoutSeconds,
        };

        var expiresAtMono = checked(_clock.MonotonicNowSeconds + Math.Max(1, request.TimeoutSeconds));
        var pending = new PendingPrompt(
            Kind: AssistPipeMessages.KindExtension,
            ApprovalId: request.ApprovalId,
            SessionId: request.SessionId,
            OwnerUserSid: ownerSid,
            OwnerSessionId: ownerSessionId.Value,
            ExpiresAtMonoSeconds: expiresAtMono);

        lock (_gate)
        {
            _pendingExtension = pending;
        }

        if (!_bridge.TrySendShowPrompt(ownerSid, ownerSessionId.Value, payload, _ => OnPromptSendFaulted(pending)))
        {
            lock (_gate)
            {
                if (ReferenceEquals(_pendingExtension, pending))
                    _pendingExtension = null;
            }
            return false;
        }

        return true;
    }

    public void CancelPrompt(string approvalId, string reason)
    {
        if (string.IsNullOrWhiteSpace(approvalId))
            return;

        PendingPrompt? cancelled = null;
        lock (_gate)
        {
            if (_pendingIdentity is not null && FixedTimeEqualsUtf8(_pendingIdentity.ApprovalId, approvalId))
            {
                cancelled = _pendingIdentity;
                _pendingIdentity = null;
            }
            else if (_pendingExtension is not null && FixedTimeEqualsUtf8(_pendingExtension.ApprovalId, approvalId))
            {
                cancelled = _pendingExtension;
                _pendingExtension = null;
            }
        }

        if (cancelled is not null)
        {
            _bridge.TrySendCancelPrompt(
                cancelled.OwnerUserSid,
                cancelled.OwnerSessionId,
                new AssistCancelPromptPayload
                {
                    ApprovalId = cancelled.ApprovalId,
                    Reason = reason ?? "cancelled",
                });
        }
    }

    /// <summary>
    /// Validates and atomically consumes a helper's prompt decision.
    /// Returns true only when the peer is an OS-verified own Nexus helper in the exact
    /// owning user/session and the single-use <c>approval_id</c> is currently pending and unexpired.
    /// </summary>
    internal bool TryAcceptPromptDecision(AssistHelperPeer sender, AssistPromptDecisionPayload decision, out Task? dispatchTask)
    {
        dispatchTask = null;
        if (sender is null || decision is null)
            return false;
        if (!sender.IsVerifiedOwnBinary || sender.SessionId < 0 || string.IsNullOrWhiteSpace(sender.UserSid))
            return false;
        if (string.IsNullOrWhiteSpace(decision.ApprovalId))
            return false;

        PendingPrompt? matched = null;
        PendingPrompt? expired = null;
        AssistSessionCoordinator? coordinator;
        var nowMono = _clock.MonotonicNowSeconds;

        lock (_gate)
        {
            coordinator = _coordinator;
            if (coordinator is null || Volatile.Read(ref _disposed) != 0)
                return false;

            if (string.Equals(decision.Kind, AssistPipeMessages.KindIdentity, StringComparison.Ordinal)
                && _pendingIdentity is not null
                && IsAuthorizedForPrompt(sender, _pendingIdentity)
                && FixedTimeEqualsUtf8(_pendingIdentity.ApprovalId, decision.ApprovalId))
            {
                if (nowMono >= _pendingIdentity.ExpiresAtMonoSeconds)
                {
                    expired = _pendingIdentity;
                    _pendingIdentity = null;
                }
                else
                {
                    matched = _pendingIdentity;
                    _pendingIdentity = null;
                }
            }
            else if (string.Equals(decision.Kind, AssistPipeMessages.KindExtension, StringComparison.Ordinal)
                && _pendingExtension is not null
                && IsAuthorizedForPrompt(sender, _pendingExtension)
                && FixedTimeEqualsUtf8(_pendingExtension.ApprovalId, decision.ApprovalId))
            {
                if (nowMono >= _pendingExtension.ExpiresAtMonoSeconds)
                {
                    expired = _pendingExtension;
                    _pendingExtension = null;
                }
                else
                {
                    matched = _pendingExtension;
                    _pendingExtension = null;
                }
            }
        }

        if (expired is not null)
        {
            _bridge.TrySendCancelPrompt(
                expired.OwnerUserSid,
                expired.OwnerSessionId,
                new AssistCancelPromptPayload
                {
                    ApprovalId = expired.ApprovalId,
                    Reason = "prompt_timeout",
                });
            return false;
        }

        if (matched is null)
            return false;

        if (!coordinator.IsCallerAuthorizedForActiveSession(sender.UserSid, sender.SessionId))
            return false;

        if (string.Equals(matched.Kind, AssistPipeMessages.KindIdentity, StringComparison.Ordinal))
        {
            dispatchTask = Task.Run(async () =>
            {
                try { await coordinator.SubmitIdentityDecisionAsync(matched.ApprovalId, decision.Allowed).ConfigureAwait(false); }
                catch { /* best-effort */ }
            });
            return true;
        }

        if (string.Equals(matched.Kind, AssistPipeMessages.KindExtension, StringComparison.Ordinal))
        {
            dispatchTask = Task.Run(async () =>
            {
                try { await coordinator.SubmitExtensionDecisionAsync(matched.ApprovalId, decision.Allowed).ConfigureAwait(false); }
                catch { /* best-effort */ }
            });
            return true;
        }

        return false;
    }

    private void OnPromptDecisionReceived(AssistHelperPeer sender, AssistPromptDecisionPayload decision)
    {
        _ = TryAcceptPromptDecision(sender, decision, out _);
    }

    private void OnHelperDisconnected(AssistHelperPeer peer)
    {
        if (peer is null)
            return;

        PendingPrompt? droppedIdentity = null;
        PendingPrompt? droppedExtension = null;
        AssistSessionCoordinator? coordinator;

        lock (_gate)
        {
            coordinator = _coordinator;
            if (_pendingIdentity is not null && IsAuthorizedForPrompt(peer, _pendingIdentity))
            {
                droppedIdentity = _pendingIdentity;
                _pendingIdentity = null;
            }
            if (_pendingExtension is not null && IsAuthorizedForPrompt(peer, _pendingExtension))
            {
                droppedExtension = _pendingExtension;
                _pendingExtension = null;
            }
        }

        if (droppedIdentity is not null)
        {
            FailClosedIdentity(coordinator, droppedIdentity.ApprovalId);
        }
        if (droppedExtension is not null && coordinator is not null)
        {
            _ = Task.Run(async () =>
            {
                try { await coordinator.SubmitExtensionDecisionAsync(droppedExtension.ApprovalId, allowed: false).ConfigureAwait(false); }
                catch { /* best-effort */ }
            });
        }
    }

    private void OnPromptSendFaulted(PendingPrompt failed)
    {
        AssistSessionCoordinator? coordinator;
        bool matchedIdentity = false;
        bool matchedExtension = false;
        lock (_gate)
        {
            coordinator = _coordinator;
            if (ReferenceEquals(_pendingIdentity, failed))
            {
                _pendingIdentity = null;
                matchedIdentity = true;
            }
            else if (ReferenceEquals(_pendingExtension, failed))
            {
                _pendingExtension = null;
                matchedExtension = true;
            }
        }

        if (matchedIdentity)
        {
            FailClosedIdentity(coordinator, failed.ApprovalId);
        }
        else if (matchedExtension && coordinator is not null)
        {
            _ = Task.Run(async () =>
            {
                try { await coordinator.SubmitExtensionDecisionAsync(failed.ApprovalId, allowed: false).ConfigureAwait(false); }
                catch { /* best-effort */ }
            });
        }
    }

    private static void FailClosedIdentity(AssistSessionCoordinator? coordinator, string approvalId)
    {
        if (coordinator is null || string.IsNullOrWhiteSpace(approvalId))
            return;

        _ = Task.Run(async () =>
        {
            try { await coordinator.SubmitIdentityDecisionAsync(approvalId, allowed: false).ConfigureAwait(false); }
            catch { /* best-effort */ }
        });
    }

    private static bool IsAuthorizedForPrompt(AssistHelperPeer peer, PendingPrompt prompt) =>
        peer.IsVerifiedOwnBinary
        && peer.SessionId == prompt.OwnerSessionId
        && string.Equals(peer.UserSid, prompt.OwnerUserSid, StringComparison.OrdinalIgnoreCase);

    private static bool FixedTimeEqualsUtf8(string a, string b)
    {
        var aBytes = Encoding.UTF8.GetBytes(a);
        var bBytes = Encoding.UTF8.GetBytes(b);
        return CryptographicOperations.FixedTimeEquals(aBytes, bBytes);
    }

    /// <summary>
    /// Strips Unicode control, format, bidi, line/paragraph separator, surrogate, private-use,
    /// and unassigned characters and enforces a maximum length per Spec Section 7.4.
    /// </summary>
    public static string SanitizeDisplayText(string? value, int maxLength = 64)
        => StrictJsonReader.SanitizeDisplayText(value ?? string.Empty, maxLength);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _bridge.PromptDecisionReceived -= OnPromptDecisionReceived;
        _bridge.HelperDisconnected -= OnHelperDisconnected;
    }
}
