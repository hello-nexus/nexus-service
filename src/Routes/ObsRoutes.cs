using Nexus.Service.Auth;
using Nexus.Service.Models;
using Nexus.Service.Models.Obs;
using Nexus.Service.Obs;

namespace Nexus.Service.Routes;

public static class ObsRoutes
{
    public static void MapObsEndpoints(this WebApplication app)
    {
        app.MapGet("/api/obs/config", (IObsProvider obs) => obs.GetConfig()).AllowPanel().SupportNever();

        app.MapPost("/api/obs/config", (ObsConfigBody body, IObsProvider obs) =>
        {
            obs.SetConfig(body);
            return ApiResponse.Ok();
        }).AllowPanel().SupportNever();

        app.MapGet("/api/obs/status", async (IObsProvider obs, CancellationToken ct) =>
            await obs.GetStatusAsync(ct)).AllowPanel().SupportNever();

        app.MapPost("/api/obs/connect", async (IObsProvider obs, CancellationToken ct) =>
            await obs.GetStatusAsync(ct)).AllowPanel().SupportNever();

        app.MapPost("/api/obs/recording/toggle", async (IObsProvider obs, CancellationToken ct) =>
            await obs.ToggleRecordingAsync(ct)).AllowPanel().SupportNever();

        app.MapPost("/api/obs/streaming/toggle", async (IObsProvider obs, CancellationToken ct) =>
            await obs.ToggleStreamingAsync(ct)).AllowPanel().SupportNever();

        app.MapPost("/api/obs/scene", async (ObsSetSceneBody body, IObsProvider obs, CancellationToken ct) =>
            await obs.SetSceneAsync(body.SceneName, ct)).AllowPanel().SupportNever();

        app.MapPost("/api/obs/launch", (IObsProvider obs) => obs.Launch()).AllowPanel().SupportNever();
    }
}
