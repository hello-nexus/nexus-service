using System.Collections.Generic;

namespace Nexus.Service.Persistence;

/// <summary>True when <paramref name="key"/> is remapped; a null <paramref name="mapped"/> drops it.</summary>
public delegate bool KeyRemapper(string key, out string? mapped);

/// <summary>
/// Rewrites saved device/zone id keys. Collections are replaced, never mutated, and returned as-is when no key
/// matches; an untouched key is copied first so a remapped key never clobbers another device's entry.
/// </summary>
public static class SettingsKeyRemap
{
    public static Dictionary<string, T> RemapDict<T>(Dictionary<string, T> source, KeyRemapper remap)
    {
        if (source.Count == 0)
            return source;

        var anyMatch = false;
        foreach (var key in source.Keys)
        {
            if (remap(key, out _))
            {
                anyMatch = true;
                break;
            }
        }
        if (!anyMatch)
            return source;

        var next = new Dictionary<string, T>(source.Count, source.Comparer);
        foreach (var (key, value) in source)
        {
            if (!remap(key, out _))
            {
                next[key] = value;
            }
        }
        foreach (var (key, value) in source)
        {
            if (remap(key, out var mapped)
                && mapped is not null
                && !next.ContainsKey(mapped))
            {
                next[mapped] = value;
            }
        }
        return next;
    }

    public static List<string> RemapList(List<string> source, KeyRemapper remap)
    {
        if (source.Count == 0)
            return source;

        var anyMatch = false;
        foreach (var item in source)
        {
            if (remap(item, out _))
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
            if (remap(item, out var mapped))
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

    /// <summary>Every id-keyed field of every layout preset.</summary>
    public static void RemapPresets(List<LayoutPreset> presets, KeyRemapper remap)
    {
        foreach (var preset in presets)
        {
            preset.Layouts = RemapDict(preset.Layouts, remap);
            if (preset.DisabledDevices is not null)
                preset.DisabledDevices = RemapList(preset.DisabledDevices, remap);
            if (preset.UncontrolledDevices is not null)
                preset.UncontrolledDevices = RemapList(preset.UncontrolledDevices, remap);
            if (preset.DevicePins is not null)
                preset.DevicePins = RemapDict(preset.DevicePins, remap);
            if (preset.DevicePrefs is not null)
                preset.DevicePrefs = RemapDict(preset.DevicePrefs, remap);
            if (preset.StaticDeviceLooks is not null)
                preset.StaticDeviceLooks = RemapDict(preset.StaticDeviceLooks, remap);
        }
    }
}
