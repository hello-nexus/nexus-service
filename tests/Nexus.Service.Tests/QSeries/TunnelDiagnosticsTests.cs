using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Nexus.Service.Auth;
using Nexus.Service.Panel;
using Xunit;

namespace Nexus.Service.Tests.QSeries;

public class TunnelDiagnosticsTests
{
    private const string WebViewUa = "Mozilla/5.0 (Linux; Android 11; HYTE Q60 Display Build/RP1A; wv) AppleWebKit/537.36 Chrome/83.0 Mobile Safari/537.36";

    private static (TunnelRequestLog Log, List<string> Lines, Action<TimeSpan> Advance) Make()
    {
        var now = new DateTimeOffset(2026, 12, 4, 2, 4, 48, TimeSpan.Zero);
        var lines = new List<string>();
        var log = new TunnelRequestLog(() => now, lines.Add);
        return (log, lines, d => now += d);
    }

    private static void ExhaustBudget(TunnelRequestLog log, List<string> lines)
    {
        for (var i = 0; i < TunnelRequestLog.Budget; i++) log.Record("GET", "/assets/*", 200, 1);
        lines.Clear();
    }

    private static int Count(List<string> lines, string fragment) => lines.Count(l => l.Contains(fragment, StringComparison.Ordinal));

    [Fact]
    public void A_run_logs_its_start_once_with_route_and_client()
    {
        var (log, lines, advance) = Make();
        log.Record("POST", "/panel/devices", 401, 3, "webview");
        advance(TimeSpan.FromSeconds(2));
        log.Record("POST", "/panel/devices", 401, 3, "webview");

        Assert.Equal(1, Count(lines, "401 run started"));
        Assert.Contains("[panel-tunnel] 401 run started: POST /panel/devices (webview)", lines);
    }

    [Fact]
    public void A_gap_without_401_ends_the_run_so_a_later_burst_starts_fresh()
    {
        var (log, lines, advance) = Make();
        log.Record("POST", "/panel/devices", 401, 3, "webview");
        advance(TimeSpan.FromSeconds(4));
        log.Record("POST", "/panel/devices", 401, 3, "webview");
        advance(TunnelRequestLog.RunGap);
        log.Record("GET", "/ping", 200, 1, "qshell");

        var ended = Assert.Single(lines, l => l.Contains("401 run ended", StringComparison.Ordinal));
        Assert.Contains("after 4s", ended);
        Assert.Contains("2 401s", ended);

        log.Record("POST", "/panel/devices", 401, 3, "qshell");
        Assert.Equal(2, Count(lines, "401 run started"));
        Assert.Contains("[panel-tunnel] 401 run started: POST /panel/devices (qshell)", lines);
    }

    [Fact]
    public void A_401_inside_the_gap_extends_the_run()
    {
        var (log, lines, advance) = Make();
        for (var i = 0; i < 10; i++)
        {
            log.Record("POST", "/panel/devices", 401, 3, "webview");
            advance(TunnelRequestLog.RunGap - TimeSpan.FromSeconds(1));
        }
        Assert.Equal(1, Count(lines, "401 run started"));
        Assert.Equal(0, Count(lines, "401 run ended"));
    }

    [Fact]
    public void An_authenticated_success_ends_the_run_but_a_public_success_does_not()
    {
        var (log, lines, _) = Make();
        log.Record("POST", "/panel/devices", 401, 3, "webview");
        log.Record("GET", "/pair", 200, 1, "qshell");
        Assert.Equal(0, Count(lines, "401 run ended"));

        log.Record("POST", "/panel/devices", 200, 3, "qshell", authenticated: true);
        Assert.Contains("an authenticated request succeeded", Assert.Single(lines, l => l.Contains("401 run ended", StringComparison.Ordinal)));
    }

    [Fact]
    public void Pair_stays_visible_during_a_run_after_the_budget_is_spent()
    {
        var (log, lines, advance) = Make();
        ExhaustBudget(log, lines);

        log.Record("GET", "/ping", 200, 1, "qshell");
        log.Record("POST", "/panel/devices", 401, 3, "webview");
        advance(TimeSpan.FromSeconds(1));
        log.Record("GET", "/pair", 200, 1, "qshell");
        log.Record("GET", "/ping", 200, 1, "qshell");

        Assert.Contains("[panel-tunnel] POST /panel/devices -> 401 in 3ms (webview)", lines);
        Assert.Contains("[panel-tunnel] GET /pair -> 200 in 1ms (qshell)", lines);
        Assert.Contains("[panel-tunnel] GET /ping -> 200 in 1ms (qshell)", lines);
    }

    [Fact]
    public void Each_route_and_client_is_logged_once_per_run_and_repeats_are_summarized_per_interval()
    {
        var (log, lines, advance) = Make();
        ExhaustBudget(log, lines);

        for (var i = 0; i < 40; i++)
        {
            log.Record("GET", "/ping", 200, 1, "qshell");
            log.Record("POST", "/panel/devices", 401, 3, "webview");
            log.Record("POST", "/panel/devices", 401, 3, "qshell");
            advance(TimeSpan.FromSeconds(2));
        }

        Assert.Equal(1, Count(lines, "POST /panel/devices -> 401 in 3ms (webview)"));
        Assert.Equal(1, Count(lines, "POST /panel/devices -> 401 in 3ms (qshell)"));
        // The first ping precedes the run and falls under the spent budget; the next one is the run's first.
        Assert.Equal(1, Count(lines, "GET /ping -> 200 in 1ms (qshell)"));
        var summary = Assert.Single(lines, l => l.Contains("requests during 401 run", StringComparison.Ordinal));
        Assert.Contains("POST /panel/devices -> 401 (webview) x", summary);
        Assert.Contains("POST /panel/devices -> 401 (qshell) x", summary);
        Assert.True(lines.Count <= 6, string.Join("\n", lines));
    }

    [Fact]
    public void Kinds_past_the_cap_are_one_bounded_counter()
    {
        var (log, lines, advance) = Make();
        log.Record("POST", "/panel/devices", 401, 3, "webview");
        for (var i = 0; i < 600; i++) log.Record("GET", $"/kind{i}", 401, 1, "other");
        advance(TunnelRequestLog.RunGap);
        log.Record("GET", "/ping", 200, 1, "qshell");

        Assert.Equal(TunnelRequestLog.RunKeyCap, lines.Count(l => l.Contains(" -> 401 in ", StringComparison.Ordinal)));
        var summary = Assert.Single(lines, l => l.Contains("requests during 401 run", StringComparison.Ordinal));
        Assert.Contains($"+{600 - (TunnelRequestLog.RunKeyCap - 1)} other", summary);
        Assert.DoesNotContain("/kind599", summary);
        Assert.True(summary.Length < 400, summary);
    }

    [Fact]
    public void The_run_end_flushes_pending_repeats()
    {
        var (log, lines, advance) = Make();
        log.Record("POST", "/panel/devices", 401, 3, "webview");
        log.Record("POST", "/panel/devices", 401, 3, "webview");
        log.Record("POST", "/panel/devices", 401, 3, "webview");
        advance(TunnelRequestLog.RunGap);
        log.Record("GET", "/ping", 200, 1, "qshell");

        Assert.Contains("[panel-tunnel] requests during 401 run: POST /panel/devices -> 401 (webview) x2", lines);
    }

    [Fact]
    public void Two_panels_on_different_builds_log_each_build_once()
    {
        var monitor = new PanelTunnelMonitor(9401);
        var logged = new List<string>();
        for (var i = 0; i < 10; i++)
        {
            if (monitor.NoteQshellBuild("b338b8a01c40") is { } a) logged.Add(a);
            if (monitor.NoteQshellBuild("1ab8833aa000") is { } b) logged.Add(b);
        }
        Assert.Equal(new[] { "b338b8a01c40", "1ab8833aa000" }, logged);
    }

    [Fact]
    public void Logged_builds_are_capped()
    {
        var monitor = new PanelTunnelMonitor(9401);
        var logged = Enumerable.Range(0, PanelTunnelMonitor.MaxQshellBuildsLogged + 5)
            .Count(i => monitor.NoteQshellBuild($"build{i}") is not null);
        Assert.Equal(PanelTunnelMonitor.MaxQshellBuildsLogged, logged);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc\nforged line")]
    [InlineData("a b")]
    public void A_build_that_could_forge_a_log_line_is_ignored(string? value)
    {
        Assert.Null(new PanelTunnelMonitor(9401).NoteQshellBuild(value));
    }

    [Theory]
    [InlineData("okhttp/4.9.2", "qshell")]
    [InlineData(WebViewUa, "webview")]
    [InlineData("Mozilla/5.0 (X11; Linux x86_64) Chrome/120.0", "other")]
    [InlineData("", "other")]
    public void Client_class_comes_from_the_user_agent(string userAgent, string expected)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers.UserAgent = userAgent;
        Assert.Equal(expected, TunnelRequestMiddleware.ClientOf(ctx.Request));
    }

    private static DefaultHttpContext TunnelCtx(string method, string path, string userAgent)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.LocalPort = 9401;
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        ctx.Request.Headers.UserAgent = userAgent;
        ctx.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(path), 0, null, null));
        return ctx;
    }

    [Fact]
    public async Task Middleware_tags_each_logged_request_with_its_client()
    {
        var lines = new List<string>();
        var monitor = new PanelTunnelMonitor(9401, () => 0, new TunnelRequestLog(() => DateTimeOffset.UnixEpoch, lines.Add));

        await TunnelRequestMiddleware.InvokeAsync(TunnelCtx("GET", "/ping", "okhttp/4.9.2"), ctx =>
        {
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        }, monitor);
        await TunnelRequestMiddleware.InvokeAsync(TunnelCtx("POST", "/panel/devices", WebViewUa), ctx =>
        {
            ctx.Response.StatusCode = 401;
            return Task.CompletedTask;
        }, monitor);

        Assert.Contains(lines, l => l.StartsWith("[panel-tunnel] GET /ping -> 200 in ", StringComparison.Ordinal) && l.EndsWith(" (qshell)", StringComparison.Ordinal));
        Assert.Contains("[panel-tunnel] 401 run started: POST /panel/devices (webview)", lines);
    }

    [Fact]
    public async Task Middleware_ends_a_run_on_an_authenticated_success()
    {
        var lines = new List<string>();
        var monitor = new PanelTunnelMonitor(9401, () => 0, new TunnelRequestLog(() => DateTimeOffset.UnixEpoch, lines.Add));

        await TunnelRequestMiddleware.InvokeAsync(TunnelCtx("POST", "/panel/devices", WebViewUa), ctx =>
        {
            ctx.Response.StatusCode = 401;
            return Task.CompletedTask;
        }, monitor);
        await TunnelRequestMiddleware.InvokeAsync(TunnelCtx("POST", "/panel/devices", "okhttp/4.9.2"), ctx =>
        {
            ctx.Items[PathAuthMiddleware.DesktopCallerItem] = true;
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        }, monitor);

        Assert.Contains(lines, l => l.Contains("401 run ended", StringComparison.Ordinal) && l.Contains("an authenticated request succeeded", StringComparison.Ordinal));
    }
}
