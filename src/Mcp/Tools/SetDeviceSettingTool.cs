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

    public async Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        var deviceId = McpArgs.StringArg(args, "device");
        var field = McpArgs.StringArg(args, "field");
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(field)
            || args is not { ValueKind: JsonValueKind.Object } a || !a.TryGetProperty("value", out var raw))
        {
            return McpToolExecutionResult.Error("'device', 'field' and 'value' are required.");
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
                $"'{device.Name}' has no setting '{field}'. Settable: {string.Join(", ", settable)}.");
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
}
