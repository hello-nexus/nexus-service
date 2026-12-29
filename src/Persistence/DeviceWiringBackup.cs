using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    public Dictionary<string, float> DeviceAspectRatios { get; set; } = new();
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
                DeviceAspectRatios = d.DeviceAspectRatios,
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
    /// The file is untrusted: a device whose entries hold a null element keeps its live wiring. A device whose
    /// partition changes loses its old cards' per-zone state, as a partition edit does.
    /// </summary>
    public static WiringRestoreResult Restore(NexusSettings live, DeviceWiring file, IReadOnlyCollection<string> liveCardIds)
    {
        var result = new WiringRestoreResult();
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in liveCardIds)
        {
            present.Add(id);
            present.Add(OwnerOf(id));
        }
        var clean = Clean(file, out var malformed);
        var owners = new HashSet<string>(StringComparer.Ordinal);
        foreach (var owner in Keys(file).Select(OwnerOf).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (!present.Contains(owner))
            {
                result.Absent.Add(owner);
            }
            else if (malformed.Contains(owner))
            {
                result.Invalid.Add(owner);
            }
            else
            {
                owners.Add(owner);
            }
        }
        result.Restored = owners.Count;
        if (owners.Count == 0)
        {
            return result;
        }

        var d = live.Devices;
        foreach (var owner in owners)
        {
            if (!SamePartition(d.ZonePartitions.GetValueOrDefault(owner), clean.ZonePartitions.GetValueOrDefault(owner)))
            {
                // Layouts stay: they are profile content the import just loaded for the restored cards.
                Nexus.Service.Lighting.Zones.ZoneStateDrop.Drop(live, liveCardIds.Where(id => OwnerOf(id) == owner).ToList(), keepLayouts: true);
            }
        }
        // A hand-edited file can hold a count or ratio no setter accepts.
        Merge(d.ZoneLedCounts, clean.ZoneLedCounts.Where(kv => kv.Value >= 0).ToDictionary(kv => kv.Key, kv => kv.Value), owners);
        Merge(d.PortChains, clean.PortChains, owners);
        Merge(d.ZonePartitions, clean.ZonePartitions, owners);
        Merge(d.DeviceLedOverrides, clean.DeviceLedOverrides, owners);
        Merge(d.DeviceAspectRatios, clean.DeviceAspectRatios.Where(kv => kv.Value > 0 && float.IsFinite(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value), owners);
        Merge(d.AppliedMappings, clean.AppliedMappings, owners);
        Merge(d.LedGroups, clean.LedGroups, owners);
        result.RestoredIds = owners;
        return result;
    }

    /// <summary>
    /// A round trip of <paramref name="file"/>: a null property comes back as its default. A null list element or
    /// map value survives the trip, so the owning device lands in <paramref name="malformed"/> instead.
    /// </summary>
    private static DeviceWiring Clean(DeviceWiring file, out HashSet<string> malformed)
    {
        malformed = new HashSet<string>(StringComparer.Ordinal);
        var node = JsonSerializer.SerializeToNode(file, PersistenceJsonContext.Default.DeviceWiring)!.AsObject();
        foreach (var (_, map) in node)
        {
            if (map is not JsonObject entries)
            {
                continue;
            }
            foreach (var (key, entry) in entries)
            {
                if (entry is null || HasNull(entry))
                {
                    malformed.Add(OwnerOf(key));
                }
            }
        }
        return node.Deserialize(PersistenceJsonContext.Default.DeviceWiring) ?? new DeviceWiring();
    }

    private static bool HasNull(JsonNode node) => node switch
    {
        JsonArray a => a.Any(item => item is null || HasNull(item)),
        JsonObject o => o.Any(kv => kv.Value is null || HasNull(kv.Value)),
        _ => false,
    };

    private static bool SamePartition(List<ZoneDef>? a, List<ZoneDef>? b) =>
        JsonSerializer.Serialize(a ?? [], PersistenceJsonContext.Default.ListZoneDef)
            == JsonSerializer.Serialize(b ?? [], PersistenceJsonContext.Default.ListZoneDef);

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
            .Concat(w.DeviceAspectRatios?.Keys ?? Enumerable.Empty<string>())
            .Concat(w.AppliedMappings?.Keys ?? Enumerable.Empty<string>())
            .Concat(w.LedGroups?.Keys ?? Enumerable.Empty<string>());

    private static bool IsEmpty(DeviceWiring w) => !Keys(w).Any();

    private static void Merge<T>(Dictionary<string, T> live, Dictionary<string, T> file, HashSet<string> owners)
    {
        foreach (var key in live.Keys.Where(k => owners.Contains(OwnerOf(k))).ToList())
        {
            live.Remove(key);
        }
        foreach (var (key, value) in file)
        {
            if (value is not null && owners.Contains(OwnerOf(key)))
            {
                live[key] = value;
            }
        }
    }
}

/// <summary>What a restore did, by owning device id.</summary>
public sealed class WiringRestoreResult
{
    public int Restored { get; set; }
    /// <summary>Devices the file covers that this PC does not show.</summary>
    public List<string> Absent { get; set; } = new();
    /// <summary>Present devices whose entries in the file are malformed, left as they were.</summary>
    public List<string> Invalid { get; set; } = new();
    [System.Text.Json.Serialization.JsonIgnore]
    public HashSet<string> RestoredIds { get; set; } = new();
}
