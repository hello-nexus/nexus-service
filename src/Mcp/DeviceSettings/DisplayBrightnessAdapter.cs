using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using Nexus.Service.Mcp;
using Nexus.Service.Models.Displays;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Platform.Displays;

namespace Nexus.Service.Mcp.DeviceSettings;

/// <summary>Monitor and panel brightness (DDC/CI, internal panels, Y70), written through
/// DisplayBrightnessController.SetBrightnessAsync like POST /displays/{id}/brightness.</summary>
public sealed class DisplayBrightnessAdapter : IDeviceSettingsAdapter
{
    private readonly DisplayBrightnessController _displays;

    public DisplayBrightnessAdapter(DisplayBrightnessController displays) { _displays = displays; }

    public string Family => "display";

    public bool Owns(string deviceId) => _displays.ListDisplays().Displays.Any(d => d.Id == deviceId);

    public IReadOnlyList<McpDeviceSettingsDevice> Describe() =>
        _displays.ListDisplays().Displays
            .Where(d => d.BrightnessControl.Supported && d.BrightnessControl.Current is not null)
            .Select(d => new McpDeviceSettingsDevice
            {
                Id = d.Id,
                Name = d.Name,
                Family = Family,
                Fields =
                {
                    new McpDeviceSettingField
                    {
                        Name = "brightness",
                        Type = "int",
                        Value = d.BrightnessControl.Current!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        Min = d.BrightnessControl.Min,
                        Max = d.BrightnessControl.Max,
                        Unit = "percent",
                        Capability = McpCapability.Lighting,
                    },
                },
            })
            .ToList();

    public async Task<string?> ApplyAsync(string deviceId, string field, string value, CancellationToken ct)
    {
        var result = await _displays.SetBrightnessAsync(deviceId, int.Parse(value, System.Globalization.CultureInfo.InvariantCulture), ct);
        return result.Status == DisplayBrightnessWriteStatuses.Applied
            ? null
            : (string.IsNullOrEmpty(result.Error) ? $"Brightness was not applied ({result.Status})." : result.Error);
    }
}
