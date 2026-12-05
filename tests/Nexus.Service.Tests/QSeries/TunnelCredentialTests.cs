using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Auth;
using Nexus.Service.Panel;
using Nexus.Service.QSeries;
using Xunit;

namespace Nexus.Service.Tests.QSeries;

public class TunnelCredentialTests
{
    private const long Now = 10_000_000;
    private static readonly long Sustain = (long)QSeriesPortWatcher.TunnelUnauthorizedSustain.TotalMilliseconds;
    private static readonly long Recent = (long)QSeriesPortWatcher.TunnelUnauthorizedRecent.TotalMilliseconds;
    private static readonly long ClearAfter = (long)QSeriesPortWatcher.QshellStorageClearAfter.TotalMilliseconds;
    private static readonly long RecoveringGrace = (long)QSeriesPortWatcher.QshellRecoveringGrace.TotalMilliseconds;

    private static DefaultHttpContext Ctx(string method = "POST", string path = "/panel/devices", string? userAgent = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.LocalPort = 9401;
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        if (userAgent is not null) ctx.Request.Headers.UserAgent = userAgent;
        return ctx;
    }

    private static RequestDelegate Respond(int status, bool authenticated = false) => ctx =>
    {
        if (authenticated) ctx.Items[PathAuthMiddleware.DesktopCallerItem] = true;
        ctx.Response.StatusCode = status;
        return Task.CompletedTask;
    };

    [Fact]
    public void A_sustained_recent_run_of_401s_with_no_page_socket_is_a_rejected_credential()
    {
        Assert.True(QSeriesPortWatcher.TunnelCredentialRejected(Now - Sustain, Now - 1_000, 0, Now));
    }

    [Fact]
    public void A_short_run_is_not_yet_rejected()
    {
        Assert.False(QSeriesPortWatcher.TunnelCredentialRejected(Now - Sustain + 1, Now - 1_000, 0, Now));
    }

    [Fact]
    public void The_state_ends_when_the_401s_stop()
    {
        Assert.False(QSeriesPortWatcher.TunnelCredentialRejected(Now - 10 * Sustain, Now - Recent, 0, Now));
    }

    [Fact]
    public void No_run_or_an_authenticated_socket_is_never_rejected()
    {
        Assert.False(QSeriesPortWatcher.TunnelCredentialRejected(0, Now - 1_000, 0, Now));
        Assert.False(QSeriesPortWatcher.TunnelCredentialRejected(Now - 10 * Sustain, Now - 1_000, 1, Now));
    }

    [Fact]
    public void Storage_is_cleared_after_the_long_window_for_a_sole_quiet_panel()
    {
        Assert.True(QSeriesPortWatcher.ShouldClearQshellStorage(Now - ClearAfter, 0, false, 1, Now));
        Assert.False(QSeriesPortWatcher.ShouldClearQshellStorage(Now - ClearAfter + 1, 0, false, 1, Now));
    }

    [Fact]
    public void Storage_is_cleared_at_most_once_per_run()
    {
        Assert.False(QSeriesPortWatcher.ShouldClearQshellStorage(Now - ClearAfter, 0, true, 1, Now));
    }

    [Fact]
    public void Storage_is_never_cleared_while_qshell_reports_recovering()
    {
        Assert.False(QSeriesPortWatcher.ShouldClearQshellStorage(Now - ClearAfter, Now - RecoveringGrace + 1, false, 1, Now));
        Assert.True(QSeriesPortWatcher.ShouldClearQshellStorage(Now - ClearAfter, Now - RecoveringGrace, false, 1, Now));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void Storage_is_cleared_only_with_a_sole_panel_because_the_401s_are_host_wide(int panels, bool expected)
    {
        Assert.Equal(expected, QSeriesPortWatcher.ShouldClearQshellStorage(Now - ClearAfter, 0, false, panels, Now));
    }

    [Fact]
    public void The_clear_window_outlasts_the_rejection_window()
    {
        Assert.True(QSeriesPortWatcher.QshellStorageClearAfter > QSeriesPortWatcher.TunnelUnauthorizedSustain);
    }

    [Fact]
    public async Task Middleware_opens_a_run_on_401_and_an_authenticated_success_ends_it()
    {
        var clock = Now;
        var monitor = new PanelTunnelMonitor(9401, () => clock);

        await TunnelRequestMiddleware.InvokeAsync(Ctx(), Respond(401), monitor);
        clock += 2_000;
        await TunnelRequestMiddleware.InvokeAsync(Ctx(), Respond(401), monitor);
        Assert.Equal(Now, monitor.UnauthorizedSinceUnixMs);
        Assert.Equal(Now + 2_000, monitor.LastUnauthorizedUnixMs);

        await TunnelRequestMiddleware.InvokeAsync(Ctx("GET", "/ping"), Respond(200), monitor);
        Assert.Equal(Now, monitor.UnauthorizedSinceUnixMs);

        await TunnelRequestMiddleware.InvokeAsync(Ctx(), Respond(200, authenticated: true), monitor);
        Assert.Equal(0, monitor.UnauthorizedSinceUnixMs);
    }

    [Fact]
    public async Task Middleware_records_auth_only_for_tunnel_requests()
    {
        var monitor = new PanelTunnelMonitor(9401);
        var ctx = Ctx();
        ctx.Connection.LocalPort = 9400;
        await TunnelRequestMiddleware.InvokeAsync(ctx, Respond(401), monitor);
        Assert.Equal(0, monitor.UnauthorizedSinceUnixMs);
    }

    [Theory]
    [InlineData("okhttp/4.9.2", "qshell")]
    [InlineData("Mozilla/5.0 (Linux; Android 11; HYTE Q60 Display Build/RP1A; wv) AppleWebKit/537.36 Chrome/83.0 Mobile Safari/537.36", "webview")]
    [InlineData("Mozilla/5.0 (X11; Linux x86_64) Chrome/120.0", "other")]
    [InlineData("", "other")]
    public void Client_class_comes_from_the_user_agent(string userAgent, string expected)
    {
        Assert.Equal(expected, TunnelRequestMiddleware.ClientOf(Ctx(userAgent: userAgent).Request));
    }

    [Fact]
    public async Task The_build_header_marks_a_qshell_request_and_the_last_401_names_its_client()
    {
        var monitor = new PanelTunnelMonitor(9401);
        var ctx = Ctx(userAgent: "Mozilla/5.0 (Linux; Android 11; wv)");
        ctx.Request.Headers[PanelTunnelMonitor.QshellBuildHeader] = "abc1234";
        await TunnelRequestMiddleware.InvokeAsync(ctx, Respond(401), monitor);
        Assert.Equal("qshell", monitor.LastUnauthorizedClient);
        Assert.Equal("abc1234", monitor.QshellBuild);
    }

    [Fact]
    public void A_build_is_reported_once_per_change()
    {
        var monitor = new PanelTunnelMonitor(9401);
        Assert.Equal("abc1234", monitor.NoteQshellBuild("abc1234"));
        Assert.Null(monitor.NoteQshellBuild("abc1234"));
        Assert.Equal("def5678", monitor.NoteQshellBuild("def5678"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc\nforged line")]
    [InlineData("a b")]
    public void A_build_that_could_forge_a_log_line_is_ignored(string? value)
    {
        var monitor = new PanelTunnelMonitor(9401);
        Assert.Null(monitor.NoteQshellBuild(value));
        Assert.Equal("", monitor.QshellBuild);
    }

    [Fact]
    public void An_overlong_build_is_ignored()
    {
        var monitor = new PanelTunnelMonitor(9401);
        Assert.Null(monitor.NoteQshellBuild(new string('a', 65)));
    }
}
