using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System;
using System.IO.Pipelines;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Panel;
using Nexus.Service.QSeries;
using Xunit;

namespace Nexus.Service.Tests.QSeries;

public class PanelTunnelMonitorTests
{
    [Fact]
    public void Inactive_when_port_null()
    {
        var monitor = new PanelTunnelMonitor(null);
        Assert.False(monitor.IsActive);
        Assert.Null(monitor.Port);
    }

    [Fact]
    public void Active_with_port_and_zero_activity_until_marked()
    {
        var monitor = new PanelTunnelMonitor(9401);
        Assert.True(monitor.IsActive);
        Assert.Equal(9401, monitor.Port);
        Assert.Equal(0, monitor.LastInboundActivityUnixMs);

        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        monitor.MarkInboundActivity();
        Assert.InRange(monitor.LastInboundActivityUnixMs, before, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }
}

public class PanelTunnelAuthTests
{
    private static DefaultHttpContext ContextOnPort(int port)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.LocalPort = port;
        return ctx;
    }

    [Fact]
    public void Only_tunnel_port_requests_are_tunnel_requests()
    {
        var monitor = new PanelTunnelMonitor(9401);
        Assert.False(monitor.IsTunnelRequest(ContextOnPort(9400)));
        Assert.True(monitor.IsTunnelRequest(ContextOnPort(9401)));
    }

    [Fact]
    public void Unbound_monitor_never_matches()
    {
        var monitor = new PanelTunnelMonitor(null);
        Assert.False(monitor.IsTunnelRequest(ContextOnPort(0)));
    }

    [Fact]
    public void Socket_count_balances_and_close_restamps()
    {
        var monitor = new PanelTunnelMonitor(9401);
        monitor.SocketOpened();
        monitor.SocketOpened();
        Assert.Equal(2, monitor.AuthenticatedSockets);
        var opened = monitor.LastPageSocketUnixMs;
        Assert.NotEqual(0, opened);

        monitor.SocketClosed();
        monitor.SocketClosed();
        Assert.Equal(0, monitor.AuthenticatedSockets);
        Assert.True(monitor.LastPageSocketUnixMs >= opened);
    }
}

public class PanelContactedSinceTests
{
    private const long FirstSeen = 1_000_000;

    private static PanelTunnelMonitor Monitor() => new(9401);

    [Fact]
    public void Tunnel_active_with_a_page_socket_is_alive()
    {
        var monitor = Monitor();
        monitor.SocketOpened();
        Assert.True(QSeriesPortWatcher.PanelContactedSince(monitor, null, 0));
        Assert.True(QSeriesPortWatcher.PanelContactedSince(monitor, null, FirstSeen));
    }

    [Fact]
    public void Tunnel_active_with_a_socket_that_came_and_went_since_first_seen_is_alive()
    {
        var monitor = Monitor();
        monitor.SocketOpened();
        monitor.SocketClosed();
        Assert.True(QSeriesPortWatcher.PanelContactedSince(monitor, null, 0));
    }

    [Fact]
    public void Shell_bytes_and_authorized_calls_without_a_page_socket_are_not_alive()
    {
        // qshell's ping, pair and allocate retries: bytes and an authorized request, never a socket.
        var monitor = Monitor();
        monitor.MarkInboundActivity();
        Assert.False(QSeriesPortWatcher.PanelContactedSince(monitor, null, 1));
    }

    [Fact]
    public void Tunnel_active_with_a_socket_older_than_first_seen_is_dead()
    {
        var monitor = Monitor();
        monitor.SocketOpened();
        monitor.SocketClosed();
        Assert.False(QSeriesPortWatcher.PanelContactedSince(monitor, null, monitor.LastPageSocketUnixMs + 1));
    }

    [Fact]
    public void A_bundle_fetch_holds_the_reboot_off_until_the_quiet_window_passes()
    {
        var monitor = Monitor();
        monitor.BundleRequestEnded(monitor.BundleRequestStarted(), true);
        Assert.True(QSeriesPortWatcher.PanelContactedSince(monitor, null, 1));
        var later = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (long)PanelTunnelMonitor.PageRequestQuiet.TotalMilliseconds + 1;
        Assert.False(monitor.PageLoading(later));
    }

    [Fact]
    public void No_bundle_fetch_is_not_loading()
    {
        Assert.False(Monitor().PageLoading(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
    }

    [Theory]
    [InlineData("GET", "/assets/index-abc.js", true)]
    [InlineData("GET", "/Assets/chunk.css", true)]
    [InlineData("HEAD", "/assets/index-abc.js", false)]
    [InlineData("GET", "/assets/devices/fan.png", false)]
    [InlineData("GET", "/assets/brands/x.svg", false)]
    [InlineData("GET", "/", false)]
    [InlineData("GET", "/index.html", false)]
    [InlineData("GET", "/ready", false)]
    [InlineData("GET", "/hardware/profile", false)]
    [InlineData("GET", "/panel/phone/x", false)]
    [InlineData("POST", "/panel/devices", false)]
    [InlineData("GET", "/ping", false)]
    [InlineData("GET", "/assetsx.js", false)]
    [InlineData("GET", "/ws", false)]
    public void Only_bundle_code_gets_count_as_loading(string method, string path, bool bundle)
    {
        Assert.Equal(bundle, PanelTunnelMonitor.IsBundleRequest(method, path));
    }

    [Fact]
    public void A_bundle_download_in_flight_holds_loading_past_the_quiet_window_but_ages_out()
    {
        var monitor = Monitor();
        var id = monitor.BundleRequestStarted();
        var start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var pastQuiet = start + (long)PanelTunnelMonitor.PageRequestQuiet.TotalMilliseconds + 1;
        Assert.True(monitor.PageLoading(pastQuiet));
        Assert.False(monitor.PageLoading(start + (long)PanelTunnelMonitor.BundleInFlightCap.TotalMilliseconds + 1));
        monitor.BundleRequestEnded(id, false);
        Assert.False(monitor.PageLoading(pastQuiet));
    }

    [Fact]
    public async Task A_sixty_second_index_html_poll_never_holds_page_loading()
    {
        var monitor = new PanelTunnelMonitor(9401);
        var ctx = new DefaultHttpContext();
        ctx.Connection.LocalPort = 9401;
        ctx.Request.Method = "GET";
        ctx.Request.Path = "/index.html";
        for (var i = 0; i < 3; i++)
        {
            await TunnelRequestMiddleware.InvokeAsync(ctx, _ => Task.CompletedTask, monitor);
            Assert.False(monitor.PageLoading(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        }
    }

    [Fact]
    public async Task Middleware_rethrows_and_leaves_no_in_flight_bundle_request()
    {
        var monitor = new PanelTunnelMonitor(9401);
        var ctx = new DefaultHttpContext();
        ctx.Connection.LocalPort = 9401;
        ctx.Request.Method = "GET";
        ctx.Request.Path = "/assets/app.js";
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TunnelRequestMiddleware.InvokeAsync(ctx, _ => throw new InvalidOperationException(), monitor));
        var pastQuiet = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (long)PanelTunnelMonitor.PageRequestQuiet.TotalMilliseconds + 1;
        Assert.False(monitor.PageLoading(pastQuiet));
    }

    private sealed class Upgradable : Microsoft.AspNetCore.Http.Features.IHttpUpgradeFeature
    {
        public bool IsUpgradableRequest => true;
        public Task<System.IO.Stream> UpgradeAsync() => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(true, "websocket", true)]
    [InlineData(true, "WebSocket", true)]
    [InlineData(true, "h2c", false)]
    [InlineData(false, "websocket", false)]
    public void Websocket_upgrade_is_detected_without_the_websocket_middleware(bool upgradable, string header, bool expected)
    {
        var ctx = new DefaultHttpContext();
        if (upgradable) ctx.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpUpgradeFeature>(new Upgradable());
        ctx.Request.Headers.Upgrade = header;
        Assert.Equal(expected, TunnelRequestMiddleware.IsWebSocketUpgrade(ctx));
    }

    [Fact]
    public void Tunnel_active_ignores_record_last_seen()
    {
        // A fresh record LastSeenAt (qshell allocate, desktop dashboard GETs) must not
        // count as panel liveness when the tunnel signal is available.
        Assert.False(QSeriesPortWatcher.PanelContactedSince(Monitor(), FirstSeen + 500, FirstSeen));
    }

    [Fact]
    public void Legacy_fallback_uses_record_last_seen()
    {
        Assert.True(QSeriesPortWatcher.PanelContactedSince(null, FirstSeen + 1, FirstSeen));
        Assert.False(QSeriesPortWatcher.PanelContactedSince(null, FirstSeen - 1, FirstSeen));
        Assert.False(QSeriesPortWatcher.PanelContactedSince(null, null, FirstSeen));
    }
}

public class EscalationRebootPermittedTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 8, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void First_attempt_with_no_prior_reboots_is_permitted()
    {
        Assert.True(QSeriesPortWatcher.EscalationRebootPermitted(0, null, null, Now));
    }

    [Fact]
    public void Budget_exhausted_after_three_attempts()
    {
        Assert.True(QSeriesPortWatcher.EscalationRebootPermitted(2, null, null, Now));
        Assert.False(QSeriesPortWatcher.EscalationRebootPermitted(3, null, null, Now));
    }

    [Fact]
    public void Recent_reseat_reboot_blocks_escalation()
    {
        // Any reboot (reseat path included) within its 2-min cooldown must
        // block; past it, escalation is allowed again.
        Assert.False(QSeriesPortWatcher.EscalationRebootPermitted(0, Now.AddMinutes(-1), null, Now));
        Assert.True(QSeriesPortWatcher.EscalationRebootPermitted(0, Now.AddMinutes(-3), null, Now));
    }

    [Fact]
    public void Escalation_retries_are_spaced_thirty_minutes()
    {
        Assert.False(QSeriesPortWatcher.EscalationRebootPermitted(1, Now.AddMinutes(-29), Now.AddMinutes(-29), Now));
        Assert.True(QSeriesPortWatcher.EscalationRebootPermitted(1, Now.AddMinutes(-31), Now.AddMinutes(-31), Now));
    }
}

public class StaleSessionDetectedTests
{
    private const long FirstSeen = 1_000_000;
    private static readonly long Grace = (long)QSeriesPortWatcher.StaleSessionGrace.TotalMilliseconds;

    [Fact]
    public void A_wall_clock_step_forward_does_not_age_the_session()
    {
        var jumped = FirstSeen + 10_803_000;
        Assert.False(QSeriesPortWatcher.StaleSessionDetected(FirstSeen + 2_000, 0, 0, false, false, FirstSeen, FirstSeen, jumped, TimeSpan.FromSeconds(5)));
        Assert.True(QSeriesPortWatcher.StaleSessionDetected(FirstSeen + 2_000, 0, 0, false, false, FirstSeen, FirstSeen, jumped, QSeriesPortWatcher.StaleSessionGrace));
    }

    [Fact]
    public void Contacted_but_no_page_socket_past_the_grace_is_stale()
    {
        Assert.True(QSeriesPortWatcher.StaleSessionDetected(FirstSeen + 2_000, 0, 0, false, false, FirstSeen, FirstSeen, FirstSeen + Grace));
        Assert.True(QSeriesPortWatcher.StaleSessionDetected(FirstSeen + 2_000, FirstSeen - 1, 0, false, false, FirstSeen, FirstSeen, FirstSeen + Grace + 1));
    }

    [Fact]
    public void Silent_panel_is_the_escalation_reboot_s_case_not_this_one()
    {
        Assert.False(QSeriesPortWatcher.StaleSessionDetected(FirstSeen - 1, 0, 0, false, false, FirstSeen, FirstSeen, FirstSeen + Grace));
        Assert.False(QSeriesPortWatcher.StaleSessionDetected(0, 0, 0, false, false, FirstSeen, FirstSeen, FirstSeen + Grace));
    }

    [Fact]
    public void A_page_socket_since_first_sighting_is_not_stale()
    {
        Assert.False(QSeriesPortWatcher.StaleSessionDetected(FirstSeen + 2_000, FirstSeen + 3_000, 0, false, false, FirstSeen, FirstSeen, FirstSeen + Grace));
        Assert.False(QSeriesPortWatcher.StaleSessionDetected(FirstSeen + 2_000, FirstSeen, 0, false, false, FirstSeen, FirstSeen, FirstSeen + Grace));
    }

    [Fact]
    public void A_page_still_loading_is_not_stale()
    {
        Assert.False(QSeriesPortWatcher.StaleSessionDetected(FirstSeen + 2_000, 0, 0, true, false, FirstSeen, FirstSeen, FirstSeen + Grace + 1));
    }

    [Fact]
    public void Open_authenticated_socket_is_never_stale()
    {
        // A socket that survived a re-enumeration re-anchor authenticated before the new first sighting.
        Assert.False(QSeriesPortWatcher.StaleSessionDetected(FirstSeen + 2_000, FirstSeen - 5_000, 1, false, false, FirstSeen, FirstSeen, FirstSeen + Grace));
    }

    [Fact]
    public void Grace_covers_a_reconnect_backoff()
    {
        Assert.False(QSeriesPortWatcher.StaleSessionDetected(FirstSeen + 2_000, 0, 0, false, false, FirstSeen, FirstSeen, FirstSeen + Grace - 1));
        // nexus-web useMultiplexSocket RECONNECT_MAX_MS: a healthy page's next upgrade is at most this far away.
        Assert.True(QSeriesPortWatcher.StaleSessionGrace > TimeSpan.FromSeconds(60));
    }
}

public class TunnelActivityPipeReaderTests
{
    [Fact]
    public async Task Marks_activity_when_read_yields_bytes()
    {
        var monitor = new PanelTunnelMonitor(9401);
        var pipe = new Pipe();
        var reader = new TunnelActivityPipeReader(pipe.Reader, monitor);

        await pipe.Writer.WriteAsync(new byte[] { 1, 2, 3 });

        var result = await reader.ReadAsync();
        Assert.Equal(3, result.Buffer.Length);
        Assert.NotEqual(0, monitor.LastInboundActivityUnixMs);

        reader.AdvanceTo(result.Buffer.End);
        await reader.CompleteAsync();
        await pipe.Writer.CompleteAsync();
    }

    [Fact]
    public async Task Does_not_mark_on_empty_completion()
    {
        var monitor = new PanelTunnelMonitor(9401);
        var pipe = new Pipe();
        var reader = new TunnelActivityPipeReader(pipe.Reader, monitor);

        await pipe.Writer.CompleteAsync();

        var result = await reader.ReadAsync();
        Assert.True(result.IsCompleted);
        Assert.Equal(0, monitor.LastInboundActivityUnixMs);

        await reader.CompleteAsync();
    }

    [Fact]
    public async Task TryRead_marks_activity_on_buffered_bytes()
    {
        var monitor = new PanelTunnelMonitor(9401);
        var pipe = new Pipe();
        var reader = new TunnelActivityPipeReader(pipe.Reader, monitor);

        await pipe.Writer.WriteAsync(new byte[] { 7 });

        Assert.True(reader.TryRead(out var result));
        Assert.Equal(1, result.Buffer.Length);
        Assert.NotEqual(0, monitor.LastInboundActivityUnixMs);

        reader.AdvanceTo(result.Buffer.End);
        await reader.CompleteAsync();
        await pipe.Writer.CompleteAsync();
    }

    [Fact]
    public async Task Canceled_read_does_not_mark_even_with_buffered_bytes()
    {
        var monitor = new PanelTunnelMonitor(9401);
        var pipe = new Pipe();
        var reader = new TunnelActivityPipeReader(pipe.Reader, monitor);

        // Buffer a byte but leave it unexamined, then cancel: the canceled
        // result surfaces the old bytes and must not count as fresh activity.
        await pipe.Writer.WriteAsync(new byte[] { 7 });
        var first = await reader.ReadAsync();
        reader.AdvanceTo(first.Buffer.Start, first.Buffer.Start);
        var marked = monitor.LastInboundActivityUnixMs;

        reader.CancelPendingRead();
        var canceled = await reader.ReadAsync();
        Assert.True(canceled.IsCanceled);
        Assert.Equal(marked, monitor.LastInboundActivityUnixMs);

        reader.AdvanceTo(canceled.Buffer.Start, canceled.Buffer.Start);
        await reader.CompleteAsync();
        await pipe.Writer.CompleteAsync();
    }
}

public class PanelBootTimeSwitchTests
{
    [Theory]
    [InlineData(14.0, true)]
    [InlineData(0.5, true)]
    [InlineData(89.9, true)]
    [InlineData(90.0, false)]
    [InlineData(3600.0, false)]
    [InlineData(-1.0, false)]
    public void Uptime_inside_the_boot_window_is_the_panel_s_own_switch(double uptime, bool expected)
    {
        Assert.Equal(expected, QSeriesPortWatcher.IsPanelBootTimeSwitch(uptime));
    }

    [Fact]
    public void Unreadable_uptime_keeps_the_reseat_behavior()
    {
        Assert.False(QSeriesPortWatcher.IsPanelBootTimeSwitch(null));
    }

    [Theory]
    [InlineData("14.52 54.20\n", 14.52)]
    [InlineData("  3600.00   100.00", 3600.0)]
    public void Parses_the_first_proc_uptime_field(string output, double expected)
    {
        Assert.Equal(expected, QSeriesPortWatcher.ParseUptimeSeconds(output));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("cat: /proc/uptime: Permission denied")]
    [InlineData("NaN 1")]
    public void Unreadable_output_parses_to_null(string? output)
    {
        Assert.Null(QSeriesPortWatcher.ParseUptimeSeconds(output));
    }
}

public class TunnelRequestLogTests
{
    private static (TunnelRequestLog Log, List<string> Lines, Func<DateTimeOffset> Clock, Action<TimeSpan> Advance) Make()
    {
        var now = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var lines = new List<string>();
        var log = new TunnelRequestLog(() => now, lines.Add);
        return (log, lines, () => now, d => now += d);
    }

    [Fact]
    public void Logs_method_path_status_and_duration_only()
    {
        var (log, lines, _, _) = Make();
        log.Record("GET", "/panel/{id}", 200, 12);
        Assert.Equal("[panel-tunnel] GET /panel/{id} -> 200 in 12ms", Assert.Single(lines));
    }

    [Fact]
    public void RecordOpen_logs_the_upgrade_before_it_closes()
    {
        var (log, lines, _, _) = Make();
        log.RecordOpen("GET", "/ws");
        Assert.Equal("[panel-tunnel] GET /ws -> 101 (open)", Assert.Single(lines));
    }

    [Theory]
    [InlineData("/apps-api/code/{sessionId}/{**path}", "/apps-api/code/SECRET/x.js", "/apps-api/code/{sessionId}/{**path}")]
    [InlineData(null, "/assets/index-abc.js", "/assets/*")]
    [InlineData(null, "/ws", "/ws")]
    [InlineData(null, "/", "/")]
    [InlineData(null, "/index.html", "/index.html")]
    [InlineData(null, "/0123456789abcdef0123456789abcdef0123456789/x", "(unmatched)")]
    [InlineData("", "/a1b2/x", "(unmatched)")]
    public void Logged_path_never_carries_a_concrete_secret_segment(string? template, string path, string expected)
    {
        var safe = TunnelRequestLog.SafePath(template, path);
        Assert.Equal(expected, safe);
        Assert.DoesNotContain("SECRET", safe);
    }

    [Fact]
    public void Path_with_control_characters_cannot_forge_a_line()
    {
        var (log, lines, _, _) = Make();
        log.Record("GET", "/a\r\n[panel-tunnel] POST /x -> 200", 404, 1);
        var line = Assert.Single(lines);
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\r', line);
    }

    [Fact]
    public void Caps_per_request_lines_then_summarizes_at_most_once_per_interval()
    {
        var (log, lines, _, advance) = Make();
        for (var i = 0; i < TunnelRequestLog.Budget + 5; i++) log.Record("GET", "/ping", 200, 1);
        Assert.Equal(TunnelRequestLog.Budget, lines.Count);

        advance(TunnelRequestLog.SummaryInterval);
        log.Record("GET", "/pair", 500, 1);
        Assert.Equal(TunnelRequestLog.Budget + 1, lines.Count);
        Assert.Contains("6 further requests: 5 ok, 0 4xx, 1 5xx", lines[^1]);

        log.Record("GET", "/ping", 200, 1);
        Assert.Equal(TunnelRequestLog.Budget + 1, lines.Count);
    }

    [Fact]
    public void Rearm_restores_the_per_request_budget()
    {
        var (log, lines, _, _) = Make();
        for (var i = 0; i < TunnelRequestLog.Budget + 3; i++) log.Record("GET", "/ping", 200, 1);
        log.Rearm();
        lines.Clear();
        log.Record("GET", "/pair", 200, 1);
        Assert.Equal("[panel-tunnel] GET /pair -> 200 in 1ms", Assert.Single(lines));
    }
}

public class ShellProbeBoundTests
{
    [Fact]
    public async Task A_stalled_probe_times_out_instead_of_holding_the_tick()
    {
        Assert.True(QSeriesPortWatcher.ShellProbeTimeout < TimedAdbClient.CallTimeout);
        await Assert.ThrowsAsync<TimeoutException>(() => TimedAdbClient.Bounded<string>(
            "probe", TimeSpan.FromMilliseconds(50), async t => { await Task.Delay(Timeout.Infinite, t); return ""; }, default));
    }
}

public class QshellOwnsPageRecoveryTests
{
    private const long Now = 10_000_000;
    private static readonly long Beat = Now - 1_000;
    private static readonly long Lapsed = Now - (long)QSeriesPortWatcher.QshellRecoveringGrace.TotalMilliseconds - 1;
    private static readonly int Self = QSeriesPortWatcher.QshellSelfRecoveringVersionCode;

    [Fact]
    public void Self_recovering_qshell_with_a_recent_heartbeat_owns_a_page_symptom()
    {
        Assert.True(QSeriesPortWatcher.QshellOwnsPageRecovery(Self, Beat, Now, TimeSpan.FromMinutes(4), 1));
        Assert.True(QSeriesPortWatcher.QshellOwnsPageRecovery(Self + 5, Beat, Now, TimeSpan.Zero, 1));
    }

    [Fact]
    public void Older_or_unknown_qshell_keeps_the_service_gates_even_with_heartbeats()
    {
        Assert.False(QSeriesPortWatcher.QshellOwnsPageRecovery(Self - 1, Beat, Now, TimeSpan.FromMinutes(4), 1));
        Assert.False(QSeriesPortWatcher.QshellOwnsPageRecovery(-1, Beat, Now, TimeSpan.FromMinutes(4), 1));
        Assert.False(QSeriesPortWatcher.QshellOwnsPageRecovery(null, Beat, Now, TimeSpan.FromMinutes(4), 1));
    }

    [Fact]
    public void No_heartbeat_means_a_rendered_or_silent_panel_and_the_deferral_lapses()
    {
        Assert.False(QSeriesPortWatcher.QshellOwnsPageRecovery(Self, Lapsed, Now, TimeSpan.FromMinutes(4), 1));
        Assert.False(QSeriesPortWatcher.QshellOwnsPageRecovery(Self, 0, Now, TimeSpan.FromMinutes(4), 1));
    }

    [Fact]
    public void A_rendered_page_without_a_socket_is_still_stale_at_the_normal_grace()
    {
        const long firstSeen = 1_000_000;
        var grace = (long)QSeriesPortWatcher.StaleSessionGrace.TotalMilliseconds;
        var nowMs = firstSeen + grace;
        Assert.False(QSeriesPortWatcher.QshellOwnsPageRecovery(Self, 0, nowMs, TimeSpan.FromMilliseconds(grace), 1));
        Assert.True(QSeriesPortWatcher.StaleSessionDetected(nowMs - 1_000, 0, 0, false, false, firstSeen, firstSeen, nowMs));
    }

    [Fact]
    public void Deferral_lapses_within_the_grace_once_the_heartbeats_stop()
    {
        // qshell stops the heartbeat after repeated failed render cycles; the service gates then apply.
        var grace = (long)QSeriesPortWatcher.QshellRecoveringGrace.TotalMilliseconds;
        Assert.True(QSeriesPortWatcher.QshellOwnsPageRecovery(Self, Now - grace + 1, Now, TimeSpan.FromMinutes(4), 1));
        Assert.False(QSeriesPortWatcher.QshellOwnsPageRecovery(Self, Now - grace, Now, TimeSpan.FromMinutes(4), 1));
        Assert.True(QSeriesPortWatcher.QshellRecoveringGrace <= TimeSpan.FromSeconds(30));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    public void Only_a_sole_attached_panel_can_defer_because_the_heartbeat_is_host_wide(int panels, bool expected)
    {
        Assert.Equal(expected, QSeriesPortWatcher.QshellOwnsPageRecovery(Self, Beat, Now, TimeSpan.FromMinutes(4), panels));
    }

    [Fact]
    public void A_promoted_panel_online_over_usb_and_tcp_counts_once()
    {
        var promotions = new[] { ("USB1", "10.0.0.5:5555") };
        Assert.Equal(1, QSeriesPortWatcher.DistinctPanelCount(new[] { "USB1", "10.0.0.5:5555" }, promotions));
        Assert.Equal(1, QSeriesPortWatcher.DistinctPanelCount(new[] { "10.0.0.5:5555" }, promotions));
        Assert.Equal(2, QSeriesPortWatcher.DistinctPanelCount(new[] { "USB1", "10.0.0.5:5555", "USB2" }, promotions));
        Assert.Equal(0, QSeriesPortWatcher.DistinctPanelCount(Array.Empty<string>(), promotions));
    }

    [Fact]
    public void The_last_resort_bound_returns_the_reboot_to_the_service()
    {
        var bound = QSeriesPortWatcher.QshellPageRecoveryLastResort;
        Assert.True(QSeriesPortWatcher.QshellOwnsPageRecovery(Self, Beat, Now, bound - TimeSpan.FromSeconds(1), 1));
        Assert.False(QSeriesPortWatcher.QshellOwnsPageRecovery(Self, Beat, Now, bound, 1));
    }
}

public class QshellHeartbeatTests
{
    private static DefaultHttpContext Ctx(string? header)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.LocalPort = 9401;
        ctx.Request.Method = "GET";
        ctx.Request.Path = "/ping";
        if (header is not null) ctx.Request.Headers["x-nexus-qshell"] = header;
        return ctx;
    }

    [Theory]
    [InlineData("recovering", true)]
    [InlineData("Recovering", true)]
    [InlineData("rendered", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_the_recovering_value_is_a_heartbeat(string? value, bool expected)
    {
        Assert.Equal(expected, PanelTunnelMonitor.IsQshellRecoveringHeartbeat("GET", "/ping", value));
    }

    [Theory]
    [InlineData("GET", "/ping", true)]
    [InlineData("GET", "/ping/", true)]
    [InlineData("POST", "/ping", false)]
    [InlineData("GET", "/assets/app.js", false)]
    [InlineData("GET", "/panel/abc", false)]
    public void Only_a_get_ping_can_carry_the_heartbeat(string method, string path, bool expected)
    {
        Assert.Equal(expected, PanelTunnelMonitor.IsQshellRecoveringHeartbeat(method, path, "recovering"));
    }

    [Fact]
    public async Task Middleware_records_the_header_case_insensitively_and_only_for_the_right_value()
    {
        var monitor = new PanelTunnelMonitor(9401);
        await TunnelRequestMiddleware.InvokeAsync(Ctx(null), _ => Task.CompletedTask, monitor);
        await TunnelRequestMiddleware.InvokeAsync(Ctx("rendered"), _ => Task.CompletedTask, monitor);
        Assert.Equal(0, monitor.LastQshellRecoveringUnixMs);

        await TunnelRequestMiddleware.InvokeAsync(Ctx("recovering"), _ => Task.CompletedTask, monitor);
        Assert.NotEqual(0, monitor.LastQshellRecoveringUnixMs);
    }

    [Fact]
    public async Task A_heartbeat_off_the_tunnel_port_is_ignored()
    {
        var monitor = new PanelTunnelMonitor(9401);
        var ctx = Ctx("recovering");
        ctx.Connection.LocalPort = 9400;
        await TunnelRequestMiddleware.InvokeAsync(ctx, _ => Task.CompletedTask, monitor);
        Assert.Equal(0, monitor.LastQshellRecoveringUnixMs);
    }

    [Theory]
    [InlineData(200, false, true)]
    [InlineData(200, true, false)]
    [InlineData(404, false, false)]
    [InlineData(500, false, false)]
    public void An_aborted_or_failed_bundle_download_is_not_a_success(int status, bool aborted, bool expected)
    {
        Assert.Equal(expected, TunnelRequestMiddleware.BundleSucceeded(status, aborted));
    }
}

public class QshellVersionReprobeTests
{
    private static readonly TimeSpan Interval = QSeriesPortWatcher.QshellVersionReprobeInterval;

    [Fact]
    public void A_missing_or_absent_version_is_re_read_at_the_interval_only()
    {
        Assert.True(QSeriesPortWatcher.ShouldReprobeQshellVersion(null, Interval, false));
        Assert.True(QSeriesPortWatcher.ShouldReprobeQshellVersion(-1, Interval, false));
        Assert.False(QSeriesPortWatcher.ShouldReprobeQshellVersion(null, Interval - TimeSpan.FromSeconds(1), false));
        Assert.False(QSeriesPortWatcher.ShouldReprobeQshellVersion(-1, TimeSpan.Zero, false));
    }

    [Fact]
    public void A_known_version_is_kept_until_an_install_finishes()
    {
        Assert.False(QSeriesPortWatcher.ShouldReprobeQshellVersion(5, TimeSpan.MaxValue, false));
        Assert.True(QSeriesPortWatcher.ShouldReprobeQshellVersion(5, TimeSpan.Zero, true));
    }
}

public class RebootRequestTargetingTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly Dictionary<string, string> Promoted = new() { ["USB1"] = "10.0.0.5:5555" };
    private static bool Same(string a, string b) => QSeriesPortWatcher.IsSameTransport(a, b, Promoted);

    [Fact]
    public void A_request_without_a_serial_is_taken_by_whichever_panel_asks_first()
    {
        var q = new RebootRequestQueue();
        q.Add(null, "user", Now);
        Assert.True(q.TryTake("USB2", Now, Same, out var reason));
        Assert.Equal("user", reason);
        Assert.False(q.TryTake("USB2", Now, Same, out _));
    }

    [Fact]
    public void A_request_for_one_panel_is_left_for_that_panel()
    {
        var q = new RebootRequestQueue();
        q.Add("USB1", "install", Now);
        Assert.False(q.TryTake("USB2", Now, Same, out _));
        Assert.True(q.TryTake("USB1", Now, Same, out var reason));
        Assert.Equal("install", reason);
    }

    [Fact]
    public void A_user_restart_does_not_replace_a_pending_post_install_request()
    {
        var q = new RebootRequestQueue();
        q.Add("USB1", "install", Now);
        q.Add(null, "user", Now);
        // Panel B's pass takes the user request; panel A's request is still pending afterwards.
        Assert.True(q.TryTake("USB2", Now, Same, out var first));
        Assert.Equal("user", first);
        Assert.True(q.TryTake("USB1", Now, Same, out var second));
        Assert.Equal("install", second);
    }

    [Fact]
    public void The_panel_specific_request_wins_over_the_user_request_for_that_panel()
    {
        var q = new RebootRequestQueue();
        q.Add(null, "user", Now);
        q.Add("USB1", "install", Now);
        Assert.True(q.TryTake("USB1", Now, Same, out var reason));
        Assert.Equal("install", reason);
        // One reboot satisfies the user restart too; it must not reboot the panel again on reattach.
        Assert.False(q.TryTake("USB1", Now, Same, out _));
    }

    [Fact]
    public void Restart_clicked_then_flash_on_one_panel_is_one_reboot()
    {
        var q = new RebootRequestQueue();
        q.Add(null, "user", Now);
        q.Add("USB1", "install", Now.AddSeconds(30));
        Assert.True(q.TryTake("USB1", Now.AddSeconds(31), Same, out _));
        Assert.False(q.TryTake("USB1", Now.AddSeconds(60), Same, out _));
    }

    [Fact]
    public void A_usb_serial_and_its_promoted_tcp_alias_are_the_same_panel_in_either_direction()
    {
        Assert.True(Same("USB1", "10.0.0.5:5555"));
        Assert.True(Same("10.0.0.5:5555", "USB1"));
        Assert.False(Same("USB2", "10.0.0.5:5555"));
        var q = new RebootRequestQueue();
        q.Add("USB1", "install", Now);
        Assert.True(q.TryTake("10.0.0.5:5555", Now, Same, out _));
    }

    [Fact]
    public void An_old_request_expires_instead_of_rebooting_later()
    {
        var q = new RebootRequestQueue();
        q.Add("USB1", "install", Now);
        q.Add(null, "user", Now);
        var late = Now + RebootRequestQueue.Window + TimeSpan.FromSeconds(1);
        Assert.False(q.TryTake("USB1", late, Same, out _));
    }
}

public class KilledWhileLoadedTests
{
    private const string Panel = "USB1";
    private static readonly long Grace = (long)QSeriesPortWatcher.StaleSessionGrace.TotalMilliseconds;
    private static readonly long LastResort = (long)QSeriesPortWatcher.QshellPageRecoveryLastResort.TotalMilliseconds;
    private static readonly long HeartbeatGrace = (long)QSeriesPortWatcher.QshellRecoveringGrace.TotalMilliseconds;
    private const long TickMs = 10_000;

    private static long Sec(int s) => s * 1_000L;
    private static long Min(int m) => m * 60_000L;

    /// <summary>
    /// A panel driven through the watcher's per-tick order on a simulated clock: Observe the pid and the page's
    /// sockets, re-arm the episode on a NewEpisode (the first-sighting block skips the baseline then), then ask
    /// the stale-session and escalation decisions through the same static entry points the watcher calls.
    /// </summary>
    private sealed class Rig
    {
        public long Now = Min(60);
        public readonly PanelTunnelMonitor Monitor;
        public readonly QshellEpisodeTracker Tracker = new();
        public long EpisodeStart;
        public int Pid = 100;
        public long LastBeat;
        public int Version = QSeriesPortWatcher.QshellSelfRecoveringVersionCode;
        public QshellEpisodeTracker.Change LastChange;
        private int _lastPid = 100;
        private long _qshellStartedMs = long.MinValue / 2;

        public Rig() => Monitor = new PanelTunnelMonitor(9401, () => Now);

        /// <summary>First sighting: the anchor is the time before the pid read.</summary>
        public void FirstSighting()
        {
            EpisodeStart = Now;
            Tracker.Baseline(Panel, Pid, Now);
        }

        /// <summary>One tick. <paramref name="silent"/> models a killed qshell that sends no bytes; <paramref name="readFails"/> models a pid read that fails.</summary>
        public void Tick(bool heartbeat = false, bool silent = false, bool readFails = false)
        {
            Now += TickMs;
            if (Pid != _lastPid)
            {
                _lastPid = Pid;
                _qshellStartedMs = Now;
            }
            if (!silent) Monitor.MarkInboundActivity();
            if (heartbeat) LastBeat = Now;
            if (readFails)
            {
                Tracker.Sample(Panel, Now, Monitor.AuthenticatedSockets > 0, Monitor.LastPageSocketOpenedUnixMs);
                LastChange = QshellEpisodeTracker.Change.None;
                return;
            }
            LastChange = Tracker.Observe(Panel, Pid, Now, Monitor.AuthenticatedSockets > 0, Monitor.LastPageSocketOpenedUnixMs);
            if (LastChange == QshellEpisodeTracker.Change.NewEpisode) EpisodeStart = Now;
        }

        public void Run(long durationMs, bool heartbeat = false, bool silent = false)
        {
            for (var end = Now + durationMs; Now < end;) Tick(heartbeat, silent);
        }

        /// <summary>
        /// The escalation reboot as production decides it: before EscalationGrace only a tunnel silent for its grace, and a
        /// stranded qshell old enough to have finished its bootstrap, reboots early; past it, any page not contacted does.
        /// A page contacted, or a qshell recovering within its heartbeat grace, never does.
        /// </summary>
        public bool EscalationReboot()
        {
            var sinceEpisode = TimeSpan.FromMilliseconds(Now - EpisodeStart);
            var beforeGrace = sinceEpisode < QSeriesPortWatcher.EscalationGrace;
            // The reverse stands from first sighting, so the tunnel has been open since the episode start.
            if (beforeGrace && !(sinceEpisode >= QSeriesPortWatcher.TunnelSilenceGrace)) return false;
            if (PageContacted()) return false;
            if (QSeriesPortWatcher.QshellOwnsPageRecovery(Version, LastBeat, Now, sinceEpisode, 1)) return false;
            if (!beforeGrace) return true;
            return QSeriesPortWatcher.StrandedBeforeGrace(
                sinceEpisode, TimeSpan.FromMilliseconds(Now - _qshellStartedMs), Monitor.AuthenticatedSockets);
        }

        public bool StaleReboot() =>
            QSeriesPortWatcher.StaleSessionDetected(Monitor, Tracker, Panel, EpisodeStart, Now)
            && !QSeriesPortWatcher.QshellOwnsPageRecovery(Version, LastBeat, Now, TimeSpan.FromMilliseconds(Now - EpisodeStart), 1);

        public bool PageContacted() =>
            QSeriesPortWatcher.PageContacted(Monitor, Tracker, Panel, null, EpisodeStart, Now);
    }

    [Fact]
    public void A_socket_closed_after_the_anchor_is_not_liveness()
    {
        var rig = new Rig();
        rig.Monitor.SocketOpened();
        rig.Now += 1_000;
        var anchor = rig.Now;
        rig.Monitor.SocketClosed();
        Assert.False(rig.Monitor.PageLiveSince(anchor));
        Assert.False(QSeriesPortWatcher.PanelContactedSince(rig.Monitor, null, anchor));
    }

    [Fact]
    public void A_healthy_reconnect_after_the_anchor_is_liveness()
    {
        var rig = new Rig();
        rig.Monitor.SocketOpened();
        var anchor = rig.Monitor.LastPageSocketOpenedUnixMs;
        rig.Monitor.SocketClosed();
        rig.Monitor.SocketOpened();
        Assert.True(rig.Monitor.PageLiveSince(anchor));
        Assert.True(rig.Monitor.PageLiveSince(anchor + 1));
    }

    [Fact]
    public void The_stale_path_reads_the_open_stamp_not_the_close_stamp()
    {
        var rig = new Rig();
        rig.Monitor.SocketOpened();
        rig.Now += 5_000;
        rig.Monitor.SocketClosed();
        rig.Monitor.MarkInboundActivity();
        Assert.True(rig.Monitor.LastPageSocketUnixMs > rig.Monitor.LastPageSocketOpenedUnixMs);
        var firstSeen = rig.Now - 1_000;
        rig.Now = firstSeen + Grace;
        Assert.True(QSeriesPortWatcher.StaleSessionDetected(rig.Monitor, new QshellEpisodeTracker(), Panel, firstSeen, rig.Now));
    }

    [Fact]
    public void An_install_then_a_force_stop_three_minutes_later_ends_in_a_reboot()
    {
        var rig = new Rig();
        rig.FirstSighting();
        rig.Run(Sec(20));
        rig.Monitor.SocketOpened();
        rig.Run(Min(10));
        Assert.True(rig.PageContacted());

        // install -r: the old page's socket lingers, the new page never loads. A fresh episode starts.
        rig.Pid = 200;
        rig.Tick(heartbeat: true);
        Assert.Equal(QshellEpisodeTracker.Change.NewEpisode, rig.LastChange);
        var episode = rig.EpisodeStart;
        rig.Run(Sec(45), heartbeat: true);
        rig.Monitor.SocketClosed();
        rig.Run(Min(3), heartbeat: true);
        Assert.False(rig.StaleReboot());

        // force-stop three minutes in: the page was never live again, so only the anchor moves.
        rig.Pid = 300;
        rig.Tick(heartbeat: true);
        Assert.Equal(QshellEpisodeTracker.Change.AnchorMoved, rig.LastChange);
        Assert.Equal(episode, rig.EpisodeStart);

        // Heartbeats defer until the last resort from the episode start, then it reboots.
        while (rig.Now - episode < LastResort - TickMs) rig.Tick(heartbeat: true);
        Assert.False(rig.StaleReboot());
        rig.Tick(heartbeat: true);
        Assert.True(rig.StaleReboot());
    }

    [Fact]
    public void Heartbeats_that_stop_after_a_kill_reboot_within_their_grace()
    {
        var rig = new Rig();
        rig.FirstSighting();
        rig.Monitor.SocketOpened();
        rig.Run(Min(30));
        rig.Pid = 200;
        rig.Monitor.SocketClosed();
        rig.Tick(heartbeat: true);
        rig.Run(Min(3), heartbeat: true);
        var last = rig.LastBeat;
        while (rig.Now - last <= HeartbeatGrace) rig.Tick();
        Assert.True(rig.StaleReboot());
    }

    [Fact]
    public void A_crash_loop_whose_page_never_loads_reaches_the_last_resort_from_the_episode_start()
    {
        var rig = new Rig();
        rig.FirstSighting();
        var episode = rig.EpisodeStart;
        while (rig.Now - episode < LastResort - TickMs)
        {
            if ((rig.Now - episode) % Sec(90) == 0) rig.Pid++;
            rig.Tick(heartbeat: true);
            Assert.NotEqual(QshellEpisodeTracker.Change.NewEpisode, rig.LastChange);
            Assert.False(rig.StaleReboot());
        }
        rig.Tick(heartbeat: true);
        Assert.Equal(episode, rig.EpisodeStart);
        Assert.True(rig.StaleReboot());
    }

    [Fact]
    public void A_crash_loop_whose_page_opens_a_socket_each_cycle_is_bounded()
    {
        var rig = new Rig();
        rig.FirstSighting();
        var changes = new List<QshellEpisodeTracker.Change>();
        for (var cycle = 0; cycle < QshellEpisodeTracker.MaxEpisodesPerWindow + 2; cycle++)
        {
            rig.Monitor.SocketOpened();
            rig.Tick(heartbeat: true);
            rig.Pid++;
            rig.Monitor.SocketClosed();
            rig.Tick(heartbeat: true);
            changes.Add(rig.LastChange);
        }
        Assert.Equal(QshellEpisodeTracker.MaxEpisodesPerWindow, changes.Count(c => c == QshellEpisodeTracker.Change.NewEpisode));
        Assert.Contains(QshellEpisodeTracker.Change.LoopBounded, changes);
        var boundedAt = rig.EpisodeStart;
        rig.Monitor.SocketOpened();
        rig.Tick();
        rig.Pid++;
        rig.Tick();
        Assert.Equal(QshellEpisodeTracker.Change.LoopBounded, rig.LastChange);
        Assert.Equal(boundedAt, rig.EpisodeStart);
    }

    [Fact]
    public void A_warm_reload_before_the_next_tick_is_live_and_never_reboots()
    {
        var rig = new Rig();
        rig.FirstSighting();
        rig.Monitor.SocketOpened();
        rig.Run(Min(5));
        // Kill and reload: the new page opens its socket before the next tick observes the new pid.
        rig.Monitor.SocketClosed();
        rig.Now += Sec(3);
        rig.Monitor.SocketOpened();
        rig.Pid = 200;
        rig.Run(Min(30));
        Assert.True(rig.PageContacted());
        Assert.False(rig.StaleReboot());
    }

    [Fact]
    public void A_service_restart_with_the_page_loaded_then_a_slow_reconnect_does_not_reboot()
    {
        var rig = new Rig();
        // The page's socket opened before first sighting (the service restarted under a loaded page).
        rig.Monitor.SocketOpened();
        rig.Now += Sec(5);
        rig.FirstSighting();
        rig.Run(Min(300));
        Assert.False(rig.StaleReboot());
        // A socket drop with a reconnect gap of about a minute.
        rig.Monitor.SocketClosed();
        for (var gap = 0L; gap < Sec(60); gap += TickMs)
        {
            rig.Tick();
            Assert.False(rig.StaleReboot());
            Assert.True(rig.PageContacted());
        }
        rig.Monitor.SocketOpened();
        rig.Run(Min(5));
        Assert.False(rig.StaleReboot());
    }

    [Fact]
    public void A_page_whose_socket_stays_down_past_the_reconnect_window_is_stale_again()
    {
        var rig = new Rig();
        rig.Monitor.SocketOpened();
        rig.Now += Sec(5);
        rig.FirstSighting();
        rig.Version = QSeriesPortWatcher.QshellSelfRecoveringVersionCode - 1;
        rig.Run(Min(300));
        rig.Monitor.SocketClosed();
        rig.Run(Grace + TickMs);
        Assert.False(rig.PageContacted());
        Assert.True(rig.StaleReboot());
    }

    [Fact]
    public void A_kill_after_a_long_healthy_run_whose_socket_predates_the_anchor_gets_a_fresh_episode_with_normal_grace()
    {
        var rig = new Rig();
        rig.Monitor.SocketOpened();
        rig.Now += Sec(5);
        rig.FirstSighting();
        rig.Version = QSeriesPortWatcher.QshellSelfRecoveringVersionCode - 1;
        rig.Run(Min(240));
        Assert.False(rig.StaleReboot());

        rig.Pid = 200;
        rig.Tick();
        Assert.Equal(QshellEpisodeTracker.Change.NewEpisode, rig.LastChange);
        var episode = rig.EpisodeStart;
        rig.Monitor.SocketClosed();
        while (rig.Now - episode < Grace - TickMs)
        {
            rig.Tick();
            Assert.False(rig.StaleReboot());
        }
        rig.Tick();
        Assert.True(rig.StaleReboot());
    }

    [Fact]
    public void A_healthy_panel_with_a_stable_pid_and_an_open_socket_never_reboots()
    {
        var rig = new Rig();
        rig.FirstSighting();
        rig.Monitor.SocketOpened();
        for (var i = 0; i < 12 * 60; i++)
        {
            rig.Run(Min(1));
            Assert.Equal(QshellEpisodeTracker.Change.None, rig.LastChange);
            Assert.False(rig.StaleReboot());
            Assert.True(rig.PageContacted());
        }
    }

    [Fact]
    public void A_reboot_with_a_missed_detach_baselines_the_new_pid_and_makes_no_restart()
    {
        var rig = new Rig();
        rig.FirstSighting();
        rig.Monitor.SocketOpened();
        rig.Run(Min(5));
        // The panel rebooted with its detach missed: the re-armed first sighting baselines the new process.
        rig.Pid = 500;
        rig.FirstSighting();
        rig.Run(Min(5));
        Assert.Equal(QshellEpisodeTracker.Change.None, rig.LastChange);
    }

    [Fact]
    public void A_not_running_qshell_advances_the_observation_but_a_failed_read_does_not()
    {
        var tracker = new QshellEpisodeTracker();
        tracker.Baseline(Panel, 100, Sec(1));
        // Not running (pidof printed nothing): the observation advances.
        Assert.Equal(QshellEpisodeTracker.Change.None, tracker.Observe(Panel, null, Sec(10), false, 0));
        Assert.Equal(QshellEpisodeTracker.Change.AnchorMoved, tracker.Observe(Panel, 200, Sec(20), false, 0));
        Assert.Equal(Sec(10), tracker.AnchorMs(Panel, -1));
    }

    [Fact]
    public void A_failed_read_then_a_restart_anchors_at_the_last_tick_that_saw_the_old_process()
    {
        var rig = new Rig();
        rig.FirstSighting();
        rig.Monitor.SocketOpened();
        rig.Run(Min(5));
        var lastGoodObservation = rig.Now;
        var baselineAnchor = rig.Tracker.AnchorMs(Panel, -1);
        // Restart between ticks; the new page opens its socket before the next tick, whose pid read fails.
        rig.Monitor.SocketClosed();
        rig.Now += Sec(3);
        rig.Monitor.SocketOpened();
        rig.Pid = 200;
        rig.Tick(readFails: true);
        Assert.Equal(QshellEpisodeTracker.Change.None, rig.LastChange);
        Assert.Equal(baselineAnchor, rig.Tracker.AnchorMs(Panel, -1));
        // The next good read sees the new pid and anchors before the socket opened.
        rig.Tick();
        Assert.Equal(QshellEpisodeTracker.Change.NewEpisode, rig.LastChange);
        Assert.Equal(lastGoodObservation, rig.Tracker.AnchorMs(Panel, -1));
        Assert.True(rig.Monitor.PageLiveSince(rig.Tracker.AnchorMs(Panel, -1)));
        // A routine socket drop with a reconnect gap does not reboot the healthy panel.
        rig.Monitor.SocketClosed();
        for (var gap = 0L; gap < Sec(60); gap += TickMs)
        {
            rig.Tick();
            Assert.False(rig.StaleReboot());
            Assert.True(rig.PageContacted());
        }
    }

    [Fact]
    public void A_killed_qshell_that_sends_nothing_is_rebooted_early_once_its_bootstrap_bound_passes()
    {
        var rig = new Rig();
        rig.FirstSighting();
        rig.Monitor.SocketOpened();
        rig.Run(Min(30));
        rig.Pid = 200;
        rig.Monitor.SocketClosed();
        rig.Tick(silent: true);
        Assert.Equal(QshellEpisodeTracker.Change.NewEpisode, rig.LastChange);
        var killed = rig.Now;
        var bound = (long)QSeriesPortWatcher.QshellBootstrapStartBound.TotalMilliseconds;
        while (rig.Now - killed < bound - TickMs)
        {
            rig.Tick(silent: true);
            Assert.False(rig.EscalationReboot());
        }
        // Before EscalationGrace: production reboots a stranded qshell as soon as its process outlives the bootstrap bound.
        rig.Tick(silent: true);
        Assert.True(rig.Now - rig.EpisodeStart < (long)QSeriesPortWatcher.EscalationGrace.TotalMilliseconds);
        Assert.True(rig.EscalationReboot());
        // Silent: no bytes since the kill, so the stale-session path stays out of it.
        Assert.False(rig.StaleReboot());
    }

    [Fact]
    public void A_page_that_loads_after_the_kill_never_reaches_the_early_escalation()
    {
        var rig = new Rig();
        rig.FirstSighting();
        rig.Monitor.SocketOpened();
        rig.Run(Min(30));
        rig.Pid = 200;
        rig.Monitor.SocketClosed();
        rig.Tick(silent: true);
        rig.Run(Sec(30), silent: true);
        rig.Monitor.SocketOpened();
        rig.Run(Min(10));
        Assert.False(rig.EscalationReboot());
        Assert.False(rig.StaleReboot());
    }

    [Fact]
    public void A_recovering_qshell_defers_the_escalation_path_until_its_heartbeats_stop()
    {
        var rig = new Rig();
        rig.FirstSighting();
        rig.Monitor.SocketOpened();
        rig.Run(Min(30));
        rig.Pid = 200;
        rig.Monitor.SocketClosed();
        rig.Tick(heartbeat: true);
        var episode = rig.EpisodeStart;
        var grace = (long)QSeriesPortWatcher.EscalationGrace.TotalMilliseconds;
        while (rig.Now - episode < grace + Min(1)) rig.Tick(heartbeat: true);
        Assert.False(rig.EscalationReboot());
        var last = rig.LastBeat;
        while (rig.Now - last <= HeartbeatGrace) rig.Tick();
        Assert.True(rig.EscalationReboot());
    }

    [Fact]
    public void A_fourth_restart_in_the_loop_window_is_a_crash_loop_and_is_rebooted_after_the_grace()
    {
        var rig = new Rig();
        rig.FirstSighting();
        rig.Version = QSeriesPortWatcher.QshellSelfRecoveringVersionCode - 1;
        for (var i = 0; i < QshellEpisodeTracker.MaxEpisodesPerWindow; i++)
        {
            rig.Monitor.SocketOpened();
            rig.Tick();
            rig.Pid++;
            rig.Monitor.SocketClosed();
            rig.Tick();
            Assert.Equal(QshellEpisodeTracker.Change.NewEpisode, rig.LastChange);
        }
        var lastEpisode = rig.EpisodeStart;
        // The fourth reload opens a socket during its load gap, but the loop bound keeps the old episode clock.
        rig.Monitor.SocketOpened();
        rig.Tick();
        rig.Pid++;
        rig.Monitor.SocketClosed();
        rig.Tick();
        Assert.Equal(QshellEpisodeTracker.Change.LoopBounded, rig.LastChange);
        Assert.Equal(lastEpisode, rig.EpisodeStart);
        while (rig.Now - lastEpisode < Grace - TickMs)
        {
            rig.Tick();
            Assert.False(rig.StaleReboot());
        }
        rig.Tick();
        Assert.True(rig.StaleReboot());
        Assert.Equal(QshellEpisodeTracker.MaxEpisodesPerWindow, rig.Tracker.EpisodesInWindow(Panel, rig.Now));
    }

    [Fact]
    public void An_observation_without_a_baseline_does_nothing_and_a_prune_forgets_the_panel()
    {
        var tracker = new QshellEpisodeTracker();
        Assert.Equal(QshellEpisodeTracker.Change.None, tracker.Observe(Panel, 100, 0, true, 0));
        tracker.Baseline(Panel, 100, 0);
        Assert.True(tracker.Has(Panel));
        tracker.Prune(new HashSet<string>());
        Assert.False(tracker.Has(Panel));
        Assert.Equal(-1, tracker.AnchorMs(Panel, -1));
    }

    [Theory]
    [InlineData("4321\n", 4321)]
    [InlineData("  4321  ", 4321)]
    [InlineData("", null)]
    [InlineData("pidof: not found", null)]
    [InlineData("0", null)]
    public void Parses_the_pid_from_pidof_output(string output, int? expected)
    {
        Assert.Equal(expected, QSeriesPortWatcher.ParseFirstPid(output));
    }

    [Fact]
    public void The_last_resort_outlasts_the_stale_grace_and_the_heartbeat_grace()
    {
        Assert.True(QSeriesPortWatcher.QshellPageRecoveryLastResort > QSeriesPortWatcher.StaleSessionGrace);
        Assert.True(QSeriesPortWatcher.QshellPageRecoveryLastResort > QSeriesPortWatcher.QshellRecoveringGrace);
        Assert.True(QSeriesPortWatcher.StaleSessionGrace > TimeSpan.FromSeconds(60));
    }
}
