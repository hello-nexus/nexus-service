using System;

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

    /// <summary>
    /// One-time fold of the two old levels into the shared one: the keys zone level times the firmware
    /// level, which is the product the keyboard showed while streaming. The underglow zone had its own
    /// level; one shared value cannot keep both, and the keys are what the user judges. Zone levels live
    /// in the workstation settings, never in a profile file, so a profile file passes the live settings
    /// as <paramref name="prefsFrom"/>. True when the stored value changed.
    /// </summary>
    public static bool Apply(NexusSettings? doc, NexusSettings? prefsFrom = null)
    {
        if (doc is null)
        {
            return false;
        }
        var zone = 100;
        foreach (var (id, pref) in (prefsFrom ?? doc).Devices.LightingDevicePrefs)
        {
            if (pref is not null && id.StartsWith(HubPrefix, StringComparison.Ordinal)
                && id.EndsWith(KeysSuffix, StringComparison.Ordinal))
            {
                zone = Math.Clamp(pref.Brightness, 0, 100);
                break;
            }
        }
        var firmware = Math.Clamp(doc.Keeb.FirmwareLighting.Brightness, 0, 100);
        var shared = (int)Math.Round(zone * firmware / 100.0);
        if (shared == doc.Keeb.FirmwareLighting.Brightness)
        {
            return false;
        }
        doc.Keeb.FirmwareLighting.Brightness = shared;
        return true;
    }
}
