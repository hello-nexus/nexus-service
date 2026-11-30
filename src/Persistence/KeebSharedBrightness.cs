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

    /// <summary>
    /// The level the keys zone scaled what the user saw, as a percent. Only the software stream was ever
    /// scaled by it, so a zone that is disabled or uncontrolled, or a Lighting feature that is off, means
    /// the zone level never showed and the firmware level stands alone.
    /// </summary>
    public static int KeysZoneLevel(NexusSettings settings) =>
        FindKeysZone(settings) is { } zone ? zone.Level : 100;

    /// <summary>
    /// One-time fold of the old zone level into the shared one: the keys zone level times the firmware
    /// level, which is the product the keyboard showed while streaming. The underglow zone had its own
    /// level; one shared value cannot keep both, and the keys are what the user judges. The matched zone
    /// level is then reset to full and the factor kept in
    /// <see cref="NexusSettings.KeebSharedBrightnessFoldPercent"/> for the profile files, so running the
    /// fold again is a no-op. True when anything changed.
    /// </summary>
    public static bool Apply(NexusSettings? doc)
    {
        if (doc is null || FindKeysZone(doc) is not { } zone)
        {
            return false;
        }
        var changed = false;
        if (zone.Level != 100 && FeatureGates.LightingOf(doc) && !IsOff(doc, zone.Id))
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

    /// <summary>
    /// Folds <paramref name="factorPercent"/> into a profile file. Zone levels never travel with a profile, so
    /// the factor is the one the workstation fold recorded. A file stamped at the current schema already
    /// holds a folded value (the stamp is written by the fold and by every rewrite of the file) and is left
    /// alone. True when the file changed.
    /// </summary>
    public static bool ApplyProfile(NexusSettings? data, int factorPercent)
    {
        if (data is null || data.SchemaVersion >= NexusSettings.CurrentSchemaVersion)
        {
            return false;
        }
        Fold(data, Math.Clamp(factorPercent, 0, 100));
        data.SchemaVersion = NexusSettings.CurrentSchemaVersion;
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

    private static bool IsOff(NexusSettings settings, string zoneId) =>
        settings.Devices.DisabledLightingDevices.Contains(zoneId)
        || settings.Devices.UncontrolledLightingDevices.Contains(zoneId);

    private readonly record struct KeysZone(string Id, LightingDevicePreference Pref)
    {
        public int Level => Math.Clamp(Pref.Brightness, 0, 100);
    }

    /// <summary>
    /// The keys zone of the keeb the settings describe: no hub is connected while settings load, so the keeb
    /// is the first one by ordinal id among those with a stored partition or keys zone level, and its keys
    /// zone is the first zone of its partition that covers the keys segment (the default keys card without
    /// a partition). Null when that zone has no stored level.
    /// </summary>
    private static KeysZone? FindKeysZone(NexusSettings settings)
    {
        string? hub = null;
        foreach (var id in settings.Devices.ZonePartitions.Keys)
        {
            Consider(id, ref hub);
        }
        foreach (var id in settings.Devices.LightingDevicePrefs.Keys)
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
            || !settings.Devices.LightingDevicePrefs.TryGetValue(zoneId, out var pref) || pref is null)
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
