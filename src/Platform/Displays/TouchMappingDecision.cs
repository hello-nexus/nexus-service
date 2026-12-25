using System;
using System.Collections.Generic;
using Nexus.Service.Models.Displays;

namespace Nexus.Service.Platform.Displays;

public enum TouchMappingOutcome
{
    NoPanel,
    NoDigitizer,
    AlreadyCorrect,
    NeedsRepair,
    /// <summary>Several distinct physical digitizers match one panel and none is on it; no safe pick.</summary>
    Ambiguous,
}

/// <summary>Which tier of the decision matrix produced a repair plan.</summary>
public enum TouchMappingTier
{
    Catalog,
    Generic,
}

/// <summary>One catalog family's digitizer presence, its attached panel display identities, and those its present digitizer belongs to.</summary>
public sealed record PanelTouchPresence(bool? Present, IReadOnlyList<string> Displays, IReadOnlyList<string> DigitizerDisplays);

public sealed record TouchMappingRepairPlan(
    string DigitizerInterfacePath,
    string PanelDisplayId,
    string PanelMonitorInterfacePath,
    TouchMappingTier Tier);

/// <summary>
/// Pure decision matrix over a touch-mapping snapshot: whether a catalog
/// panel is attached, whether its digitizer is present, and whether the
/// current OS association already matches. A physical panel can expose
/// multiple digitizer HID collections, each with its own Digimon value, so
/// every catalog-matching digitizer is evaluated independently. No I/O -
/// TouchMappingGuard is the only caller that acts on the result.
///
/// A digitizer whose USB descriptor (VID/PID) collides with another catalog
/// entry's is disambiguated by TouchPanelCatalog's companion-hub check (see
/// TouchPanelCatalogEntry.CompanionUsbIds): a companion-scoped entry always
/// wins that digitizer over an unscoped entry with the same VID/PID.
///
/// A second, generic tier runs only when the catalog tier found nothing to
/// repair: on a box with exactly one USB-attached touch digitizer and
/// exactly one touch-expected display (a curated KnownPanelDisplays entry or
/// a Y70-EDID match) that digitizer isn't already mapped to, it infers the
/// pairing without needing the digitizer's VID/PID in the catalog at all. A
/// digitizer already in the catalog is excluded from this tier even when its
/// own panel is absent, so it never gets inferred onto a different
/// touch-expected display.
///
/// The "exactly one" counts include catalog digitizers and catalog displays,
/// not just generic ones: a box with two catalog panels attached at once has
/// two USB digitizers and two touch-expected displays, so the generic tier
/// stays out even though a pairing might look unambiguous. This keeps the
/// ambiguity gate conservative rather than threading catalog/generic
/// exclusion through the counts too; multi-panel rigs stay
/// catalog-tier-plus-manual-button, same as multi-digitizer rigs.
/// </summary>
public static class TouchMappingDecision
{
    public static (TouchMappingOutcome Outcome, IReadOnlyList<TouchMappingRepairPlan> Plans) Decide(TouchMapSnapshot snapshot)
    {
        var plans = new List<TouchMappingRepairPlan>();
        var matchedPanel = false;
        var matchedDigitizer = false;
        var ambiguous = false;

        foreach (var display in snapshot.Displays)
        {
            var entry = TouchPanelCatalog.MatchDisplay(display.MonitorInterfacePath, display.Width, display.Height);
            if (entry is null) continue;
            matchedPanel = true;

            var candidates = new List<TouchMapDigitizerInfo>();
            foreach (var candidate in snapshot.Digitizers)
            {
                if (!TouchPanelCatalog.MatchesDigitizer(entry, candidate)) continue;
                // Most-specific-wins: an unscoped entry (e.g. y70) never
                // claims a digitizer a companion-scoped entry (e.g.
                // xeneon-edge) has already confirmed via its hub sibling,
                // even though their VID/PIDs collide (descriptor-identical
                // digitizer chips on different panels).
                if (!entry.IsCompanionScoped && TouchPanelCatalog.IsClaimedByCompanionScopedEntry(candidate)) continue;
                candidates.Add(candidate);
            }
            if (candidates.Count == 0) continue;
            matchedDigitizer = true;

            // A third-party digitizer can share the catalog VID/PID. When
            // several distinct physical devices match, only those sharing a
            // physical device with one already on this panel are ours; with
            // none on the panel there is no safe pick.
            var onPanelDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var allDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // Mixed key sources would split one device silently: use USB ids
            // only when every candidate has one, else the path fallback for all.
            var useUsbIds = candidates.TrueForAll(c => !string.IsNullOrEmpty(c.UsbDeviceInstanceId));
            foreach (var candidate in candidates)
            {
                var key = PhysicalDeviceKey(candidate, useUsbIds);
                allDevices.Add(key);
                if (string.Equals(candidate.AssociatedDisplayId, display.Id, StringComparison.Ordinal))
                    onPanelDevices.Add(key);
            }
            var multipleDevices = allDevices.Count > 1;
            if (multipleDevices && onPanelDevices.Count == 0)
            {
                ambiguous = true;
                continue;
            }

            foreach (var candidate in candidates)
            {
                if (string.Equals(candidate.AssociatedDisplayId, display.Id, StringComparison.Ordinal)) continue;
                if (multipleDevices && !onPanelDevices.Contains(PhysicalDeviceKey(candidate, useUsbIds))) continue;

                plans.Add(new TouchMappingRepairPlan(
                    candidate.InterfacePath, display.Id, display.MonitorInterfacePath, TouchMappingTier.Catalog));
            }
        }

        if (plans.Count == 0)
        {
            var genericPlan = DecideGenericTier(snapshot);
            if (genericPlan is not null) plans.Add(genericPlan);
        }

        if (plans.Count > 0) return (TouchMappingOutcome.NeedsRepair, plans);
        if (!matchedPanel) return (TouchMappingOutcome.NoPanel, plans);
        if (!matchedDigitizer) return (TouchMappingOutcome.NoDigitizer, plans);
        if (ambiguous) return (TouchMappingOutcome.Ambiguous, plans);
        return (TouchMappingOutcome.AlreadyCorrect, plans);
    }

    /// <summary>
    /// Per catalog family whose panel display is attached: true when a
    /// matching digitizer is enumerated, false when it is absent, null when
    /// absence cannot be judged (pointer query failed, an unnamed touch
    /// pointer, or touch input switched off, all of which empty the digitizer
    /// list without a drop). Same candidate rules as <see cref="Decide"/>.
    /// Also names the attached display identities ("family:EDID fragment")
    /// and those a present digitizer belongs to: those it is associated with,
    /// or, with one identity attached, that one while it is unassociated.
    /// </summary>
    public static Dictionary<string, PanelTouchPresence> PanelDigitizerPresence(TouchMapSnapshot snapshot)
    {
        var judgeable = snapshot.PointerQueryOk && snapshot.UnnamedTouchPointers == 0 && snapshot.TouchInputEnabled;
        var present = new Dictionary<string, bool>(StringComparer.Ordinal);
        var displays = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var associated = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var unassociated = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var display in snapshot.Displays)
        {
            if (TouchPanelCatalog.MatchDisplayFragment(display.MonitorInterfacePath, display.Width, display.Height) is not { } match) continue;
            var family = match.Entry.Family;
            var identity = family + ":" + match.Fragment;
            if (!displays.TryGetValue(family, out var ids))
            {
                displays[family] = ids = new List<string>();
                associated[family] = new List<string>();
                unassociated[family] = false;
                present[family] = false;
            }
            if (!ids.Contains(identity)) ids.Add(identity);
            foreach (var candidate in snapshot.Digitizers)
            {
                if (!TouchPanelCatalog.MatchesDigitizer(match.Entry, candidate)) continue;
                if (!match.Entry.IsCompanionScoped && TouchPanelCatalog.IsClaimedByCompanionScopedEntry(candidate)) continue;
                present[family] = true;
                if (string.IsNullOrEmpty(candidate.AssociatedDisplayId)) unassociated[family] = true;
                else if (string.Equals(candidate.AssociatedDisplayId, display.Id, StringComparison.Ordinal) && !associated[family].Contains(identity))
                    associated[family].Add(identity);
            }
        }
        var result = new Dictionary<string, PanelTouchPresence>(StringComparer.Ordinal);
        foreach (var (family, ids) in displays)
        {
            var isPresent = present[family];
            // A digitizer associated with another display (a third-party monitor sharing a generic id) credits nothing.
            var seenOn = !isPresent ? new List<string>() : ids.Count == 1 && unassociated[family] ? ids : associated[family];
            result[family] = new PanelTouchPresence(isPresent ? true : (judgeable ? false : null), ids, seenOn);
        }
        return result;
    }

    /// <summary>
    /// Identity of the physical device behind a digitizer: its USB device
    /// instance id when useUsbId is set, otherwise the HID path with the
    /// interface/collection suffix cut and the trailing instance segment
    /// dropped, so all collections of one device share a key and a second
    /// device with the same VID/PID does not. The fallback does not merge a
    /// composite device's MI_00/MI_01 interfaces (their parent hashes differ):
    /// that yields Ambiguous, never a wrong remap.
    /// </summary>
    private static string PhysicalDeviceKey(TouchMapDigitizerInfo digitizer, bool useUsbId)
    {
        if (useUsbId) return digitizer.UsbDeviceInstanceId;
        var parts = digitizer.InterfacePath.Split('#');
        if (parts.Length < 3) return digitizer.InterfacePath;
        var instance = parts[2];
        var cut = instance.LastIndexOf('&');
        if (cut > 0) instance = instance.Substring(0, cut);
        var hardwareId = parts[1];
        var suffix = hardwareId.IndexOf('&', hardwareId.IndexOf("PID_", StringComparison.OrdinalIgnoreCase) + 1);
        if (suffix > 0) hardwareId = hardwareId.Substring(0, suffix);
        return hardwareId + "#" + instance;
    }

    private static TouchMappingRepairPlan? DecideGenericTier(TouchMapSnapshot snapshot)
    {
        TouchMapDigitizerInfo? onlyUsbDigitizer = null;
        var usbDigitizerCount = 0;
        foreach (var digitizer in snapshot.Digitizers)
        {
            if (!digitizer.IsUsbAttached) continue;
            usbDigitizerCount++;
            onlyUsbDigitizer = digitizer;
        }
        if (usbDigitizerCount != 1 || onlyUsbDigitizer is null) return null;
        if (TouchPanelCatalog.IsKnownDigitizer(onlyUsbDigitizer.InterfacePath)) return null;

        TouchMapDisplayInfo? touchExpectedDisplay = null;
        var touchExpectedCount = 0;
        foreach (var display in snapshot.Displays)
        {
            if (!IsTouchExpected(display)) continue;
            touchExpectedCount++;
            touchExpectedDisplay = display;
        }
        if (touchExpectedCount != 1 || touchExpectedDisplay is null) return null;
        if (!touchExpectedDisplay.MonitorInterfacePath.StartsWith(@"\\?\", StringComparison.Ordinal)) return null;
        if (string.Equals(onlyUsbDigitizer.AssociatedDisplayId, touchExpectedDisplay.Id, StringComparison.Ordinal)) return null;

        return new TouchMappingRepairPlan(
            onlyUsbDigitizer.InterfacePath, touchExpectedDisplay.Id, touchExpectedDisplay.MonitorInterfacePath, TouchMappingTier.Generic);
    }

    /// <summary>
    /// True when any attached display is a touch-expected panel model. Drives
    /// the edge-swipe policy: display presence alone is the signal, whatever
    /// state the digitizer enumeration or OS mapping is in (an
    /// already-correct generic-tier box reports NoPanel from Decide, and a
    /// companion-mismatched catalog digitizer reports NoDigitizer - both
    /// still have touch glass attached).
    /// </summary>
    public static bool HasTouchExpectedDisplay(TouchMapSnapshot snapshot)
    {
        foreach (var display in snapshot.Displays)
        {
            if (IsTouchExpected(display)) return true;
        }
        return false;
    }

    /// <summary>
    /// True when a display is a panel model the guard expects to be
    /// touch-capable: either a TouchPanelCatalog EDID match or another
    /// curated KnownPanelDisplays entry with Touch=true. Uses the
    /// Manufacturer/Model the snapshot already carries (the same PnP split
    /// WindowsDisplayIdentity.ResolveIdentity computes) rather than
    /// re-parsing MonitorInterfacePath.
    /// </summary>
    private static bool IsTouchExpected(TouchMapDisplayInfo display) =>
        TouchPanelCatalog.MatchDisplay(display.MonitorInterfacePath, display.Width, display.Height) is not null
        || KnownPanelDisplays.Match(display.Manufacturer, display.Model, name: null, display.Width, display.Height)?.Touch == true;
}
