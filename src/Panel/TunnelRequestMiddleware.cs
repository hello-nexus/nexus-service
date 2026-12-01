using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;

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
        // Read before UseWebSockets would accept the upgrade, so the feature rather than IsWebSocketRequest.
        if (IsWebSocketUpgrade(ctx)) monitor.RequestLog.RecordOpen(method, TunnelRequestLog.SafePath(null, path));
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
            if (bundleId != 0) monitor.BundleRequestEnded(bundleId, status < 400);
            var template = (ctx.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
            monitor.RequestLog.Record(
                method,
                TunnelRequestLog.SafePath(template, path),
                status,
                (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    internal static bool IsWebSocketUpgrade(HttpContext ctx) =>
        ctx.Features.Get<IHttpUpgradeFeature>()?.IsUpgradableRequest == true
        && ctx.Request.Headers.Upgrade.ToString().Contains("websocket", StringComparison.OrdinalIgnoreCase);
}
