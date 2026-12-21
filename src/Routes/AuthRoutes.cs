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
            if (!authority.TryPair(ctx, out var token, out var error, out var unverifiedClient) || string.IsNullOrEmpty(token))
            {
                if (unverifiedClient)
                {
                    return Results.Json(
                        new PairUnsupportedClientResponse { Error = true, Msg = error, SupportedBrowsers = SupportedBrowserNames() },
                        AppJsonContext.Default.PairUnsupportedClientResponse,
                        statusCode: 403);
                }
                return Results.Json(
                    new ApiResponse { Error = true, Msg = error },
                    AppJsonContext.Default.ApiResponse,
                    statusCode: 403);
            }

            return Results.Ok(new PairResponse(token));
        }).AllowPublic();
    }

    private static string[] SupportedBrowserNames() =>
        OperatingSystem.IsWindows() ? Nexus.Service.Platform.DesktopBrowserCatalog.WindowsSupportedBrowserNames
        : OperatingSystem.IsMacOS() ? Nexus.Service.Platform.DesktopBrowserCatalog.MacSupportedBrowserNames
        : Nexus.Service.Platform.DesktopBrowserCatalog.LinuxSupportedBrowserNames;
}
