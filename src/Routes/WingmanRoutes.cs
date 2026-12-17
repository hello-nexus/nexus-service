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
            var outcome = await wingman.AskAsync(body.Text, CancellationToken.None, body.AskId, body.SessionId);
            switch (outcome.Kind)
            {
                case WingmanAskKind.Busy:
                    return Results.Json(ApiResponse.Fail(outcome.Reason ?? "Busy."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status409Conflict);
                case WingmanAskKind.Unavailable:
                    return Results.Json(
                        new WingmanUnavailableResponse { Error = true, Msg = outcome.Reason ?? "Unavailable.", Reason = outcome.Code ?? "", ResetsAt = outcome.ResetsAt },
                        AppJsonContext.Default.WingmanUnavailableResponse,
                        statusCode: StatusCodes.Status409Conflict);
                case WingmanAskKind.Invalid:
                    return Results.Json(ApiResponse.Fail(outcome.Reason ?? "Refused."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status400BadRequest);
                default:
                    return Results.Json(new WingmanAskResponse { Exchange = outcome.Exchange!, SessionId = outcome.SessionId }, AppJsonContext.Default.WingmanAskResponse);
            }
        });

        app.MapPost("/wingman/ask/cancel", async (WingmanCancelRequest? body, WingmanService wingman) =>
        {
            await wingman.CancelAskAsync(body?.AskId);
            return Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse);
        });

        app.MapGet("/wingman/confirm", (WingmanConfirmGate gate) =>
            Results.Json(new WingmanConfirmResponse { Confirm = gate.Current }, AppJsonContext.Default.WingmanConfirmResponse));

        app.MapPost("/wingman/confirm/answer", (WingmanConfirmAnswerRequest body, WingmanConfirmGate gate) =>
            gate.Answer(body.Id, body.Approve)
                ? Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse)
                : Results.Json(ApiResponse.Fail("No such prompt."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status404NotFound));

        app.MapPost("/wingman/actions/run", async (WingmanActionRunRequest body, WingmanService wingman) =>
        {
            var outcome = await wingman.RunActionAsync(body.ExchangeId, body.Index, CancellationToken.None);
            switch (outcome.Kind)
            {
                case WingmanRunKind.Disabled:
                    return Results.Json(
                        new WingmanUnavailableResponse { Error = true, Msg = WingmanReasons.Message(WingmanReasons.Disabled), Reason = WingmanReasons.Disabled },
                        AppJsonContext.Default.WingmanUnavailableResponse,
                        statusCode: StatusCodes.Status409Conflict);
                case WingmanRunKind.NotFound:
                    return Results.Json(ApiResponse.Fail("No such action."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status404NotFound);
                case WingmanRunKind.NotAllowed:
                    return Results.Json(ApiResponse.Fail("This action cannot be run again."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status400BadRequest);
                case WingmanRunKind.Busy:
                    return Results.Json(ApiResponse.Fail("Wingman is busy with another job."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status409Conflict);
                default:
                    return Results.Json(new WingmanActionRunResponse { Ok = outcome.Ok, Summary = outcome.Summary }, AppJsonContext.Default.WingmanActionRunResponse);
            }
        });

        app.MapGet("/wingman/stream", (WingmanService wingman, int? limit, string? before) =>
        {
            var (exchanges, hasMore) = wingman.Stream.Page(limit ?? 50, before);
            return Results.Json(new WingmanStreamResponse { Exchanges = exchanges, HasMore = hasMore }, AppJsonContext.Default.WingmanStreamResponse);
        });

        // A widget or lighting effect's own conversation, same page shape as the main stream. A key that is no session is an empty page.
        app.MapGet("/wingman/sessions/{key}", (string key, WingmanService wingman, int? limit, string? before) =>
        {
            var stream = wingman.SessionStream(key);
            var (exchanges, hasMore) = stream is null ? (new System.Collections.Generic.List<WingmanExchange>(), false) : stream.Page(limit ?? 50, before);
            return Results.Json(new WingmanStreamResponse { Exchanges = exchanges, HasMore = hasMore, SessionId = wingman.Sessions?.ResolveKey(key) }, AppJsonContext.Default.WingmanStreamResponse);
        });

        app.MapDelete("/wingman/stream", (WingmanService wingman) =>
        {
            wingman.Stream.Clear();
            return Results.NoContent();
        });
    }
}
