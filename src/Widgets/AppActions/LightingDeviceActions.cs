using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Devices;
using Nexus.Service.Lifecycle;
using Nexus.Service.Models.Devices;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;
using Nexus.Service.Serialization;
using static Nexus.Service.Widgets.AppActions.AppActionHelpers;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>
/// Host actions for the Lighting page's per-device cards: the list is <c>GET /devices/lighting-devices/all</c>
/// (renames included), power is <c>POST /devices/lighting-devices/power</c> and brightness is
/// <c>POST /devices/lighting-devices/brightness</c>, the same provider calls the page and the MCP lighting tools make.
/// Apps never see a hardware id: each card carries an opaque id from <see cref="AppDeviceIds"/>.
/// </summary>
public static class LightingDeviceActions
{
    internal const string IdKind = "lighting";

    public static void RegisterAll(AppActionRegistry registry)
    {
        registry.Register("lighting.devices", (services, _, _) =>
        {
            var dto = new AppLightingDevicesDto();
            var gates = services.GetService<FeatureGates>();
            if (gates is null || gates.Lighting)
            {
                var ids = services.GetRequiredService<AppDeviceIds>();
                var all = DevicesRoutes.NamedLightingDevices(services.GetRequiredService<ILightingDeviceProvider>(), services.GetRequiredService<IConfigStore>());
                foreach (var d in all.Devices)
                {
                    dto.Devices.Add(new AppLightingDeviceDto
                    {
                        Id = ids.ToOpaque(IdKind, d.Id),
                        Name = d.Name,
                        Type = d.Type,
                        On = d.LedsOn,
                        Brightness = d.Brightness,
                        Controlled = d.Controlled,
                    });
                }
            }
            return Task.FromResult<JsonElement?>(ToElement(dto, AppJsonContext.Default.AppLightingDevicesDto));
        }, AppActionTier.Phone);

        registry.Register("lighting.setDevicePower", (services, args, _) =>
        {
            var on = Bool(args, "on");
            if (on is null)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "on must be true or false"));
            }
            return Task.FromResult<JsonElement?>(Write(services, args, (ld, store, raw) =>
            {
                DevicesRoutes.SetDevicePower(ld, store, raw, on.Value);
                return on.Value ? "on" : "off";
            }));
        }, AppActionTier.Phone);

        registry.Register("lighting.setDeviceBrightness", (services, args, _) =>
        {
            if (args is null || !args.TryGetValue("brightness", out var el) || el.ValueKind != JsonValueKind.Number
                || !el.TryGetDouble(out var percent) || !double.IsFinite(percent))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "brightness must be a number from 0 to 100"));
            }
            if (percent < 0 || percent > 100)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "brightness must be between 0 and 100"));
            }
            var level = (int)Math.Round(percent, MidpointRounding.AwayFromZero);
            return Task.FromResult<JsonElement?>(Write(services, args, (ld, _, raw) =>
            {
                ld.SetBrightness(raw, level);
                return level.ToString(CultureInfo.InvariantCulture);
            }));
        }, AppActionTier.Phone);
    }

    /// <summary>The checks both writes share, in the order the routes meet them: the Lighting gate, then the card, then Nexus control of it.</summary>
    private static JsonElement Write(IServiceProvider services, Dictionary<string, JsonElement>? args,
        Func<ILightingDeviceProvider, IConfigStore, string, string> apply)
    {
        var id = Str(args, "id");
        if (string.IsNullOrEmpty(id))
        {
            return Ack(false, "missing id");
        }
        var gates = services.GetService<FeatureGates>();
        if (gates is not null && !gates.Lighting)
        {
            return Ack(false, "lighting disabled");
        }
        var ld = services.GetRequiredService<ILightingDeviceProvider>();
        var devices = ld.GetAll().Devices;
        var raw = services.GetRequiredService<AppDeviceIds>().Resolve(IdKind, id, devices.Select(d => d.Id));
        if (raw is null)
        {
            return Ack(false, "unknown device");
        }
        // The card's own toggle in the app: an uncontrolled device is handed to its vendor software, and Nexus stops writing to it.
        if (!devices.First(d => d.Id == raw).Controlled)
        {
            return Ack(false, "this device is not under Nexus control");
        }
        return Ack(true, applied: apply(ld, services.GetRequiredService<IConfigStore>(), raw));
    }

    /// <summary>
    /// The optional device target of <c>lighting.setEffect</c> and <c>lighting.setColor</c>: <c>devices</c> is one id or an array of ids from
    /// <c>lighting.devices</c> (<c>id</c> is accepted as a one-device alias). Returns null with <paramref name="raws"/> null when no target was
    /// given, null with the resolved hardware ids when every id names a device under Nexus control, else the error to return. All or none:
    /// one bad id applies nothing.
    /// </summary>
    internal static JsonElement? ResolveTargets(IServiceProvider services, Dictionary<string, JsonElement>? args, out List<string>? raws)
    {
        raws = null;
        var names = new List<string>();
        var given = false;
        foreach (var field in new[] { "devices", "id" })
        {
            if (args is null || !args.TryGetValue(field, out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                continue;
            }
            given = true;
            if (el.ValueKind == JsonValueKind.String)
            {
                names.Add(el.GetString() ?? "");
            }
            else if (el.ValueKind == JsonValueKind.Array && field == "devices")
            {
                foreach (var item in el.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                    {
                        return Ack(false, "devices must be device ids");
                    }
                    names.Add(item.GetString() ?? "");
                }
            }
            else
            {
                return Ack(false, "devices must be a device id or an array of device ids");
            }
        }
        if (!given)
        {
            return null;
        }
        if (names.Count == 0 || names.Exists(string.IsNullOrEmpty))
        {
            return Ack(false, "devices must name at least one device");
        }
        var ld = services.GetRequiredService<ILightingDeviceProvider>();
        var devices = ld.GetAll().Devices;
        var ids = services.GetRequiredService<AppDeviceIds>();
        var resolved = new List<string>();
        foreach (var name in names)
        {
            var raw = ids.Resolve(IdKind, name, devices.Select(d => d.Id));
            if (raw is null)
            {
                return Ack(false, "unknown device");
            }
            if (!devices.First(d => d.Id == raw).Controlled)
            {
                return Ack(false, "this device is not under Nexus control");
            }
            if (!resolved.Contains(raw))
            {
                resolved.Add(raw);
            }
        }
        raws = resolved;
        return null;
    }

    /// <summary>Pins the devices to <paramref name="pin"/> (a null pin returns them to the global mode) through the Lighting page's pins write, then announces it.</summary>
    internal static JsonElement ApplyPin(IServiceProvider services, List<string> raws, Nexus.Service.Persistence.DevicePin? pin, string applied)
    {
        var why = DevicesRoutes.SetDevicePins(services.GetRequiredService<Nexus.Service.Lighting.DevicePinTracker>(), services.GetRequiredService<IConfigStore>(), raws, pin);
        if (why is not null)
        {
            return Ack(false, why);
        }
        BroadcastLighting(services);
        return Ack(true, applied: applied);
    }

    public static IReadOnlyList<string> AllActions => new[] { "lighting.devices", "lighting.setDevicePower", "lighting.setDeviceBrightness" };
}
