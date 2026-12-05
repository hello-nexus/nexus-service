using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using Microsoft.AspNetCore.Http;

namespace Nexus.Service.Panel;

/// <summary>
/// Liveness signal for the Q-series panel's USB reverse tunnel. The service
/// binds a second loopback-only listener on <see cref="Port"/> and
/// <c>QSeriesPortWatcher</c> points the panel's <c>adb reverse</c> at it. The
/// adb tunnel is the only intended client; another loopback-local process
/// connecting there would also count, and the signal is host-global (a second
/// attached panel shares it) - parity with the single-record legacy signal.
/// On the main port, panel traffic is indistinguishable from the desktop
/// dashboard - both arrive as 127.0.0.1 - which let an open dashboard mask a
/// stranded panel from the watcher's escalation reboot.
/// <see cref="MarkInboundActivity"/> is stamped by the tunnel listener's
/// connection middleware on every inbound read, including WebSocket keepalive
/// pongs, so an idle-but-healthy panel still registers activity.
/// </summary>
public sealed class PanelTunnelMonitor
{
    /// <summary>Stamp value for an event that has not happened; far enough below any reading that elapsed math cannot overflow.</summary>
    public const long Never = long.MinValue / 4;

    private long _lastInboundActivityMs = Never;

    private readonly Func<long> _nowMs;

    public PanelTunnelMonitor(int? port) : this(port, () => Nexus.Service.Common.HostClock.MonotonicMs(Nexus.Service.Common.HostClock.Instance)) { }

    /// <summary>Test seam: the clock every stamp reads, in monotonic milliseconds.</summary>
    internal PanelTunnelMonitor(int? port, Func<long> nowMs) : this(port, nowMs, new TunnelRequestLog()) { }

    /// <summary>Test seam: also the request log, so a test can read its lines.</summary>
    internal PanelTunnelMonitor(int? port, Func<long> nowMs, TunnelRequestLog requestLog)
    {
        Port = port;
        _nowMs = nowMs;
        RequestLog = requestLog;
    }

    /// <summary>Tunnel listener port; null when the bind was unavailable
    /// (port taken, non-Windows, test host) - consumers then fall back to the
    /// legacy record-based liveness signal.</summary>
    public int? Port { get; }

    public bool IsActive => Port is not null;

    /// <summary>Monotonic ms of the last inbound byte on the tunnel listener; <see cref="Never"/> when
    /// nothing has arrived since service start.</summary>
    public long LastInboundActivityMs => Interlocked.Read(ref _lastInboundActivityMs);

    public void MarkInboundActivity() =>
        Interlocked.Exchange(ref _lastInboundActivityMs, _nowMs());

    private long _lastPageSocketMs = Never;
    private long _lastBundleRequestMs = Never;
    private int _authenticatedSockets;

    /// <summary>How long after its last bundle request a page that has not opened its socket still counts as loading.</summary>
    internal static readonly TimeSpan PageRequestQuiet = TimeSpan.FromSeconds(60);

    /// <summary>Multiplex sockets currently open on the tunnel listener; every one of them passed validation at its upgrade.</summary>
    public int AuthenticatedSockets => Volatile.Read(ref _authenticatedSockets);

    /// <summary>
    /// Monotonic ms of the last multiplex socket open or close on the tunnel listener; <see cref="Never"/> when none
    /// since service start. Only the loaded Nexus page opens <c>/ws</c>: qshell's own calls
    /// and retries never do, and the desktop editor previewing the panel page reaches the main
    /// port, not this listener.
    /// </summary>
    public long LastPageSocketMs => Interlocked.Read(ref _lastPageSocketMs);

    private long _lastPageSocketOpenedMs = Never;

    /// <summary>Monotonic ms of the last multiplex socket open; <see cref="Never"/> when none since service start. A close is not liveness: killing the page's process closes its old socket after the watcher's anchor.</summary>
    public long LastPageSocketOpenedMs => Interlocked.Read(ref _lastPageSocketOpenedMs);

    /// <summary>True when the page holds a socket now or opened one at or after <paramref name="sinceMs"/>.</summary>
    public bool PageLiveSince(long sinceMs) => AuthenticatedSockets > 0 || LastPageSocketOpenedMs >= sinceMs;

    /// <summary>
    /// The SPA's code bundle: GET of a static <c>/assets/*.js</c> or <c>*.css</c> file, which a page fetches
    /// while loading. The root document, <c>/index.html</c> (the loaded page's build-reload poll), icon and
    /// image assets a loaded page keeps fetching, HEAD probes, public probes and API calls do not prove a
    /// page is mid-load and never count.
    /// </summary>
    internal static bool IsBundleRequest(string method, string path) =>
        HttpMethods.IsGet(method)
        && path.StartsWith("/assets/", StringComparison.OrdinalIgnoreCase)
        && (path.EndsWith(".js", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".css", StringComparison.OrdinalIgnoreCase));

    /// <summary>Longest an in-flight bundle request keeps counting; a hung one ages out.</summary>
    internal static readonly TimeSpan BundleInFlightCap = TimeSpan.FromMinutes(5);

    private long _bundleRequestSeq;
    private readonly ConcurrentDictionary<long, long> _bundleInFlight = new();

    /// <summary>A bundle request started; pass the id to <see cref="BundleRequestEnded"/>.</summary>
    public long BundleRequestStarted()
    {
        var id = Interlocked.Increment(ref _bundleRequestSeq);
        var now = _nowMs();
        _bundleInFlight[id] = now;
        Interlocked.Exchange(ref _lastBundleRequestMs, now);
        return id;
    }

    /// <summary>The request ended; only a success restamps the quiet window.</summary>
    public void BundleRequestEnded(long id, bool succeeded)
    {
        _bundleInFlight.TryRemove(id, out _);
        if (succeeded) Interlocked.Exchange(ref _lastBundleRequestMs, _nowMs());
    }

    /// <summary>
    /// True while a bundle request is in flight (younger than <see cref="BundleInFlightCap"/>) or one
    /// started or succeeded within <see cref="PageRequestQuiet"/>: a page mid-load over a slow link,
    /// including a download that outlasts the quiet window.
    /// </summary>
    public bool PageLoading(long nowMs)
    {
        if (nowMs - Interlocked.Read(ref _lastBundleRequestMs) < (long)PageRequestQuiet.TotalMilliseconds) return true;
        var cap = (long)BundleInFlightCap.TotalMilliseconds;
        foreach (var startedMs in _bundleInFlight.Values)
        {
            if (nowMs - startedMs < cap) return true;
        }
        return false;
    }

    /// <summary>Header a self-recovering qshell adds to its <c>GET /ping</c> while its page is not rendered.</summary>
    internal const string QshellStateHeader = "X-Nexus-Qshell";

    internal const string QshellRecoveringValue = "recovering";

    /// <summary>True only for qshell's explicit heartbeat: <c>GET /ping</c> carrying the recovering state header.</summary>
    internal static bool IsQshellRecoveringHeartbeat(string method, string path, string? headerValue) =>
        HttpMethods.IsGet(method)
        && string.Equals(path.Length > 1 ? path.TrimEnd('/') : path, "/ping", StringComparison.OrdinalIgnoreCase)
        && string.Equals(headerValue?.Trim(), QshellRecoveringValue, StringComparison.OrdinalIgnoreCase);

    private long _lastQshellRecoveringMs = Never;

    /// <summary>Monotonic ms of the last recovering heartbeat on the tunnel listener; <see cref="Never"/> when none since service start.</summary>
    public long LastQshellRecoveringMs => Interlocked.Read(ref _lastQshellRecoveringMs);

    public void MarkQshellRecovering() =>
        Interlocked.Exchange(ref _lastQshellRecoveringMs, _nowMs());

    /// <summary>Header qshell adds to its own requests carrying the git SHA it was built from.</summary>
    internal const string QshellBuildHeader = "X-Nexus-Qshell-Build";

    /// <summary>Distinct builds logged per service process; the header is client-controlled.</summary>
    internal const int MaxQshellBuildsLogged = 16;

    /// <summary>Builds already logged, keyed by value: a tunnel request carries no panel identity, as every panel arrives through the host adb server.</summary>
    private readonly HashSet<string> _qshellBuildsLogged = new(StringComparer.Ordinal);

    /// <summary>Returns the build the first time this service process sees it, else null; a value that could forge a log line is ignored.</summary>
    public string? NoteQshellBuild(string? headerValue)
    {
        if (string.IsNullOrEmpty(headerValue)) return null;
        lock (_qshellBuildsLogged)
        {
            if (_qshellBuildsLogged.Contains(headerValue) || _qshellBuildsLogged.Count >= MaxQshellBuildsLogged) return null;
            if (!IsPlainBuild(headerValue)) return null;
            _qshellBuildsLogged.Add(headerValue);
        }
        return headerValue;
    }

    private static bool IsPlainBuild(string value)
    {
        if (value.Length > 64) return false;
        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '+' or '_')) return false;
        }
        return true;
    }

    /// <summary>Requests logged for the Q-series tunnel; see <see cref="TunnelRequestLog"/>.</summary>
    public TunnelRequestLog RequestLog { get; }

    public bool IsTunnelRequest(HttpContext ctx) => Port is int port && ctx.Connection.LocalPort == port;

    public void SocketOpened()
    {
        Interlocked.Increment(ref _authenticatedSockets);
        var now = _nowMs();
        Interlocked.Exchange(ref _lastPageSocketOpenedMs, now);
        Interlocked.Exchange(ref _lastPageSocketMs, now);
    }

    /// <summary>Stamps before decrementing so a reader never sees zero sockets with a stale stamp for a page that just dropped.</summary>
    public void SocketClosed()
    {
        Interlocked.Exchange(ref _lastPageSocketMs, _nowMs());
        Interlocked.Decrement(ref _authenticatedSockets);
    }
}
