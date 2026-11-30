using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using Nexus.Service.Devices;
using Nexus.Service.Lifecycle;
using Nexus.Service.Models.Mcp;

namespace Nexus.Service.Mcp.DeviceSettings;

/// <summary>Per-device brightness on every card of the Lighting page (OpenRGB devices, hubs, fans, strips),
/// written through ILightingDeviceProvider.SetBrightness like POST /devices/lighting-devices/brightness.
/// Honors the same Lighting feature gate as that route.</summary>
public sealed class LightingDeviceBrightnessAdapter : IDeviceSettingsAdapter
{
    private readonly ILightingDeviceProvider _devices;
    private readonly FeatureGates _gates;

    public LightingDeviceBrightnessAdapter(ILightingDeviceProvider devices, FeatureGates gates)
    {
        _devices = devices;
        _gates = gates;
    }

    public string Family => "lighting-device";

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
                    new McpDeviceSettingField { Name = "brightness", Type = "int", Value = d.Brightness.ToString(System.Globalization.CultureInfo.InvariantCulture), Min = 0, Max = 100, Unit = "percent" },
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

        _devices.SetBrightness(deviceId, int.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
        return Task.FromResult<string?>(null);
    }
}
