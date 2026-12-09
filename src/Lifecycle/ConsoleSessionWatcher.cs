using System;
using System.Threading;

namespace Nexus.Service.Lifecycle;

/// <summary>
/// Keeps one last-known console state (session id and lock) shared by the WTS event path and a light poll,
/// both updating it under one gate and both running the same handler. Events stay the primary path; the poll
/// fires only when a direct read differs from the last known state, which covers transitions Windows never
/// notifies a service about (a restart sign-on session that becomes the console without an event).
/// The handler runs under the gate, so an event and a poll that land together are serialized and the second
/// sees the state the first recorded.
/// </summary>
internal sealed class ConsoleSessionWatcher : IDisposable
{
    private readonly Func<int> _consoleSession;
    private readonly Func<bool?> _consoleLocked;
    private readonly Action<uint, int, string, bool> _handle;
    private readonly object _gate = new();
    private Timer? _timer;
    private volatile bool _disposed;
    private int _lastConsole = -1;
    private bool _lastLocked;

    /// <param name="consoleSession">Session at the physical console, negative when none.</param>
    /// <param name="consoleLocked">Lock state of that session, null when it cannot be read.</param>
    /// <param name="handle">The WTS event handler: event type, session id, reason for the log line, true when the poll inferred the event.</param>
    public ConsoleSessionWatcher(Func<int> consoleSession, Func<bool?> consoleLocked, Action<uint, int, string, bool> handle)
    {
        _consoleSession = consoleSession;
        _consoleLocked = consoleLocked;
        _handle = handle;
    }

    /// <summary>Records the current state without running the handler.</summary>
    public void Seed()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            Record();
        }
    }

    /// <summary>Starts the poll. Call after <see cref="Seed"/>.</summary>
    public void Start(TimeSpan interval)
    {
        lock (_gate)
        {
            if (_disposed || _timer is not null)
            {
                return;
            }
            _timer = new Timer(_ => Poll(), null, interval, interval);
        }
    }

    /// <summary>A WTS event. Always handled (it carries intent the poll cannot see); the state it leaves is what the poll compares to.</summary>
    public void OnWtsEvent(uint eventType, int sessionId)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            var previousConsole = _lastConsole;
            var console = _consoleSession();
            Record(console, _consoleLocked());
            // A console that moved without its own event (restart sign-on) would otherwise be recorded here and never applied.
            if (console >= 0 && console != previousConsole && eventType != ConsoleLockTracker.ConsoleConnect)
            {
                _handle(ConsoleLockTracker.ConsoleConnect, console, "WTS event: console changed", true);
            }
            _handle(eventType, sessionId, $"WTS event {eventType} for session {sessionId}", false);
        }
    }

    /// <summary>One poll tick: runs the handler only when the console or its lock differs from the last known state.</summary>
    public void Poll()
    {
        // A tick that finds the gate busy is skipped: the next one compares against whatever the holder recorded.
        if (!Monitor.TryEnter(_gate))
        {
            return;
        }
        try
        {
            if (_disposed)
            {
                return;
            }
            var console = _consoleSession();
            var locked = _consoleLocked();
            if (console != _lastConsole)
            {
                var previous = _lastConsole;
                Record(console, locked);
                _handle(console >= 0 ? ConsoleLockTracker.ConsoleConnect : ConsoleLockTracker.ConsoleDisconnect,
                    console >= 0 ? console : previous, "poll: console changed", true);
            }
            else if (locked is { } l && l != _lastLocked)
            {
                Record(console, locked);
                _handle(l ? ConsoleLockTracker.SessionLock : ConsoleLockTracker.SessionUnlock, console, "poll: lock changed", true);
            }
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    // Takes no gate: the SCM stop path must not wait on a poll in flight, which finds the flag and does nothing more.
    public void Dispose()
    {
        _disposed = true;
        Interlocked.Exchange(ref _timer, null)?.Dispose();
    }

    private void Record() => Record(_consoleSession(), _consoleLocked());

    // An unreadable lock keeps the previous value: no information is not a transition.
    private void Record(int console, bool? locked)
    {
        _lastConsole = console;
        if (locked is { } l)
        {
            _lastLocked = l;
        }
    }
}
