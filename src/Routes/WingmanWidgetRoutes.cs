using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Models;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Panel.Streams;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.Wingman;

namespace Nexus.Service.Routes;

/// <summary>
/// Wingman-authored widgets: list with pending and approved capabilities, approve, revoke, delete (desktop
/// bearer auth only, so a panel client cannot approve its own access) and the error intake the web host
/// posts to (desktop auth too: its text reaches a model that holds write tools).
/// </summary>
public static class WingmanWidgetRoutes
{
    public static void MapWingmanWidgetEndpoints(this WebApplication app)
    {
        app.MapGet("/wingman/widgets", (WingmanWidgetStore store) =>
        {
            var response = new WingmanWidgetListResponse { LastDeleted = store.LastDeleted };
            response.Widgets.AddRange(WingmanWidgetStore.NewestFirst(store.Entries().Select(store.ToDto)));
            return Results.Json(response, AppJsonContext.Default.WingmanWidgetListResponse);
        });

        app.MapPost("/wingman/widgets/{id}/approve", (string id, WingmanWidgetCapabilityRequest? body, WingmanWidgetStore store, WingmanWidgetApprovals approvals) =>
        {
            if (!store.TryGet(id, out var entry))
            {
                return NotFound();
            }
            approvals.Approve(entry, body?.Hosts, body?.All ?? false);
            store.NotifyApprovalChanged(id);
            return Results.Json(store.ToDto(entry), AppJsonContext.Default.WingmanWidgetDto);
        });

        app.MapPost("/wingman/widgets/{id}/revoke", (string id, WingmanWidgetCapabilityRequest? body, WingmanWidgetStore store, WingmanWidgetApprovals approvals) =>
        {
            if (!store.TryGet(id, out var entry))
            {
                return NotFound();
            }
            approvals.Revoke(entry, body?.Hosts, body?.All ?? false);
            store.NotifyApprovalChanged(id);
            return Results.Json(store.ToDto(entry), AppJsonContext.Default.WingmanWidgetDto);
        });

        // The only field a user edits. Goes through the same store path as update_widget, so the same
        // name rules (non-empty, unique, case-insensitive) apply.
        app.MapPost("/wingman/widgets/{id}/rename", (string id, WingmanWidgetRenameRequest? body, WingmanWidgetStore store) =>
        {
            var name = body?.Name?.Trim() ?? "";
            var (status, response) = RenameOutcome(store.Update(id, new WingmanWidgetSpec { Name = name }, renameOnly: true));
            return Results.Json(response, AppJsonContext.Default.ApiResponse, statusCode: status);
        });

        // Asked before a delete, so the confirmation can name the screens the widget disappears from.
        app.MapGet("/wingman/widgets/{id}/usage", (string id, WingmanWidgetStore store, IConfigStore config) =>
        {
            if (!store.TryGet(id, out _))
            {
                return NotFound();
            }
            var usage = new WingmanWidgetUsageResponse();
            config.Read(s => usage.Uses = WingmanWidgetUsage.Find(s, id));
            return Results.Json(usage, AppJsonContext.Default.WingmanWidgetUsageResponse);
        });

        app.MapDelete("/wingman/widgets/{id}", (string id, string revision, WingmanWidgetStore store) =>
            MutationResult(store.Delete(id, revision)));

        app.MapPost("/wingman/widgets/{id}/undo", (string id, string revision, WingmanWidgetStore store) =>
            MutationResult(store.Undo(id, revision)));

        // A live desktop tile passed its first nonempty contract scan. A later error still disqualifies it.
        app.MapPost("/wingman/widgets/{id}/working", (string id, string revision, WingmanWidgetStore store) =>
            store.RecordRender(id, revision, working: true, capture: false) ? Results.NoContent() : Results.Conflict());

        app.MapGet("/wingman/widgets/{id}/errors", (string id, WingmanWidgetStore store) =>
        {
            if (!store.TryGet(id, out _))
            {
                return NotFound();
            }
            var response = new WingmanWidgetErrorsResponse { Id = id };
            response.Errors.AddRange(store.Errors.Get(id));
            return Results.Json(response, AppJsonContext.Default.WingmanWidgetErrorsResponse);
        });

        app.MapPost("/apps-api/wingman/errors/{id}", async (string id, HttpContext ctx, WingmanWidgetStore store, WidgetCaptureSignals captures) =>
        {
            // Only Wingman widgets are tracked; any other app id is not an error to the caller.
            if (!store.TryGet(id, out _))
            {
                return Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse);
            }
            var (report, tooLarge) = await ReadCappedAsync(ctx);
            if (tooLarge)
            {
                return Results.Json(ApiResponse.Fail("body over the size cap"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status413PayloadTooLarge);
            }
            if (report is null)
            {
                return Results.Json(ApiResponse.Fail("body missing or malformed"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status400BadRequest);
            }
            switch (TakeReport(id, report, store.Errors, captures))
            {
                case ErrorIntake.Invalid:
                    return Results.Json(ApiResponse.Fail("unknown kind or empty message"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status400BadRequest);
                case ErrorIntake.Captured:
                    return Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse);
            }
            store.NotifyError(id);
            return Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse);
        });

        // The render page reports once the widget mounted (or failed to); the capture counts frames only from then on.
        app.MapPost("/wingman/render/{captureId}/ready", (string captureId, WidgetRenderReadyRequest body, WidgetCaptureSignals captures) =>
        {
            return captures.Report(captureId, body.State, body.Detail, body.TileX, body.TileY, body.TileWidth, body.TileHeight, body.ContractDropped) switch
            {
                WidgetReadyOutcome.Applied => Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse),
                WidgetReadyOutcome.UnknownCapture => Results.Json(ApiResponse.Fail("No such capture."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status404NotFound),
                _ => Results.Json(ApiResponse.Fail("Unknown state."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status400BadRequest),
            };
        });
    }

    private static IResult MutationResult(WingmanWidgetWriteResult result)
    {
        var (status, body) = RenameOutcome(result);
        return Results.Json(body, AppJsonContext.Default.ApiResponse, statusCode: result.Conflict ? StatusCodes.Status409Conflict : status);
    }

    /// <summary>The rename route's answer: 200, 404 for a widget that is gone (user-facing text, since a delete can
    /// land between the click and the request), 409 for a name that is taken, 400 for any other refusal.</summary>
    internal static (int Status, ApiResponse Body) RenameOutcome(WingmanWidgetWriteResult result)
    {
        if (result.Ok) return (StatusCodes.Status200OK, ApiResponse.Ok());
        if (result.NotFound) return (StatusCodes.Status404NotFound, ApiResponse.Fail("No such Wingman widget."));
        return (result.NameTaken ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest, ApiResponse.Fail(string.Join(" ", result.Errors)));
    }

    internal enum ErrorIntake { Stored, Captured, Invalid }

    /// <summary>A render page's errors belong to its capture alone: a tagged report never reaches the user's error history or its listeners, even when the capture has ended.</summary>
    internal static ErrorIntake TakeReport(string appId, WingmanWidgetErrorReport report, WingmanWidgetErrors errors, WidgetCaptureSignals captures)
    {
        if (string.IsNullOrEmpty(report.CaptureId))
        {
            return errors.Add(appId, report) ? ErrorIntake.Stored : ErrorIntake.Invalid;
        }
        if (!WingmanWidgetErrors.IsKnownKind(report.Kind) || string.IsNullOrWhiteSpace(report.Message))
        {
            return ErrorIntake.Invalid;
        }
        if (captures.TryGet(report.CaptureId, out var capture))
        {
            capture.AddError(report.Kind, report.Message, report.Line);
        }
        return ErrorIntake.Captured;
    }

    private const int MaxReportBytes = 4096;

    /// <summary>Reads at most <see cref="MaxReportBytes"/> of the body, so a large post is refused before it is buffered. The report is null when the body is missing or malformed; <c>TooLarge</c> is set when it exceeds the cap.</summary>
    private static async Task<(WingmanWidgetErrorReport? Report, bool TooLarge)> ReadCappedAsync(HttpContext ctx)
    {
        if (ctx.Request.ContentLength is > MaxReportBytes) return (null, true);
        var buffer = new byte[MaxReportBytes + 1];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await ctx.Request.Body.ReadAsync(buffer.AsMemory(read), ctx.RequestAborted);
            if (n == 0) break;
            read += n;
        }
        if (read > MaxReportBytes) return (null, true);
        try
        {
            return (JsonSerializer.Deserialize(buffer.AsSpan(0, read), AppJsonContext.Default.WingmanWidgetErrorReport), false);
        }
        catch (JsonException)
        {
            return (null, false);
        }
    }

    private static IResult NotFound() =>
        Results.Json(ApiResponse.Fail("No such Wingman widget."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status404NotFound);
}
