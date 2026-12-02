using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Models;
using Nexus.Service.Models.Widgets;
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
            var response = new WingmanWidgetListResponse();
            foreach (var entry in store.Entries())
            {
                response.Widgets.Add(store.ToDto(entry));
            }
            return Results.Json(response, AppJsonContext.Default.WingmanWidgetListResponse);
        });

        app.MapPost("/wingman/widgets/{id}/approve", (string id, WingmanWidgetCapabilityRequest? body, WingmanWidgetStore store, WingmanWidgetApprovals approvals) =>
        {
            if (!store.TryGet(id, out var entry))
            {
                return NotFound();
            }
            approvals.Approve(entry, body?.Hosts, body?.Actions, body?.All ?? false);
            store.NotifyApprovalChanged(id);
            return Results.Json(store.ToDto(entry), AppJsonContext.Default.WingmanWidgetDto);
        });

        app.MapPost("/wingman/widgets/{id}/revoke", (string id, WingmanWidgetCapabilityRequest? body, WingmanWidgetStore store, WingmanWidgetApprovals approvals) =>
        {
            if (!store.TryGet(id, out var entry))
            {
                return NotFound();
            }
            approvals.Revoke(entry, body?.Hosts, body?.Actions, body?.All ?? false);
            store.NotifyApprovalChanged(id);
            return Results.Json(store.ToDto(entry), AppJsonContext.Default.WingmanWidgetDto);
        });

        app.MapDelete("/wingman/widgets/{id}", (string id, WingmanWidgetStore store) =>
        {
            var result = store.Delete(id);
            return result.Ok
                ? Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse)
                : NotFound();
        });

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

        app.MapPost("/apps-api/wingman/errors/{id}", async (string id, HttpContext ctx, WingmanWidgetStore store) =>
        {
            // Only Wingman widgets are tracked; any other app id is not an error to the caller.
            if (!store.TryGet(id, out _))
            {
                return Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse);
            }
            var report = await ReadCappedAsync(ctx);
            if (report is null)
            {
                return Results.Json(ApiResponse.Fail("body missing, malformed or over the size cap"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status413PayloadTooLarge);
            }
            if (!store.Errors.Add(id, report))
            {
                return Results.Json(ApiResponse.Fail("unknown kind or empty message"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status400BadRequest);
            }
            store.NotifyError(id);
            return Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse);
        });
    }

    private const int MaxReportBytes = 4096;

    /// <summary>Reads at most <see cref="MaxReportBytes"/> of the body, so a large post is refused before it is buffered. Null when over the cap or not a report.</summary>
    private static async Task<WingmanWidgetErrorReport?> ReadCappedAsync(HttpContext ctx)
    {
        if (ctx.Request.ContentLength is > MaxReportBytes) return null;
        var buffer = new byte[MaxReportBytes + 1];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await ctx.Request.Body.ReadAsync(buffer.AsMemory(read), ctx.RequestAborted);
            if (n == 0) break;
            read += n;
        }
        if (read > MaxReportBytes) return null;
        try
        {
            return JsonSerializer.Deserialize(buffer.AsSpan(0, read), AppJsonContext.Default.WingmanWidgetErrorReport);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IResult NotFound() =>
        Results.Json(ApiResponse.Fail("No such Wingman widget."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status404NotFound);
}
