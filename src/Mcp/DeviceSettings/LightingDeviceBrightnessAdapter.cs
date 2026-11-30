using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using Nexus.Service.Devices;
using Nexus.Service.Lifecycle;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;

namespace Nexus.Service.Mcp.DeviceSettings;

/// <summary>Per-device brightness on every card of the Lighting page (OpenRGB devices, hubs, fans, strips),
/// written through ILightingDeviceProvider.SetBrightness like POST /devices/lighting-devices/brightness.
/// Honors the same Lighting feature gate as that route.</summary>
public sealed class LightingDeviceBrightnessAdapter : IDeviceSettingsAdapter
{
    private readonly ILightingDeviceProvider _devices;
    private readonly FeatureGates _gates;
    private readonly IConfigStore _store;

    public LightingDeviceBrightnessAdapter(ILightingDeviceProvider devices, FeatureGates gates, IConfigStore store)
    {
        _store = store;
        _devices = devices;
        _gates = gates;
    }

    public string Family => "lighting-device";

    public bool Owns(string deviceId) => _gates.Lighting && _devices.GetAll().Devices.Any(d => d.Controlled && d.Id == deviceId);

    public IReadOnlyList<McpDeviceSettingsDevice> Describe()
    {
        if (!_gates.Lighting)
        {
            return System.Array.Empty<McpDeviceSettingsDevice>();
        }

        return _devices.GetAll().Devices
            .Where(d => d.Controlled)
            .Select(d => new McpDeviceSettingsDevice
            {
                Id = d.Id,
                Name = d.Name,
                Family = Family,
                Fields =
                {
                    new McpDeviceSettingField { Capability = McpCapability.Lighting, Name = "brightness", Type = "int", Value = d.Brightness.ToString(System.Globalization.CultureInfo.InvariantCulture), Min = 0, Max = 100, Unit = "percent" },
                    new McpDeviceSettingField { Name = "power", Type = "bool", Value = d.LedsOn ? "true" : "false", Capability = McpCapability.Lighting, Description = "Whether this device's LEDs are on." },
                },
            })
            .ToList();
    }

    public Task<string?> ApplyAsync(string deviceId, string field, string value, CancellationToken ct)
    {
        if (!_gates.Lighting)
        {
            return Task.FromResult<string?>("Lighting is turned off in Nexus.");
        }

        switch (field)
        {
            case "brightness":
                _devices.SetBrightness(deviceId, int.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
                break;
            case "power":
                // Same pair the power route makes: the provider call, then the active layout preset records it.
                _devices.SetPower(deviceId, value == "true");
                DevicesRoutes.CaptureDeviceStateIntoActive(_store);
                break;
            default:
                return Task.FromResult<string?>($"Unknown field '{field}'.");
        }

        return Task.FromResult<string?>(null);
    }
}
