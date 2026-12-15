using System.Runtime.InteropServices;
using Nexus.Service.Auth;
using Nexus.Service.Models;
using Nexus.Service.Panel;

namespace Nexus.Service.Routes;

public static class PingRoutes
{
    internal static IResult FlashActive(HttpContext ctx, Nexus.Service.Devices.Firmware.FlashGate gate) =>
        Nexus.Service.Auth.AuthRequestPolicy.IsLoopbackRemote(ctx) && Nexus.Service.Auth.AuthRequestPolicy.IsLocalHostHeader(ctx)
            ? Results.Content(gate.IsFlashing ? "{\"active\":true}" : "{\"active\":false}", "application/json")
            : Results.NotFound();

    internal static IResult PendingUpdate(HttpContext ctx, IServiceProvider sp)
    {
        if (!Nexus.Service.Auth.AuthRequestPolicy.IsLoopbackRemote(ctx) || !Nexus.Service.Auth.AuthRequestPolicy.IsLocalHostHeader(ctx))
            return Results.NotFound();

        var status = sp.GetService<Nexus.Service.Update.UpdateService>()?.Status;
        if (status is not null
            && string.Equals(status.State, "installing", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(status.LatestVersion))
        {
            var encoded = System.Text.Json.JsonEncodedText.Encode(status.LatestVersion);
            return Results.Content($"{{\"active\":true,\"version\":\"{encoded}\"}}", "application/json");
        }

        return Results.Content("{\"active\":false}", "application/json");
    }

    public static void MapPingEndpoints(this WebApplication app)
    {
        var platform = RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "macos"
            : RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "windows"
            : "linux";

        // MachineName resolves through PanelPhonePairingService so a host-name
        // override set via /panel/host-name is reflected immediately on the
        // next ping (no service restart). Non-loopback callers receive only the
        // minimal liveness payload (service, initialized, platform); version and
        // machineName are omitted so unauthenticated LAN probes cannot fingerprint
        // the host. Authenticated paired phones read machineName from
        // GET /panel/phone/service-info.
        app.MapGet("/ping", (HttpContext ctx, PanelPhonePairingService pairing) =>
        {
            var isLoopback = AuthRequestPolicy.IsLoopbackRemote(ctx);
            var isSupport = SupportSessionContext.TryGetPrincipal(ctx, out _);
            return new PingResponse
            {
                Service = "nexus-service",
                Version = isLoopback || isSupport ? BuildInfo.Version : null,
                Initialized = true,
                Platform = platform,
                MachineName = isLoopback && !isSupport ? pairing.MachineName : null,
            };
        }).AllowPublic().SupportView();

        // Read by the installer before it stops the service: it carries no token, so
        // this is loopback-only and exposes a single boolean.
        app.MapGet("/service/flash-active", FlashActive).AllowPublic().SupportNever();

        // Read by WindowsLauncher after starting a stopped service so it can show
        // the updater splash without reading protected %ProgramData%\Nexus files.
        app.MapGet("/service/pending-update", PendingUpdate).AllowPublic().SupportNever();

        // Bare-bones health and config endpoints for the HYTE OEM Q-series
        // launcher (`com.companyname.thiccapp`). Its RN bootstrap polls
        // `/ready` and `/hardware/profile` over USB adb reverse (loopback); if
        // either returns non-2xx the launcher flips its WebView back to the idle
        // face. By serving stubs here on the nexus service we let the OEM's
        // WebView stay open and load our panel at `/panel/{deviceId}`.
        // Loopback-only: never reachable from the LAN.
        // Raw-JSON literals because the .NET 10 AOT JsonSerializer rejects
        // anonymous types at runtime - we'd otherwise hit 500s here.
        app.MapGet("/ready", (HttpContext ctx) =>
            Nexus.Service.Auth.AuthRequestPolicy.IsLoopbackRemote(ctx)
                ? Results.Content("{\"ready\":true}", "application/json")
                : Results.NotFound())
            .LocalhostOnly()
            .AllowPublic().SupportNever();
        app.MapGet("/hardware/profile", (HttpContext ctx) =>
            Nexus.Service.Auth.AuthRequestPolicy.IsLoopbackRemote(ctx)
                ? Results.Content(
                    "{\"offlineView\":\"default\",\"disableDisplayWithoutSata\":false,\"intervalDuration\":0,\"mediaFiles\":[],\"text\":\"\",\"preview\":false}",
                    "application/json")
                : Results.NotFound())
            .LocalhostOnly()
            .AllowPublic().SupportNever();
    }
}
