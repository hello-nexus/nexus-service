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
/// The header only ever reduces rights, so it is honored whether or not a session is active.
/// </summary>
public static class RemoteAssistRequest
{
    private const string RepMarkedItem = "Nexus.AssistRepMarked";
    private const int MaxAuditTemplateChars = 128;

    public static bool IsRepMarked(HttpContext ctx)
        => ctx.Items.TryGetValue(RepMarkedItem, out var v) && v is true;

    /// <summary>True from the rep's code being accepted until the session ends, whoever sent the request.</summary>
    public static bool IsSupportSessionActive(HttpContext ctx)
        => ctx.RequestServices.GetService<ISupportSessionState>()?.GetSnapshot().State
            is SupportSessionState.AwaitingIdentityApproval or SupportSessionState.Active;

    /// <summary>The 403 a route returns when a rep-marked save would add or change an action that touches the OS.</summary>
    public static IResult RefuseOsAction()
        => Results.Json(ApiResponse.Fail("assist_rep_os_action"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status403Forbidden);

    private static bool IsRead(string method)
        => HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);

    /// <summary>Runs the rest of a rep-marked write inside <see cref="RepWriteScope"/>, so a save any route makes is checked by the settings store.</summary>
    internal static async System.Threading.Tasks.Task RunGuardedAsync(HttpContext ctx, RequestDelegate next)
    {
        if (!IsRepMarked(ctx) || IsRead(ctx.Request.Method))
        {
            await next(ctx);
            return;
        }
        using var scope = RepWriteScope.Begin();
        try
        {
            await next(ctx);
        }
        catch (RepWriteRefusedException) when (!ctx.Response.HasStarted)
        {
            await RefuseOsAction().ExecuteAsync(ctx);
        }
    }

    /// <summary>
    /// Marks a rep-marked request and refuses a denylisted write or read; returns true when it was refused (403 already written).
    /// Runs only after the caller authenticated, so an unauthenticated caller gets the normal auth response and cannot write audit entries.
    /// The marker applies with or without a session: it only reduces rights, so a rep write that arrives after End is still refused.
    /// </summary>
    /// <param name="auditable">True only for the local dashboard caller; the coordinator records the request only while a session exists.</param>
    internal static async System.Threading.Tasks.Task<bool> EnforceAsync(HttpContext ctx, bool auditable)
    {
        if (!string.Equals(ctx.Request.Headers[RemoteAssistDenylist.ActorHeader].ToString(), RemoteAssistDenylist.ActorRep, StringComparison.OrdinalIgnoreCase))
            return false;

        ctx.Items[RepMarkedItem] = true;
        var method = ctx.Request.Method;
        var template = (ctx.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
        var isRead = IsRead(method);
        if (isRead && !RemoteAssistDenylist.IsReadDenied(template, ctx.Request.Path.Value))
            return false;

        var coordinator = auditable ? ctx.RequestServices.GetService<AssistSessionCoordinator>() : null;
        var auditTemplate = template ?? "unmatched";
        if (auditTemplate.Length > MaxAuditTemplateChars)
            auditTemplate = auditTemplate[..MaxAuditTemplateChars];

        if (isRead || RemoteAssistDenylist.IsRouteDenied(template) || RemoteAssistDenylist.IsPathDenied(ctx.Request.Path.Value))
        {
            coordinator?.AuditRepRequest(method, auditTemplate, StatusCodes.Status403Forbidden);
            await AuthErrorResponse.WriteAsync(ctx, StatusCodes.Status403Forbidden, "SupportForbidden", "This action is not permitted in a support session.");
            return true;
        }

        if (coordinator is not null)
        {
            ctx.Response.OnCompleted(() =>
            {
                coordinator.AuditRepRequest(method, auditTemplate, ctx.Response.StatusCode);
                return System.Threading.Tasks.Task.CompletedTask;
            });
        }
        return false;
    }
}
