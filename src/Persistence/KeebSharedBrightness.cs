using System;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Zones;

namespace Nexus.Service.Persistence;

/// <summary>
/// The keeb has one brightness: Keeb.FirmwareLighting.Brightness. The device page slider, every keeb
/// zone card and the streamed frames all read it, and a write also lands in the firmware byte. The
/// per-zone level stored in Devices.LightingDevicePrefs is no longer read for keeb zones.
/// </summary>
public static class KeebSharedBrightness
{
    /// <summary>The schema version that carries the fold; a profile file below it is unfolded.</summary>
    public const int SchemaVersion = 33;

    private const string HubPrefix = "keeb:";
    private const string KeysSuffix = ":keys";

    /// <summary>The shared level, clamped to a percent.</summary>
    public static int Percent(NexusSettings settings) =>
        Math.Clamp(settings.Keeb.FirmwareLighting.Brightness, 0, 100);

    /// <summary>True for a keeb card or zone id (the hub id and its zones share the prefix).</summary>
    public static bool IsKeebZoneId(string id) => id.StartsWith(HubPrefix, StringComparison.Ordinal);

    /// <summary>The first keeb id by ordinal order, so a preset with several picks the same one every time.</summary>
    public static string? FirstKeebZoneId(System.Collections.Generic.IEnumerable<string> ids)
    {
        string? first = null;
        foreach (var id in ids)
        {
            if (IsKeebZoneId(id) && (first is null || string.CompareOrdinal(id, first) < 0))
            {
                first = id;
            }
        }
        return first;
    }

    /// <summary>The keys zone level that scaled the stream; a zone that never showed (disabled, uncontrolled, Lighting off) counts as full.</summary>
    public static int KeysZoneLevel(NexusSettings settings) =>
        FindKeysZone(settings.Devices.LightingDevicePrefs, settings) is { } zone ? zone.Level : 100;

    /// <summary>One-time fold of the keys zone level into the shared one; the zone is then reset to full and the factor kept for profile files, so a re-run is a no-op.</summary>
    public static bool Apply(NexusSettings? doc)
    {
        if (doc is null)
        {
            return false;
        }
        var firmware = Math.Clamp(doc.Keeb.FirmwareLighting.Brightness, 0, 100);
        var changed = FoldPresets(doc, firmware);
        if (FindKeysZone(doc.Devices.LightingDevicePrefs, doc) is not { } zone)
        {
            return changed;
        }
        if (zone.Level != 100 && Scaled(doc, doc.Devices.DisabledLightingDevices, doc.Devices.UncontrolledLightingDevices, zone.Id))
        {
            changed |= Fold(doc, zone.Level);
            doc.KeebSharedBrightnessFoldPercent = zone.Level;
        }
        if (zone.Pref.Brightness != 100)
        {
            zone.Pref.Brightness = 100;
            changed = true;
        }
        return changed;
    }

    /// <summary>A preset holds its own per-zone levels, so each one gets the same fold the settings get: its keys level times the firmware level when that zone scaled the stream, else the firmware level.</summary>
    private static bool FoldPresets(NexusSettings doc, int firmware)
    {
        var changed = false;
        foreach (var preset in doc.Lighting.LayoutPresets)
        {
            if (preset.DevicePrefs is not { } prefs || FirstKeebZoneId(prefs.Keys) is null)
            {
                continue;
            }
            var value = firmware;
            if (FindKeysZone(prefs, doc) is { } zone
                && Scaled(doc, preset.DisabledDevices ?? [], preset.UncontrolledDevices ?? [], zone.Id))
            {
                value = (int)Math.Round(zone.Level * firmware / 100.0);
            }
            foreach (var kv in prefs)
            {
                if (kv.Value is not null && IsKeebZoneId(kv.Key) && kv.Value.Brightness != value)
                {
                    kv.Value.Brightness = value;
                    changed = true;
                }
            }
        }
        return changed;
    }

    /// <summary>Folds the recorded factor into a profile file below <see cref="SchemaVersion"/> and stamps it; zone levels never travel with a profile.</summary>
    public static bool ApplyProfile(NexusSettings? data, int factorPercent)
    {
        if (data is null || data.SchemaVersion >= SchemaVersion)
        {
            return false;
        }
        Fold(data, Math.Clamp(factorPercent, 0, 100));
        data.SchemaVersion = SchemaVersion;
        return true;
    }

    private static bool Fold(NexusSettings doc, int factorPercent)
    {
        var firmware = Math.Clamp(doc.Keeb.FirmwareLighting.Brightness, 0, 100);
        var shared = (int)Math.Round(factorPercent * firmware / 100.0);
        if (shared == doc.Keeb.FirmwareLighting.Brightness)
        {
            return false;
        }
        doc.Keeb.FirmwareLighting.Brightness = shared;
        return true;
    }

    private static bool Scaled(NexusSettings settings, System.Collections.Generic.List<string> disabled, System.Collections.Generic.List<string> uncontrolled, string zoneId) =>
        FeatureGates.LightingOf(settings) && !disabled.Contains(zoneId) && !uncontrolled.Contains(zoneId);

    private readonly record struct KeysZone(string Id, LightingDevicePreference Pref)
    {
        public int Level => Math.Clamp(Pref.Brightness, 0, 100);
    }

    /// <summary>No hub is connected while settings load, so the keeb is the first by ordinal id among those with a partition or keys level, and its keys zone is the first partition zone over the keys segment (the default keys card without one).</summary>
    private static KeysZone? FindKeysZone(System.Collections.Generic.Dictionary<string, LightingDevicePreference> prefs, NexusSettings settings)
    {
        string? hub = null;
        foreach (var id in settings.Devices.ZonePartitions.Keys)
        {
            Consider(id, ref hub);
        }
        foreach (var id in prefs.Keys)
        {
            if (id.EndsWith(KeysSuffix, StringComparison.Ordinal))
            {
                Consider(id[..^KeysSuffix.Length], ref hub);
            }
        }
        if (hub is null)
        {
            return null;
        }
        var zoneId = hub + KeysSuffix;
        if (settings.Devices.ZonePartitions.TryGetValue(hub, out var defs) && defs is { Count: > 0 })
        {
            zoneId = null;
            for (var i = 0; i < defs.Count && zoneId is null; i++)
            {
                foreach (var slice in defs[i].Slices)
                {
                    if (slice.Segment == KeebZoneSupport.KeysSegment)
                    {
                        zoneId = ZoneResolution.CustomZoneId(hub, i);
                        break;
                    }
                }
            }
        }
        if (zoneId is null
            || !prefs.TryGetValue(zoneId, out var pref) || pref is null)
        {
            return null;
        }
        return new KeysZone(zoneId, pref);
    }

    private static void Consider(string id, ref string? hub)
    {
        if (id.StartsWith(HubPrefix, StringComparison.Ordinal)
            && (hub is null || string.CompareOrdinal(id, hub) < 0))
        {
            hub = id;
        }
    }
}
