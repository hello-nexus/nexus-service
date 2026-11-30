using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp.DeviceSettings;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Serialization;

namespace Nexus.Service.Mcp.Tools;

/// <summary>Read tool: every connected device's own settings Nexus can change, with type, range, allowed
/// values and the current value. Companion to set_device_setting.</summary>
public sealed class ListDeviceSettingsTool : IMcpTool
{
    private readonly IReadOnlyList<IDeviceSettingsAdapter> _adapters;

    public ListDeviceSettingsTool(IEnumerable<IDeviceSettingsAdapter> adapters)
    {
        _adapters = adapters.ToList();
    }

    public string Name => "list_device_settings";
    public string Title => "List Device Settings";

    public string Description =>
        "Lists each connected device's own settings that Nexus can change, with current value, range and " +
        "allowed values. Nexus controls these itself; they are not held in a vendor app. Call this first " +
        "when the user asks to change one device: keyboard brightness or lighting effect, dim one device " +
        "(mouse, fan, strip, RAM), or monitor brightness. Pass the returned device id and field name to " +
        "set_device_setting. For every synced RGB device at once use set_brightness instead.";

    public McpCapability Capability => McpCapability.Lighting;
    public bool ReadOnly => true;

    public string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{" +
        "\"family\":{\"type\":\"string\",\"description\":\"Optional filter: keeb, lighting-device or display.\"}" +
        "},\"additionalProperties\":false}";

    public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        var family = McpArgs.StringArg(args, "family");
        var result = new McpDeviceSettingsListResult();
        foreach (var adapter in _adapters)
        {
            if (family is not null && !string.Equals(adapter.Family, family, System.StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Devices.AddRange(adapter.Describe());
        }

        var json = JsonSerializer.Serialize(result, AppJsonContext.Default.McpDeviceSettingsListResult);
        return Task.FromResult(McpToolExecutionResult.Ok(json));
    }
}
