using System;
using System.Collections.Concurrent;
using System.Linq;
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
    private long _lastInboundActivityUnixMs;

    private readonly Func<long> _nowMs;

    public PanelTunnelMonitor(int? port) : this(port, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) { }

    /// <summary>Test seam: the clock every stamp reads.</summary>
    internal PanelTunnelMonitor(int? port, Func<long> nowMs)
    {
        Port = port;
        _nowMs = nowMs;
    }

    /// <summary>Tunnel listener port; null when the bind was unavailable
    /// (port taken, non-Windows, test host) - consumers then fall back to the
    /// legacy record-based liveness signal.</summary>
    public int? Port { get; }

    public bool IsActive => Port is not null;

    /// <summary>Unix ms of the last inbound byte on the tunnel listener; 0 when
    /// nothing has arrived since service start.</summary>
    public long LastInboundActivityUnixMs => Interlocked.Read(ref _lastInboundActivityUnixMs);

    public void MarkInboundActivity() =>
        Interlocked.Exchange(ref _lastInboundActivityUnixMs, _nowMs());

    private long _lastPageSocketUnixMs;
    private long _lastBundleRequestUnixMs;
    private int _authenticatedSockets;

    /// <summary>How long after its last bundle request a page that has not opened its socket still counts as loading.</summary>
    internal static readonly TimeSpan PageRequestQuiet = TimeSpan.FromSeconds(60);

    /// <summary>Multiplex sockets currently open on the tunnel listener; every one of them passed validation at its upgrade.</summary>
    public int AuthenticatedSockets => Volatile.Read(ref _authenticatedSockets);

    /// <summary>
    /// Unix ms of the last multiplex socket open or close on the tunnel listener; 0 when none
    /// since service start. Only the loaded Nexus page opens <c>/ws</c>: qshell's own calls
    /// and retries never do, and the desktop editor previewing the panel page reaches the main
    /// port, not this listener.
    /// </summary>
    public long LastPageSocketUnixMs => Interlocked.Read(ref _lastPageSocketUnixMs);

    private long _lastPageSocketOpenedUnixMs;

    /// <summary>Unix ms of the last multiplex socket open; 0 when none since service start. A close is not liveness: killing the page's process closes its old socket after the watcher's anchor.</summary>
    public long LastPageSocketOpenedUnixMs => Interlocked.Read(ref _lastPageSocketOpenedUnixMs);

    /// <summary>True when the page holds a socket now or opened one at or after <paramref name="sinceUnixMs"/>.</summary>
    public bool PageLiveSince(long sinceUnixMs) => AuthenticatedSockets > 0 || LastPageSocketOpenedUnixMs >= sinceUnixMs;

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
        Interlocked.Exchange(ref _lastBundleRequestUnixMs, now);
        return id;
    }

    /// <summary>The request ended; only a success restamps the quiet window.</summary>
    public void BundleRequestEnded(long id, bool succeeded)
    {
        _bundleInFlight.TryRemove(id, out _);
        if (succeeded) Interlocked.Exchange(ref _lastBundleRequestUnixMs, _nowMs());
    }

    /// <summary>
    /// True while a bundle request is in flight (younger than <see cref="BundleInFlightCap"/>) or one
    /// started or succeeded within <see cref="PageRequestQuiet"/>: a page mid-load over a slow link,
    /// including a download that outlasts the quiet window.
    /// </summary>
    public bool PageLoading(long nowUnixMs)
    {
        if (nowUnixMs - Interlocked.Read(ref _lastBundleRequestUnixMs) < (long)PageRequestQuiet.TotalMilliseconds) return true;
        var cap = (long)BundleInFlightCap.TotalMilliseconds;
        foreach (var startedMs in _bundleInFlight.Values)
        {
            if (nowUnixMs - startedMs < cap) return true;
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

    private long _lastQshellRecoveringUnixMs;

    /// <summary>Unix ms of the last recovering heartbeat on the tunnel listener; 0 when none since service start.</summary>
    public long LastQshellRecoveringUnixMs => Interlocked.Read(ref _lastQshellRecoveringUnixMs);

    public void MarkQshellRecovering() =>
        Interlocked.Exchange(ref _lastQshellRecoveringUnixMs, _nowMs());

    private long _unauthorizedSinceUnixMs;
    private long _lastUnauthorizedUnixMs;
    private string _lastUnauthorizedClient = "";

    /// <summary>Unix ms of the first 401 with no authenticated success since; 0 while auth is fine.</summary>
    public long UnauthorizedSinceUnixMs => Interlocked.Read(ref _unauthorizedSinceUnixMs);

    public long LastUnauthorizedUnixMs => Interlocked.Read(ref _lastUnauthorizedUnixMs);

    /// <summary>Client class of the last 401 (see TunnelRequestMiddleware.ClientOf).</summary>
    public string LastUnauthorizedClient => Volatile.Read(ref _lastUnauthorizedClient);

    /// <summary>A 401 opens or extends the rejected run; an authenticated success ends it.</summary>
    public void RecordAuthOutcome(int status, bool authenticated, string client)
    {
        var now = _nowMs();
        if (status == StatusCodes.Status401Unauthorized)
        {
            Interlocked.CompareExchange(ref _unauthorizedSinceUnixMs, now, 0);
            Interlocked.Exchange(ref _lastUnauthorizedUnixMs, now);
            Volatile.Write(ref _lastUnauthorizedClient, client);
        }
        else if (authenticated && status < 400)
        {
            Interlocked.Exchange(ref _unauthorizedSinceUnixMs, 0);
        }
    }

    /// <summary>Header qshell adds to its own requests carrying the git SHA it was built from.</summary>
    internal const string QshellBuildHeader = "X-Nexus-Qshell-Build";

    private string _qshellBuild = "";

    /// <summary>Last qshell build seen on the tunnel; empty for a qshell that predates the header.</summary>
    public string QshellBuild => Volatile.Read(ref _qshellBuild);

    /// <summary>Returns the sanitized build when it differs from the last one seen, else null; the value is client-controlled.</summary>
    public string? NoteQshellBuild(string? headerValue)
    {
        var value = headerValue?.Trim() ?? "";
        if (value.Length is 0 or > 64 || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+' or '_')) return null;
        return Interlocked.Exchange(ref _qshellBuild, value) == value ? null : value;
    }

    /// <summary>Requests logged for the Q-series tunnel; see <see cref="TunnelRequestLog"/>.</summary>
    public TunnelRequestLog RequestLog { get; } = new();

    public bool IsTunnelRequest(HttpContext ctx) => Port is int port && ctx.Connection.LocalPort == port;

    public void SocketOpened()
    {
        Interlocked.Increment(ref _authenticatedSockets);
        var now = _nowMs();
        Interlocked.Exchange(ref _lastPageSocketOpenedUnixMs, now);
        Interlocked.Exchange(ref _lastPageSocketUnixMs, now);
    }

    /// <summary>Stamps before decrementing so a reader never sees zero sockets with a stale stamp for a page that just dropped.</summary>
    public void SocketClosed()
    {
        Interlocked.Exchange(ref _lastPageSocketUnixMs, _nowMs());
        Interlocked.Decrement(ref _authenticatedSockets);
    }
}
