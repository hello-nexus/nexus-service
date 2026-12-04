#if WINDOWS
using System;
using System.Collections.Concurrent;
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
    private readonly object _routeGate = new();
    private HelperConnection? _routed;
    private System.Threading.Timer? _consoleTimer;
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
            _consoleTimer ??= new System.Threading.Timer(_ => Reroute(null), null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
            _consoleTimer.Change(ConsoleChangeDebounceMs, System.Threading.Timeout.Infinite);
        }
    }

    /// <summary>Whether <paramref name="conn"/> is the helper routed calls go to.</summary>
    public bool IsRouted(HelperConnection conn)
        => ConsolePreference.AcceptsFrom(_bySession.Keys, ActiveConsoleSessionId(), conn.SessionId);

    /// <summary>
    /// Recomputes the routed helper and, when it changed, raises <see cref="ConsoleHelperChanged"/> and re-raises
    /// <see cref="Connected"/> for the new one (unless it is the helper that just connected, whose own
    /// Connected follows), so every state push that re-asserts on connect reaches the new console helper.
    /// </summary>
    private void Reroute(HelperConnection? justConnected)
    {
        HelperConnection? previous, current;
        lock (_routeGate)
        {
            var session = ConsolePreference.PickSessionForConsole(_bySession.Keys, ActiveConsoleSessionId());
            current = session is { } s && _bySession.TryGetValue(s, out var c) ? c : null;
            if (ReferenceEquals(current, _routed)) return;
            previous = _routed;
            _routed = current;
        }
        ServiceLog.Info($"[helper-registry] routed helper now session {current?.SessionId.ToString() ?? "none"} (was {previous?.SessionId.ToString() ?? "none"}; console session {ActiveConsoleSessionId()})");
        RaiseEach(ConsoleHelperChanged, previous, current);
        if (current is not null && !ReferenceEquals(current, justConnected)) RaiseEach(Connected, current);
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
    /// user's helper also reports (media, audio, screen time, theme, idle) subscribes here, so two helpers
    /// cannot overwrite each other. Per-user actions (a tray click) stay on <see cref="InboundEnvelope"/>.
    /// </summary>
    public event Action<HelperConnection, HelperEnvelope>? ConsoleInboundEnvelope;

    /// <summary>
    /// The routed helper changed: a console switch, or the routed helper connecting or dropping. The previous
    /// helper may already be gone. Raised before <see cref="Connected"/> is re-raised for the new one.
    /// </summary>
    public event Action<HelperConnection?, HelperConnection?>? ConsoleHelperChanged;

    public System.Collections.Generic.ICollection<HelperConnection> GetAll() => _bySession.Values;

    public bool IsAnyConnected => !_bySession.IsEmpty;

    public HelperConnection? GetForSession(int sessionId)
        => _bySession.TryGetValue(sessionId, out var c) ? c : null;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    /// <summary>Id of the session on the physical console, or -1 when none is attached.</summary>
    public static int ActiveConsoleSessionId() => (int)WTSGetActiveConsoleSessionId();

    /// <summary>The helper of the session on the physical console; null when that session has none.</summary>
    public HelperConnection? GetForConsole() => GetForSession(ActiveConsoleSessionId());

    /// <summary>The console session's helper, else whichever helper exists (an RDP user has no console helper).</summary>
    public HelperConnection? GetForConsoleOrAny() => ConsolePreference.Pick(GetForConsole(), GetAny);

    /// <summary>The console session's helper, else whichever helper exists. Per-user surfaces that must reach every signed-in user use <see cref="GetAll"/>.</summary>
    public HelperConnection? GetAny()
    {
        var console = ActiveConsoleSessionId();
        var picked = ConsolePreference.PickForConsole(_bySession, console);
        if (_bySession.Count > 1) LogPickChange(picked, console);
        return picked;
    }

    private int _lastPickedSession = int.MinValue;
    private int _lastPickConsole = int.MinValue;

    /// <summary>Two-user diagnostics: one line each time the routed helper or the console session changes, not per call.</summary>
    private void LogPickChange(HelperConnection? picked, int console)
    {
        var session = picked?.SessionId ?? -2;
        if (session == _lastPickedSession && console == _lastPickConsole) return;
        _lastPickedSession = session;
        _lastPickConsole = console;
        ServiceLog.Info($"[helper-registry] routed calls go to session {session} (console session {console}, {_bySession.Count} helpers connected)");
    }

    /// <summary>
    /// Sends to every connected helper, for per-user surfaces (tray icon state, profile list, lifecycle) that each
    /// signed-in user owns. One helper failing does not stop the others; the first failure is rethrown after all finish.
    /// </summary>
    public async Task SendToAllAsync(Func<HelperConnection, Task> send)
    {
        var tasks = new System.Collections.Generic.List<Task>();
        foreach (var conn in _bySession.Values)
        {
            try { tasks.Add(send(conn)); }
            catch (Exception ex) { tasks.Add(Task.FromException(ex)); }
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    internal void Register(HelperConnection conn)
    {
        if (_bySession.TryGetValue(conn.SessionId, out var existing) && !ReferenceEquals(existing, conn))
        {
            _ = Task.Run(existing.DisposeAsync);
        }
        _bySession[conn.SessionId] = conn;
        ServiceLog.Info($"[helper-registry] connected session={conn.SessionId} pid={conn.Pid} (console session {ActiveConsoleSessionId()}, {_bySession.Count} helpers connected)");
        Reroute(justConnected: conn);
        Connected?.Invoke(conn);
    }

    internal void Unregister(HelperConnection conn)
    {
        if (_bySession.TryGetValue(conn.SessionId, out var existing) && ReferenceEquals(existing, conn))
        {
            _bySession.TryRemove(conn.SessionId, out _);
        }
        ServiceLog.Info($"[helper-registry] disconnected session={conn.SessionId} pid={conn.Pid} (console session {ActiveConsoleSessionId()}, {_bySession.Count} helpers remain)");
        Disconnected?.Invoke(conn);
        Reroute(null);
    }

    internal void RaiseInbound(HelperConnection conn, HelperEnvelope env)
    {
        InboundEnvelope?.Invoke(conn, env);
        if (ConsoleInboundEnvelope is not null && IsRouted(conn)) ConsoleInboundEnvelope.Invoke(conn, env);
    }
}
#endif
