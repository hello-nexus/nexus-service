using System;
using System.Collections.Generic;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Handlers;
using Nexus.Service.Models.Displays;
using Nexus.Service.Peripherals.Hyte.Y70Display;

namespace Nexus.Service.Platform.Displays;

/// <summary>
/// A touch panel model the touch-mapping guard is allowed to repair: the
/// display's EDID hardware-id fragments (matched the same way
/// DisplayTopologyService.IsY70Display does) and the USB VID/PIDs of the
/// digitizer that should target it. Scoped per entry so a digitizer never
/// matches a different model's panel.
///
/// CompanionUsbIds disambiguates a digitizer whose USB descriptor (VID/PID,
/// even the bus-reported name) is identical to another catalog entry's: a
/// device must also have a sibling on its own internal USB hub matching one
/// of these ids to count as a match. Null/empty means VID/PID alone is
/// sufficient (the Y70's digitizer has no descriptor-identical sibling
/// panel). See TouchMapDigitizerInfo.CompanionHardwareIds.
///
/// IgnoredByRecovery leaves the panel's display and digitizer out of the
/// missing-digitizer check, so a healthy one never masks a missing Y70 digitizer.
/// DigitizerUnconfirmed marks a model whose DigitizerIds are not confirmed on
/// hardware: what Windows reports for its touch goes to the service log, and a
/// digitizer no entry knows may be this panel's.
/// </summary>
public sealed record TouchPanelCatalogEntry(
    string Family,
    IReadOnlyList<string> DisplayHardwareIdFragments,
    IReadOnlyList<UsbId> DigitizerIds,
    IReadOnlyList<UsbId>? CompanionUsbIds = null,
    bool IgnoredByRecovery = false,
    bool DigitizerUnconfirmed = false)
{
    public bool IsCompanionScoped => CompanionUsbIds is { Count: > 0 };
}

/// <summary>
/// Panels the touch-mapping guard knows how to repair. The guard is a no-op
/// for any digitizer or display that doesn't match an entry here.
/// </summary>
public static class TouchPanelCatalog
{
    // The Xeneon Edge's touch digitizer (VID_27C0&PID_0859) is descriptor-
    // identical to the Y70's - same VID/PID, same BusReportedDeviceDesc and
    // productString ("TouchScreen"), no ContainerId difference. CompanionUsbIds
    // disambiguates: the Edge's digitizer shares its internal USB hub with the
    // Corsair control endpoint (VID_1B1C&PID_1D0D), which the Y70's digitizer's
    // hub never carries.
    private static readonly UsbId[] XeneonEdgeDigitizerIds = { new(0x27C0, 0x0859) };
    private static readonly UsbId[] XeneonEdgeCompanionUsbIds = { new(0x1B1C, 0x1D0D) };

    private static readonly UsbId[] HorizonDigitizerIds = { new(0xA108, 0xAD11) };

    private static readonly UsbId[] MeridianDigitizerIds = { new(0x3402, 0x0C09) };

    private static readonly TouchPanelCatalogEntry[] Entries =
    {
        new("y70", Y70DisplayProtocol.DdcPanelHardwareNames, Y70Handler.TouchDigitizers),
        new(KnownPanelDisplays.XeneonEdgeFamily, new[] { "CRXED00" }, XeneonEdgeDigitizerIds, XeneonEdgeCompanionUsbIds),
        // The EDID id is generic; the digitizer id is what scopes it to this panel.
        new(KnownPanelDisplays.HorizonFamily, new[] { "IPA0100" }, HorizonDigitizerIds, IgnoredByRecovery: true),
        new(KnownPanelDisplays.MeridianFamily, new[] { "DELD0E6" }, MeridianDigitizerIds, IgnoredByRecovery: true, DigitizerUnconfirmed: true),
    };

    /// <summary>True when the digitizer belongs to an entry the missing-digitizer recovery leaves out.</summary>
    public static bool IsIgnoredByRecovery(string digitizerInterfacePath) =>
        Array.Exists(Entries, e => e.IgnoredByRecovery && MatchesDigitizer(e, digitizerInterfacePath));

    /// <summary>VID/PIDs of every companion-scoped entry's hub sibling (e.g. the Edge's control endpoint).</summary>
    public static IEnumerable<UsbId> CompanionUsbIds()
    {
        foreach (var entry in Entries)
        {
            if (!entry.IsCompanionScoped) continue;
            foreach (var id in entry.CompanionUsbIds!) yield return id;
        }
    }

    /// <summary>The entry for a monitor path. An entry whose EDID id is shared with other products only matches at its own pixel size.</summary>
    public static TouchPanelCatalogEntry? MatchDisplay(string monitorInterfacePath, int? width = null, int? height = null, DisplayNativeFacts? native = null)
        => MatchDisplayFragment(monitorInterfacePath, width, height, native)?.Entry;

    public static TouchPanelCatalogEntry? MatchDisplay(TouchMapDisplayInfo display)
        => MatchDisplay(display.MonitorInterfacePath, display.Width, display.Height, display.Native);

    /// <summary>Like <see cref="MatchDisplay"/>, plus the EDID hardware-id fragment that matched, which tells a family's display models apart.</summary>
    public static (TouchPanelCatalogEntry Entry, string Fragment)? MatchDisplayFragment(string monitorInterfacePath, int? width = null, int? height = null, DisplayNativeFacts? native = null)
    {
        if (string.IsNullOrEmpty(monitorInterfacePath)) return null;
        foreach (var entry in Entries)
        {
            if (entry.Family == KnownPanelDisplays.HorizonFamily && !KnownPanelDisplays.IsHorizonResolution(width, height)) continue;
            if (entry.Family == KnownPanelDisplays.MeridianFamily && !KnownPanelDisplays.IsMeridianPanel(native)) continue;
            foreach (var fragment in entry.DisplayHardwareIdFragments)
            {
                if (monitorInterfacePath.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0)
                    return (entry, fragment);
            }
        }
        return null;
    }

    /// <summary>Whether a device path or USB instance id is the Meridian's touch digitizer.</summary>
    public static bool IsMeridianDigitizer(string devicePath) =>
        MatchesDigitizer(Array.Find(Entries, e => e.Family == KnownPanelDisplays.MeridianFamily)!, devicePath);

    public static bool MatchesDigitizer(TouchPanelCatalogEntry entry, string digitizerInterfacePath)
    {
        if (string.IsNullOrEmpty(digitizerInterfacePath)) return false;
        foreach (var id in entry.DigitizerIds)
        {
            var fragment = $"VID_{id.VendorId:X4}&PID_{id.ProductId:X4}";
            if (digitizerInterfacePath.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Full match for a live digitizer: VID/PID as above, plus - for a
    /// companion-scoped entry - a sibling on the digitizer's own USB hub
    /// matching one of entry.CompanionUsbIds. A companion-scoped entry never
    /// matches without a confirmed sibling, even on a VID/PID hit.
    /// </summary>
    public static bool MatchesDigitizer(TouchPanelCatalogEntry entry, TouchMapDigitizerInfo digitizer)
    {
        if (!MatchesDigitizer(entry, digitizer.InterfacePath)) return false;
        if (!entry.IsCompanionScoped) return true;
        foreach (var hardwareId in digitizer.CompanionHardwareIds)
        {
            foreach (var id in entry.CompanionUsbIds!)
            {
                var fragment = $"VID_{id.VendorId:X4}&PID_{id.ProductId:X4}";
                if (hardwareId.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// True when a companion-scoped entry claims this digitizer (VID/PID and
    /// a confirmed hub sibling). Used to keep an unscoped entry (e.g. y70)
    /// from matching a digitizer that a more specific entry (e.g. xeneon-edge)
    /// already owns, even though their VID/PIDs collide - see TouchMappingDecision.
    /// </summary>
    public static bool IsClaimedByCompanionScopedEntry(TouchMapDigitizerInfo digitizer)
    {
        foreach (var entry in Entries)
        {
            if (entry.IsCompanionScoped && MatchesDigitizer(entry, digitizer)) return true;
        }
        return false;
    }

    /// <summary>
    /// True when the digitizer matches any catalog entry's VID/PID, regardless
    /// of whether that entry's panel display is currently attached. The
    /// generic touch-mapping tier uses this to exclude a catalog digitizer
    /// even when its own panel is absent, so it never gets inferred onto a
    /// different touch-expected display.
    /// </summary>
    public static bool IsKnownDigitizer(string digitizerInterfacePath)
    {
        if (string.IsNullOrEmpty(digitizerInterfacePath)) return false;
        foreach (var entry in Entries)
        {
            if (MatchesDigitizer(entry, digitizerInterfacePath)) return true;
        }
        return false;
    }
}
