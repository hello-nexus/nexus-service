using System;
using System.Collections.Generic;
using Nexus.Service.Persistence;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>
/// Game controllers, mice and keyboards whose OpenRGB detectors stay disabled until the user turns
/// the device's card on: the Sony detectors open the gamepad's own HID
/// interface and write its output report, which fights games and Steam Input
/// for the controller. The mouse detectors put the mouse in a software or host
/// control mode in which its buttons or DPI stop working until it re-enumerates.
/// The keyboard detector switches the keyboard to a mode in which its volume dial is dead.
/// A present held-off device shows as a detector-excluded card
/// keyed by <see cref="KeyOf"/>; turning that card on records the detector in
/// <see cref="DevicesSettings.OpenRgbGamepadDetectorsAllowed"/>.
/// </summary>
public static class OpenRgbGamepadDefaults
{
    /// <param name="Detector">REGISTER_*_DETECTOR name in nexus-rgb/openrgb-headless, verbatim.</param>
    /// <param name="Type">OpenRGB device type of the synthesized card.</param>
    /// <param name="UsagePage">Optional HID usage page filter when a VID/PID is shared across controllers.</param>
    /// <param name="Usage">Optional HID usage filter when a VID/PID is shared across controllers.</param>
    public sealed record Entry(
        string Detector,
        string Vendor,
        int VendorId,
        int ProductId,
        uint Type = GamepadType,
        ushort? UsagePage = null,
        ushort? Usage = null);

    /// <summary>OpenRGB DEVICE_TYPE_MOTHERBOARD.</summary>
    private const uint MotherboardType = 0;

    /// <summary>OpenRGB DEVICE_TYPE_GAMEPAD.</summary>
    private const uint GamepadType = 10;

    /// <summary>OpenRGB DEVICE_TYPE_MOUSE.</summary>
    private const uint MouseType = 6;

    /// <summary>OpenRGB DEVICE_TYPE_KEYBOARD.</summary>
    private const uint KeyboardType = 5;

    public const string Msi761Detector = "MSI Mystic Light X870";
    public const int Msi761VendorId = 0x0DB0;
    public const int Msi761ProductId = 0x0076;
    public const ushort Msi761UsagePage = 0xFF00;
    public const ushort Msi761Usage = 0x01;

    private const string KeyPrefix = "openrgb-gamepad-";

    public static readonly IReadOnlyList<Entry> Entries = new Entry[]
    {
        new("Sony DualShock 4", "Sony", 0x054C, 0x05C4),
        new("Sony DualShock 4", "Sony", 0x054C, 0x09CC),
        new("Sony DualShock 4", "Sony", 0x054C, 0x0BA0),
        new("Sony DualSense", "Sony", 0x054C, 0x0CE6),
        new("Sony DualSense Edge", "Sony", 0x054C, 0x0DF2),
        new("GameSir Nova 2 Lite", "GameSir", 0x3537, 0x100F),
        // Mice: OpenRGB control mode breaks their buttons or DPI.
        new("Corsair Katar Pro", "Corsair", 0x1B1C, 0x1B93, MouseType),
        new("Corsair Katar Pro V2", "Corsair", 0x1B1C, 0x1BBA, MouseType),
        new("Corsair Katar Pro XT", "Corsair", 0x1B1C, 0x1BAC, MouseType),
        new("Corsair Dark Core RGB Pro (Wired)", "Corsair", 0x1B1C, 0x1B80, MouseType),
        new("Corsair M55 RGB PRO", "Corsair", 0x1B1C, 0x1B70, MouseType),
        new("Corsair M65 RGB Ultra Wired", "Corsair", 0x1B1C, 0x1B9E, MouseType),
        new("Corsair Scimitar PRO RGB", "Corsair", 0x1B1C, 0x1B3E, MouseType),
        // One detector name over both VID/PID pairs, so the denylist covers every registration.
        new("HyperX Pulsefire Haste", "HyperX", 0x0951, 0x1727, MouseType),
        new("HyperX Pulsefire Haste", "HyperX", 0x03F0, 0x0F8F, MouseType),
        new("Corsair K70 Core SE RGB", "Corsair", 0x1B1C, 0x2B09, KeyboardType),
        // MSI 761 motherboards: hold off on fresh installs so the board keeps its smooth built-in effect.
        // Usage 0xFF00:0x01 disambiguates from 185-byte MSI boards sharing 0DB0:0076 (usage 0x0001:0x00).
        new(Msi761Detector, "MSI", Msi761VendorId, Msi761ProductId, MotherboardType, UsagePage: Msi761UsagePage, Usage: Msi761Usage),
    };

    /// <summary>
    /// Opts an existing install's mice into OpenRGB so only new installs hold them off.
    /// A mouse whose held-off card already exists stays held off.
    /// </summary>
    public static void KeepMiceOn(NexusSettings s)
    {
        var allowed = new List<string>(s.Devices.OpenRgbGamepadDetectorsAllowed);
        foreach (var e in Entries)
        {
            if (e.Type == MouseType && !allowed.Contains(e.Detector) && !s.Devices.OpenRgbDetectorExclusions.ContainsKey(KeyOf(e.Detector)))
                allowed.Add(e.Detector);
        }
        s.Devices.OpenRgbGamepadDetectorsAllowed = allowed;
    }

    /// <summary>The schema version whose migration runs <see cref="KeepMsi761On"/>.</summary>
    public const int Msi761SchemaVersion = 35;

    /// <summary>
    /// Opts an existing install's MSI 761 motherboard into OpenRGB so only new installs hold it off.
    /// A board already excluded stays excluded.
    /// </summary>
    public static void KeepMsi761On(NexusSettings s)
    {
        if (s.Devices.OpenRgbGamepadDetectorsAllowed.Contains(Msi761Detector))
            return;
        var key = KeyOf(Msi761Detector);
        foreach (var kv in s.Devices.OpenRgbDetectorExclusions)
        {
            if (kv.Key == key || kv.Value.DetectorName == Msi761Detector)
                return;
        }
        s.Devices.OpenRgbGamepadDetectorsAllowed = new List<string>(s.Devices.OpenRgbGamepadDetectorsAllowed) { Msi761Detector };
    }

    public static bool MatchesHid(Entry e, Nexus.Service.Peripherals.Hid.HidDeviceInfo hid) =>
        hid.VendorId == e.VendorId
        && hid.ProductId == e.ProductId
        && (!e.UsagePage.HasValue || hid.UsagePage == e.UsagePage.Value)
        && (!e.Usage.HasValue || hid.Usage == e.Usage.Value);

    /// <summary>Exclusion key of a detector's synthesized card.</summary>
    public static string KeyOf(string detector) =>
        KeyPrefix + detector.ToLowerInvariant().Replace(' ', '-');

    public static bool IsAllowed(NexusSettings s, string detector) =>
        s.Devices.OpenRgbGamepadDetectorsAllowed.Contains(detector);

    private static bool IsDetectorHeldOff(NexusSettings s, string detector) =>
        !IsAllowed(s, detector)
        && !(detector == Msi761Detector && s.Devices.MsiMysticLightLighting.HardwareModeActive);

    /// <summary>True when <paramref name="detector"/> is one of <see cref="Entries"/> and held off; a detector that is not an entry never is.</summary>
    public static bool IsHeldOffDetector(NexusSettings s, string detector)
    {
        foreach (var e in Entries)
        {
            if (e.Detector == detector)
                return IsDetectorHeldOff(s, detector);
        }
        return false;
    }

    /// <summary>Detectors to keep disabled whether or not the controller is plugged in.</summary>
    public static SortedSet<string> HeldOffDetectors(NexusSettings s)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var e in Entries)
        {
            if (IsDetectorHeldOff(s, e.Detector))
                names.Add(e.Detector);
        }
        return names;
    }

    /// <summary>True for the synthesized card key of a detector still held off.</summary>
    public static bool IsHeldOffKey(NexusSettings s, string key)
    {
        foreach (var e in Entries)
        {
            if (KeyOf(e.Detector) == key)
                return IsDetectorHeldOff(s, e.Detector);
        }
        return false;
    }

    /// <summary>True when (vid, pid) belongs to a held-off device with no HID usage filter, which no re-detect can find.</summary>
    public static bool IsHeldOff(NexusSettings s, int vendorId, int productId)
    {
        foreach (var e in Entries)
        {
            if (e.VendorId != vendorId || e.ProductId != productId)
                continue;
            if (e.UsagePage.HasValue || e.Usage.HasValue)
                continue;
            if (IsDetectorHeldOff(s, e.Detector))
                return true;
        }
        return false;
    }

    /// <summary>Records <paramref name="detector"/> as allowed if it is in <see cref="Entries"/> and not yet allowed.</summary>
    public static void AllowDetector(NexusSettings s, string detector)
    {
        if (IsAllowed(s, detector))
            return;
        foreach (var e in Entries)
        {
            if (e.Detector != detector)
                continue;
            s.Devices.OpenRgbGamepadDetectorsAllowed = new List<string>(s.Devices.OpenRgbGamepadDetectorsAllowed) { e.Detector };
            return;
        }
    }

    /// <summary>True when <see cref="ApplyPresence"/> would change anything.</summary>
    public static bool PresenceChanges(NexusSettings s, IReadOnlySet<string> presentDetectors)
    {
        foreach (var detector in HeldOffDetectors(s))
        {
            var key = KeyOf(detector);
            var wants = WantsCard(s, detector, presentDetectors);
            if (wants != s.Devices.OpenRgbDetectorExclusions.ContainsKey(key)
                || (wants && !s.Devices.UncontrolledLightingDevices.Contains(key)))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>A controller the user excluded before it was held off already has its own off card.</summary>
    private static bool WantsCard(NexusSettings s, string detector, IReadOnlySet<string> presentDetectors)
    {
        if (!presentDetectors.Contains(detector))
            return false;
        var key = KeyOf(detector);
        foreach (var kv in s.Devices.OpenRgbDetectorExclusions)
        {
            if (kv.Key != key && kv.Value.DetectorName == detector)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Adds a card for each held-off controller in <paramref name="presentDetectors"/>
    /// and drops the card of one no longer present. Returns whether anything changed.
    /// Runs inside IConfigStore.Update; collections are replaced, never mutated.
    /// </summary>
    public static bool ApplyPresence(NexusSettings s, IReadOnlySet<string> presentDetectors)
    {
        var exclusions = s.Devices.OpenRgbDetectorExclusions;
        var uncontrolled = s.Devices.UncontrolledLightingDevices;
        Dictionary<string, OpenRgbDetectorExclusion>? nextExclusions = null;
        List<string>? nextUncontrolled = null;
        foreach (var detector in HeldOffDetectors(s))
        {
            var key = KeyOf(detector);
            var present = WantsCard(s, detector, presentDetectors);
            // A layout preset swap can drop the key from the uncontrolled list while the card stays.
            if (present == exclusions.ContainsKey(key) && (!present || uncontrolled.Contains(key)))
                continue;
            nextExclusions ??= new Dictionary<string, OpenRgbDetectorExclusion>(exclusions);
            nextUncontrolled ??= new List<string>(uncontrolled);
            if (present)
            {
                nextExclusions[key] = new OpenRgbDetectorExclusion
                {
                    DetectorName = detector,
                    DeviceName = detector,
                    Vendor = VendorOf(detector),
                    LedCount = 1,
                    Type = TypeOf(detector),
                };
                if (!nextUncontrolled.Contains(key))
                    nextUncontrolled.Add(key);
            }
            else
            {
                nextExclusions.Remove(key);
                nextUncontrolled.Remove(key);
            }
        }
        if (nextExclusions is null || nextUncontrolled is null)
            return false;
        s.Devices.OpenRgbDetectorExclusions = nextExclusions;
        s.Devices.UncontrolledLightingDevices = nextUncontrolled;
        return true;
    }

    /// <summary>Allows the held-off detector behind an excluded card the user turned on; a no-op for any other device.</summary>
    public static void AllowFor(NexusSettings s, string exclusionKey)
    {
        if (!s.Devices.OpenRgbDetectorExclusions.TryGetValue(exclusionKey, out var snap) || IsAllowed(s, snap.DetectorName))
            return;
        foreach (var e in Entries)
        {
            if (e.Detector != snap.DetectorName)
                continue;
            if (e.Type == KeyboardType)
                AllowKeyboard(s, e.Detector);
            else
                s.Devices.OpenRgbGamepadDetectorsAllowed = new List<string>(s.Devices.OpenRgbGamepadDetectorsAllowed) { e.Detector };
            return;
        }
    }

    /// <summary>Holds a keyboard off again once the user turned off every live one of its detector, so a layout preset cannot turn it back on.</summary>
    public static void HoldOffAgain(NexusSettings s, IReadOnlyList<RgbDevice> devices, string cardId)
    {
        if (LiveKeyboardDetector(devices, cardId) is not { } detector || !IsAllowed(s, detector))
            return;
        foreach (var d in devices)
        {
            if (d.Name == detector && !OpenRgbZoneSupport.IsFullyUncontrolled(d, s))
                return;
        }
        var allowed = new List<string>(s.Devices.OpenRgbGamepadDetectorsAllowed);
        allowed.RemoveAll(name => name == detector);
        s.Devices.OpenRgbGamepadDetectorsAllowed = allowed;
    }

    /// <summary>Allows a keyboard turned back on from its live card, before the re-detect that follows turning it off.</summary>
    public static void AllowLive(NexusSettings s, IReadOnlyList<RgbDevice> devices, string cardId)
    {
        if (LiveKeyboardDetector(devices, cardId) is { } detector && !IsAllowed(s, detector))
            AllowKeyboard(s, detector);
    }

    /// <summary>Drops the held-off card's uncontrolled mark too, so the next reconcile lifts a card left beside the one the user turned on.</summary>
    private static void AllowKeyboard(NexusSettings s, string detector)
    {
        s.Devices.OpenRgbGamepadDetectorsAllowed = new List<string>(s.Devices.OpenRgbGamepadDetectorsAllowed) { detector };
        var uncontrolled = new List<string>(s.Devices.UncontrolledLightingDevices);
        if (uncontrolled.Remove(KeyOf(detector)))
            s.Devices.UncontrolledLightingDevices = uncontrolled;
    }

    /// <summary>True for a keyboard detector the user has not turned on.</summary>
    public static bool IsHeldOffKeyboard(NexusSettings s, string detector)
    {
        foreach (var e in Entries)
        {
            if (e.Type == KeyboardType && e.Detector == detector)
                return !IsAllowed(s, detector);
        }
        return false;
    }

    /// <summary>True when the card belongs to a keyboard held off by default that the user has not turned on, live or excluded.</summary>
    public static bool IsHeldOffKeyboardCard(NexusSettings s, IReadOnlyList<RgbDevice>? live, string cardId)
    {
        if (OpenRgbDetectorExclusions.ExcludedBaseOf(cardId, s) is { } key
            && s.Devices.OpenRgbDetectorExclusions.TryGetValue(key, out var snap)
            && IsHeldOffKeyboard(s, snap.DetectorName))
        {
            return true;
        }
        return live is not null && LiveKeyboardDetector(live, cardId) is { } detector && IsHeldOffKeyboard(s, detector);
    }

    /// <summary>The keyboard entry's detector behind a live card, or null.</summary>
    private static string? LiveKeyboardDetector(IReadOnlyList<RgbDevice> devices, string cardId)
    {
        foreach (var d in devices)
        {
            if (!OpenRgbDetectorExclusions.IsCardOf(cardId, d.StableId))
                continue;
            foreach (var e in Entries)
            {
                if (e.Type == KeyboardType && e.Detector == d.Name)
                    return e.Detector;
            }
        }
        return null;
    }

    private static uint TypeOf(string detector)
    {
        foreach (var e in Entries)
        {
            if (e.Detector == detector)
                return e.Type;
        }
        return GamepadType;
    }

    private static string VendorOf(string detector)
    {
        foreach (var e in Entries)
        {
            if (e.Detector == detector)
                return e.Vendor;
        }
        return "";
    }
}
