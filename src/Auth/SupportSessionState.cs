using System;
using System.Threading;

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

public enum SupportAuthDecision
{
    Allow,
    DenySessionInactive,
}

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
