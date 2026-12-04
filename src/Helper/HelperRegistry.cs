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

    /// <summary>Raised whenever a helper completes its hello handshake.</summary>
    public event Action<HelperConnection>? Connected;

    /// <summary>Raised when a helper drops or is displaced.</summary>
    public event Action<HelperConnection>? Disconnected;

    /// <summary>
    /// Every non-result envelope received from any helper. Result envelopes
    /// are routed internally by HelperConnection to the originating TCS.
    /// </summary>
    public event Action<HelperConnection, HelperEnvelope>? InboundEnvelope;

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
    }

    internal void RaiseInbound(HelperConnection conn, HelperEnvelope env)
        => InboundEnvelope?.Invoke(conn, env);
}
#endif
