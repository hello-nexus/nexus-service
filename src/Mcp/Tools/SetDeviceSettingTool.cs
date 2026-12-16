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
using Nexus.Service.Widgets.AppActions;

namespace Nexus.Service.Mcp.Tools;

/// <summary>Write tool: changes one device setting listed by list_device_settings. The value is validated
/// against the listed type, range and options, then handed to the family adapter, which uses the same
/// service call the dashboard's device page makes.</summary>
public sealed class SetDeviceSettingTool : IMcpTool, Nexus.Service.Wingman.IWingmanSchemaTool
{
    private readonly DeviceSettingsService _settings;
    private readonly IConfigStore _store;

    public SetDeviceSettingTool(IEnumerable<IDeviceSettingsAdapter> adapters, MultiplexHub hub, IConfigStore store)
    {
        _store = store;
        _settings = new DeviceSettingsService(adapters, hub);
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

    /// <summary>What Wingman's model is told: one single-typed field per kind of value, so a number is never sent as text.</summary>
    public string WingmanInputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{" +
        "\"device\":{\"type\":\"string\",\"description\":\"Device id from list_device_settings.\"}," +
        "\"field\":{\"type\":\"string\",\"description\":\"Field name from list_device_settings, e.g. brightness.\"}," +
        "\"on\":{\"type\":\"boolean\",\"description\":\"For a bool field: true or false.\"}," +
        "\"number\":{\"type\":\"integer\",\"description\":\"For an int field: a whole number in the listed range.\"}," +
        "\"option\":{\"type\":\"string\",\"description\":\"For an enum field: one of the listed options.\"}" +
        "},\"required\":[\"device\",\"field\"],\"additionalProperties\":false}";

    public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct) => RunAsync(args, wingman: false, ct);

    public Task<McpToolExecutionResult> ExecuteForWingmanAsync(JsonElement? args, CancellationToken ct) => RunAsync(args, wingman: true, ct);

    private async Task<McpToolExecutionResult> RunAsync(JsonElement? args, bool wingman, CancellationToken ct)
    {
        var deviceId = McpArgs.StringArg(args, "device");
        var field = McpArgs.StringArg(args, "field");
        JsonElement raw = default;
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(field)
            || (!wingman && (args is not { ValueKind: JsonValueKind.Object } a || !a.TryGetProperty("value", out raw))))
        {
            return McpToolExecutionResult.Error(wingman ? "'device' and 'field' are required." : "'device', 'field' and 'value' are required.");
        }

        var (target, failure, resolveError) = await _settings.ResolveAsync(deviceId, ct);
        if (target is null)
        {
            return McpToolExecutionResult.Error(failure == DeviceSettingsService.ResolveFailure.Unavailable
                ? $"{resolveError} Retry, or call list_device_settings."
                : $"{resolveError} Call list_device_settings for the connected devices and their ids.");
        }

        var device = target.Device;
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
                $"'{device.Name}' has no setting '{(wingman ? AppActionHelpers.DisplayName(field, McpArgs.NameEchoChars) : field)}'. Settable: {string.Join(", ", settable)}.");
        }

        if (wingman && WingmanField(spec, args, out raw) is { } wrongField)
        {
            return McpToolExecutionResult.Error(wrongField);
        }

        var canonical = DeviceSettingsService.Canonicalize(spec, raw, out var problem);
        if (canonical is null)
        {
            return McpToolExecutionResult.Error(problem);
        }

        var error = await _settings.ApplyAsync(target, spec.Name, canonical, ct);
        if (error is not null)
        {
            return McpToolExecutionResult.Error(error);
        }

        var json = JsonSerializer.Serialize(
            new McpSetDeviceSettingResult { DeviceId = deviceId, Field = spec.Name, Value = canonical },
            AppJsonContext.Default.McpSetDeviceSettingResult);
        return McpToolExecutionResult.Ok(json);
    }

    /// <summary>
    /// The Wingman shape: exactly one of on (bool), number (int) or option (enum), the one the field's type takes. Another field,
    /// two, none, the old value or a null is refused, and so is a wrong JSON kind inside the right field, before any write.
    /// </summary>
    private static string? WingmanField(McpDeviceSettingField spec, JsonElement? args, out JsonElement raw)
    {
        var (field, hint) = spec.Type switch
        {
            "bool" => ("on", "an on/off setting: send it as on: true or false."),
            "int" => ("number", $"a number setting: send it as number, a whole number from {spec.Min} to {spec.Max}."),
            _ => ("option", $"a choice setting: send it as option, one of: {string.Join(", ", spec.Options ?? new List<string>())}."),
        };
        if (McpArgs.PickTypedField(spec.Name, field, hint, args, out raw) is { } wrong)
        {
            return wrong;
        }
        return field switch
        {
            "on" when raw.ValueKind is not (JsonValueKind.True or JsonValueKind.False) => McpArgs.NotBoolean(spec.Name, raw),
            "number" when raw.ValueKind != JsonValueKind.Number => McpArgs.NotNumber(spec.Name, raw),
            "option" when raw.ValueKind != JsonValueKind.String => $"{spec.Name} takes an option string, not {McpArgs.Describe(raw)}.",
            _ => null,
        };
    }
}
