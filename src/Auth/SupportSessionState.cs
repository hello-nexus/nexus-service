using System;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Relay;

namespace Nexus.Service.Auth;

/// <summary>
/// Support session lifecycle states from handshake-lease-spec section 7.1.
/// Only <see cref="ActiveViewOnly"/> and <see cref="ActiveWriteGranted"/> grant access.
/// </summary>
public enum SupportSessionState
{
    Off,
    OfferOpen,
    AwaitingIdentityApproval,
    ActiveViewOnly,
    ActiveWriteGranted,
    Ended,
}

public enum SupportDownloadKind
{
    SupportBundle,
    DiagnosticsReport,
}

/// <summary>
/// Atomic point-in-time snapshot of the support session state, active session id,
/// monotonic grant epoch, and revocation cancellation tokens.
/// </summary>
public sealed record SupportSessionSnapshot(
    SupportSessionState State,
    string? ActiveSessionId,
    uint ActiveGrantEpoch,
    CancellationToken SessionCancellationToken,
    CancellationToken WriteGrantCancellationToken);

/// <summary>
/// Result of a single atomic authorization check against <see cref="ISupportSessionState"/>.
/// </summary>
public readonly record struct SupportAuthorizationResult(
    SupportAuthDecision Decision,
    uint GrantEpoch,
    CancellationToken RequestCancellationToken);

public interface ISupportSessionState
{
    const int MaxBundlesPerSession = 2;
    const int MaxReportsPerSession = 2;

    SupportSessionSnapshot GetSnapshot();

    /// <summary>
    /// Atomically checks session state, session id, capability, optional grant epoch,
    /// and per-session download quota (at most 2 support bundles and 2 PDF reports per session)
    /// in one synchronized step. Returns the cancellation token that fires immediately on
    /// session termination (and on write-grant revocation for Change requests).
    /// </summary>
    SupportAuthorizationResult TryAuthorize(
        string sessionId,
        SupportCapability capability,
        SupportDownloadKind? downloadKind = null,
        uint? requiredGrantEpoch = null);

    /// <summary>
    /// Re-checks whether an in-flight Change request is still authorized to commit
    /// (session active, write grant still held, and grant epoch unchanged).
    /// </summary>
    bool IsWriteGrantStillValid(string sessionId, uint grantEpoch);

    /// <summary>
    /// Reserves the one-export-at-a-time slot for a chunked diagnostics export after checking
    /// active session state and per-session quota (2 bundles + 2 reports). Does not increment
    /// the quota counter until <see cref="TryCommitExportStart"/> succeeds.
    /// </summary>
    bool TryBeginExport(string sessionId, SupportDownloadKind kind, out SupportAuthDecision denialReason);

    /// <summary>
    /// Atomically consumes one quota unit for the active chunked export right before emitting
    /// <c>export_start</c> (R4: count on export_start).
    /// </summary>
    bool TryCommitExportStart(string sessionId, SupportDownloadKind kind);

    /// <summary>
    /// Releases the one-export-at-a-time slot when a chunked export finishes, fails, or aborts.
    /// </summary>
    void EndExport(string sessionId);
}

/// <summary>
/// Fail-closed inactive implementation used as a fallback when no session manager is registered.
/// </summary>
public sealed class InactiveSupportSessionState : ISupportSessionState
{
    public static readonly InactiveSupportSessionState Instance = new();

    private static readonly SupportSessionSnapshot InactiveSnapshot = new(
        SupportSessionState.Off,
        null,
        0,
        CancellationToken.None,
        CancellationToken.None);

    public SupportSessionSnapshot GetSnapshot() => InactiveSnapshot;

    public SupportAuthorizationResult TryAuthorize(
        string sessionId,
        SupportCapability capability,
        SupportDownloadKind? downloadKind = null,
        uint? requiredGrantEpoch = null)
        => new(SupportAuthDecision.DenySessionInactive, 0, CancellationToken.None);

    public bool IsWriteGrantStillValid(string sessionId, uint grantEpoch) => false;

    public bool TryBeginExport(string sessionId, SupportDownloadKind kind, out SupportAuthDecision denialReason)
    {
        denialReason = SupportAuthDecision.DenySessionInactive;
        return false;
    }

    public bool TryCommitExportStart(string sessionId, SupportDownloadKind kind) => false;

    public void EndExport(string sessionId) { }
}

/// <summary>
/// Thread-safe, atomic support session state store enforcing lifecycle transitions,
/// monotonic write-grant epochs, in-flight cancellation on revocation/end, and
/// race-free per-session download caps (handshake-lease-spec sections 7.1 and 7.2).
/// Starts in <see cref="SupportSessionState.Off"/> (fail closed).
/// </summary>
public sealed class SupportSessionManager : ISupportSessionState, IDisposable
{
    private readonly object _lock = new();
    private SupportSessionState _state = SupportSessionState.Off;
    private string? _activeSessionId;
    private uint _nextGrantEpoch;
    private uint _activeGrantEpoch;
    private int _bundlesUsed;
    private int _reportsUsed;
    private SupportDownloadKind? _activeExportKind;
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _writeGrantCts;
    private bool _disposed;

    public SupportSessionSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            return new SupportSessionSnapshot(
                _state,
                _activeSessionId,
                _activeGrantEpoch,
                _sessionCts?.Token ?? CancellationToken.None,
                _writeGrantCts?.Token ?? CancellationToken.None);
        }
    }

    public SupportAuthorizationResult TryAuthorize(
        string sessionId,
        SupportCapability capability,
        SupportDownloadKind? downloadKind = null,
        uint? requiredGrantEpoch = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return new(SupportAuthDecision.DenySessionInactive, 0, CancellationToken.None);

        lock (_lock)
        {
            if (_disposed
                || _state is not (SupportSessionState.ActiveViewOnly or SupportSessionState.ActiveWriteGranted)
                || !string.Equals(_activeSessionId, sessionId, StringComparison.Ordinal))
            {
                return new(SupportAuthDecision.DenySessionInactive, 0, CancellationToken.None);
            }

            CancellationToken token;
            switch (capability)
            {
                case SupportCapability.View:
                    token = _sessionCts?.Token ?? CancellationToken.None;
                    break;
                case SupportCapability.Change:
                    if (_state != SupportSessionState.ActiveWriteGranted || _activeGrantEpoch == 0)
                        return new(SupportAuthDecision.DenyWriteGrantRequired, 0, CancellationToken.None);
                    if (requiredGrantEpoch.HasValue && requiredGrantEpoch.Value != _activeGrantEpoch)
                        return new(SupportAuthDecision.DenyWriteGrantRequired, 0, CancellationToken.None);
                    token = _writeGrantCts?.Token ?? _sessionCts?.Token ?? CancellationToken.None;
                    break;
                default:
                    return new(SupportAuthDecision.DenyCapabilityNever, 0, CancellationToken.None);
            }

            if (downloadKind is { } kind)
            {
                if (kind == SupportDownloadKind.SupportBundle)
                {
                    if (_bundlesUsed >= ISupportSessionState.MaxBundlesPerSession)
                        return new(SupportAuthDecision.DenyDownloadCapExceeded, 0, CancellationToken.None);
                    _bundlesUsed++;
                }
                else
                {
                    if (_reportsUsed >= ISupportSessionState.MaxReportsPerSession)
                        return new(SupportAuthDecision.DenyDownloadCapExceeded, 0, CancellationToken.None);
                    _reportsUsed++;
                }
            }

            return new(SupportAuthDecision.Allow, _activeGrantEpoch, token);
        }
    }

    public bool IsWriteGrantStillValid(string sessionId, uint grantEpoch)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || grantEpoch == 0)
            return false;

        lock (_lock)
        {
            return !_disposed
                && _state == SupportSessionState.ActiveWriteGranted
                && string.Equals(_activeSessionId, sessionId, StringComparison.Ordinal)
                && _activeGrantEpoch == grantEpoch;
        }
    }

    public bool TryBeginExport(string sessionId, SupportDownloadKind kind, out SupportAuthDecision denialReason)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            denialReason = SupportAuthDecision.DenySessionInactive;
            return false;
        }

        lock (_lock)
        {
            if (_disposed
                || _state is not (SupportSessionState.ActiveViewOnly or SupportSessionState.ActiveWriteGranted)
                || !string.Equals(_activeSessionId, sessionId, StringComparison.Ordinal))
            {
                denialReason = SupportAuthDecision.DenySessionInactive;
                return false;
            }

            if (_activeExportKind.HasValue)
            {
                denialReason = SupportAuthDecision.DenyExportInProgress;
                return false;
            }

            if (kind == SupportDownloadKind.SupportBundle
                ? _bundlesUsed >= ISupportSessionState.MaxBundlesPerSession
                : _reportsUsed >= ISupportSessionState.MaxReportsPerSession)
            {
                denialReason = SupportAuthDecision.DenyDownloadCapExceeded;
                return false;
            }

            _activeExportKind = kind;
            denialReason = SupportAuthDecision.Allow;
            return true;
        }
    }

    public bool TryCommitExportStart(string sessionId, SupportDownloadKind kind)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return false;

        lock (_lock)
        {
            if (_disposed
                || _state is not (SupportSessionState.ActiveViewOnly or SupportSessionState.ActiveWriteGranted)
                || !string.Equals(_activeSessionId, sessionId, StringComparison.Ordinal)
                || _activeExportKind != kind)
            {
                return false;
            }

            if (kind == SupportDownloadKind.SupportBundle)
            {
                if (_bundlesUsed >= ISupportSessionState.MaxBundlesPerSession)
                    return false;
                _bundlesUsed++;
            }
            else
            {
                if (_reportsUsed >= ISupportSessionState.MaxReportsPerSession)
                    return false;
                _reportsUsed++;
            }

            return true;
        }
    }

    public void EndExport(string sessionId)
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            if (_activeExportKind is null)
                return;
            if (string.IsNullOrEmpty(sessionId) || string.Equals(_activeSessionId, sessionId, StringComparison.Ordinal))
            {
                _activeExportKind = null;
            }
        }
    }

    public void TransitionToOfferOpen(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        CancellationTokenSource? oldSession;
        CancellationTokenSource? oldWrite;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            (oldSession, oldWrite) = DetachTokensLocked();
            _state = SupportSessionState.OfferOpen;
            _activeSessionId = sessionId;
            _activeGrantEpoch = 0;
            _bundlesUsed = 0;
            _reportsUsed = 0;
            _activeExportKind = null;
        }
        CancelAndDispose(oldWrite);
        CancelAndDispose(oldSession);
    }

    public void TransitionToAwaitingApproval(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        CancellationTokenSource? oldSession;
        CancellationTokenSource? oldWrite;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            (oldSession, oldWrite) = DetachTokensLocked();
            _state = SupportSessionState.AwaitingIdentityApproval;
            _activeSessionId = sessionId;
            _activeGrantEpoch = 0;
            _bundlesUsed = 0;
            _reportsUsed = 0;
            _activeExportKind = null;
        }
        CancelAndDispose(oldWrite);
        CancelAndDispose(oldSession);
    }

    public void ActivateViewOnly(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        CancellationTokenSource? oldSession;
        CancellationTokenSource? oldWrite;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            (oldSession, oldWrite) = DetachTokensLocked();
            _sessionCts = new CancellationTokenSource();
            _state = SupportSessionState.ActiveViewOnly;
            _activeSessionId = sessionId;
            _activeGrantEpoch = 0;
            _nextGrantEpoch = 0;
            _bundlesUsed = 0;
            _reportsUsed = 0;
            _activeExportKind = null;
        }
        CancelAndDispose(oldWrite);
        CancelAndDispose(oldSession);
    }

    public uint GrantWrite(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        CancellationTokenSource? oldWrite;
        uint epoch;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state is not (SupportSessionState.ActiveViewOnly or SupportSessionState.ActiveWriteGranted)
                || !string.Equals(_activeSessionId, sessionId, StringComparison.Ordinal)
                || _sessionCts is null)
            {
                throw new InvalidOperationException("Cannot grant write access without an active matching support session.");
            }

            oldWrite = _writeGrantCts;
            _nextGrantEpoch = checked(_nextGrantEpoch + 1);
            _activeGrantEpoch = _nextGrantEpoch;
            _writeGrantCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
            _state = SupportSessionState.ActiveWriteGranted;
            epoch = _activeGrantEpoch;
        }
        CancelAndDispose(oldWrite);
        return epoch;
    }

    public bool RevokeWriteGrant(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return false;

        CancellationTokenSource? oldWrite;
        lock (_lock)
        {
            if (_disposed
                || _state != SupportSessionState.ActiveWriteGranted
                || !string.Equals(_activeSessionId, sessionId, StringComparison.Ordinal))
            {
                return false;
            }

            _state = SupportSessionState.ActiveViewOnly;
            _activeGrantEpoch = 0;
            oldWrite = _writeGrantCts;
            _writeGrantCts = null;
        }
        CancelAndDispose(oldWrite);
        return true;
    }

    public void EndSession(string? sessionId = null)
    {
        CancellationTokenSource? oldSession;
        CancellationTokenSource? oldWrite;
        lock (_lock)
        {
            if (_disposed)
                return;
            if (sessionId is not null && !string.Equals(_activeSessionId, sessionId, StringComparison.Ordinal))
                return;

            (oldSession, oldWrite) = DetachTokensLocked();
            _state = SupportSessionState.Ended;
            _activeSessionId = null;
            _activeGrantEpoch = 0;
            _activeExportKind = null;
        }
        CancelAndDispose(oldWrite);
        CancelAndDispose(oldSession);
    }

    public void ResetToOff()
    {
        CancellationTokenSource? oldSession;
        CancellationTokenSource? oldWrite;
        lock (_lock)
        {
            if (_disposed)
                return;

            (oldSession, oldWrite) = DetachTokensLocked();
            _state = SupportSessionState.Off;
            _activeSessionId = null;
            _activeGrantEpoch = 0;
            _bundlesUsed = 0;
            _reportsUsed = 0;
            _activeExportKind = null;
        }
        CancelAndDispose(oldWrite);
        CancelAndDispose(oldSession);
    }

    public void Dispose()
    {
        CancellationTokenSource? oldSession;
        CancellationTokenSource? oldWrite;
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            (oldSession, oldWrite) = DetachTokensLocked();
            _state = SupportSessionState.Off;
            _activeSessionId = null;
            _activeGrantEpoch = 0;
            _activeExportKind = null;
        }
        CancelAndDispose(oldWrite);
        CancelAndDispose(oldSession);
    }

    private (CancellationTokenSource? Session, CancellationTokenSource? Write) DetachTokensLocked()
    {
        var s = _sessionCts;
        var w = _writeGrantCts;
        _sessionCts = null;
        _writeGrantCts = null;
        return (s, w);
    }

    private static void CancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;
        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
    }
}

public sealed record SupportSessionPrincipal(
    string SessionId,
    string BrandId,
    string RepId,
    uint GrantEpoch = 0);

/// <summary>
/// Server-side per-request principal binding for requests arriving over a support session.
/// Uses a private reference-identity sentinel so network callers cannot forge a support principal.
/// </summary>
public static class SupportSessionContext
{
    public const string PrincipalItem = "Nexus.SupportSessionPrincipal";
    public const string DispatchMarkerItem = "Nexus.SupportSessionDispatch";
    public const string GrantEpochItem = "Nexus.SupportGrantEpoch";
    private const string ChunkedExportManagedItem = "Nexus.SupportChunkedExportManaged";

    internal static readonly object TrustedDispatchMarker = new();

    internal static void MarkChunkedExportManaged(HttpContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ctx.Items[ChunkedExportManagedItem] = TrustedDispatchMarker;
    }

    internal static bool IsChunkedExportManaged(HttpContext ctx)
        => ctx.Items.TryGetValue(ChunkedExportManagedItem, out var marker)
            && ReferenceEquals(marker, TrustedDispatchMarker);

    public static void AttachPrincipal(HttpContext ctx, SupportSessionPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(principal);
        if (string.IsNullOrWhiteSpace(principal.SessionId))
            throw new ArgumentException("SessionId is required.", nameof(principal));

        // Strip desktop and phone session markers so a request never holds dual principals.
        ctx.Items.Remove(PathAuthMiddleware.DesktopCallerItem);
        ctx.Items.Remove(PathAuthMiddleware.DesktopCallerIdentityItem);
        ctx.Items.Remove(PathAuthMiddleware.PhoneSessionIdItem);
        ctx.Items.Remove(RelayHttpDispatcher.TrustedRelayDispatchKey);
        ctx.Items.Remove(GrantEpochItem);

        ctx.Items[DispatchMarkerItem] = TrustedDispatchMarker;
        ctx.Items[PrincipalItem] = principal;
    }

    /// <summary>
    /// True when the request was injected by a trusted in-process support dispatcher.
    /// Used to gate static files, OPTIONS, and fail-closed principal validation even if
    /// the principal item is missing or invalid.
    /// </summary>
    public static bool IsSupportDispatch(HttpContext ctx)
        => ctx.Items.TryGetValue(DispatchMarkerItem, out var marker)
            && ReferenceEquals(marker, TrustedDispatchMarker);

    public static bool TryGetPrincipal(HttpContext ctx, out SupportSessionPrincipal? principal)
    {
        principal = null;
        if (!IsSupportDispatch(ctx))
            return false;

        if (ctx.Items.TryGetValue(PrincipalItem, out var raw)
            && raw is SupportSessionPrincipal p
            && !string.IsNullOrWhiteSpace(p.SessionId))
        {
            principal = p;
            return true;
        }
        return false;
    }
}
