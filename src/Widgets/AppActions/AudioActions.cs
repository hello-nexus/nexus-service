using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Activity;
using Nexus.Service.Audio;
using Nexus.Service.Models.Activity;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Serialization;
using static Nexus.Service.Widgets.AppActions.AppActionHelpers;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>
/// Host actions for audio: the default speaker and microphone level and mute (the providers the /system/volume
/// and /system/mic routes call), the per-app mixer and the default output and input devices (the
/// <see cref="AudioMixerService"/> the /system/audio/mixer and /system/audio/default-* routes call).
/// </summary>
public static class AudioActions
{
    public static void RegisterAll(AppActionRegistry registry)
    {
        registry.Register("audio.volume", (services, _, _) =>
            Task.FromResult<JsonElement?>(State(services.GetRequiredService<IVolumeProvider>().GetState())), AppActionTier.Phone);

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
        }, AppActionTier.Phone);

        registry.Register("audio.mic", (services, _, _) =>
            Task.FromResult<JsonElement?>(State(services.GetRequiredService<IVolumeProvider>().GetCaptureState())), AppActionTier.Phone);

        registry.Register("audio.setMicMute", (services, args, _) =>
        {
            if (Bool(args, "muted") is not { } muted)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "muted must be true or false"));
            }
            var vol = services.GetRequiredService<IVolumeProvider>();
            vol.SetCaptureMuted(muted);
            return Task.FromResult<JsonElement?>(State(vol.GetCaptureState()));
        }, AppActionTier.Phone);

        registry.Register("audio.mixer", (services, _, _) =>
        {
            var state = services.GetRequiredService<AudioMixerService>().GetState();
            var dto = new AppAudioMixerDto
            {
                Supported = state.Supported,
                Sessions = state.Sessions.Select(x => new AppAudioSessionDto { Id = x.Id, Name = x.Name, Volume = x.Volume, Muted = x.Muted, Active = x.Active }).ToList(),
            };
            return Task.FromResult<JsonElement?>(ToElement(dto, AppJsonContext.Default.AppAudioMixerDto));
        }, AppActionTier.Phone);

        registry.Register("audio.setAppVolume", (services, args, _) =>
        {
            var id = Str(args, "id");
            if (string.IsNullOrEmpty(id))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "missing id"));
            }
            if (Num(args, "volume") is not { } volume || !double.IsFinite(volume) || volume < 0 || volume > 1)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "volume must be 0..1"));
            }
            var mixer = services.GetRequiredService<AudioMixerService>();
            if (!HasSession(mixer, id!))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "unknown app"));
            }
            mixer.SetVolume(id!, volume, commit: true, "app-action");
            return Task.FromResult<JsonElement?>(Ack(true, applied: id));
        }, AppActionTier.Phone);

        registry.Register("audio.setAppMute", (services, args, _) =>
        {
            var id = Str(args, "id");
            if (string.IsNullOrEmpty(id))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "missing id"));
            }
            if (Bool(args, "muted") is not { } muted)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "muted must be true or false"));
            }
            var mixer = services.GetRequiredService<AudioMixerService>();
            if (!HasSession(mixer, id!))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "unknown app"));
            }
            mixer.SetMuted(id!, muted, "app-action");
            return Task.FromResult<JsonElement?>(Ack(true, applied: id));
        }, AppActionTier.Phone);

        registry.Register("audio.devices", (services, _, _) =>
        {
            var list = services.GetRequiredService<AudioMixerService>().ListDevices();
            var dto = new AppAudioDevicesDto
            {
                Outputs = list.Outputs.Select(Device).ToList(),
                Inputs = list.Inputs.Select(Device).ToList(),
            };
            return Task.FromResult<JsonElement?>(ToElement(dto, AppJsonContext.Default.AppAudioDevicesDto));
        }, AppActionTier.Phone);

        registry.Register("audio.setDefaultOutput", (services, args, _) => Task.FromResult<JsonElement?>(SetDefault(services, args, output: true)), AppActionTier.Phone);
        registry.Register("audio.setDefaultInput", (services, args, _) => Task.FromResult<JsonElement?>(SetDefault(services, args, output: false)), AppActionTier.Phone);
    }

    private static AppAudioDeviceDto Device(AudioDevice d) => new() { Id = d.Id, Name = d.Name, IsDefault = d.IsDefault };

    private static bool HasSession(AudioMixerService mixer, string id) =>
        mixer.GetState().Sessions.Any(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Only an endpoint the device list names is accepted, so an app cannot hand the provider an arbitrary string.</summary>
    private static JsonElement SetDefault(IServiceProvider services, Dictionary<string, JsonElement>? args, bool output)
    {
        var id = Str(args, "id");
        if (string.IsNullOrEmpty(id))
        {
            return Ack(false, "missing id");
        }
        var mixer = services.GetRequiredService<AudioMixerService>();
        var list = mixer.ListDevices();
        var known = (output ? list.Outputs : list.Inputs).Any(d => string.Equals(d.Id, id, StringComparison.Ordinal));
        if (!known)
        {
            return Ack(false, output ? "unknown output device" : "unknown input device");
        }
        return mixer.SetDefaultDevice(output, id!)
            ? Ack(true, applied: id)
            : Ack(false, output ? "failed to set output device" : "failed to set input device");
    }

    private static JsonElement State(VolumeState state)
    {
        var json = JsonSerializer.Serialize(state, AppJsonContext.Default.VolumeState);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    public static IReadOnlyList<string> AllActions => new[]
    {
        "audio.volume", "audio.setMute", "audio.mic", "audio.setMicMute", "audio.mixer", "audio.setAppVolume",
        "audio.setAppMute", "audio.devices", "audio.setDefaultOutput", "audio.setDefaultInput",
    };
}
