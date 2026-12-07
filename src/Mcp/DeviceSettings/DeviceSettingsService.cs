using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Sockets;

namespace Nexus.Service.Mcp.DeviceSettings;

/// <summary>
/// The adapter registry's shared lookup, validation and write path, used by the MCP tools, the Deck
/// <c>deviceSetting</c> op and the dashboard routes. Consent is not applied here: the MCP tools filter
/// by <see cref="DeviceSettingsConsent"/> around these calls, the Deck and the dashboard do not.
/// </summary>
public sealed class DeviceSettingsService
{
    /// <summary>Why a device could not be resolved: no present device has the id, or its family did not answer in time.</summary>
    public enum ResolveFailure { None, NotFound, Unavailable }

    /// <summary>The adapter that owns a device and its current description.</summary>
    public sealed record Target(IDeviceSettingsAdapter Owner, McpDeviceSettingsDevice Device);

    private readonly IReadOnlyList<IDeviceSettingsAdapter> _adapters;
    private readonly MultiplexHub? _hub;

    public DeviceSettingsService(IEnumerable<IDeviceSettingsAdapter> adapters, MultiplexHub? hub)
    {
        _adapters = adapters.ToList();
        _hub = hub;
    }

    /// <summary>Every present device of the family (all families when null), unfiltered.</summary>
    public async Task<McpDeviceSettingsListResult> ListAsync(string? family, CancellationToken ct)
    {
        var result = new McpDeviceSettingsListResult();
        foreach (var adapter in _adapters)
        {
            if (family is not null && !string.Equals(adapter.Family, family, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var (devices, error) = await DeviceSettingsAdapterCalls.RunAsync(adapter, adapter.Describe, ct);
            if (error is not null)
            {
                result.Skipped.Add(error);
                continue;
            }

            result.Devices.AddRange(devices!);
        }

        return result;
    }

    /// <summary>Picks the owning adapter for <paramref name="deviceId"/> and describes the device.
    /// Returns a neutral error line (never throws) when no present device has that id; each caller adds its own guidance.</summary>
    public async Task<(Target? Target, ResolveFailure Failure, string? Error)> ResolveAsync(string deviceId, CancellationToken ct)
    {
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
            return (null, ResolveFailure.Unavailable, $"'{deviceId}' could not be checked ({string.Join("; ", unavailable)}).");
        }

        if (owner is null)
        {
            return (null, ResolveFailure.NotFound, NoDevice(deviceId));
        }

        var (described, describeError) = await DeviceSettingsAdapterCalls.RunAsync(owner, owner.Describe, ct);
        if (describeError is not null)
        {
            return (null, ResolveFailure.Unavailable, $"Could not read '{deviceId}': {describeError}.");
        }

        var device = described!.FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.Ordinal));
        return device is null ? (null, ResolveFailure.NotFound, NoDevice(deviceId)) : (new Target(owner, device), ResolveFailure.None, null);
    }

    private static string NoDevice(string deviceId) => $"No settable device '{deviceId}'.";

    /// <summary>Writes one already-canonical value through the family's dashboard write path and pings the
    /// pages that listen for a topic. Null on success, else the error text.</summary>
    public async Task<string?> ApplyAsync(Target target, string field, string canonical, CancellationToken ct)
    {
        string? error;
        try
        {
            error = await target.Owner.ApplyAsync(target.Device.Id, field, canonical, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = $"{target.Owner.Family}: {ex.Message}";
        }

        if (error is null)
        {
            // Only pages that listen for a topic get one; the other device pages poll or load on open.
            switch (target.Owner.Family)
            {
                case "lighting-device" when _hub is not null: PanelTopics.BroadcastLighting(_hub); break;
                case "display" when _hub is not null: PanelTopics.BroadcastDisplays(_hub); break;
            }
        }

        return error;
    }

    public static McpDeviceSettingField? FindField(McpDeviceSettingsDevice device, string field) =>
        device.Fields.FirstOrDefault(f => string.Equals(f.Name, field, StringComparison.OrdinalIgnoreCase));

    /// <summary>Validates a wire value against the field's type, range and options. Null plus
    /// <paramref name="problem"/> when it does not fit.</summary>
    public static string? Canonicalize(McpDeviceSettingField spec, JsonElement raw, out string problem)
    {
        switch (spec.Type)
        {
            case "int":
                return raw.ValueKind == JsonValueKind.Number && raw.TryGetDouble(out var d)
                    ? CanonicalizeInt(spec, d, out problem)
                    : Fail($"'{spec.Name}' needs a whole number.", out problem);
            case "bool":
                return raw.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? CanonicalizeBool(raw.GetBoolean(), out problem)
                    : Fail($"'{spec.Name}' needs true or false.", out problem);
            case "enum":
                return CanonicalizeEnum(spec, raw.ValueKind == JsonValueKind.String ? raw.GetString() : null, out problem);
            default:
                return Fail($"'{spec.Name}' has an unsupported type.", out problem);
        }
    }

    public static string? CanonicalizeInt(McpDeviceSettingField spec, double d, out string problem)
    {
        problem = "";
        if (!double.IsFinite(d) || d != Math.Floor(d))
        {
            return Fail($"'{spec.Name}' needs a whole number.", out problem);
        }

        if (d < (spec.Min ?? int.MinValue) || d > (spec.Max ?? int.MaxValue))
        {
            return Fail($"'{spec.Name}' must be between {spec.Min} and {spec.Max}.", out problem);
        }

        return ((int)d).ToString(CultureInfo.InvariantCulture);
    }

    public static string CanonicalizeBool(bool value, out string problem)
    {
        problem = "";
        return value ? "true" : "false";
    }

    public static string? CanonicalizeEnum(McpDeviceSettingField spec, string? text, out string problem)
    {
        problem = "";
        var match = spec.Options?.FirstOrDefault(o => string.Equals(o, text, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            problem = $"'{spec.Name}' must be one of: {string.Join(", ", spec.Options ?? new List<string>())}.";
        }

        return match;
    }

    private static string? Fail(string message, out string problem)
    {
        problem = message;
        return null;
    }
}
