using System;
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

    public PanelTunnelMonitor(int? port) => Port = port;

    /// <summary>Tunnel listener port; null when the bind was unavailable
    /// (port taken, non-Windows, test host) - consumers then fall back to the
    /// legacy record-based liveness signal.</summary>
    public int? Port { get; }

    public bool IsActive => Port is not null;

    /// <summary>Unix ms of the last inbound byte on the tunnel listener; 0 when
    /// nothing has arrived since service start.</summary>
    public long LastInboundActivityUnixMs => Interlocked.Read(ref _lastInboundActivityUnixMs);

    public void MarkInboundActivity() =>
        Interlocked.Exchange(ref _lastInboundActivityUnixMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    private long _lastPageSocketUnixMs;
    private long _lastPageRequestUnixMs;
    private int _authenticatedSockets;
    private int _pageRequestsInFlight;

    /// <summary>How long after its last successful request a page that has not opened its socket still counts as loading.</summary>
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

    /// <summary>True when the page holds a socket now or opened or dropped one at or after <paramref name="sinceUnixMs"/>.</summary>
    public bool PageLiveSince(long sinceUnixMs) => AuthenticatedSockets > 0 || LastPageSocketUnixMs >= sinceUnixMs;

    /// <summary>
    /// qshell's own endpoints (nexus-service bootstrap: ping, pair, allocate). Their traffic says
    /// the shell runs, not that the page does, so it never counts as page activity.
    /// </summary>
    internal static bool IsShellRequest(string method, string path)
    {
        var trimmed = path.Length > 1 ? path.TrimEnd('/') : path;
        return (HttpMethods.IsGet(method) && (string.Equals(trimmed, "/ping", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(trimmed, "/pair", StringComparison.OrdinalIgnoreCase)))
            || (HttpMethods.IsPost(method) && string.Equals(trimmed, "/panel/devices", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A non-shell request has started: the page is fetching its document, bundle or data.</summary>
    public void PageRequestStarted() => Interlocked.Increment(ref _pageRequestsInFlight);

    /// <summary>
    /// The request ended. Only a success stamps the loading window: a stale-session page whose
    /// calls all fail must not hold off its recovery.
    /// </summary>
    public void PageRequestFinished(bool succeeded)
    {
        if (succeeded) Interlocked.Exchange(ref _lastPageRequestUnixMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Interlocked.Decrement(ref _pageRequestsInFlight);
    }

    /// <summary>True while a non-shell request is in flight or one succeeded within <see cref="PageRequestQuiet"/>: a page still loading over a slow link.</summary>
    public bool PageLoading(long nowUnixMs) =>
        Volatile.Read(ref _pageRequestsInFlight) > 0
        || nowUnixMs - Interlocked.Read(ref _lastPageRequestUnixMs) < (long)PageRequestQuiet.TotalMilliseconds;

    /// <summary>Requests logged for the Q-series tunnel; see <see cref="TunnelRequestLog"/>.</summary>
    public TunnelRequestLog RequestLog { get; } = new();

    public bool IsTunnelRequest(HttpContext ctx) => Port is int port && ctx.Connection.LocalPort == port;

    public void SocketOpened()
    {
        Interlocked.Increment(ref _authenticatedSockets);
        Interlocked.Exchange(ref _lastPageSocketUnixMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    /// <summary>Stamps before decrementing so a reader never sees zero sockets with a stale stamp for a page that just dropped.</summary>
    public void SocketClosed()
    {
        Interlocked.Exchange(ref _lastPageSocketUnixMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Interlocked.Decrement(ref _authenticatedSockets);
    }
}
