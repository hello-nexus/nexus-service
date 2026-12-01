using System.Collections.Generic;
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
    public void Only_tunnel_port_requests_mark_authorized()
    {
        var monitor = new PanelTunnelMonitor(9401);
        Assert.False(monitor.IsTunnelRequest(ContextOnPort(9400)));
        monitor.MarkAuthorized(ContextOnPort(9400));
        Assert.Equal(0, monitor.LastAuthorizedUnixMs);

        Assert.True(monitor.IsTunnelRequest(ContextOnPort(9401)));
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        monitor.MarkAuthorized(ContextOnPort(9401));
        Assert.InRange(monitor.LastAuthorizedUnixMs, before, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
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
        var opened = monitor.LastAuthorizedUnixMs;
        Assert.NotEqual(0, opened);

        monitor.SocketClosed();
        monitor.SocketClosed();
        Assert.Equal(0, monitor.AuthenticatedSockets);
        Assert.True(monitor.LastAuthorizedUnixMs >= opened);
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
    public void Contacted_but_no_page_socket_past_the_grace_is_stale()
    {
        Assert.True(QSeriesPortWatcher.StaleSessionDetected(FirstSeen + 2_000, 0, 0, FirstSeen, FirstSeen + Grace));
        Assert.True(QSeriesPortWatcher.StaleSessionDetected(FirstSeen + 2_000, FirstSeen - 1, 0, FirstSeen, FirstSeen + Grace + 1));
    }

    [Fact]
    public void Silent_panel_is_the_escalation_reboot_s_case_not_this_one()
    {
        Assert.False(QSeriesPortWatcher.StaleSessionDetected(FirstSeen - 1, 0, 0, FirstSeen, FirstSeen + Grace));
        Assert.False(QSeriesPortWatcher.StaleSessionDetected(0, 0, 0, FirstSeen, FirstSeen + Grace));
    }

    [Fact]
    public void A_page_socket_since_first_sighting_is_not_stale()
    {
        Assert.False(QSeriesPortWatcher.StaleSessionDetected(FirstSeen + 2_000, FirstSeen + 3_000, 0, FirstSeen, FirstSeen + Grace));
        Assert.False(QSeriesPortWatcher.StaleSessionDetected(FirstSeen + 2_000, FirstSeen, 0, FirstSeen, FirstSeen + Grace));
    }

    [Fact]
    public void Open_authenticated_socket_is_never_stale()
    {
        // A socket that survived a re-enumeration re-anchor authenticated before the new first sighting.
        Assert.False(QSeriesPortWatcher.StaleSessionDetected(FirstSeen + 2_000, FirstSeen - 5_000, 1, FirstSeen, FirstSeen + Grace));
    }

    [Fact]
    public void Grace_covers_a_reconnect_backoff()
    {
        Assert.False(QSeriesPortWatcher.StaleSessionDetected(FirstSeen + 2_000, 0, 0, FirstSeen, FirstSeen + Grace - 1));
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
        log.Record("GET", "/panel/abc", 200, 12);
        Assert.Equal("[panel-tunnel] GET /panel/abc -> 200 in 12ms", Assert.Single(lines));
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
