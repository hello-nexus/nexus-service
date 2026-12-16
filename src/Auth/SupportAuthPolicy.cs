using System;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Nexus.Service.Auth;

public enum SupportAuthDecision
{
    Allow,
    DenySessionInactive,
    DenyAdminOrLocalhost,
    DenyDenylisted,
}

/// <summary>The single check every tunneled request passes: active session, no admin or localhost route, not denylisted.</summary>
public static class SupportAuthPolicy
{
    public static SupportAuthorizationResult Evaluate(
        HttpContext ctx,
        SupportSessionPrincipal principal,
        ISupportSessionState sessionState)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(sessionState);

        var active = sessionState.TryAuthorize(principal.SessionId);
        if (active.Decision != SupportAuthDecision.Allow)
            return active;

        var endpoint = ctx.GetEndpoint();
        var template = (endpoint as RouteEndpoint)?.RoutePattern.RawText;
        if (endpoint is null || RemoteAssistDenylist.IsRouteDenied(template))
            return new(SupportAuthDecision.DenyDenylisted, CancellationToken.None);

        if (endpoint.Metadata.GetMetadata<RequireAdminAccess>() is not null
            || (endpoint.Metadata.GetMetadata<LocalhostOnlyAccess>() is not null
                && !RemoteAssistDenylist.IsLocalhostOnlyExempt(template)))
        {
            return new(SupportAuthDecision.DenyAdminOrLocalhost, CancellationToken.None);
        }

        return active;
    }
}
