#if WINDOWS
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Platform;

namespace Nexus.Service.Helper;

/// <summary>
/// Tracks the active helper connection per WTS session id. One connection
/// per session is the invariant; a new connection from the same session
/// displaces the prior one (closes the older pipe). Service-side code
/// (settings hooks, command clients, telemetry subscribers) talks to the
/// registry rather than holding pipe references directly.
/// </summary>
public sealed class HelperRegistry
{
    private readonly ConcurrentDictionary<int, HelperConnection> _bySession = new();

    // Every membership and routing change is decided under _routeGate and queues the events it
    // implies in that same critical section, so the events come out in decision order. One drainer
    // at a time raises them, outside the lock.
    private readonly object _routeGate = new();
    private readonly Queue<Action> _pending = new();
    private bool _draining;
    private HelperConnection? _routed;
    private Timer? _consoleTimer;
    private const int ConsoleChangeDebounceMs = 1000;

    public HelperRegistry()
    {
        // Fast user switching moves the console without any helper connecting; the routed helper must follow it.
        Nexus.Service.Lifecycle.WindowsServiceHost.ConsoleSessionChanged += OnConsoleSessionChanged;
    }

    /// <summary>Raised on the SCM control thread for any logon: debounced and moved to the pool.</summary>
    private void OnConsoleSessionChanged()
    {
        lock (_routeGate)
        {
            _consoleTimer ??= new Timer(_ => RerouteFromTimer(), null, Timeout.Infinite, Timeout.Infinite);
            _consoleTimer.Change(ConsoleChangeDebounceMs, Timeout.Infinite);
        }
    }

    private void RerouteFromTimer()
    {
        lock (_routeGate) { RerouteLocked(null); }
        Drain();
    }

    /// <summary>Whether <paramref name="conn"/> is the helper routed calls go to. Reads the cached routing, so it agrees with the debounced decision.</summary>
    public bool IsRouted(HelperConnection conn) => ReferenceEquals(conn, Volatile.Read(ref _routed));

    /// <summary>
    /// Recomputes the routed helper. Call under <see cref="_routeGate"/>. A change of routed SESSION queues
    /// <see cref="ConsoleHelperChanged"/>, a Connected for the new routed helper (so every push that re-asserts
    /// on connect reaches it), and <see cref="ConsoleHelperSettled"/> last. A helper replaced within its own
    /// session (a pipe reconnect) only updates the cached routing. <paramref name="justConnected"/> always
    /// gets exactly one Connected, in the same order as everything else.
    /// </summary>
    private void RerouteLocked(HelperConnection? justConnected)
    {
        var console = ActiveConsoleSessionId();
        var session = ConsolePreference.PickSessionForConsole(_bySession.Keys, console);
        var current = session is { } s && _bySession.TryGetValue(s, out var c) ? c : null;
        var previous = _routed;
        if (!ReferenceEquals(current, previous)) Volatile.Write(ref _routed, current);

        var sessionChanged = previous?.SessionId != current?.SessionId;
        if (!sessionChanged)
        {
            if (justConnected is not null) QueueConnected(justConnected);
            return;
        }

        ServiceLog.Info($"[helper-registry] routed helper now session {current?.SessionId.ToString() ?? "none"} (was {previous?.SessionId.ToString() ?? "none"}; console session {console})");
        _pending.Enqueue(() => RaiseEach(ConsoleHelperChanged, previous, current));
        if (current is not null) QueueConnected(current);
        if (justConnected is not null && !ReferenceEquals(current, justConnected)) QueueConnected(justConnected);
        _pending.Enqueue(() => RaiseEach(ConsoleHelperSettled, previous, current));
    }

    private void QueueConnected(HelperConnection conn) => _pending.Enqueue(() => RaiseEach(Connected, conn));

    private void Drain()
    {
        lock (_routeGate)
        {
            if (_draining) return;
            _draining = true;
        }
        while (true)
        {
            Action? next;
            lock (_routeGate)
            {
                if (!_pending.TryDequeue(out next))
                {
                    _draining = false;
                    return;
                }
            }
            try { next(); }
            catch (Exception ex) { ServiceLog.Warn($"[helper-registry] event failed: {ex.Message}"); }
        }
    }

    private static void RaiseEach<T>(Action<T>? ev, T arg)
    {
        if (ev is null) return;
        foreach (var d in ev.GetInvocationList())
        {
            try { ((Action<T>)d)(arg); }
            catch (Exception ex) { ServiceLog.Warn($"[helper-registry] handler failed: {ex.Message}"); }
        }
    }

    private static void RaiseEach<T1, T2>(Action<T1, T2>? ev, T1 a, T2 b)
    {
        if (ev is null) return;
        foreach (var d in ev.GetInvocationList())
        {
            try { ((Action<T1, T2>)d)(a, b); }
            catch (Exception ex) { ServiceLog.Warn($"[helper-registry] handler failed: {ex.Message}"); }
        }
    }

    /// <summary>Raised whenever a helper completes its hello handshake.</summary>
    public event Action<HelperConnection>? Connected;

    /// <summary>Raised when a helper drops or is displaced.</summary>
    public event Action<HelperConnection>? Disconnected;

    /// <summary>
    /// Every non-result envelope received from any helper. Result envelopes
    /// are routed internally by HelperConnection to the originating TCS.
    /// </summary>
    public event Action<HelperConnection, HelperEnvelope>? InboundEnvelope;

    /// <summary>
    /// Inbound envelopes from the routed (console-preferred) helper only. Per-user state a second signed-in
    /// user's helper also reports (media, audio, screen time focus, theme, idle) subscribes here, so two helpers
    /// cannot overwrite each other. Per-user actions (a tray click) stay on <see cref="InboundEnvelope"/>.
    /// </summary>
    public event Action<HelperConnection, HelperEnvelope>? ConsoleInboundEnvelope;

    /// <summary>
    /// The routed helper's session changed: a console switch, or the routed helper connecting or dropping.
    /// The previous helper may already be gone. Use <see cref="ConsolePreference.IsHandoff"/> to tell a switch
    /// between two live sessions from a helper being lost or found. Not raised for a helper replaced within
    /// its own session.
    /// </summary>
    public event Action<HelperConnection?, HelperConnection?>? ConsoleHelperChanged;

    /// <summary>
    /// Raised after every <see cref="ConsoleHelperChanged"/> subscriber has run and Connected has been
    /// re-raised for the new routed helper, so a request sent from here cannot be answered before a late
    /// clear runs.
    /// </summary>
    public event Action<HelperConnection?, HelperConnection?>? ConsoleHelperSettled;

    public ICollection<HelperConnection> GetAll() => _bySession.Values;

    public bool IsAnyConnected => !_bySession.IsEmpty;

    public HelperConnection? GetForSession(int sessionId)
        => _bySession.TryGetValue(sessionId, out var c) ? c : null;

    /// <summary>
    /// Returns the helper connection owned by <paramref name="userSid"/> (and matching
    /// <paramref name="sessionId"/> when specified). Never falls back to another user's
    /// helper, preventing cross-user spawns/input injection on shared Windows machines.
    /// </summary>
    public HelperConnection? GetForUser(string userSid, int? sessionId = null)
    {
        if (string.IsNullOrWhiteSpace(userSid)) return null;
        if (sessionId is int sid)
        {
            return _bySession.TryGetValue(sid, out var exact)
                && string.Equals(exact.UserSid, userSid, StringComparison.OrdinalIgnoreCase)
                ? exact
                : null;
        }
        foreach (var conn in _bySession.Values)
        {
            if (string.Equals(conn.UserSid, userSid, StringComparison.OrdinalIgnoreCase))
                return conn;
        }
        return null;
    }

    /// <summary>True when a helper verified for <paramref name="userSid"/> in <paramref name="sessionId"/> is connected.</summary>
    public bool HasVerifiedUser(string userSid, int sessionId)
        => GetForUser(userSid, sessionId) is not null;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    /// <summary>Id of the session on the physical console, or -1 when none is attached.</summary>
    public static int ActiveConsoleSessionId() => (int)WTSGetActiveConsoleSessionId();

    /// <summary>The helper of the session on the physical console; null when that session has none.</summary>
    public HelperConnection? GetForConsole() => GetForSession(ActiveConsoleSessionId());

    /// <summary>The console session's helper, else whichever helper exists (an RDP user has no console helper).</summary>
    public HelperConnection? GetForConsoleOrAny() => ConsolePreference.Pick(GetForConsole(), GetAny);

    /// <summary>The routed helper: the console session's, else whichever exists. Lock-free. Per-user surfaces that must reach every signed-in user use <see cref="GetAll"/>.</summary>
    public HelperConnection? GetAny() => Volatile.Read(ref _routed);

    /// <summary>
    /// Sends to every connected helper, for per-user surfaces (tray icon state, profile list, lifecycle) that each
    /// signed-in user owns. One helper failing does not stop the others; the first failure is rethrown after all finish.
    /// </summary>
    public async Task SendToAllAsync(Func<HelperConnection, Task> send)
    {
        var tasks = new List<Task>();
        foreach (var conn in _bySession.Values)
        {
            try { tasks.Add(send(conn)); }
            catch (Exception ex) { tasks.Add(Task.FromException(ex)); }
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    internal void Register(HelperConnection conn)
    {
        HelperConnection? existing;
        lock (_routeGate)
        {
            _bySession.TryGetValue(conn.SessionId, out existing);
            _bySession[conn.SessionId] = conn;
            ServiceLog.Info($"[helper-registry] connected session={conn.SessionId} pid={conn.Pid} (console session {ActiveConsoleSessionId()}, {_bySession.Count} helpers connected)");
            RerouteLocked(justConnected: conn);
        }
        if (existing is not null && !ReferenceEquals(existing, conn)) _ = Task.Run(existing.DisposeAsync);
        Drain();
    }

    internal void Unregister(HelperConnection conn)
    {
        lock (_routeGate)
        {
            if (_bySession.TryGetValue(conn.SessionId, out var existing) && ReferenceEquals(existing, conn))
            {
                _bySession.TryRemove(conn.SessionId, out _);
            }
            ServiceLog.Info($"[helper-registry] disconnected session={conn.SessionId} pid={conn.Pid} (console session {ActiveConsoleSessionId()}, {_bySession.Count} helpers remain)");
            _pending.Enqueue(() => RaiseEach(Disconnected, conn));
            RerouteLocked(null);
        }
        Drain();
    }

    internal void RaiseInbound(HelperConnection conn, HelperEnvelope env)
    {
        InboundEnvelope?.Invoke(conn, env);
        if (ConsoleInboundEnvelope is not null && IsRouted(conn)) ConsoleInboundEnvelope.Invoke(conn, env);
    }
}
#endif
