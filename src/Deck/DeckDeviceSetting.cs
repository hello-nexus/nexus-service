using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp.DeviceSettings;
using Nexus.Service.Models.Mcp;

namespace Nexus.Service.Deck;

/// <summary>
/// The <c>deviceSetting</c> Deck op: one field of one device from the adapter registry, written the way the
/// dashboard's device page writes it. Mode set writes the key's value, toggle flips a bool, step moves an int
/// by a signed amount (clamped to the field's range) or cycles an enum. A missing device or field is a
/// returned error, never a throw. The AI consent filter does not apply: the user bound the key themselves.
/// </summary>
/// <summary>Why a device setting press wrote nothing.</summary>
internal enum DeckDeviceSettingFailure { None, NotFound, Unavailable, Rejected, WriteFailed }

internal sealed record DeckDeviceSettingResult(DeckDeviceSettingFailure Failure, string? Error, string? FieldName = null);

internal static class DeckDeviceSetting
{
    // Key presses run concurrently, and toggle and step read the field before writing it, so two quick presses
    // on one field would both start from the same value. A gate is taken per device field, and only once the
    // registry has confirmed both exist, so a stale or mistyped key cannot add entries; the key set is bounded
    // by the devices and fields the registry describes.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> FieldGates = new(StringComparer.Ordinal);

    /// <summary>Whether a gate exists for the field; a test seam for the bound on that set.</summary>
    internal static bool HasGate(string deviceId, string field) => FieldGates.ContainsKey(GateKey(deviceId, field));

    private static string GateKey(string deviceId, string field) => $"{deviceId}\u0000{field.ToLowerInvariant()}";

    /// <summary>Null on success, else why nothing was written.</summary>
    public static async Task<string?> RunAsync(DeviceSettingsService service, DeckNexusAction na, CancellationToken ct)
    {
        return (await RunWithResultAsync(service, na, ct)).Error;
    }

    /// <summary>Like <see cref="RunAsync"/>, with how the press failed so a route can pick a status.</summary>
    public static async Task<DeckDeviceSettingResult> RunWithResultAsync(DeviceSettingsService service, DeckNexusAction na, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(na.DeviceId) || string.IsNullOrEmpty(na.SettingId))
        {
            return new(DeckDeviceSettingFailure.NotFound, "Device setting key has no device or setting chosen.");
        }

        var (known, _) = await LookupAsync(service, na, ct);
        if (known.Failure != DeckDeviceSettingFailure.None)
        {
            return known;
        }

        var gate = FieldGates.GetOrAdd(GateKey(na.DeviceId!, known.FieldName!), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Read again under the gate: the value a toggle or step starts from is the one the last press left.
            var (fresh, target) = await LookupAsync(service, na, ct);
            if (fresh.Failure != DeckDeviceSettingFailure.None)
            {
                return fresh;
            }

            var spec = DeviceSettingsService.FindField(target!.Device, na.SettingId!)!;
            var canonical = Resolve(spec, na.Mode, na, out var problem);
            if (canonical is null)
            {
                return new(DeckDeviceSettingFailure.Rejected, problem);
            }

            var error = await service.ApplyAsync(target, spec.Name, canonical, ct);
            return error is null ? new(DeckDeviceSettingFailure.None, null) : new(DeckDeviceSettingFailure.WriteFailed, error);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<(DeckDeviceSettingResult Result, DeviceSettingsService.Target? Target)> LookupAsync(
        DeviceSettingsService service, DeckNexusAction na, CancellationToken ct)
    {
        var (target, failure, error) = await service.ResolveAsync(na.DeviceId!, ct);
        if (target is null)
        {
            return (new(failure == DeviceSettingsService.ResolveFailure.Unavailable ? DeckDeviceSettingFailure.Unavailable : DeckDeviceSettingFailure.NotFound, error), null);
        }

        var spec = DeviceSettingsService.FindField(target.Device, na.SettingId!);
        return spec is null
            ? (new(DeckDeviceSettingFailure.NotFound, $"'{target.Device.Name}' has no setting '{na.SettingId}'."), null)
            : (new(DeckDeviceSettingFailure.None, null, spec.Name), target);
    }

    private static string? Resolve(McpDeviceSettingField spec, string? mode, DeckNexusAction na, out string problem)
    {
        problem = "";
        switch (mode ?? "set")
        {
            case "set":
                return spec.Type switch
                {
                    "int" when na.Value is { } v => DeviceSettingsService.CanonicalizeInt(spec, Math.Round(v), out problem),
                    "bool" when na.On is { } on => DeviceSettingsService.CanonicalizeBool(on, out problem),
                    "enum" => DeviceSettingsService.CanonicalizeEnum(spec, na.Item, out problem),
                    _ => Fail($"'{spec.Name}' has no value to write.", out problem),
                };
            case "toggle":
                return spec.Type == "bool"
                    ? DeviceSettingsService.CanonicalizeBool(!string.Equals(spec.Value, "true", StringComparison.OrdinalIgnoreCase), out problem)
                    : Fail($"'{spec.Name}' is not an on/off setting, so it cannot be toggled.", out problem);
            case "step":
                return Step(spec, na.Value ?? 0, out problem);
            default:
                return Fail($"Unknown mode '{mode}'.", out problem);
        }
    }

    private static string? Step(McpDeviceSettingField spec, double amount, out string problem)
    {
        problem = "";
        if (!double.IsFinite(amount) || amount == 0)
        {
            return Fail($"'{spec.Name}' needs a non-zero step.", out problem);
        }

        if (spec.Type == "int" && int.TryParse(spec.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var current))
        {
            var next = Math.Clamp(current + Math.Round(amount), spec.Min ?? int.MinValue, spec.Max ?? int.MaxValue);
            return DeviceSettingsService.CanonicalizeInt(spec, next, out problem);
        }

        if (spec.Type == "enum" && spec.Options is { Count: > 0 } options)
        {
            var index = options.FindIndex(o => string.Equals(o, spec.Value, StringComparison.OrdinalIgnoreCase));
            var count = options.Count;
            var next = index < 0 ? 0 : (((index + (amount > 0 ? 1 : -1)) % count) + count) % count;
            return options[next];
        }

        return Fail($"'{spec.Name}' cannot be stepped.", out problem);
    }

    private static string? Fail(string message, out string problem)
    {
        problem = message;
        return null;
    }
}
