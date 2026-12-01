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

    /// <summary>True when the page holds a socket now or opened or dropped one at or after <paramref name="sinceUnixMs"/>.</summary>
    public bool PageLiveSince(long sinceUnixMs) => AuthenticatedSockets > 0 || LastPageSocketUnixMs >= sinceUnixMs;

    /// <summary>
    /// The SPA bundle: static <c>/assets/*</c> files, which the page fetches once while loading and which
    /// nothing polls. The root document, <c>/index.html</c> (the loaded page's build-reload poll), public
    /// probes and authenticated API calls do not prove a page is mid-load and never count.
    /// </summary>
    internal static bool IsBundleRequest(string path) => path.StartsWith("/assets/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A bundle request started, or finished with a success: the page is still fetching its bundle.
    /// Only these stamps count, so a page whose bundle fails or hangs holds off its recovery for at
    /// most the quiet window.
    /// </summary>
    public void MarkBundleActivity() =>
        Interlocked.Exchange(ref _lastBundleRequestUnixMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    /// <summary>True when a bundle request started or succeeded within <see cref="PageRequestQuiet"/>: a page mid-load over a slow link.</summary>
    public bool PageLoading(long nowUnixMs) =>
        nowUnixMs - Interlocked.Read(ref _lastBundleRequestUnixMs) < (long)PageRequestQuiet.TotalMilliseconds;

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
