using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Models.Obs;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Obs;
using Nexus.Service.Serialization;
using static Nexus.Service.Widgets.AppActions.AppActionHelpers;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>
/// Host actions for OBS. Each is the provider call behind its <c>/api/obs/*</c> route (status, recording and streaming
/// toggles, scene), so the connection, password and port are the ones the user set up in Nexus. OBS being closed or
/// refusing the password comes back as <c>connected: false</c> with a reason, never as an exception.
/// </summary>
public static class ObsActions
{
    private const int MaxSceneNameChars = 256;

    public static void RegisterAll(AppActionRegistry registry)
    {
        registry.Register("obs.status", async (services, _, ct) =>
            ToElement(Project(await services.GetRequiredService<IObsProvider>().GetStatusAsync(ct)), AppJsonContext.Default.AppObsStatusDto), AppActionTier.Phone);

        registry.Register("obs.toggleRecording", async (services, _, ct) =>
            Write(await services.GetRequiredService<IObsProvider>().ToggleRecordingAsync(ct)), AppActionTier.Phone);

        registry.Register("obs.toggleStreaming", async (services, _, ct) =>
            Write(await services.GetRequiredService<IObsProvider>().ToggleStreamingAsync(ct)), AppActionTier.Phone);

        registry.Register("obs.setScene", async (services, args, ct) =>
        {
            var name = Str(args, "name")?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                return Write(false, "missing name", null);
            }
            if (name.Length > MaxSceneNameChars)
            {
                return Write(false, $"name must be at most {MaxSceneNameChars} characters", null);
            }
            var obs = services.GetRequiredService<IObsProvider>();
            // OBS answers an unknown scene with an error that drops the connection, so the list is checked first.
            var status = await obs.GetStatusAsync(ct);
            if (!status.Connected)
            {
                return Write(status);
            }
            if (!status.Scenes.Any(s => string.Equals(s.Name, name, StringComparison.Ordinal)))
            {
                return Write(false, "unknown scene", Project(status));
            }
            return Write(await obs.SetSceneAsync(name, ct));
        }, AppActionTier.Phone);
    }

    private static AppObsStatusDto Project(ObsStatusResponse r) => new()
    {
        Connected = r.Connected,
        Reason = string.IsNullOrEmpty(r.Reason) ? null : r.Reason,
        ActiveScene = string.IsNullOrEmpty(r.ActiveScene) ? null : r.ActiveScene,
        Scenes = r.Scenes.Select(s => s.Name).ToList(),
        Recording = r.Recording,
        Streaming = r.Streaming,
    };

    private static JsonElement Write(ObsStatusResponse r) => r.Connected
        ? Write(true, null, Project(r))
        : Write(false, Describe(r), Project(r));

    private static JsonElement Write(bool ok, string? message, AppObsStatusDto? status)
        => ToElement(new AppObsWriteDto { Ok = ok, Message = message, Status = status }, AppJsonContext.Default.AppObsWriteDto);

    /// <summary>What a down connection means to the user, by the reason the provider classified it under.</summary>
    private static string Describe(ObsStatusResponse r) => r.Reason switch
    {
        "offline" => "OBS is not running, or its WebSocket server is turned off",
        "auth" => "OBS needs its WebSocket password, set in Nexus's OBS settings",
        _ => string.IsNullOrEmpty(r.Msg) ? "OBS is not reachable" : r.Msg,
    };

    public static IReadOnlyList<string> AllActions => new[] { "obs.status", "obs.toggleRecording", "obs.toggleStreaming", "obs.setScene" };
}
