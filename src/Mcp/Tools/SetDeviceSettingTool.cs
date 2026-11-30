using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp.DeviceSettings;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Nexus.Service.Sockets;

namespace Nexus.Service.Mcp.Tools;

/// <summary>Write tool: changes one device setting listed by list_device_settings. The value is validated
/// against the listed type, range and options, then handed to the family adapter, which uses the same
/// service call the dashboard's device page makes.</summary>
public sealed class SetDeviceSettingTool : IMcpTool
{
    private readonly IReadOnlyList<IDeviceSettingsAdapter> _adapters;
    private readonly MultiplexHub _hub;
    private readonly IConfigStore _store;

    public SetDeviceSettingTool(IEnumerable<IDeviceSettingsAdapter> adapters, MultiplexHub hub, IConfigStore store)
    {
        _store = store;
        _adapters = adapters.ToList();
        _hub = hub;
    }

    public string Name => "set_device_setting";
    public string Title => "Set Device Setting";

    public string Description =>
        "Changes one setting on one device, using a device id and field from list_device_settings. Use it for " +
        "'keyboard brightness', 'dim my mouse', 'set the keyboard to rainbow' or 'turn the monitor down'. " +
        "Value is a number, true/false, or one of the listed options.";

    public McpCapability Capability => McpCapability.Lighting;
    public bool IsAllowed(AiIntegrationSettings settings) => DeviceSettingsConsent.AllowsAny(settings);
    public string ConsentLabel => DeviceSettingsConsent.Label;
    public bool ReadOnly => false;

    public string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{" +
        "\"device\":{\"type\":\"string\",\"description\":\"Device id from list_device_settings.\"}," +
        "\"field\":{\"type\":\"string\",\"description\":\"Field name from list_device_settings, e.g. brightness.\"}," +
        "\"value\":{\"type\":[\"number\",\"string\",\"boolean\"]}" +
        "},\"required\":[\"device\",\"field\",\"value\"],\"additionalProperties\":false}";

    public async Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        var deviceId = McpArgs.StringArg(args, "device");
        var field = McpArgs.StringArg(args, "field");
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(field)
            || args is not { ValueKind: JsonValueKind.Object } a || !a.TryGetProperty("value", out var raw))
        {
            return McpToolExecutionResult.Error("'device', 'field' and 'value' are required.");
        }

        IDeviceSettingsAdapter? owner = null;
        McpDeviceSettingsDevice? device = null;
        foreach (var adapter in _adapters)
        {
            device = adapter.Describe().FirstOrDefault(d => string.Equals(d.Id, deviceId, System.StringComparison.Ordinal));
            if (device is not null)
            {
                owner = adapter;
                break;
            }
        }

        if (owner is null || device is null)
        {
            return McpToolExecutionResult.Error(
                $"No settable device '{deviceId}'. Call list_device_settings for the connected devices and their ids.");
        }

        var spec = device.Fields.FirstOrDefault(f => string.Equals(f.Name, field, System.StringComparison.OrdinalIgnoreCase));
        if (spec is not null && !spec.Capability.IsAllowed(_store.Load().AiIntegration))
        {
            return McpToolExecutionResult.Error(
                $"{spec.Capability.ToggleLabel()} is turned off in AI Integration settings. Enable it to change '{spec.Name}' on '{device.Name}'.");
        }

        if (spec is null)
        {
            return McpToolExecutionResult.Error(
                $"'{device.Name}' has no setting '{field}'. Settable: {string.Join(", ", device.Fields.Select(f => f.Name))}.");
        }

        var canonical = Canonicalize(spec, raw, out var problem);
        if (canonical is null)
        {
            return McpToolExecutionResult.Error(problem);
        }

        var error = await owner.ApplyAsync(deviceId, spec.Name, canonical, ct);
        if (error is not null)
        {
            return McpToolExecutionResult.Error(error);
        }

        PanelTopics.BroadcastLighting(_hub);
        var json = JsonSerializer.Serialize(
            new McpSetDeviceSettingResult { DeviceId = deviceId, Field = spec.Name, Value = canonical },
            AppJsonContext.Default.McpSetDeviceSettingResult);
        return McpToolExecutionResult.Ok(json);
    }

    private static string? Canonicalize(McpDeviceSettingField spec, JsonElement raw, out string problem)
    {
        problem = "";
        switch (spec.Type)
        {
            case "int":
                if (raw.ValueKind != JsonValueKind.Number || !raw.TryGetDouble(out var d) || !double.IsFinite(d) || d != System.Math.Floor(d))
                {
                    problem = $"'{spec.Name}' needs a whole number.";
                    return null;
                }

                if (d < (spec.Min ?? int.MinValue) || d > (spec.Max ?? int.MaxValue))
                {
                    problem = $"'{spec.Name}' must be between {spec.Min} and {spec.Max}.";
                    return null;
                }

                return ((int)d).ToString(CultureInfo.InvariantCulture);
            case "bool":
                if (raw.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    return raw.GetBoolean() ? "true" : "false";
                }

                problem = $"'{spec.Name}' needs true or false.";
                return null;
            case "enum":
                var text = raw.ValueKind == JsonValueKind.String ? raw.GetString() : null;
                var match = spec.Options?.FirstOrDefault(o => string.Equals(o, text, System.StringComparison.OrdinalIgnoreCase));
                if (match is null)
                {
                    problem = $"'{spec.Name}' must be one of: {string.Join(", ", spec.Options ?? new List<string>())}.";
                }

                return match;
            default:
                problem = $"'{spec.Name}' has an unsupported type.";
                return null;
        }
    }
}
