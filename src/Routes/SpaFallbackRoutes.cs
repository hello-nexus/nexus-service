using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Panel.Streams;
using Nexus.Service.Widgets.Wingman;

namespace Nexus.Service.Routes;

public static class SpaFallbackRoutes
{
    /// <summary>
    /// SPA fallback. The default pattern carries a :nonfile constraint, so a path whose last segment holds a dot is
    /// treated as a missing static file and 404s. These pages carry a dotted reverse-DNS id, so each is mapped
    /// explicitly rather than dropping the constraint: a genuinely missing asset elsewhere still 404s instead of being
    /// answered with the shell. Explicit endpoints and static files match before these catch-alls.
    /// </summary>
    public static void MapSpaFallbacks(this IEndpointRouteBuilder app)
    {
        // Store app pages: /store/com.hellonexus.aquarium.
        app.MapFallbackToFile("store/{**appId}", "index.html");
        // SDK app:<id> pages and device/<key>; real /system/* endpoints are Order-0 routes matched first.
        app.MapFallbackToFile("system/{**rest}", "index.html");
        // A Wingman widget render page: /panel/widget-render~<widget id>~<size>~<capture id>. Only this page is mapped,
        // so no other dotted path under /panel changes.
        app.MapFallbackToFile($"panel/{WidgetRenderService.PagePrefix}{{page}}", "index.html");
        app.MapFallbackToFile("index.html");
    }

    /// <summary>Tells a waiting render capture when its page was refused, so it fails at once with that reason instead of waiting for a renderer that is not coming.</summary>
    public static void UseWidgetRenderPageWatch(this IApplicationBuilder app)
    {
        app.Use(async (ctx, next) =>
        {
            await next(ctx);
            if (ctx.Response.StatusCode >= 400
                && HttpMethods.IsGet(ctx.Request.Method)
                && ctx.Request.Path.StartsWithSegments("/panel", out var rest)
                && rest.Value is { } tail && tail.AsSpan(1).StartsWith(WidgetRenderService.PagePrefix, System.StringComparison.Ordinal))
            {
                ctx.RequestServices.GetService<WidgetCaptureSignals>()?.NotePageResponse(ctx.Request.Path.Value!, ctx.Response.StatusCode);
            }
        });
    }
}
