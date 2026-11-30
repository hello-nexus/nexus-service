using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Persistence;

namespace Nexus.Service.Mcp.DeviceSettings;

/// <summary>Per-field consent for the device-settings tools: brightness and effect fields sit under the
/// lighting toggle, every other field under the device-settings toggle.</summary>
internal static class DeviceSettingsConsent
{
    public const string Label = "Allow lighting control or Allow device settings";

    public static bool AllowsAny(AiIntegrationSettings s) => s.AllowLighting || s.AllowDevices;

    /// <summary>Copies of the devices holding only the fields the live consent allows; devices left with none are dropped.</summary>
    public static List<McpDeviceSettingsDevice> Filter(IEnumerable<McpDeviceSettingsDevice> devices, AiIntegrationSettings s) =>
        devices
            .Select(d => new McpDeviceSettingsDevice
            {
                Id = d.Id,
                Name = d.Name,
                Family = d.Family,
                Fields = d.Fields.Where(f => f.Capability.IsAllowed(s)).ToList(),
            })
            .Where(d => d.Fields.Count > 0)
            .ToList();
}
