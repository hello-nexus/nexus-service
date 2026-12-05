using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Nexus.Service.Platform;

namespace Nexus.Service.Panel;

/// <summary>
/// Q-series tunnel traffic: stamps bundle activity for the watcher's page-loading signal and logs
/// method, route template and status of each request (see <see cref="TunnelRequestLog"/>).
/// </summary>
internal static class TunnelRequestMiddleware
{
    public static async Task InvokeAsync(HttpContext ctx, RequestDelegate next, PanelTunnelMonitor monitor)
    {
        if (!monitor.IsTunnelRequest(ctx))
        {
            await next(ctx);
            return;
        }
        var method = ctx.Request.Method;
        var path = ctx.Request.Path.Value ?? "/";
        var isBundle = PanelTunnelMonitor.IsBundleRequest(method, path);
        if (PanelTunnelMonitor.IsQshellRecoveringHeartbeat(method, path, ctx.Request.Headers[PanelTunnelMonitor.QshellStateHeader].ToString()))
        {
            monitor.MarkQshellRecovering();
        }
        if (monitor.NoteQshellBuild(ctx.Request.Headers[PanelTunnelMonitor.QshellBuildHeader].ToString()) is { } build)
        {
            ServiceLog.Info($"[panel-tunnel] qshell build {build}");
        }
        // Read before UseWebSockets would accept the upgrade, so the feature rather than IsWebSocketRequest.
        var client = ClientOf(ctx.Request);
        if (IsWebSocketUpgrade(ctx)) monitor.RequestLog.RecordOpen(method, TunnelRequestLog.SafePath(null, path), client);
        var started = Stopwatch.GetTimestamp();
        var status = StatusCodes.Status500InternalServerError;
        long bundleId = 0;
        try
        {
            if (isBundle) bundleId = monitor.BundleRequestStarted();
            await next(ctx);
            status = ctx.Response.StatusCode;
        }
        catch
        {
            status = ctx.Response.HasStarted ? ctx.Response.StatusCode : StatusCodes.Status500InternalServerError;
            throw;
        }
        finally
        {
            if (bundleId != 0) monitor.BundleRequestEnded(bundleId, BundleSucceeded(status, ctx.RequestAborted.IsCancellationRequested));
            var template = (ctx.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
            monitor.RequestLog.Record(
                method,
                TunnelRequestLog.SafePath(template, path),
                status,
                (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                client,
                IsAuthenticated(ctx));
        }
    }

    /// <summary>True when the auth middleware accepted the request's credential, not merely a public path.</summary>
    internal static bool IsAuthenticated(HttpContext ctx) =>
        ctx.Items.TryGetValue(Nexus.Service.Auth.PathAuthMiddleware.DesktopCallerItem, out var desktop) && desktop is true
        || ctx.Items.ContainsKey(Nexus.Service.Auth.PathAuthMiddleware.PhoneSessionIdItem);

    /// <summary>Coarse client class for the log; never the raw User-Agent. qshell's fetch is OkHttp, the page is a WebView.</summary>
    internal static string ClientOf(HttpRequest request)
    {
        if (!string.IsNullOrEmpty(request.Headers[PanelTunnelMonitor.QshellBuildHeader].ToString())) return "qshell";
        var ua = request.Headers.UserAgent.ToString();
        if (ua.StartsWith("okhttp/", StringComparison.OrdinalIgnoreCase)) return "qshell";
        if (ua.Contains("; wv)", StringComparison.Ordinal)) return "webview";
        return "other";
    }

    /// <summary>A download the client dropped midway still reports its status, but did not finish.</summary>
    internal static bool BundleSucceeded(int status, bool aborted) => status < 400 && !aborted;

    internal static bool IsWebSocketUpgrade(HttpContext ctx) =>
        ctx.Features.Get<IHttpUpgradeFeature>()?.IsUpgradableRequest == true
        && ctx.Request.Headers.Upgrade.ToString().Contains("websocket", StringComparison.OrdinalIgnoreCase);
}
