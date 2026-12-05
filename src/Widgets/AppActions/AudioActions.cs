using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Activity;
using Nexus.Service.Models.Activity;
using Nexus.Service.Serialization;
using static Nexus.Service.Widgets.AppActions.AppActionHelpers;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>Host actions for the default speaker and microphone: level and mute reads, and mute writes. Each calls the provider the /system/volume and /system/mic routes call.</summary>
public static class AudioActions
{
    public static void RegisterAll(AppActionRegistry registry)
    {
        registry.Register("audio.volume", (services, _, _) =>
            Task.FromResult<JsonElement?>(State(services.GetRequiredService<IVolumeProvider>().GetState())));

        registry.Register("audio.setMute", (services, args, _) =>
        {
            if (Bool(args, "muted") is not { } muted)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "muted must be true or false"));
            }
            var vol = services.GetRequiredService<IVolumeProvider>();
            vol.SetMuted(muted);
            BroadcastVolume(services);
            return Task.FromResult<JsonElement?>(State(vol.GetState()));
        });

        registry.Register("audio.mic", (services, _, _) =>
            Task.FromResult<JsonElement?>(State(services.GetRequiredService<IVolumeProvider>().GetCaptureState())));

        registry.Register("audio.setMicMute", (services, args, _) =>
        {
            if (Bool(args, "muted") is not { } muted)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "muted must be true or false"));
            }
            var vol = services.GetRequiredService<IVolumeProvider>();
            vol.SetCaptureMuted(muted);
            return Task.FromResult<JsonElement?>(State(vol.GetCaptureState()));
        });
    }

    private static JsonElement State(VolumeState state)
    {
        var json = JsonSerializer.Serialize(state, AppJsonContext.Default.VolumeState);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    public static IReadOnlyList<string> AllActions => new[] { "audio.volume", "audio.setMute", "audio.mic", "audio.setMicMute" };
}
