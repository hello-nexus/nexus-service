using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Models;
using Nexus.Service.Serialization;
using Nexus.Service.Wingman;

namespace Nexus.Service.Routes;

/// <summary>
/// Wingman, the Nexus AI agent: provider/model/effort config, the ask endpoint
/// and the single persistent stream. Desktop bearer auth like every other
/// dashboard-only route (no AllowPanel). Ask runs against its own token, not
/// the request's, so a client navigating away cannot abort a job mid-change.
/// </summary>
public static class WingmanRoutes
{
    public static void MapWingmanEndpoints(this WebApplication app)
    {
        app.MapGet("/wingman/status", async (WingmanService wingman, CancellationToken ct) =>
            Results.Json(await wingman.GetStatusAsync(ct), AppJsonContext.Default.WingmanStatusResponse));

        app.MapPost("/wingman/config", async (WingmanConfigRequest body, WingmanService wingman, CancellationToken ct) =>
        {
            var error = wingman.SetConfig(body);
            return error is null
                ? Results.Json(await wingman.GetStatusAsync(ct), AppJsonContext.Default.WingmanStatusResponse)
                : Results.Json(ApiResponse.Fail(error), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status400BadRequest);
        });

        app.MapPost("/wingman/ask", async (WingmanAskRequest body, WingmanService wingman) =>
        {
            var outcome = await wingman.AskAsync(body.Text, CancellationToken.None);
            switch (outcome.Kind)
            {
                case WingmanAskKind.Busy:
                    return Results.Json(ApiResponse.Fail(outcome.Reason ?? "Busy."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status409Conflict);
                case WingmanAskKind.Unavailable:
                    return Results.Json(
                        new WingmanUnavailableResponse { Error = true, Msg = outcome.Reason ?? "Unavailable.", Reason = outcome.Code ?? "" },
                        AppJsonContext.Default.WingmanUnavailableResponse,
                        statusCode: StatusCodes.Status409Conflict);
                case WingmanAskKind.Invalid:
                    return Results.Json(ApiResponse.Fail(outcome.Reason ?? "Refused."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status400BadRequest);
                default:
                    return Results.Json(new WingmanAskResponse { Exchange = outcome.Exchange! }, AppJsonContext.Default.WingmanAskResponse);
            }
        });

        app.MapGet("/wingman/stream", (WingmanService wingman, int? limit, string? before) =>
        {
            var (exchanges, hasMore) = wingman.Stream.Page(limit ?? 50, before);
            return Results.Json(new WingmanStreamResponse { Exchanges = exchanges, HasMore = hasMore }, AppJsonContext.Default.WingmanStreamResponse);
        });

        app.MapDelete("/wingman/stream", (WingmanService wingman) =>
        {
            wingman.Stream.Clear();
            return Results.NoContent();
        });
    }
}
