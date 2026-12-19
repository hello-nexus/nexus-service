using System;
using System.Collections.Generic;
using Nexus.Service.Lighting.Scene;
using Nexus.Service.Persistence;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>
/// One-time idempotent remap of saved per-zone keys for MSI MS-7E56
/// motherboards after the phantom JAF zone is removed from openrgb-headless.
///
/// Old layout: JAF followed by JARGB headers.
/// New layout: JARGB headers only (each shifted down by one slot; JAF dropped).
///
/// Runs at device enumeration (after <see cref="SplitMotherboardDeviceMigration"/>
/// and before RESIZEZONE, uncontrolled checks, and frame building) and gates on
/// proof of the old layout (presence of the trailing old-layout zone key) plus a
/// persisted migrated-board marker. A new-layout install with no old-layout
/// evidence records the settled marker without remapping so subsequent refresh
/// ticks stop scanning. 3D scene bindings remap separately outside the config
/// store lock with their own scene-document marker and old-layout evidence gate
/// to avoid lock-order inversion with <see cref="LightingSceneService"/> and
/// prevent double-shifting if settings persistence fails.
///
/// Downgrade behavior: if the user rolls back to an older daemon that re-exposes
/// JAF after this migration has run, the migrated keys remain at their shifted
/// slots and will appear offset by one until returning to the updated daemon;
/// the migration does not undo itself or re-run.
/// </summary>
public static class Msi761JafRemovedMigration
{
    private const char JafZoneDigit = '0';
    private const char LastOldZoneDigit = '3';

    /// <summary>
    /// True only for an MSI motherboard reporting the post-fix JARGB-only zone
    /// list (no JAF). Every other MSI controller in this family exposes JAF
    /// first, and only this controller uses these exact zone names.
    /// </summary>
    public static bool IsTargetBoard(RgbDevice d) =>
        d.Type == 0
        && string.Equals(d.Vendor, "MSI", StringComparison.OrdinalIgnoreCase)
        && d.Zones.Count == 3
        && string.Equals(d.Zones[0].Name, "JARGB 1", StringComparison.Ordinal)
        && string.Equals(d.Zones[1].Name, "JARGB 2", StringComparison.Ordinal)
        && string.Equals(d.Zones[2].Name, "JARGB 3", StringComparison.Ordinal);

    /// <summary>
    /// Read-only probe so callers can guard <see cref="IConfigStore.Update"/>
    /// without mutating the shared settings snapshot outside the store lock
    /// and without touching <see cref="LightingSceneStore"/>.
    /// </summary>
    public static bool NeedsApply(NexusSettings settings, IReadOnlyList<RgbDevice> devices)
    {
        var devicesDone = settings.Devices.Msi761JafRemovedMigrated;
        var lightingDone = settings.Lighting.Msi761JafRemovedMigrated;

        foreach (var d in devices)
        {
            if (!IsTargetBoard(d))
                continue;
            var baseId = d.StableId;
            if (!ContainsId(devicesDone, baseId))
                return true;
            if (!ContainsId(lightingDone, baseId) && HasOldLightingEvidence(settings.Lighting, baseId))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Remaps all per-zone settings for any detected target board that shows
    /// old-layout evidence, and records the settled marker so new-layout
    /// installs stop scanning on future refresh ticks. Must be called inside
    /// <see cref="IConfigStore.Update"/>; call <see cref="ApplyScene"/>
    /// separately outside the config lock.
    /// </summary>
    public static bool Apply(NexusSettings settings, IReadOnlyList<RgbDevice> devices)
    {
        var changed = false;
        HashSet<string>? otherDeviceIds = null;

        foreach (var d in devices)
        {
            if (!IsTargetBoard(d))
                continue;
            var baseId = d.StableId;
            var devicesPending = !ContainsId(settings.Devices.Msi761JafRemovedMigrated, baseId);
            var lightingPending = !ContainsId(settings.Lighting.Msi761JafRemovedMigrated, baseId);
            if (!devicesPending && !lightingPending)
                continue;

            otherDeviceIds ??= CollectOtherDeviceIds(devices);

            if (devicesPending)
            {
                var hasEvidence = HasOldDevicesEvidence(settings.Devices, baseId)
                    || HasOldLightingEvidence(settings.Lighting, baseId);

                if (hasEvidence)
                {
                    RemapDevices(settings.Devices, baseId, otherDeviceIds);
                    if (!ContainsId(settings.Devices.Msi761JafRemovedRemapped, baseId))
                        settings.Devices.Msi761JafRemovedRemapped = AppendId(settings.Devices.Msi761JafRemovedRemapped, baseId);
                    if (lightingPending)
                        RemapLighting(settings.Lighting, baseId, otherDeviceIds);
                }

                settings.Devices.Msi761JafRemovedMigrated = AppendId(settings.Devices.Msi761JafRemovedMigrated, baseId);
                if (lightingPending)
                    settings.Lighting.Msi761JafRemovedMigrated = AppendId(settings.Lighting.Msi761JafRemovedMigrated, baseId);
                changed = true;
            }
            else if (HasOldLightingEvidence(settings.Lighting, baseId))
            {
                RemapLighting(settings.Lighting, baseId, otherDeviceIds);
                settings.Lighting.Msi761JafRemovedMigrated = AppendId(settings.Lighting.Msi761JafRemovedMigrated, baseId);
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>
    /// Remaps 3D scene bindings in <c>lighting-scene.json</c> outside the
    /// config store lock, serialized with <see cref="Nexus.Service.Routes.LightingSceneRoutes.SceneWriteLock"/>.
    /// Treats either trailing old-layout binding evidence or
    /// <paramref name="remappedBaseIds"/> (device-level upgrade proof) as
    /// evidence to remap, and records a settled scene marker on new-layout
    /// installs so subsequent refresh ticks skip loading or cloning the scene.
    /// </summary>
    public static bool ApplyScene(LightingSceneStore? sceneStore, IReadOnlyList<RgbDevice> devices, IReadOnlyList<string>? remappedBaseIds = null)
    {
        if (sceneStore is null || devices.Count == 0)
            return false;

        var anyPending = false;
        foreach (var d in devices)
        {
            if (IsTargetBoard(d) && !sceneStore.IsMsi761JafRemovedMigrated(d.StableId))
            {
                anyPending = true;
                break;
            }
        }
        if (!anyPending)
            return false;

        lock (Nexus.Service.Routes.LightingSceneRoutes.SceneWriteLock)
        {
            var sceneDoc = sceneStore.Load();
            var changed = false;
            HashSet<string>? otherDeviceIds = null;

            foreach (var d in devices)
            {
                if (!IsTargetBoard(d))
                    continue;
                var baseId = d.StableId;
                if (ContainsId(sceneDoc.Msi761JafRemovedMigrated, baseId))
                    continue;

                var hasEvidence = HasOldSceneEvidence(sceneDoc, baseId) || ContainsId(remappedBaseIds, baseId);
                if (hasEvidence)
                {
                    otherDeviceIds ??= CollectOtherDeviceIds(devices);
                    RemapSceneBindings(sceneDoc, baseId, otherDeviceIds);
                }

                sceneDoc.Msi761JafRemovedMigrated = AppendId(sceneDoc.Msi761JafRemovedMigrated, baseId);
                changed = true;
            }

            if (changed)
            {
                sceneStore.Save(sceneDoc);
            }
            return changed;
        }
    }

    /// <summary>
    /// Remaps a profile's <see cref="LightingSettings"/> when loaded on an
    /// install whose device previously upgraded from the old layout
    /// (<see cref="DevicesSettings.Msi761JafRemovedRemapped"/>). Profiles
    /// created or reset after migration already carry the lighting marker;
    /// profiles without it predate the migration and remap even when they only
    /// hold keys on earlier JARGB slots without a trailing old-layout key.
    /// </summary>
    public static bool ApplyLightingForMigratedDevices(LightingSettings lighting, IReadOnlyList<string> remappedBaseIds)
    {
        if (remappedBaseIds is null || remappedBaseIds.Count == 0)
            return false;

        var changed = false;
        foreach (var baseId in remappedBaseIds)
        {
            if (string.IsNullOrEmpty(baseId) || ContainsId(lighting.Msi761JafRemovedMigrated, baseId))
                continue;

            RemapLighting(lighting, baseId, null);
            lighting.Msi761JafRemovedMigrated = AppendId(lighting.Msi761JafRemovedMigrated, baseId);
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// Matches a zone key belonging strictly to <paramref name="baseId"/>
    /// (exact base prefix followed by a single zone digit and optional
    /// colon-delimited child suffix). Keys that collide with another live
    /// device's whole stable id are left untouched.
    /// </summary>
    internal static bool TryRemapKey(string key, string baseId, out string? mapped, HashSet<string>? otherDeviceIds = null)
    {
        mapped = null;
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(baseId))
            return false;

        if (otherDeviceIds is not null && otherDeviceIds.Contains(key))
            return false;

        var prefixLen = baseId.Length;
        if (key.Length < prefixLen + 2
            || !key.StartsWith(baseId, StringComparison.Ordinal)
            || key[prefixLen] != '-')
        {
            return false;
        }

        var digit = key[prefixLen + 1];
        if (digit < JafZoneDigit || digit > LastOldZoneDigit)
            return false;

        var tailIdx = prefixLen + 2;
        if (tailIdx < key.Length && key[tailIdx] != ':')
            return false;

        if (digit == JafZoneDigit)
        {
            mapped = null;
            return true;
        }

        var newIdx = (digit - '0') - 1;
        mapped = tailIdx < key.Length
            ? $"{baseId}-{newIdx}{key[tailIdx..]}"
            : $"{baseId}-{newIdx}";
        return true;
    }

    internal static bool IsOldTrailingZoneKey(string? key, string baseId)
    {
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(baseId))
            return false;
        var prefixLen = baseId.Length;
        if (key.Length < prefixLen + 2
            || !key.StartsWith(baseId, StringComparison.Ordinal)
            || key[prefixLen] != '-'
            || key[prefixLen + 1] != LastOldZoneDigit)
        {
            return false;
        }
        var tailIdx = prefixLen + 2;
        return tailIdx == key.Length || key[tailIdx] == ':';
    }

    private static bool HasOldDevicesEvidence(DevicesSettings devices, string baseId) =>
        HasOldKey(devices.ZoneLedCounts.Keys, baseId)
        || HasOldKey(devices.MappingKnownDevices, baseId)
        || HasOldKey(devices.LightingDevicePrefs.Keys, baseId)
        || HasOldKey(devices.DisabledLightingDevices, baseId)
        || HasOldKey(devices.UncontrolledLightingDevices, baseId)
        || HasOldKey(devices.SaveToDeviceLightingDevices, baseId)
        || HasOldKey(devices.SamplingModes.Keys, baseId)
        || HasOldKey(devices.ColorSamplingModes.Keys, baseId)
        || HasOldKey(devices.LightingMaxRates.Keys, baseId)
        || HasOldKey(devices.ZonePartitions.Keys, baseId)
        || HasOldKey(devices.PortChains.Keys, baseId)
        || HasOldKey(devices.DeviceLedOverrides.Keys, baseId)
        || HasOldKey(devices.DeviceAspectRatios.Keys, baseId)
        || HasOldKey(devices.AppliedMappings.Keys, baseId)
        || HasOldKey(devices.LedGroups.Keys, baseId)
        || HasOldKey(devices.MappingAutoApplyDeclined, baseId);

    private static bool HasOldLightingEvidence(LightingSettings lighting, string baseId)
    {
        if (HasOldKey(lighting.DeviceLayouts.Keys, baseId)
            || HasOldKey(lighting.DevicePins.Keys, baseId)
            || HasOldKey(lighting.DeviceNames.Keys, baseId)
            || HasOldKey(lighting.LedColorLocks.Keys, baseId)
            || HasOldKey(lighting.KeyReactions.Keys, baseId)
            || HasOldKey(lighting.BrightnessScale.Keys, baseId)
            || HasOldKey(lighting.SpeedScale.Keys, baseId)
            || (lighting.StaticDeviceLooks is not null && HasOldKey(lighting.StaticDeviceLooks.Keys, baseId)))
        {
            return true;
        }

        if (HasOldGroupEvidence(lighting.DeviceGroups, baseId)
            || HasOldGroupEvidence(lighting.DeviceStacks, baseId))
        {
            return true;
        }

        foreach (var preset in lighting.LayoutPresets)
        {
            if (HasOldKey(preset.Layouts.Keys, baseId)
                || (preset.DisabledDevices is not null && HasOldKey(preset.DisabledDevices, baseId))
                || (preset.UncontrolledDevices is not null && HasOldKey(preset.UncontrolledDevices, baseId))
                || (preset.DevicePins is not null && HasOldKey(preset.DevicePins.Keys, baseId))
                || (preset.DevicePrefs is not null && HasOldKey(preset.DevicePrefs.Keys, baseId))
                || (preset.StaticDeviceLooks is not null && HasOldKey(preset.StaticDeviceLooks.Keys, baseId)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasOldGroupEvidence(List<DeviceGroup> groups, string baseId)
    {
        foreach (var group in groups)
        {
            if (IsOldTrailingZoneKey(group.After, baseId) || HasOldKey(group.Members, baseId))
                return true;
        }
        return false;
    }

    private static bool HasOldSceneEvidence(LightingSceneDoc? sceneDoc, string baseId)
    {
        if (sceneDoc is null)
            return false;
        foreach (var binding in sceneDoc.Bindings)
        {
            if (IsOldTrailingZoneKey(binding.DeviceId, baseId))
                return true;
        }
        return false;
    }

    private static bool HasOldKey(IEnumerable<string> keys, string baseId)
    {
        foreach (var key in keys)
        {
            if (IsOldTrailingZoneKey(key, baseId))
                return true;
        }
        return false;
    }

    private static bool RemapSceneBindings(LightingSceneDoc sceneDoc, string baseId, HashSet<string>? otherDeviceIds)
    {
        var anyMatch = false;
        foreach (var binding in sceneDoc.Bindings)
        {
            if (TryRemapKey(binding.DeviceId, baseId, out _, otherDeviceIds))
            {
                anyMatch = true;
                break;
            }
        }
        if (!anyMatch)
            return false;

        var next = new List<SceneBinding>(sceneDoc.Bindings.Count);
        foreach (var binding in sceneDoc.Bindings)
        {
            if (TryRemapKey(binding.DeviceId, baseId, out var mapped, otherDeviceIds))
            {
                if (mapped is not null)
                {
                    binding.DeviceId = mapped;
                    next.Add(binding);
                }
            }
            else
            {
                next.Add(binding);
            }
        }
        sceneDoc.Bindings = next;
        return true;
    }

    private static HashSet<string> CollectOtherDeviceIds(IReadOnlyList<RgbDevice> devices)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in devices)
        {
            if (!IsTargetBoard(d) && !string.IsNullOrEmpty(d.StableId))
                ids.Add(d.StableId);
        }
        return ids;
    }

    private static void RemapLighting(LightingSettings lighting, string baseId, HashSet<string>? otherDeviceIds)
    {
        lighting.DeviceLayouts = RemapDict(lighting.DeviceLayouts, baseId, otherDeviceIds);
        lighting.DevicePins = RemapDict(lighting.DevicePins, baseId, otherDeviceIds);
        lighting.DeviceNames = RemapDict(lighting.DeviceNames, baseId, otherDeviceIds);
        lighting.LedColorLocks = RemapDict(lighting.LedColorLocks, baseId, otherDeviceIds);
        lighting.KeyReactions = RemapDict(lighting.KeyReactions, baseId, otherDeviceIds);
        lighting.BrightnessScale = RemapDict(lighting.BrightnessScale, baseId, otherDeviceIds);
        lighting.SpeedScale = RemapDict(lighting.SpeedScale, baseId, otherDeviceIds);
        if (lighting.StaticDeviceLooks is not null)
            lighting.StaticDeviceLooks = RemapDict(lighting.StaticDeviceLooks, baseId, otherDeviceIds);

        RemapGroups(lighting.DeviceGroups, baseId, otherDeviceIds);
        RemapGroups(lighting.DeviceStacks, baseId, otherDeviceIds);

        foreach (var preset in lighting.LayoutPresets)
        {
            preset.Layouts = RemapDict(preset.Layouts, baseId, otherDeviceIds);
            if (preset.DisabledDevices is not null)
                preset.DisabledDevices = RemapList(preset.DisabledDevices, baseId, otherDeviceIds);
            if (preset.UncontrolledDevices is not null)
                preset.UncontrolledDevices = RemapList(preset.UncontrolledDevices, baseId, otherDeviceIds);
            if (preset.DevicePins is not null)
                preset.DevicePins = RemapDict(preset.DevicePins, baseId, otherDeviceIds);
            if (preset.DevicePrefs is not null)
                preset.DevicePrefs = RemapDict(preset.DevicePrefs, baseId, otherDeviceIds);
            if (preset.StaticDeviceLooks is not null)
                preset.StaticDeviceLooks = RemapDict(preset.StaticDeviceLooks, baseId, otherDeviceIds);
        }
    }

    private static void RemapDevices(DevicesSettings devices, string baseId, HashSet<string>? otherDeviceIds)
    {
        devices.ZoneLedCounts = RemapDict(devices.ZoneLedCounts, baseId, otherDeviceIds);
        devices.LightingDevicePrefs = RemapDict(devices.LightingDevicePrefs, baseId, otherDeviceIds);
        devices.DisabledLightingDevices = RemapList(devices.DisabledLightingDevices, baseId, otherDeviceIds);
        devices.UncontrolledLightingDevices = RemapList(devices.UncontrolledLightingDevices, baseId, otherDeviceIds);
        devices.SaveToDeviceLightingDevices = RemapList(devices.SaveToDeviceLightingDevices, baseId, otherDeviceIds);
        devices.SamplingModes = RemapDict(devices.SamplingModes, baseId, otherDeviceIds);
        devices.ColorSamplingModes = RemapDict(devices.ColorSamplingModes, baseId, otherDeviceIds);
        devices.LightingMaxRates = RemapDict(devices.LightingMaxRates, baseId, otherDeviceIds);
        devices.ZonePartitions = RemapDict(devices.ZonePartitions, baseId, otherDeviceIds);
        devices.PortChains = RemapDict(devices.PortChains, baseId, otherDeviceIds);
        devices.DeviceLedOverrides = RemapDict(devices.DeviceLedOverrides, baseId, otherDeviceIds);
        devices.DeviceAspectRatios = RemapDict(devices.DeviceAspectRatios, baseId, otherDeviceIds);
        devices.AppliedMappings = RemapDict(devices.AppliedMappings, baseId, otherDeviceIds);
        devices.LedGroups = RemapDict(devices.LedGroups, baseId, otherDeviceIds);
        devices.MappingAutoApplyDeclined = RemapList(devices.MappingAutoApplyDeclined, baseId, otherDeviceIds);
        devices.MappingKnownDevices = RemapList(devices.MappingKnownDevices, baseId, otherDeviceIds);
    }

    private static void RemapGroups(List<DeviceGroup> groups, string baseId, HashSet<string>? otherDeviceIds)
    {
        foreach (var group in groups)
        {
            group.Members = RemapList(group.Members, baseId, otherDeviceIds);
            if (group.After is not null && TryRemapKey(group.After, baseId, out var mappedAfter, otherDeviceIds))
            {
                group.After = mappedAfter;
            }
        }
    }

    private static Dictionary<string, T> RemapDict<T>(Dictionary<string, T> source, string baseId, HashSet<string>? otherDeviceIds)
    {
        if (source.Count == 0)
            return source;

        var anyMatch = false;
        foreach (var key in source.Keys)
        {
            if (TryRemapKey(key, baseId, out _, otherDeviceIds))
            {
                anyMatch = true;
                break;
            }
        }
        if (!anyMatch)
            return source;

        var next = new Dictionary<string, T>(source.Count, source.Comparer);
        // Copy untouched entries first so a shifted key never clobbers another live device's colliding id.
        foreach (var (key, value) in source)
        {
            if (!TryRemapKey(key, baseId, out _, otherDeviceIds))
            {
                next[key] = value;
            }
        }
        foreach (var (key, value) in source)
        {
            if (TryRemapKey(key, baseId, out var mapped, otherDeviceIds)
                && mapped is not null
                && !next.ContainsKey(mapped))
            {
                next[mapped] = value;
            }
        }
        return next;
    }

    private static List<string> RemapList(List<string> source, string baseId, HashSet<string>? otherDeviceIds)
    {
        if (source.Count == 0)
            return source;

        var anyMatch = false;
        foreach (var item in source)
        {
            if (TryRemapKey(item, baseId, out _, otherDeviceIds))
            {
                anyMatch = true;
                break;
            }
        }
        if (!anyMatch)
            return source;

        var next = new List<string>(source.Count);
        foreach (var item in source)
        {
            if (TryRemapKey(item, baseId, out var mapped, otherDeviceIds))
            {
                if (mapped is not null && !next.Contains(mapped))
                    next.Add(mapped);
            }
            else if (!next.Contains(item))
            {
                next.Add(item);
            }
        }
        return next;
    }

    private static bool ContainsId(IReadOnlyList<string>? list, string baseId)
    {
        if (list is null)
            return false;
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], baseId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static List<string> AppendId(List<string>? list, string baseId)
    {
        var next = new List<string>((list?.Count ?? 0) + 1);
        if (list is not null)
            next.AddRange(list);
        next.Add(baseId);
        return next;
    }
}
