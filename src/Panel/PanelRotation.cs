using System;
using System.Collections.Generic;
using Nexus.Service.Models.Panel;
using Nexus.Service.Peripherals.Nzxt;

namespace Nexus.Service.Panel;

/// <summary>
/// A panel record's mount rotation: clockwise degrees, one of 0/90/180/270. Which of those a
/// glass can take is derived from its capabilities and never stored.
/// </summary>
public static class PanelRotation
{
    private static readonly int[] None = [0];
    private static readonly int[] HalfTurn = [0, 180];
    private static readonly int[] Quarter = [0, 90, 180, 270];

    /// <summary>
    /// Rotations the record's glass takes. Pushed-frame glass turns a quarter: square glass at the
    /// same size, other glass rendered at the swapped size and turned back to its native layout
    /// by the transport. A few families keep the half turn only (see
    /// <see cref="IsSoftwareHalfTurnFamily"/>). The Lian Li square LCDs take all four, written to
    /// the screen's firmware rotation (see <see cref="IsFirmwareRotatedFamily"/>). The 8.8 inch strip maps its quarter turns onto its
    /// firmware portrait mode. The Trofeo Vision bar is on the monitor surface but takes pushed
    /// frames, so it turns like the cooler screens. A surface that does not run through an orientation filter (kiosk
    /// displays, phones, the Kraken) takes none.
    /// </summary>
    public static IReadOnlyList<int> SupportedFor(PanelDeviceCapabilities? caps)
    {
        if (caps is null)
        {
            return None;
        }
        if (caps.SupportsPortrait == true)
        {
            return Quarter;
        }
        // A Kraken record (legacy surface, or the 2023 model's square one): its transport never turns frames.
        if (string.Equals(caps.Surface, PanelSurfaces.LegacyKraken, StringComparison.Ordinal)
            || string.Equals(caps.Family, KrakenHub.DeviceId, StringComparison.Ordinal))
        {
            return None;
        }
        if (IsFirmwareRotatedFamily(caps.Family))
        {
            return Quarter;
        }
        // These screens have no firmware rotation the panel can drive, so the panel only flips the frame in software.
        if (IsSoftwareHalfTurnFamily(caps.Family))
        {
            return HalfTurn;
        }
        if (caps.Surface is not (PanelSurfaces.LcdRound or PanelSurfaces.LcdSquare or PanelSurfaces.LcdWide)
            && !IsPushedFrameMonitorFamily(caps.Family))
        {
            return None;
        }
        // A glass whose size is not known yet cannot be turned on a guess.
        return caps.CssWidth is > 0 && caps.CssHeight is > 0 ? Quarter : HalfTurn;
    }

    /// <summary>
    /// True for glass whose quarter turn swaps the render size: pushed-frame glass that is not
    /// square and has no portrait mode of its own. The 8.8 inch strip renegotiates its own
    /// geometry and square glass renders the same size either way.
    /// </summary>
    public static bool SwapsRenderSize(PanelDeviceCapabilities? caps) =>
        caps is { SupportsPortrait: not true, CssWidth: > 0, CssHeight: > 0 }
        && caps.CssWidth != caps.CssHeight
        && Contains(SupportedFor(caps), 90);

    // The Apex OLED is a keyboard strip, and the Curved glass plays video baked per mount with a crop the
    // web authors for its landscape aspect only, so neither has a swapped-aspect picture to show.
    private static bool IsSoftwareHalfTurnFamily(string? family) =>
        family is not null
        && (string.Equals(family, Streams.ApexOledPanelDiscovery.Id, StringComparison.Ordinal)
            || string.Equals(family, Peripherals.BulkPanels.HydroShift2CurveLcdDriver.Id, StringComparison.Ordinal)
            || string.Equals(family, Peripherals.CorsairLink.CorsairLinkLcd.DeviceId, StringComparison.Ordinal));

    // A bulk bar screen that lays out a page of widgets as a monitor but takes pushed frames like the cooler screens,
    // so its transport turns a quarter-turned render back to the native layout.
    private static bool IsPushedFrameMonitorFamily(string? family) =>
        string.Equals(family, Peripherals.BulkPanels.TrofeoVisionPanelDriver.Id, StringComparison.Ordinal);

    /// <summary>
    /// The Lian Li square LCDs (wired TL, TL Flex, SL wireless). The panel's rotation is the screen's firmware
    /// rotation (<c>LianLiWirelessScreenSettings.Rotation</c>), never stored on the record and never applied to frames.
    /// </summary>
    public static bool IsFirmwareRotatedFamily(string? family) =>
        family is not null
        && (string.Equals(family, Peripherals.JpegPanels.JpegPanelModel.TlLcd.HandlerId, StringComparison.Ordinal)
            || string.Equals(family, Peripherals.LianLiFlex.FlexScreens.PanelFamilyId, StringComparison.Ordinal)
            || string.Equals(family, Peripherals.LianLiWireless.Slv3LcdScreens.PanelFamilyId, StringComparison.Ordinal));

    /// <summary>True when the rotation is one of the four mount turns.</summary>
    public static bool IsValid(int rotation) => rotation is 0 or 90 or 180 or 270;

    /// <summary>The glass runs tall: the 8.8 inch strip's firmware portrait mode follows 90 and 270.</summary>
    public static bool IsPortrait(int rotation) => rotation is 90 or 270;

    /// <summary>The rotation a stored legacy Flip180/Portrait pair produced, 0 when it produced none.</summary>
    public static int FromLegacy(bool? flip180, bool? portrait, PanelDeviceCapabilities? caps)
    {
        var portraitOn = portrait == true && caps?.SupportsPortrait == true;
        var rotation = portraitOn ? (flip180 == true ? 270 : 90) : (flip180 == true ? 180 : 0);
        return Contains(SupportedFor(caps), rotation) ? rotation : 0;
    }

    /// <summary>The rotation a record takes until the user picks one: the LMK100 glass is mounted upside down in its keyboard.</summary>
    public static int DefaultFor(PanelDeviceCapabilities? caps) =>
        string.Equals(caps?.Family, Peripherals.BulkPanels.ZMatricesModel.Lmk100.HandlerId, StringComparison.Ordinal)
        && Contains(SupportedFor(caps), 180) ? 180 : 0;

    /// <summary>The rotation a stored record asks for, folding in legacy fields a pre-rotation build wrote.</summary>
    public static int Effective(PanelDeviceRecord record)
    {
        if (record.Rotation is { } stored)
        {
            return IsValid(stored) ? stored : 0;
        }
        if (record.Flip180 is null && record.Portrait is null)
        {
            return DefaultFor(record.Capabilities);
        }
        return FromLegacy(record.Flip180, record.Portrait, record.Capabilities);
    }

    /// <summary>
    /// Resolves a patch's rotation request against the record. An explicit <c>rotation</c> wins; the
    /// legacy <c>flip180</c> and <c>portrait</c> aliases change one component and keep the other.
    /// Returns false when the request is not one of the record's supported rotations.
    /// </summary>
    public static bool TryResolve(PanelDeviceRecord current, PanelDevicePatch patch, out int? rotation)
    {
        rotation = null;
        if (patch.Rotation is null && patch.Flip180 is null && patch.Portrait is null)
        {
            return true;
        }
        int target;
        if (patch.Rotation is { } requested)
        {
            target = requested;
        }
        else
        {
            var now = Effective(current);
            var flip = patch.Flip180 ?? (now >= 180);
            var portrait = current.Capabilities?.SupportsPortrait == true && (patch.Portrait ?? IsPortrait(now));
            target = portrait ? (flip ? 270 : 90) : (flip ? 180 : 0);
        }
        if (!Contains(SupportedFor(current.Capabilities), target))
        {
            return false;
        }
        rotation = target;
        return true;
    }

    private static bool Contains(IReadOnlyList<int> list, int value)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] == value)
            {
                return true;
            }
        }
        return false;
    }
}
