using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Auth;
using Nexus.Service.Models;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Serialization;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.Wingman;

namespace Nexus.Service.Routes;

/// <summary>
/// Wingman-authored widgets: list with pending and approved capabilities, approve, revoke, delete (desktop
/// bearer auth only, so a panel client cannot approve its own access) and the error intake the web host
/// posts to (panel-reachable, because a kiosk renders the widget).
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

        app.MapPost("/apps-api/wingman/errors/{id}", (string id, WingmanWidgetErrorReport body, WingmanWidgetStore store) =>
        {
            // Only Wingman widgets are tracked; any other app id is not an error to the caller.
            if (!store.TryGet(id, out _))
            {
                return Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse);
            }
            if (!store.Errors.Add(id, body))
            {
                return Results.Json(ApiResponse.Fail("unknown kind or empty message"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status400BadRequest);
            }
            store.NotifyError(id);
            return Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse);
        }).AllowPanel();
    }

    private static IResult NotFound() =>
        Results.Json(ApiResponse.Fail("No such Wingman widget."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status404NotFound);
}
