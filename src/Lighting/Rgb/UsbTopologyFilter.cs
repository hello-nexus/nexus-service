using System;
using System.Collections.Generic;
using System.Globalization;
using Nexus.Service.Devices;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>
/// Decides whether a USB topology change warrants an OpenRGB subprocess bounce.
/// Devices are counted per vid/pid/name/serial key, so an equal-count swap and
/// a second key-identical unit (serial-less hardware) both read as changes; a
/// diff is relevant only when a changed key's vendor id is in the OpenRGB
/// detector catalog. An empty catalog fails open (every change is relevant),
/// preserving the old bounce-on-anything behavior.
/// </summary>
public static class UsbTopologyFilter
{
    public static Dictionary<string, int> BuildKeys(IReadOnlyList<UsbDeviceEntry> entries)
    {
        var keys = new Dictionary<string, int>(entries.Count, StringComparer.Ordinal);
        foreach (var e in entries)
        {
            var key = $"{e.VendorId:X4}:{e.ProductId:X4}:{e.Name}:{e.Serial}";
            keys[key] = keys.TryGetValue(key, out var n) ? n + 1 : 1;
        }
        return keys;
    }

    public static (int Added, int Removed, bool Relevant) Classify(
        IReadOnlyDictionary<string, int> previous, IReadOnlyDictionary<string, int> current, IReadOnlySet<int> rgbVendorIds)
    {
        var added = 0;
        var removed = 0;
        var relevant = false;
        foreach (var kv in current)
        {
            previous.TryGetValue(kv.Key, out var before);
            if (kv.Value > before)
            {
                added += kv.Value - before;
                relevant |= IsRelevant(kv.Key, rgbVendorIds);
            }
        }
        foreach (var kv in previous)
        {
            current.TryGetValue(kv.Key, out var after);
            if (kv.Value > after)
            {
                removed += kv.Value - after;
                relevant |= IsRelevant(kv.Key, rgbVendorIds);
            }
        }
        return (added, removed, relevant);
    }

    /// <summary>
    /// Keys newly present whose vid:pid is an exact catalog device OpenRGB
    /// detects (<see cref="Nexus.Service.Peripherals.LightingDevicesCatalog.OpenRgbUsbIds"/>).
    /// Only an arrival can need a re-detect, and only of a known device: the
    /// daemon unregisters removed HID devices itself, and a webcam or headset
    /// from an RGB vendor has nothing to detect.
    /// </summary>
    public static List<string> KnownRgbArrivals(IReadOnlyDictionary<string, int> previous, IReadOnlyDictionary<string, int> current, IReadOnlySet<int> rgbUsbIds)
    {
        var arrivals = new List<string>();
        foreach (var kv in current)
        {
            previous.TryGetValue(kv.Key, out var before);
            if (kv.Value > before && TryVidPid(kv.Key, out var id) && rgbUsbIds.Contains(id))
            {
                arrivals.Add(kv.Key);
            }
        }
        return arrivals;
    }

    /// <summary>Keys of a known RGB device of the vendor that left the bus; a Lightspeed device on its receiver is never re-registered by the daemon hotplug. <paramref name="rgbUsbIds"/> should include the ids of controllers the daemon has registered, since the fork finds some by a generic detector the catalog lacks.</summary>
    public static List<string> KnownRgbRemovals(IReadOnlyDictionary<string, int> previous, IReadOnlyDictionary<string, int> current, IReadOnlySet<int> rgbUsbIds, int vendorId)
    {
        var removals = new List<string>();
        foreach (var kv in previous)
        {
            current.TryGetValue(kv.Key, out var after);
            if (kv.Value > after && TryParseVidPid(kv.Key, out var vid, out _) && vid == vendorId && TryVidPid(kv.Key, out var id) && rgbUsbIds.Contains(id))
            {
                removals.Add(kv.Key);
            }
        }
        return removals;
    }

    /// <summary>True when a Logitech device in the receiver PID range is on the bus; the fork's generic HID++ detector also finds sub-devices behind receivers outside its fixed registrations.</summary>
    public static bool HasLogitechReceiver(IReadOnlyDictionary<string, int> keys)
    {
        foreach (var kv in keys)
        {
            if (kv.Value > 0 && TryParseVidPid(kv.Key, out var vid, out var pid) && vid == 0x046D && pid >= 0xC500 && pid <= 0xC5FF)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>(vid &lt;&lt; 16) | pid parsed from the "VID_xxxx&amp;PID_xxxx" token a registered controller's location carries; false when absent.</summary>
    public static bool TryParseLocationId(string location, out int id)
    {
        id = 0;
        var v = location.IndexOf("VID_", StringComparison.OrdinalIgnoreCase);
        if (v < 0 || location.Length < v + 17 || !location.AsSpan(v + 8, 5).Equals("&PID_", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!int.TryParse(location.AsSpan(v + 4, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var vid)
            || !int.TryParse(location.AsSpan(v + 13, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var pid))
        {
            return false;
        }
        id = (vid << 16) | pid;
        return true;
    }

    /// <summary>Time left before a rescan stamped at <paramref name="lastTicks"/> may run again; zero when none is due or it never ran.</summary>
    public static TimeSpan CooldownRemaining(long lastTicks, long nowTicks, TimeSpan cooldown)
    {
        if (lastTicks == 0)
        {
            return TimeSpan.Zero;
        }
        var remaining = lastTicks + cooldown.Ticks - nowTicks;
        return remaining > 0 ? TimeSpan.FromTicks(remaining) : TimeSpan.Zero;
    }

    /// <summary>"VVVV:PPPP:..." -> vid, pid.</summary>
    public static bool TryParseVidPid(string key, out int vid, out int pid)
    {
        var ok = TryVidPid(key, out var id);
        vid = (id >> 16) & 0xFFFF;
        pid = id & 0xFFFF;
        return ok;
    }

    /// <summary>"VVVV:PPPP:..." -> (vid &lt;&lt; 16) | pid, the shape of <see cref="Nexus.Service.Peripherals.LightingDevicesCatalog.OpenRgbUsbIds"/>.</summary>
    private static bool TryVidPid(string key, out int id)
    {
        id = 0;
        if (key.Length < 9 || key[4] != ':'
            || !int.TryParse(key.AsSpan(0, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var vid)
            || !int.TryParse(key.AsSpan(5, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var pid))
        {
            return false;
        }
        id = (vid << 16) | pid;
        return true;
    }

    private static bool IsRelevant(string key, IReadOnlySet<int> rgbVendorIds)
    {
        if (rgbVendorIds.Count == 0)
        {
            return true;
        }
        return key.Length >= 4
            && int.TryParse(key.AsSpan(0, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var vid)
            && rgbVendorIds.Contains(vid);
    }
}
