using System.Net;
using Nexus.Service.Auth;
using Nexus.Service.Models;
using Nexus.Service.Serialization;

namespace Nexus.Service.Routes;

public static class AuthRoutes
{
    public static void MapAuthEndpoints(this WebApplication app)
    {
        app.MapGet("/pair", (HttpContext ctx, DesktopCallerAuthority authority) =>
        {
            // Defense in depth: reject module-import destinations (e.g.
            // `import("/pair", { with: { type: "json" } })` sends Sec-Fetch-Dest: json).
            if (!AuthRequestPolicy.IsAllowedPairFetchDest(ctx))
            {
                return Results.Json(
                    new ApiResponse { Error = true, Msg = "Pairing request rejected for this fetch destination." },
                    AppJsonContext.Default.ApiResponse,
                    statusCode: 403);
            }

            // Loopback + local Host + OS-verified interactive caller identity.
            // Never hands out the static settings.json token to arbitrary loopback
            // processes; mints a caller-bound token scoped to the verified user/session.
            if (!authority.TryPair(ctx, out var token, out var error) || string.IsNullOrEmpty(token))
            {
                return Results.Json(
                    new ApiResponse { Error = true, Msg = error },
                    AppJsonContext.Default.ApiResponse,
                    statusCode: 403);
            }

            return Results.Ok(new PairResponse(token));
        }).AllowPublic().SupportNever();
    }
}
