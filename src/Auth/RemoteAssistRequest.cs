using System;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Assist.Session;
using Nexus.Service.Models;
using Nexus.Service.Serialization;

namespace Nexus.Service.Auth;

/// <summary>
/// Requests the customer's page issues while it replays rep input carry <see cref="RemoteAssistDenylist.ActorHeader"/>.
/// The header only ever reduces rights, and only while a session is active.
/// </summary>
public static class RemoteAssistRequest
{
    private const string RepMarkedItem = "Nexus.AssistRepMarked";
    private const int MaxAuditTemplateChars = 128;

    public static bool IsRepMarked(HttpContext ctx)
        => ctx.Items.TryGetValue(RepMarkedItem, out var v) && v is true;

    /// <summary>The 403 a route returns when a rep-marked save would add or change an action that touches the OS.</summary>
    public static IResult RefuseOsAction()
        => Results.Json(ApiResponse.Fail("assist_rep_os_action"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status403Forbidden);

    /// <summary>Marks a rep-marked request during an active session; returns true when it was refused (403 already written).</summary>
    internal static async System.Threading.Tasks.Task<bool> EnforceAsync(HttpContext ctx)
    {
        if (!string.Equals(ctx.Request.Headers[RemoteAssistDenylist.ActorHeader].ToString(), RemoteAssistDenylist.ActorRep, StringComparison.OrdinalIgnoreCase))
            return false;
        var state = ctx.RequestServices.GetService<ISupportSessionState>();
        if (state is null || state.GetSnapshot().State != SupportSessionState.Active)
            return false;

        ctx.Items[RepMarkedItem] = true;
        var method = ctx.Request.Method;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method))
            return false;

        var template = (ctx.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
        var coordinator = ctx.RequestServices.GetService<AssistSessionCoordinator>();
        var auditTemplate = template ?? "unmatched";
        if (auditTemplate.Length > MaxAuditTemplateChars)
            auditTemplate = auditTemplate[..MaxAuditTemplateChars];

        if (RemoteAssistDenylist.IsRouteDenied(template) || RemoteAssistDenylist.IsPathDenied(ctx.Request.Path.Value))
        {
            coordinator?.AuditRepRequest(method, auditTemplate, StatusCodes.Status403Forbidden);
            await AuthErrorResponse.WriteAsync(ctx, StatusCodes.Status403Forbidden, "SupportForbidden", "This action is not permitted in a support session.");
            return true;
        }

        ctx.Response.OnCompleted(() =>
        {
            coordinator?.AuditRepRequest(method, auditTemplate, ctx.Response.StatusCode);
            return System.Threading.Tasks.Task.CompletedTask;
        });
        return false;
    }
}
