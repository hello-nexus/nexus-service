using System;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Relay;

namespace Nexus.Service.Auth;

public enum SupportSessionState
{
    Off,
    OfferOpen,
    AwaitingIdentityApproval,
    Active,
    Ended,
}

public sealed record SupportSessionSnapshot(
    SupportSessionState State,
    string? ActiveSessionId,
    CancellationToken SessionCancellationToken);

public readonly record struct SupportAuthorizationResult(
    SupportAuthDecision Decision,
    CancellationToken RequestCancellationToken);

public interface ISupportSessionState
{
    SupportSessionSnapshot GetSnapshot();

    /// <summary>Returns the token that fires on session end when the session is the active one.</summary>
    SupportAuthorizationResult TryAuthorize(string sessionId);
}

/// <summary>Fail-closed fallback used when no session manager is registered.</summary>
public sealed class InactiveSupportSessionState : ISupportSessionState
{
    public static readonly InactiveSupportSessionState Instance = new();

    private static readonly SupportSessionSnapshot InactiveSnapshot = new(SupportSessionState.Off, null, CancellationToken.None);

    public SupportSessionSnapshot GetSnapshot() => InactiveSnapshot;

    public SupportAuthorizationResult TryAuthorize(string sessionId)
        => new(SupportAuthDecision.DenySessionInactive, CancellationToken.None);
}

/// <summary>Thread-safe session state store. Starts in Off (fail closed).</summary>
public sealed class SupportSessionManager : ISupportSessionState, IDisposable
{
    private readonly object _lock = new();
    private SupportSessionState _state = SupportSessionState.Off;
    private string? _activeSessionId;
    private CancellationTokenSource? _sessionCts;
    private bool _disposed;

    public SupportSessionSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            return new SupportSessionSnapshot(_state, _activeSessionId, _sessionCts?.Token ?? CancellationToken.None);
        }
    }

    public SupportAuthorizationResult TryAuthorize(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return new(SupportAuthDecision.DenySessionInactive, CancellationToken.None);

        lock (_lock)
        {
            if (_disposed
                || _state != SupportSessionState.Active
                || !string.Equals(_activeSessionId, sessionId, StringComparison.Ordinal))
            {
                return new(SupportAuthDecision.DenySessionInactive, CancellationToken.None);
            }
            return new(SupportAuthDecision.Allow, _sessionCts?.Token ?? CancellationToken.None);
        }
    }

    public void TransitionToOfferOpen(string sessionId) => Transition(SupportSessionState.OfferOpen, sessionId, activate: false);

    public void TransitionToAwaitingApproval(string sessionId) => Transition(SupportSessionState.AwaitingIdentityApproval, sessionId, activate: false);

    public void Activate(string sessionId) => Transition(SupportSessionState.Active, sessionId, activate: true);

    private void Transition(SupportSessionState next, string sessionId, bool activate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        CancellationTokenSource? old;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            old = _sessionCts;
            _sessionCts = activate ? new CancellationTokenSource() : null;
            _state = next;
            _activeSessionId = sessionId;
        }
        CancelAndDispose(old);
    }

    public void EndSession(string? sessionId = null)
    {
        CancellationTokenSource? old;
        lock (_lock)
        {
            if (_disposed)
                return;
            if (sessionId is not null && !string.Equals(_activeSessionId, sessionId, StringComparison.Ordinal))
                return;

            old = _sessionCts;
            _sessionCts = null;
            _state = SupportSessionState.Ended;
            _activeSessionId = null;
        }
        CancelAndDispose(old);
    }

    public void ResetToOff()
    {
        CancellationTokenSource? old;
        lock (_lock)
        {
            if (_disposed)
                return;
            old = _sessionCts;
            _sessionCts = null;
            _state = SupportSessionState.Off;
            _activeSessionId = null;
        }
        CancelAndDispose(old);
    }

    public void Dispose()
    {
        CancellationTokenSource? old;
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            old = _sessionCts;
            _sessionCts = null;
            _state = SupportSessionState.Off;
            _activeSessionId = null;
        }
        CancelAndDispose(old);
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
    string RepId);

/// <summary>
/// Server-side per-request principal binding for requests arriving over a support session.
/// Uses a private reference-identity sentinel so network callers cannot forge a support principal.
/// </summary>
public static class SupportSessionContext
{
    public const string PrincipalItem = "Nexus.SupportSessionPrincipal";
    public const string DispatchMarkerItem = "Nexus.SupportSessionDispatch";

    internal static readonly object TrustedDispatchMarker = new();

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
