using System;
using System.Collections.Generic;
using Nexus.Service.Persistence;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>
/// Reconciles the persisted OpenRGB detector-exclusion snapshots against the
/// live device list and the uncontrolled set. A device becomes excluded when
/// every card it emits is uncontrolled AND every live device produced by the
/// same detector is too, since the daemon's denylist disables a detector and
/// takes all of its devices with it; an exclusion lifts when the device's base
/// id leaves the uncontrolled list. Pure compute - the bridge persists the delta and
/// bounces the subprocess to apply it.
/// </summary>
public static class OpenRgbDetectorExclusions
{
    public sealed class Delta
    {
        public List<KeyValuePair<string, OpenRgbDetectorExclusion>> Add { get; } = new();
        public List<string> Remove { get; } = new();
        /// <summary>Base ids appended to the uncontrolled list so a zone-ignored device's synthesized card round-trips its toggle by base id.</summary>
        public List<string> UncontrolledAdds { get; } = new();
        public bool IsEmpty => Add.Count == 0 && Remove.Count == 0 && UncontrolledAdds.Count == 0;
    }

    /// <summary>
    /// Apply a computed delta inside IConfigStore.Update. Collections are
    /// replaced, never mutated in place, so lock-free readers holding the
    /// previous reference (card emission, the process-manager launch path)
    /// never observe a torn state. Lifting an exclusion also purges the
    /// device's zone-suffixed uncontrolled ids ("{base}-{n}" split cards,
    /// "{base}:z{n}" custom zones) - without the purge the re-detected device
    /// is still fully uncontrolled and immediately re-qualifies, reverting the
    /// user's un-ignore within one bounce cycle.
    /// </summary>
    public static void Apply(NexusSettings s, Delta delta)
    {
        if (delta.Add.Count > 0 || delta.Remove.Count > 0)
        {
            var nextExclusions = new Dictionary<string, OpenRgbDetectorExclusion>(s.Devices.OpenRgbDetectorExclusions);
            foreach (var kv in delta.Add)
            {
                nextExclusions[kv.Key] = kv.Value;
            }
            foreach (var key in delta.Remove)
            {
                nextExclusions.Remove(key);
            }
            s.Devices.OpenRgbDetectorExclusions = nextExclusions;
        }

        if (delta.UncontrolledAdds.Count == 0 && delta.Remove.Count == 0)
        {
            return;
        }
        var next = new List<string>(s.Devices.UncontrolledLightingDevices.Count + delta.UncontrolledAdds.Count);
        foreach (var id in s.Devices.UncontrolledLightingDevices)
        {
            var purged = false;
            foreach (var removedBase in delta.Remove)
            {
                if (id == removedBase || IsZoneIdOf(id, removedBase))
                {
                    purged = true;
                    break;
                }
            }
            if (!purged)
            {
                next.Add(id);
            }
        }
        foreach (var id in delta.UncontrolledAdds)
        {
            if (!next.Contains(id))
            {
                next.Add(id);
            }
        }
        s.Devices.UncontrolledLightingDevices = next;
    }

    /// <summary>The excluded device a card id belongs to (its base id, a zone card, or a chain link on a header "{base}-{n}:z{m}"), or null.</summary>
    public static string? ExcludedBaseOf(string id, NexusSettings settings)
    {
        var colon = id.IndexOf(':');
        var head = colon > 0 ? id[..colon] : id;
        foreach (var key in settings.Devices.OpenRgbDetectorExclusions.Keys)
        {
            if (head == key || IsZoneIdOf(head, key) || IsZoneIdOf(id, key))
            {
                return key;
            }
        }
        return null;
    }

    /// <summary>True when a card id is the device's own card or one of its zone cards.</summary>
    public static bool IsCardOf(string id, string baseId) => id == baseId || IsZoneIdOf(id, baseId);

    private static List<OpenRgbExcludedZone> SnapshotZones(RgbDevice d)
    {
        var zones = new List<OpenRgbExcludedZone>(d.Zones.Count);
        foreach (var z in d.Zones)
        {
            zones.Add(new OpenRgbExcludedZone { Name = z.Name, ZoneType = z.ZoneType, LedCount = z.LedCount, LedsMin = z.LedsMin, LedsMax = z.LedsMax, Flags = z.Flags });
        }
        return zones;
    }

    /// <summary>
    /// True when id is a zone card of baseId: "{base}-{n}" (split default) or
    /// "{base}:z{n}" (custom partition, ZoneResolution.CustomZoneId). The
    /// numeric anchor keeps a sibling device whose serial merely extends
    /// baseId's (id "openrgb-s-MB01-EXT") out of the purge.
    /// </summary>
    private static bool IsZoneIdOf(string id, string baseId)
    {
        if (id.Length <= baseId.Length + 1 || !id.StartsWith(baseId, StringComparison.Ordinal))
        {
            return false;
        }
        var digitsFrom = id[baseId.Length] switch
        {
            '-' => baseId.Length + 1,
            ':' when id.Length > baseId.Length + 2 && id[baseId.Length + 1] == 'z' => baseId.Length + 2,
            _ => -1,
        };
        if (digitsFrom < 0 || digitsFrom >= id.Length)
        {
            return false;
        }
        for (var i = digitsFrom; i < id.Length; i++)
        {
            if (!char.IsAsciiDigit(id[i]))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// The daemon rewrites OpenRGB.json's detector keys to exactly the registered set at every
    /// detection start (adds missing, drops unregistered), so after a rescan the keys are the
    /// registered names. Null when the section is missing, empty or unreadable.
    /// </summary>
    public static HashSet<string>? LoadRegisteredDetectors(string configDir)
    {
        try
        {
            var path = System.IO.Path.Combine(configDir, "OpenRGB.json");
            if (!System.IO.File.Exists(path))
            {
                return null;
            }
            if (System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(path))?["Detectors"]?["detectors"] is not System.Text.Json.Nodes.JsonObject { Count: > 0 } map)
            {
                return null;
            }
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var kv in map)
            {
                names.Add(kv.Key);
            }
            return names;
        }
        catch
        {
            return null;
        }
    }

    /// <param name="detectorMap">Device name -> detector name, from the
    /// daemon's detector-map.json. A missing entry falls back to the device
    /// name, which is what the denylist held before the map existed.</param>
    /// <param name="registeredDetectors">Detector names the running daemon registers, from <see cref="LoadRegisteredDetectors"/>. Null or empty means unknown.</param>
    public static Delta Compute(IReadOnlyList<RgbDevice> devices, NexusSettings settings, IReadOnlyDictionary<string, string>? detectorMap = null, IReadOnlyCollection<string>? registeredDetectors = null)
    {
        var delta = new Delta();
        var exclusions = settings.Devices.OpenRgbDetectorExclusions;
        var uncontrolled = settings.Devices.UncontrolledLightingDevices;

        foreach (var kv in exclusions)
        {
            // The card a held-off keyboard left when the user turned it off stays off through a preset swap too.
            if (OpenRgbGamepadDefaults.IsHeldOffKeyboard(settings, kv.Value.DetectorName))
            {
                if (!uncontrolled.Contains(kv.Key))
                {
                    delta.UncontrolledAdds.Add(kv.Key);
                }
                continue;
            }
            // A held-off controller's card leaves only through ApplyPresence or the user's click (AllowFor), never a preset swap.
            if (!uncontrolled.Contains(kv.Key) && !OpenRgbGamepadDefaults.IsHeldOffKey(settings, kv.Key))
            {
                delta.Remove.Add(kv.Key);
            }
        }

        // A device back in control needs its detector on: the detector-wide exclusions left beside it turn per-device.
        // One indistinguishable from a device coming back, or without a location, keeps no location and is not released.
        var reopened = new HashSet<string>(StringComparer.Ordinal);
        var returning = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in delta.Remove)
        {
            if (exclusions.TryGetValue(key, out var gone) && DetectorOf(gone) is { Length: > 0 } detector)
            {
                reopened.Add(detector);
                returning.Add(ReleaseKey(gone.Location, gone.DeviceName, gone.Serial));
            }
        }
        foreach (var kv in exclusions)
        {
            if (!kv.Value.PerDevice && reopened.Contains(kv.Value.DetectorName) && !delta.Remove.Contains(kv.Key))
            {
                var location = returning.Contains(ReleaseKey(kv.Value.Location, kv.Value.DeviceName, kv.Value.Serial)) ? "" : kv.Value.Location;
                delta.Add.Add(new KeyValuePair<string, OpenRgbDetectorExclusion>(kv.Key, Rescoped(kv.Value, perDeviceDetector: kv.Value.DetectorName, location)));
            }
        }

        if (devices.Count == 0)
        {
            return delta;
        }

        // Grouped by detector, not by model: disabling one takes every device
        // it produces with it. Without a map the two groupings are identical.
        // Placeholders and phantoms (0 LEDs) never seed an exclusion; neither
        // does an index-fallback id, which OpenRGB reassigns across bounces so
        // the snapshot could not be matched back to the hardware.
        var byDetector = new Dictionary<string, List<RgbDevice>>(StringComparer.Ordinal);
        foreach (var d in devices)
        {
            if (d.LedCount <= 0 || string.IsNullOrEmpty(d.Name))
            {
                continue;
            }
            var key = OpenRgbDetectorMap.Resolve(detectorMap, d.Name);
            if (!byDetector.TryGetValue(key, out var list))
            {
                list = new List<RgbDevice>();
                byDetector[key] = list;
            }
            list.Add(d);
        }

        foreach (var group in byDetector)
        {
            // Keep MSI 761 boards loaded in OpenRGB while running a user-selected built-in effect
            // so live UpdateMode / SaveMode changes apply immediately without bouncing the daemon.
            if (group.Key == OpenRgbGamepadDefaults.Msi761Detector
                && settings.Devices.MsiMysticLightLighting.HardwareModeActive)
            {
                continue;
            }

            var allExcludable = true;
            foreach (var d in group.Value)
            {
                if (!d.HasStableHardwareId || !OpenRgbZoneSupport.IsFullyUncontrolled(d, settings))
                {
                    allExcludable = false;
                    break;
                }
            }
            // A device of a reopened detector comes back undetected, so the live group is not the whole detector.
            if (!allExcludable || reopened.Contains(group.Key))
            {
                AddPerDevice(group.Key, group.Value, devices, settings, exclusions, delta);
                continue;
            }

            var detectorName = group.Key;
            // Devices of this detector already released alone are undetected, so they join the detector-wide exclusion here.
            foreach (var kv in exclusions)
            {
                if (kv.Value.ReleasedFromDetector == detectorName && !delta.Remove.Contains(kv.Key) && !group.Value.Exists(d => d.StableId == kv.Key))
                {
                    delta.Add.Add(new KeyValuePair<string, OpenRgbDetectorExclusion>(kv.Key, Rescoped(kv.Value, perDeviceDetector: "", kv.Value.Location)));
                }
            }
            foreach (var d in group.Value)
            {
                var baseId = d.StableId;
                // Apply runs Add before Remove, so an Add here would be
                // discarded while UncontrolledAdds still re-added the base id.
                if (delta.Remove.Contains(baseId))
                {
                    continue;
                }
                if (exclusions.TryGetValue(baseId, out var existing) && !existing.PerDevice)
                {
                    // Repair turns a device name stored as the detector into the detector name.
                    // Heal swaps a stored detector the fork no longer registers for the live one.
                    // An unknown registered set heals nothing.
                    var repair = existing.DetectorName == d.Name && detectorName != d.Name;
                    var heal = registeredDetectors is { Count: > 0 }
                        && !registeredDetectors.Contains(existing.DetectorName)
                        && existing.DetectorName != detectorName;
                    if (!repair && !heal)
                    {
                        continue;
                    }
                }
                delta.Add.Add(new KeyValuePair<string, OpenRgbDetectorExclusion>(baseId, new OpenRgbDetectorExclusion
                {
                    DetectorName = detectorName,
                    DeviceName = d.Name,
                    Vendor = d.Vendor,
                    Serial = d.Serial,
                    Location = d.Location,
                    LedCount = d.LedCount,
                    Type = d.Type,
                    Zones = OpenRgbZoneSupport.IsSplitMotherboard(d) ? SnapshotZones(d) : null,
                }));
                if (!uncontrolled.Contains(baseId))
                {
                    delta.UncontrolledAdds.Add(baseId);
                }
            }
        }

        return delta;
    }

    /// <summary>
    /// Releases each fully uncontrolled device of a detector that keeps other devices in control, by its location, name
    /// and serial. A device another live device matches on all three is skipped: the daemon would release both.
    /// </summary>
    private static void AddPerDevice(string detectorName, List<RgbDevice> group, IReadOnlyList<RgbDevice> devices, NexusSettings settings,
        Dictionary<string, OpenRgbDetectorExclusion> exclusions, Delta delta)
    {
        foreach (var d in group)
        {
            if (!d.HasStableHardwareId || string.IsNullOrEmpty(d.Location) || !OpenRgbZoneSupport.IsFullyUncontrolled(d, settings)
                || delta.Remove.Contains(d.StableId))
            {
                continue;
            }
            var shared = false;
            foreach (var other in devices)
            {
                if (!ReferenceEquals(other, d) && other.Location == d.Location && other.Name == d.Name && other.Serial == d.Serial)
                {
                    shared = true;
                    break;
                }
            }
            if (shared)
            {
                continue;
            }
            if (exclusions.TryGetValue(d.StableId, out var existing) && existing.PerDevice
                && existing.Location == d.Location && existing.DeviceName == d.Name && existing.Serial == d.Serial)
            {
                continue;
            }
            delta.Add.Add(new KeyValuePair<string, OpenRgbDetectorExclusion>(d.StableId, new OpenRgbDetectorExclusion
            {
                ReleasedFromDetector = detectorName,
                DeviceName = d.Name,
                Vendor = d.Vendor,
                Serial = d.Serial,
                Location = d.Location,
                LedCount = d.LedCount,
                Type = d.Type,
                Zones = OpenRgbZoneSupport.IsSplitMotherboard(d) ? SnapshotZones(d) : null,
            }));
            if (!settings.Devices.UncontrolledLightingDevices.Contains(d.StableId))
            {
                delta.UncontrolledAdds.Add(d.StableId);
            }
        }
    }

    private static string DetectorOf(OpenRgbDetectorExclusion e) => e.PerDevice ? e.ReleasedFromDetector : e.DetectorName;

    private static string ReleaseKey(string location, string name, string serial) => $"{location}\n{name}\n{serial}";

    /// <summary>A copy that is per-device for <paramref name="perDeviceDetector"/>, or detector-wide when it is empty.</summary>
    private static OpenRgbDetectorExclusion Rescoped(OpenRgbDetectorExclusion e, string perDeviceDetector, string location) => new()
    {
        ExtensionData = e.ExtensionData,
        DetectorName = perDeviceDetector.Length > 0 ? "" : DetectorOf(e),
        ReleasedFromDetector = perDeviceDetector,
        DeviceName = e.DeviceName,
        Vendor = e.Vendor,
        Serial = e.Serial,
        Location = location,
        LedCount = e.LedCount,
        Type = e.Type,
        Zones = e.Zones,
    };

    /// <summary>The devices the daemon releases one by one (<c>Detectors.released_devices</c>): every per-device exclusion with a location.</summary>
    public static List<(string Location, string Name, string Serial)> ReleasedDevices(NexusSettings settings)
    {
        var devices = new List<(string Location, string Name, string Serial)>();
        foreach (var e in settings.Devices.OpenRgbDetectorExclusions.Values)
        {
            var device = (e.Location, e.DeviceName, e.Serial);
            if (e.PerDevice && e.Location.Length > 0 && !devices.Contains(device))
            {
                devices.Add(device);
            }
        }
        return devices;
    }
}
