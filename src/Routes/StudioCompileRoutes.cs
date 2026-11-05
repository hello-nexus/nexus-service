using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Lighting.CustomEffects;
using Nexus.Service.Models;
using Nexus.Service.Models.Lighting;
using Nexus.Service.Serialization;

namespace Nexus.Service.Routes;

/// <summary>The dashboard's answer channel for Studio compile requests the service sends over the studio/compile topic.</summary>
public static class StudioCompileRoutes
{
    public static void Map(WebApplication app)
    {
        // Dashboard-only (no AllowPanel). A late or duplicate answer from a second tab is accepted and ignored.
        app.MapPost("/lighting/studio-compile/{requestId}", (string requestId, StudioCompileReplyBody? body, StudioCompileBroker broker) =>
        {
            if (body is null)
            {
                return Results.Json(ApiResponse.Fail("body is required"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status400BadRequest);
            }
            broker.TryComplete(requestId, body);
            return Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse);
        });
    }
}
