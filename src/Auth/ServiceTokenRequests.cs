using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Nexus.Service.Auth;

/// <summary>
/// Desktop-token check for mutating and sensitive endpoints that panel surfaces
/// must not reach (Bearer header only - query tokens are never accepted -
/// validated against the OS-verified desktop caller authority). Same loopback +
/// local-Host contract as the middleware's desktop lane: the token is never
/// honored from another machine, a relayed request (null remote), a DNS-rebound
/// browser page, or a Q-series panel token.
/// </summary>
public static class ServiceTokenRequests
{
    public static bool HasServiceToken(HttpContext ctx, TokenService tokens)
    {
        if (ctx.Items.TryGetValue(PathAuthMiddleware.DesktopCallerItem, out var isDesktop) && isDesktop is true)
            return true;

        if (!AuthRequestPolicy.IsLoopbackRemote(ctx) || !AuthRequestPolicy.IsLocalHostHeader(ctx))
            return false;

        var requestToken = AuthRequestPolicy.ExtractBearerToken(ctx);
        if (string.IsNullOrEmpty(requestToken))
            return false;

        var authority = ctx.RequestServices?.GetService<DesktopCallerAuthority>();
        if (authority is not null)
        {
            return authority.TryAuthenticate(ctx, requestToken, out _, out var scope)
                && scope == DesktopTokenScope.Desktop;
        }

        return tokens.Validate(requestToken);
    }
}
