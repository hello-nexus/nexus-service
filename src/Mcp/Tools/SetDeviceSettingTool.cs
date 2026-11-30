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
        var unavailable = new List<string>();
        foreach (var adapter in _adapters)
        {
            var (owns, ownsError) = await DeviceSettingsAdapterCalls.RunAsync(adapter, () => adapter.Owns(deviceId), ct);
            if (ownsError is not null)
            {
                unavailable.Add(ownsError);
            }
            else if (owns)
            {
                owner = adapter;
                break;
            }
        }

        if (owner is null && unavailable.Count > 0)
        {
            return McpToolExecutionResult.Error(
                $"'{deviceId}' could not be checked ({string.Join("; ", unavailable)}). Retry, or call list_device_settings."
            );
        }

        if (owner is null)
        {
            return McpToolExecutionResult.Error(
                $"No settable device '{deviceId}'. Call list_device_settings for the connected devices and their ids.");
        }

        var (described, describeError) = await DeviceSettingsAdapterCalls.RunAsync(owner, owner.Describe, ct);
        if (describeError is not null)
        {
            return McpToolExecutionResult.Error($"Could not read '{deviceId}': {describeError}.");
        }

        var device = described!.FirstOrDefault(d => string.Equals(d.Id, deviceId, System.StringComparison.Ordinal));
        if (device is null)
        {
            return McpToolExecutionResult.Error(
                $"No settable device '{deviceId}'. Call list_device_settings for the connected devices and their ids.");
        }

        var consent = _store.Load().AiIntegration;
        var spec = device.Fields.FirstOrDefault(f => string.Equals(f.Name, field, System.StringComparison.OrdinalIgnoreCase));
        if (spec is not null && spec.DeniedBy(consent) is { } denied)
        {
            return McpToolExecutionResult.Error(
                $"{denied.ToggleLabel()} is turned off in AI Integration settings. Enable it to change '{spec.Name}' on '{device.Name}'.");
        }

        if (spec is null)
        {
            var settable = DeviceSettingsConsent.Filter(new[] { device }, consent).FirstOrDefault()?.Fields.Select(f => f.Name) ?? Enumerable.Empty<string>();
            return McpToolExecutionResult.Error(
                $"'{device.Name}' has no setting '{field}'. Settable: {string.Join(", ", settable)}.");
        }

        var canonical = Canonicalize(spec, raw, out var problem);
        if (canonical is null)
        {
            return McpToolExecutionResult.Error(problem);
        }

        string? error;
        try
        {
            error = await owner.ApplyAsync(deviceId, spec.Name, canonical, ct);
        }
        catch (System.Exception ex) when (ex is not System.OperationCanceledException)
        {
            error = $"{owner.Family}: {ex.Message}";
        }

        if (error is not null)
        {
            return McpToolExecutionResult.Error(error);
        }

        // Only pages that listen for a topic get one; the other device pages poll or load on open.
        switch (owner.Family)
        {
            case "lighting-device": PanelTopics.BroadcastLighting(_hub); break;
            case "display": PanelTopics.BroadcastDisplays(_hub); break;
        }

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
