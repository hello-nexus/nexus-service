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
    /// <summary>Owners with wiring on this PC: any entry in a wiring map, apart from an LED count still at the seed detection wrote (<see cref="Nexus.Service.Lighting.Zones.ZoneSeedCounts"/>).</summary>
    private static HashSet<string> WiredOwners(DevicesSettings d, WiringPresence presence)
    {
        var maps = new DeviceWiring
        {
            PortChains = d.PortChains,
            ZonePartitions = d.ZonePartitions,
            DeviceLedOverrides = d.DeviceLedOverrides,
            DeviceAspectRatios = d.DeviceAspectRatios,
            AppliedMappings = d.AppliedMappings,
            LedGroups = d.LedGroups,
        };
        return Keys(maps)
            .Concat(d.ZoneLedCounts.Where(kv => !Nexus.Service.Lighting.Zones.ZoneSeedCounts.IsSeed(kv.Key, kv.Value)).Select(kv => kv.Key))
            .Select(presence.OwnerOf)
            .ToHashSet(StringComparer.Ordinal);
    }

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
    /// Replaces the wiring of each device the file covers that <paramref name="presence"/> shows on this PC; with
    /// <paramref name="onlyUnwired"/>, only of a device with no wiring here (a seeded LED count is none), the rest kept,
    /// and no other live state is dropped. The file is untrusted: a device whose entries hold a null element keeps its
    /// live wiring. On a replace, a device whose partition changes loses its old cards' per-zone state, as a partition
    /// edit does; their canvas layouts go too unless <paramref name="keepLayouts"/>, for an import that just loaded them
    /// from the same file.
    /// </summary>
    public static WiringRestoreResult Restore(NexusSettings live, DeviceWiring file, WiringPresence presence, bool keepLayouts, bool onlyUnwired = false)
    {
        var result = new WiringRestoreResult();
        var clean = Clean(file, presence, out var malformed);
        var wired = onlyUnwired ? WiredOwners(live.Devices, presence) : null;
        var owners = new HashSet<string>(StringComparer.Ordinal);
        foreach (var owner in Keys(file).Select(presence.OwnerOf).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (!presence.Devices.Contains(owner))
            {
                result.Absent.Add(owner);
            }
            else if (malformed.Contains(owner))
            {
                result.Invalid.Add(owner);
            }
            else if (wired is not null && wired.Contains(owner))
            {
                result.Kept.Add(owner);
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
        // A fill-in writes the missing wiring only; state on the old cards stays where it is.
        foreach (var owner in onlyUnwired ? [] : owners)
        {
            if (!SamePartition(d.ZonePartitions.GetValueOrDefault(owner), clean.ZonePartitions.GetValueOrDefault(owner))
                && presence.Zones.TryGetValue(owner, out var oldZones))
            {
                Nexus.Service.Lighting.Zones.ZoneStateDrop.Drop(live, oldZones, keepLayouts);
            }
        }
        // A hand-edited file can hold a count or ratio no setter accepts.
        Merge(d.ZoneLedCounts, clean.ZoneLedCounts.Where(kv => kv.Value >= 0).ToDictionary(kv => kv.Key, kv => kv.Value), owners, presence);
        Merge(d.PortChains, clean.PortChains, owners, presence);
        Merge(d.ZonePartitions, clean.ZonePartitions, owners, presence);
        Merge(d.DeviceLedOverrides, clean.DeviceLedOverrides, owners, presence);
        Merge(d.DeviceAspectRatios, clean.DeviceAspectRatios.Where(kv => kv.Value > 0 && float.IsFinite(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value), owners, presence);
        Merge(d.AppliedMappings, clean.AppliedMappings, owners, presence);
        Merge(d.LedGroups, clean.LedGroups, owners, presence);
        result.RestoredIds = owners;
        return result;
    }

    /// <summary>
    /// A round trip of <paramref name="file"/>: a null property comes back as its default. A null list element or
    /// map value survives the trip, so the owning device lands in <paramref name="malformed"/> instead.
    /// </summary>
    private static DeviceWiring Clean(DeviceWiring file, WiringPresence presence, out HashSet<string> malformed)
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
                    malformed.Add(presence.OwnerOf(key));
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

    /// <summary>The device id a chain key ("{id}:seg{n}") or a custom partition card ("{id}:z{n}") is named after; any other key unchanged.</summary>
    public static string StripOwnedSuffix(string key)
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

    private static void Merge<T>(Dictionary<string, T> live, Dictionary<string, T> file, HashSet<string> owners, WiringPresence presence)
    {
        foreach (var key in live.Keys.Where(k => owners.Contains(presence.OwnerOf(k))).ToList())
        {
            live.Remove(key);
        }
        foreach (var (key, value) in file)
        {
            if (value is not null && owners.Contains(presence.OwnerOf(key)))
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
    /// <summary>Present devices left as they were because they already have wiring (<c>onlyUnwired</c>).</summary>
    public List<string> Kept { get; set; } = new();
    public HashSet<string> RestoredIds { get; set; } = new();
}

/// <summary>
/// This PC's lighting devices as the wiring is keyed: every structure's device id with the ids of its resolved and
/// default zones (provider-defined shapes such as "{id}:leds" or "{id}:lancool217"), plus every card no structure owns,
/// which is its own device.
/// </summary>
public sealed class WiringPresence
{
    private readonly Dictionary<string, string> _owners = new(StringComparer.Ordinal);

    public HashSet<string> Devices { get; } = new(StringComparer.Ordinal);

    /// <summary>The current zone ids of each structured device.</summary>
    public Dictionary<string, List<string>> Zones { get; } = new(StringComparer.Ordinal);

    public static WiringPresence From(IEnumerable<Nexus.Service.Lighting.Zones.DeviceStructure> structures, NexusSettings settings, IEnumerable<string> cardIds)
    {
        var p = new WiringPresence();
        var list = structures.ToList();
        // Device ids own themselves before any zone id is placed, so a zone id never takes over a device id.
        foreach (var structure in list)
        {
            p.Devices.Add(structure.DeviceId);
            p._owners[structure.DeviceId] = structure.DeviceId;
        }
        foreach (var structure in list)
        {
            var zones = Nexus.Service.Lighting.Zones.ZoneResolution.Resolve(structure, settings).Select(z => z.Id).ToList();
            p.Zones[structure.DeviceId] = zones;
            // Default zones too: a file saved on the default partition keys cards this PC has since split.
            foreach (var zone in zones.Concat(structure.DefaultZones.Select(z => z.Id)))
            {
                p._owners.TryAdd(zone, structure.DeviceId);
            }
        }
        foreach (var card in cardIds)
        {
            if (p._owners.TryAdd(card, card))
            {
                p.Devices.Add(card);
            }
        }
        return p;
    }

    /// <summary>
    /// The device a wiring key belongs to: the owner of a live card or device id, else the device a chain or
    /// custom partition key is named after (a card the restore is about to create), else the key itself.
    /// </summary>
    public string OwnerOf(string key)
    {
        if (_owners.TryGetValue(key, out var owner))
        {
            return owner;
        }
        var named = DeviceWiringBackup.StripOwnedSuffix(key);
        return _owners.TryGetValue(named, out owner) ? owner : named;
    }
}
