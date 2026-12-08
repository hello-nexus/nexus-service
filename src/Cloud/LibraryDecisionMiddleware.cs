using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Models;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;

namespace Nexus.Service.Cloud;

internal static class LibraryDecisionMiddleware
{
    /// <summary>Answers 409 with the hold's code when any route reaches a library change or export the profile manager refuses.</summary>
    public static IApplicationBuilder UseLibraryDecisionMapping(this IApplicationBuilder app) =>
        app.Use(async (ctx, next) =>
        {
            try
            {
                await next(ctx).ConfigureAwait(false);
            }
            catch (LibraryDecisionPendingException ex) when (!ctx.Response.HasStarted)
            {
                ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                await ctx.Response.WriteAsJsonAsync(ApiResponse.Fail(ex.Code), AppJsonContext.Default.ApiResponse).ConfigureAwait(false);
            }
        });
}
