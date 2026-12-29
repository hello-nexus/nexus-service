using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nexus.Service.Lighting.Mappings;
using Nexus.Service.Serialization;

namespace Nexus.Service.Persistence;

/// <summary>The per-device lighting wiring of <see cref="DevicesSettings"/>, keyed by device ids that can name serials. Carried only by a profile file exported to this user's disk.</summary>
public sealed class DeviceWiring
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    public Dictionary<string, int> ZoneLedCounts { get; set; } = new();
    public Dictionary<string, List<ChainEntry>> PortChains { get; set; } = new();
    public Dictionary<string, List<ZoneDef>> ZonePartitions { get; set; } = new();
    public Dictionary<string, List<SegmentLedOverride>> DeviceLedOverrides { get; set; } = new();
    public Dictionary<string, AppliedMappingRef> AppliedMappings { get; set; } = new();
    public Dictionary<string, List<MappingGroup>> LedGroups { get; set; } = new();
}

/// <summary>
/// Captures and restores <see cref="DeviceWiring"/> for the local profile file. Cloud sync and
/// <see cref="ProfileSharing.ExtractShareable"/> never see it. A restore works per owning device:
/// a device present on this PC takes the file's wiring whole, every other device keeps its own.
/// </summary>
public static partial class DeviceWiringBackup
{
    /// <summary>A copy of the live wiring detached from the store, or null when there is none.</summary>
    public static DeviceWiring? Capture(IConfigStore store)
    {
        DeviceWiring? copy = null;
        store.Read(s =>
        {
            var d = s.Devices;
            var wiring = new DeviceWiring
            {
                ZoneLedCounts = d.ZoneLedCounts,
                PortChains = d.PortChains,
                ZonePartitions = d.ZonePartitions,
                DeviceLedOverrides = d.DeviceLedOverrides,
                AppliedMappings = d.AppliedMappings,
                LedGroups = d.LedGroups,
            };
            // Serialized under the store's lock: the live collections are not safe to walk outside it.
            copy = JsonSerializer.Deserialize(
                JsonSerializer.SerializeToUtf8Bytes(wiring, PersistenceJsonContext.Default.DeviceWiring),
                PersistenceJsonContext.Default.DeviceWiring);
        });
        return copy is null || IsEmpty(copy) ? null : copy;
    }

    /// <summary>
    /// Replaces the wiring of each device the file covers that <paramref name="liveCardIds"/> shows on this PC.
    /// Returns the owning device ids restored.
    /// </summary>
    public static HashSet<string> Restore(DevicesSettings live, DeviceWiring file, IEnumerable<string> liveCardIds)
    {
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in liveCardIds)
        {
            present.Add(id);
            present.Add(OwnerOf(id));
        }
        var owners = Keys(file).Select(OwnerOf).Where(present.Contains).ToHashSet(StringComparer.Ordinal);
        if (owners.Count == 0)
        {
            return owners;
        }
        // A hand-edited file can hold a negative count, which no provider's own setter accepts.
        Merge(live.ZoneLedCounts, file.ZoneLedCounts?.Where(kv => kv.Value >= 0).ToDictionary(kv => kv.Key, kv => kv.Value), owners);
        Merge(live.PortChains, file.PortChains, owners);
        Merge(live.ZonePartitions, file.ZonePartitions, owners);
        Merge(live.DeviceLedOverrides, file.DeviceLedOverrides, owners);
        Merge(live.AppliedMappings, file.AppliedMappings, owners);
        Merge(live.LedGroups, file.LedGroups, owners);
        return owners;
    }

    /// <summary>The device a wiring key belongs to: a chain key ("{id}:seg{n}") or a partition card ("{id}:z{n}") names its device, any other key is the device id.</summary>
    public static string OwnerOf(string key)
    {
        var m = OwnedSuffix().Match(key);
        return m.Success ? m.Groups[1].Value : key;
    }

    [GeneratedRegex(@"^(.+):(?:seg|z)\d+$")]
    private static partial Regex OwnedSuffix();

    private static IEnumerable<string> Keys(DeviceWiring w) =>
        (w.ZoneLedCounts?.Keys ?? Enumerable.Empty<string>())
            .Concat(w.PortChains?.Keys ?? Enumerable.Empty<string>())
            .Concat(w.ZonePartitions?.Keys ?? Enumerable.Empty<string>())
            .Concat(w.DeviceLedOverrides?.Keys ?? Enumerable.Empty<string>())
            .Concat(w.AppliedMappings?.Keys ?? Enumerable.Empty<string>())
            .Concat(w.LedGroups?.Keys ?? Enumerable.Empty<string>());

    private static bool IsEmpty(DeviceWiring w) => !Keys(w).Any();

    private static void Merge<T>(Dictionary<string, T> live, Dictionary<string, T>? file, HashSet<string> owners)
    {
        foreach (var key in live.Keys.Where(k => owners.Contains(OwnerOf(k))).ToList())
        {
            live.Remove(key);
        }
        foreach (var (key, value) in file ?? new Dictionary<string, T>())
        {
            if (value is not null && owners.Contains(OwnerOf(key)))
            {
                live[key] = value;
            }
        }
    }
}
