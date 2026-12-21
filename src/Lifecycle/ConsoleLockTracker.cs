using System;

namespace Nexus.Service.Lifecycle;

/// <summary>
/// Turns per-session WTS notifications into one flag: is the session at the physical console locked.
/// A service is told about every session, so a lock in a session that is not at the console (the one
/// left behind by fast user switching) must not darken hardware the console user is looking at, and a
/// logon or console takeover must re-read the console instead of trusting an earlier lock.
/// Emits only changes. Events and the startup seed are serialized by an internal gate.
/// </summary>
internal sealed class ConsoleLockTracker
{
    internal const uint ConsoleConnect = 0x1;
    internal const uint ConsoleDisconnect = 0x2;
    internal const uint SessionLogon = 0x5;
    internal const uint SessionLogoff = 0x6;
    internal const uint SessionLock = 0x7;
    internal const uint SessionUnlock = 0x8;

    private readonly Func<int> _consoleSession;
    private readonly Func<bool?> _consoleLocked;
    private readonly Action<bool> _raise;
    private readonly object _gate = new();
    private bool _locked;

    /// <param name="consoleSession">Session at the physical console, negative when none.</param>
    /// <param name="consoleLocked">Lock state of that session, null when it cannot be read.</param>
    /// <param name="raise">Called with the new state after every change. True = locked.</param>
    public ConsoleLockTracker(Func<int> consoleSession, Func<bool?> consoleLocked, Action<bool> raise)
    {
        _consoleSession = consoleSession;
        _consoleLocked = consoleLocked;
        _raise = raise;
    }

    /// <summary>
    /// Reads the console's lock state once without waiting for an event. A service that starts after the
    /// console was locked (restart sign-on locks the session before the service runs) is told nothing
    /// about that lock. A locked read is raised even when an earlier event already set the flag, because
    /// that event may have fired before anyone subscribed. An unlocked or unreadable state changes nothing.
    /// </summary>
    public void Seed()
    {
        lock (_gate)
        {
            if (_consoleLocked() is true)
            {
                _locked = true;
                _raise(true);
            }
        }
    }

    public void OnSessionEvent(uint eventType, int sessionId)
    {
        lock (_gate)
        {
            OnSessionEventLocked(eventType, sessionId);
        }
    }

    private void OnSessionEventLocked(uint eventType, int sessionId)
    {
        var console = _consoleSession();
        switch (eventType)
        {
            case SessionLock:
            case SessionUnlock:
                if (console >= 0 && sessionId != console)
                {
                    return;
                }
                Apply(eventType == SessionLock);
                break;
            case SessionLogon:
                // A session that just logged on shows a desktop, so an unreadable state is unlocked.
                if (console >= 0 && sessionId != console)
                {
                    return;
                }
                Apply(_consoleLocked() ?? false);
                break;
            case ConsoleConnect:
                // The lock screen of a session coming back to the console is real; an unreadable state changes nothing.
                if (_consoleLocked() is { } locked)
                {
                    Apply(locked);
                }
                break;
        }
    }

    private void Apply(bool locked)
    {
        if (_locked == locked)
        {
            return;
        }
        _locked = locked;
        _raise(locked);
    }
}
