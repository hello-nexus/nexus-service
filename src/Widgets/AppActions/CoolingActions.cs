using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Cooling;
using Nexus.Service.Lifecycle;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Nexus.Service.Sockets;
using static Nexus.Service.Widgets.AppActions.AppActionHelpers;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>
/// Host actions for cooling. Each write runs the code the Cooling page's route and the Stream Deck
/// fan actions run: profiles through <see cref="FanProfiles.Apply"/>, saved presets through
/// <see cref="CoolingPresets.Activate"/>, and a manual speed or release through
/// <see cref="FanSpeedWrites"/>. An app therefore gets no separate path past the safety Nexus
/// enforces: the duty clamp and each provider's pump and fan minimums apply at the write, and the
/// thermal guard reads the stored manual intent on every curve engine tick and raises it.
/// </summary>
public static class CoolingActions
{
    private const string CoolingDisabled = "cooling disabled";

    public static void RegisterAll(AppActionRegistry registry)
    {
        registry.Register("cooling.state", (services, _, _) =>
        {
            var f = services.GetRequiredService<IFanControlProvider>();
            var dto = new AppCoolingStateDto
            {
                Channels = new List<FanChannel>(f.GetFanChannels()),
                Sources = new List<TemperatureSource>(f.GetTemperatureSources()),
            };
            return Task.FromResult<JsonElement?>(ToElement(dto, AppJsonContext.Default.AppCoolingStateDto));
        });

        registry.Register("cooling.profiles", (services, _, _) =>
        {
            var dto = new AppCoolingProfilesDto
            {
                Profiles = FanProfiles.GetBuiltInProfiles().Select(p => new AppFanProfileDto { Name = p.Name, Description = p.Description }).ToList(),
                Active = services.GetRequiredService<IConfigStore>().Load().Cooling.ActivePreset,
            };
            return Task.FromResult<JsonElement?>(ToElement(dto, AppJsonContext.Default.AppCoolingProfilesDto));
        });

        registry.Register("cooling.applyProfile", (services, args, _) =>
        {
            var name = Str(args, "name");
            if (string.IsNullOrWhiteSpace(name))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "missing name"));
            }
            if (CoolingOff(services))
            {
                return Task.FromResult<JsonElement?>(Ack(false, CoolingDisabled));
            }
            var requested = FanProfiles.ResolveBuiltInName(name);
            if (requested is null)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "unknown profile"));
            }
            // The Stream Deck fanProfile action and POST /cooling/profile/{name} run this same call.
            var applied = FanProfiles.Apply(requested, services.GetRequiredService<IFanControlProvider>(), services.GetRequiredService<IConfigStore>());
            BroadcastCooling(services);
            return Task.FromResult<JsonElement?>(Ack(true, applied: applied));
        });

        registry.Register("cooling.presets", (services, _, _) =>
        {
            var cooling = services.GetRequiredService<IConfigStore>().Load().Cooling;
            var dto = new AppCoolingPresetsDto
            {
                Presets = cooling.Presets.Select(p => new AppCoolingPresetDto { Id = p.Id, Name = p.Name, Mode = p.Mode }).ToList(),
                ActiveId = cooling.ActivePresetId,
            };
            return Task.FromResult<JsonElement?>(ToElement(dto, AppJsonContext.Default.AppCoolingPresetsDto));
        });

        registry.Register("cooling.applyPreset", (services, args, _) =>
        {
            var id = Str(args, "id");
            if (string.IsNullOrEmpty(id))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "missing id"));
            }
            if (CoolingOff(services))
            {
                return Task.FromResult<JsonElement?>(Ack(false, CoolingDisabled));
            }
            // The Stream Deck coolingPreset action and POST /cooling/presets/{id}/activate run this same call.
            if (!CoolingPresets.Activate(id!, services.GetRequiredService<IConfigStore>(), services.GetRequiredService<IFanControlProvider>()))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "unknown preset"));
            }
            BroadcastCooling(services);
            return Task.FromResult<JsonElement?>(Ack(true, applied: id));
        });

        registry.Register("cooling.setFanSpeed", (services, args, _) =>
        {
            var channel = Str(args, "channel");
            if (string.IsNullOrEmpty(channel))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "missing channel"));
            }
            if (Num(args, "percent") is not { } percent || !double.IsFinite(percent) || percent < 0 || percent > 100)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "percent must be a number from 0 to 100"));
            }
            if (CoolingOff(services))
            {
                return Task.FromResult<JsonElement?>(Ack(false, CoolingDisabled));
            }
            var fans = services.GetRequiredService<IFanControlProvider>();
            var target = fans.GetFanChannels().FirstOrDefault(c => c.Id == channel);
            if (target is null)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "unknown fan channel"));
            }
            // A telemetry-only channel (the Cooling page shows no speed control for it) takes no write.
            if (target.ReadOnly)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "this channel is read-only"));
            }
            var asked = (int)Math.Round(percent);
            var written = FanSpeedWrites.SetManual(channel!, asked, fans, services.GetRequiredService<IConfigStore>(), services.GetService<CurveEngine>());
            if (written.Mode != FanModes.Manual)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "this fan is not under Nexus control"));
            }
            BroadcastCooling(services);
            var dto = new AppFanWriteDto
            {
                Ok = true,
                Channel = written.ChannelId,
                Percent = written.Speed,
                Mode = written.Mode,
                // The device and the thermal guard have the last word, so the speed that landed is reported, not echoed.
                Message = written.Speed == asked ? null : "the device holds this fan at its own minimum",
            };
            return Task.FromResult<JsonElement?>(ToElement(dto, AppJsonContext.Default.AppFanWriteDto));
        });

        registry.Register("cooling.releaseFan", (services, args, _) =>
        {
            var channel = Str(args, "channel");
            if (string.IsNullOrEmpty(channel))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "missing channel"));
            }
            if (CoolingOff(services))
            {
                return Task.FromResult<JsonElement?>(Ack(false, CoolingDisabled));
            }
            var fans = services.GetRequiredService<IFanControlProvider>();
            if (!fans.GetFanChannels().Any(c => c.Id == channel))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "unknown fan channel"));
            }
            FanSpeedWrites.ReleaseToAuto(channel!, fans, services.GetRequiredService<IConfigStore>(), services.GetService<CurveEngine>());
            BroadcastCooling(services);
            return Task.FromResult<JsonElement?>(Ack(true, applied: channel));
        });
    }

    private static bool CoolingOff(IServiceProvider services) =>
        services.GetService<FeatureGates>() is { } gates && !gates.Cooling;

    private static void BroadcastCooling(IServiceProvider services)
    {
        if (services.GetService<MultiplexHub>() is { } hub)
        {
            PanelTopics.BroadcastCooling(hub);
        }
    }

    public static IReadOnlyList<string> AllActions => new[]
    {
        "cooling.state", "cooling.profiles", "cooling.applyProfile", "cooling.presets", "cooling.applyPreset",
        "cooling.setFanSpeed", "cooling.releaseFan",
    };
}
