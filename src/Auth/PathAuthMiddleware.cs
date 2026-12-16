using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Relay;
using Nexus.Service.Routes;

namespace Nexus.Service.Auth;

// Path-based auth gate. Runs after UseRouting so we can read
// LocalhostOnlyAccess metadata off the matched endpoint, but in front of
// the route handler so a 401/403 short-circuits any state mutation.
//
// Auth order, top to bottom:
//   1. OPTIONS preflight - always passes.
//   2. Localhost-only routes (LocalhostOnlyAccess metadata) - 404 from LAN.
//   3. Query-token Sec-Fetch-Dest check on GET/HEAD.
//   4. Public endpoints (explicit AllowPublicAccess metadata on the matched
//      endpoint, plus unmatched RFC 8615 /.well-known/ static discovery files).
//   5. SPA shell fallback for unmatched top-level GET navigations.
//   6. Trusted in-process relay dispatch.
//   7. Bearer / query token - desktop session (loopback remote AND a local
//      Host header, so a DNS-rebound browser page cannot use it).
//   8. Phone session cookie / token - paired phone session, gated by the
//      Pair Remote killswitch.
//
// Static files under wwwroot are served by UseStaticFiles before this middleware
// runs; there is no file-extension suffix bypass here.
internal static class PathAuthMiddleware
{
    /// <summary>HttpContext.Items key carrying the authenticated phone-session id.</summary>
    public const string PhoneSessionIdItem = "PhoneSessionId";

    /// <summary>Set to true only for a request authenticated by the loopback desktop token; absent for relayed and panel or phone sessions.</summary>
    public const string DesktopCallerItem = "DesktopCaller";

    /// <summary>HttpContext.Items key carrying the OS-verified <see cref="LoopbackPeerInfo"/> for a desktop caller.</summary>
    public const string DesktopCallerIdentityItem = "DesktopCallerIdentity";

    /// <summary>Returns the OS-verified desktop caller identity attached by auth middleware, or null.</summary>
    public static LoopbackPeerInfo? GetDesktopCaller(HttpContext ctx)
        => ctx.Items.TryGetValue(DesktopCallerIdentityItem, out var raw) ? raw as LoopbackPeerInfo : null;

    internal static bool IsPublicEndpoint(HttpContext ctx, string path)
    {
        if (ctx.GetEndpoint()?.Metadata.GetMetadata<AllowPublicAccess>() is { } publicAccess)
        {
            if (publicAccess.RequireLoopbackOrHttps
                && !AuthRequestPolicy.IsLoopbackRemote(ctx)
                && !ctx.Request.IsHttps)
            {
                return false;
            }
            return true;
        }

        // RFC 8615 well-known URIs (apple-app-site-association, assetlinks.json,
        // etc.) are public discovery documents by definition. They ship in the
        // SPA bundle's wwwroot and must be fetchable without a token so iOS /
        // Android Universal-Link verification can read them un-authenticated.
        // Only unmatched requests qualify; a mapped API route never rides this.
        if (ctx.GetEndpoint() is null
            && HttpMethods.IsGet(ctx.Request.Method)
            && path.StartsWith("/.well-known/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// True only for a request injected in-process by <see cref="RelayHttpDispatcher"/>:
    /// the trusted-dispatch items key must hold the dispatcher's private sentinel
    /// (reference identity, not just any value) AND a non-empty phone-session id.
    /// Both items live in server-side per-request state a network caller can't
    /// populate, and the sentinel is unreachable outside the relay assembly, so
    /// this can never be satisfied by an external request.
    /// </summary>
    internal static bool IsTrustedRelayDispatch(HttpContext ctx, out string sessionId)
    {
        sessionId = string.Empty;
        if (SupportSessionContext.IsSupportDispatch(ctx))
            return false;
        if (!ctx.Items.TryGetValue(RelayHttpDispatcher.TrustedRelayDispatchKey, out var marker)
            || !ReferenceEquals(marker, RelayHttpDispatcher.TrustedMarker))
        {
            return false;
        }
        if (ctx.Items.TryGetValue("PhoneSessionId", out var raw) && raw is string id && !string.IsNullOrEmpty(id))
        {
            sessionId = id;
            return true;
        }
        return false;
    }

    private static bool IsReadMethod(string method)
        => HttpMethods.IsGet(method) || HttpMethods.IsHead(method);

    public static IApplicationBuilder UseNexusPathAuth(this IApplicationBuilder app) =>
        app.Use(async (ctx, next) =>
        {
            // Support-session auth lane: evaluated BEFORE OPTIONS and all other lanes,
            // and never falls through to public, SPA fallback, relay, desktop, or phone lanes.
            if (SupportSessionContext.IsSupportDispatch(ctx))
            {
                if (!SupportSessionContext.TryGetPrincipal(ctx, out var supportPrincipal)
                    || supportPrincipal is null)
                {
                    await AuthErrorResponse.WriteAsync(ctx, StatusCodes.Status403Forbidden, "SupportForbidden", "Invalid support session principal.");
                    return;
                }

                var supportState = ctx.RequestServices.GetService<ISupportSessionState>()
                    ?? InactiveSupportSessionState.Instance;
                var authResult = SupportAuthPolicy.Evaluate(ctx, supportPrincipal, supportState);
                if (authResult.Decision != SupportAuthDecision.Allow)
                {
                    var (status, code, message) = authResult.Decision switch
                    {
                        SupportAuthDecision.DenySessionInactive =>
                            (StatusCodes.Status403Forbidden, "SupportSessionInactive", "No active support session."),
                        _ =>
                            (StatusCodes.Status403Forbidden, "SupportForbidden", "This route is not permitted in a support session."),
                    };
                    await AuthErrorResponse.WriteAsync(ctx, status, code, message);
                    return;
                }

                if (authResult.RequestCancellationToken.CanBeCanceled)
                {
                    var originalAborted = ctx.RequestAborted;
                    using var linkedCts = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(
                        originalAborted,
                        authResult.RequestCancellationToken);
                    ctx.RequestAborted = linkedCts.Token;
                    try
                    {
                        await next(ctx);
                    }
                    finally
                    {
                        ctx.RequestAborted = originalAborted;
                    }
                }
                else
                {
                    await next(ctx);
                }
                return;
            }

            if (string.Equals(ctx.Request.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                await next(ctx);
                return;
            }

            // Co-browse: the customer's page marks requests it issues while replaying rep input;
            // those obey the remote-assist denylist like a tunneled rep request.
            if (ctx.Request.Headers.ContainsKey("X-Nexus-Assist-Rep")
                && RemoteAssistDenylist.IsRouteDenied((ctx.GetEndpoint() as Microsoft.AspNetCore.Routing.RouteEndpoint)?.RoutePattern.RawText))
            {
                await AuthErrorResponse.WriteAsync(ctx, StatusCodes.Status403Forbidden, "SupportForbidden", "This route is not permitted in a support session.");
                return;
            }

            var path = ctx.Request.Path.Value ?? string.Empty;

            // Localhost-only routes (service control: stop, startup-mode,
            // Q-series OEM /ready + /hardware/profile) get 404 from any
            // non-loopback caller before public-path or token checks, so the
            // route's existence is never leaked to LAN scanners.
            if (ctx.GetEndpoint()?.Metadata.GetMetadata<LocalhostOnlyAccess>() is not null)
            {
                var remote = ctx.Connection.RemoteIpAddress;
                if (remote is null || !IPAddress.IsLoopback(remote))
                {
                    ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
            }

            if (IsReadMethod(ctx.Request.Method)
                && AuthRequestPolicy.HasQueryToken(ctx)
                && !AuthRequestPolicy.IsAllowedQueryTokenFetchDest(ctx))
            {
                await AuthErrorResponse.WriteAsync(ctx, 403, "InvalidFetchDest", "Token-bearing request rejected for this destination.");
                return;
            }

            if (IsPublicEndpoint(ctx, path))
            {
                await next(ctx);
                return;
            }

            // SPA shell fallback - unmatched top-level browser navigation.
            // GET-only is important: Sec-Fetch-Site: none also fires on POSTs
            // from the address bar (curl with no Origin), but a POST to a
            // state-changing endpoint must never ride the auth-bypass lane.
            if (AuthRequestPolicy.IsSpaShellFallbackAllowed(ctx))
            {
                // The desktop dashboard shell is loopback-only. Off-loopback,
                // serve the SPA shell solely for the phone-panel / pairing
                // surfaces; every other navigation 404s so the dashboard UI is
                // never reachable from the LAN or relay.
                if (!AuthRequestPolicy.IsShellReachable(ctx))
                {
                    ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                await next(ctx);
                return;
            }

            var panelPairing = ctx.RequestServices.GetRequiredService<Nexus.Service.Panel.PanelPhonePairingService>();

            // Trusted in-process relay dispatch. A REST-over-relay tunnel request
            // (RelayHttpDispatcher) arrives already authenticated end-to-end: only
            // a holder of the session token can derive rid_http + the AEAD key, so
            // it is authorized AS its phone session WITHOUT re-presenting a bearer.
            // The decision rides on HttpContext.Items, which the server creates
            // fresh per request and never fills from headers/body/query, so a
            // network caller can't set it; the value is identity-checked against a
            // private sentinel unreachable outside the relay assembly. The
            // remote-control killswitch still applies (OFF means OFF, even over
            // the relay), and so does the AllowPanel tier: a relayed phone is a
            // phone session and reaches exactly what a LAN phone session reaches.
            // The dispatcher already enforced the path allowlist.
            if (IsTrustedRelayDispatch(ctx, out var relaySessionId))
            {
                if (!panelPairing.GetRemoteControlEnabled())
                {
                    await AuthErrorResponse.WriteAsync(ctx, 403, "RemoteDisabled", "Remote control is currently disabled.");
                    return;
                }
                if (!AuthRequestPolicy.IsPanelSessionAllowed(ctx))
                {
                    await AuthErrorResponse.WriteAsync(ctx, 403, "Forbidden", "This action requires the desktop app.");
                    return;
                }
                if (ctx.GetEndpoint()?.Metadata.GetMetadata<RequirePhonePermission>() is { } relayPerm
                    && !panelPairing.HasSessionPermission(relaySessionId, relayPerm.Permission))
                {
                    await AuthErrorResponse.WriteAsync(ctx, 403, "PermissionDenied", "This device does not have permission for this action.");
                    return;
                }
                ctx.Items["PhoneSessionId"] = relaySessionId;
                await next(ctx);
                return;
            }

            var tokens = ctx.RequestServices.GetRequiredService<TokenService>();
            var requestToken = AuthRequestPolicy.ExtractRequestToken(ctx);
            var authority = ctx.RequestServices.GetService<DesktopCallerAuthority>();
            var requiresAdmin = ctx.GetEndpoint()?.Metadata.GetMetadata<RequireAdminAccess>() is not null;

            if (authority is not null)
            {
                if (authority.TryAuthenticate(ctx, requestToken, out var desktopCaller, out var scope, out var canControlMachine)
                    && desktopCaller is not null)
                {
                    if (scope == DesktopTokenScope.PanelOnly)
                    {
                        if (requiresAdmin || !AuthRequestPolicy.IsPanelSessionAllowed(ctx))
                        {
                            await AuthErrorResponse.WriteAsync(ctx, 403, "Forbidden", "This action requires the desktop app.");
                            return;
                        }
                        await next(ctx);
                        return;
                    }

                    if (requiresAdmin && !canControlMachine)
                    {
                        await AuthErrorResponse.WriteAsync(ctx, 403, "Forbidden", "This action requires the interactive console user's desktop app.");
                        return;
                    }

                    ctx.Items[DesktopCallerItem] = true;
                    ctx.Items[DesktopCallerIdentityItem] = desktopCaller;
                    await next(ctx);
                    return;
                }
            }
            else if (AuthRequestPolicy.IsLoopbackRemote(ctx)
                && AuthRequestPolicy.IsLocalHostHeader(ctx)
                && tokens.Validate(requestToken))
            {
                // Minimal test hosts that omit DesktopCallerAuthority from DI.
                if (requiresAdmin)
                {
                    await AuthErrorResponse.WriteAsync(ctx, 403, "AdminRequired", "This action requires an administrator.");
                    return;
                }
                ctx.Items[DesktopCallerItem] = true;
                await next(ctx);
                return;
            }

            var cookieToken = ctx.Request.Cookies[Nexus.Service.Panel.PanelPhonePairingService.SessionCookieName];
            var hasPanelSession =
                panelPairing.TryValidateSessionToken(requestToken, ctx, out var sessionId)
                || (!string.Equals(requestToken, cookieToken, StringComparison.Ordinal)
                    && panelPairing.TryValidateSessionToken(cookieToken, ctx, out sessionId));

            if (!hasPanelSession)
            {
                await AuthErrorResponse.WriteAsync(ctx, 401, "Unauthorized", "This panel is not paired with the Nexus service.");
                return;
            }

            // Pair Remote killswitch. When OFF, phone-session-authed requests
            // are rejected even though the session is otherwise valid. The
            // matching WS sockets have already been closed by
            // SetRemoteControlEnabledAsync; this guards new HTTP / WS upgrades.
            if (!panelPairing.GetRemoteControlEnabled())
            {
                await AuthErrorResponse.WriteAsync(ctx, 403, "RemoteDisabled", "Remote control is currently disabled.");
                return;
            }
            if (AuthRequestPolicy.RejectsInsecureCsrf(ctx))
            {
                await AuthErrorResponse.WriteAsync(ctx, 403, "CSRF", "Cross-site request blocked.");
                return;
            }
            if (!AuthRequestPolicy.IsPanelSessionAllowed(ctx))
            {
                await AuthErrorResponse.WriteAsync(ctx, 403, "Forbidden", "This action requires the desktop app.");
                return;
            }
            if (ctx.GetEndpoint()?.Metadata.GetMetadata<RequirePhonePermission>() is { } phonePerm
                && !panelPairing.HasSessionPermission(sessionId, phonePerm.Permission))
            {
                await AuthErrorResponse.WriteAsync(ctx, 403, "PermissionDenied", "This device does not have permission for this action.");
                return;
            }

            // Tag the request so the /ws upgrade can register the resulting
            // socket with MultiplexHub under this phone-session id - that's
            // how KickPhoneSessionsAsync / KickAllPhoneAsync find the right
            // sockets to close.
            if (!string.IsNullOrEmpty(sessionId))
                ctx.Items[PhoneSessionIdItem] = sessionId;
            await next(ctx);
        });
}
