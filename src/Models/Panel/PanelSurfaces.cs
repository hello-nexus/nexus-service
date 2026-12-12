using System;
using System.Collections.Generic;

namespace Nexus.Service.Models.Panel;

/// <summary>
/// Canonical <c>PanelDeviceCapabilities.Surface</c> values. The SPA infers
/// its surface from the viewport for self-registered devices; service-created
/// records (monitor promotion) stamp it explicitly.
/// </summary>
public static class PanelSurfaces
{
    public const string Y70 = "y70";
    public const string Q60 = "q60";

    /// <summary>Response header naming the asking panel's surface on a 404 served over the Q-series tunnel listener.</summary>
    public const string SurfaceHeader = "X-Nexus-Panel-Surface";
    public const string Phone = "phone";
    public const string Desktop = "desktop";
    /// <summary>A user-promoted OS monitor hosting a fullscreen panel kiosk.</summary>
    public const string Monitor = "monitor";

    /// <summary>
    /// The surface round Kraken records keep persisted (the square 2023 Kraken reports <see cref="LcdSquare"/>), so builds from before the Kraken folded into
    /// <see cref="LcdRound"/> still find them. Read it as <see cref="LcdRound"/> via <see cref="Canonical"/>.
    /// </summary>
    public const string LegacyKraken = "kraken";

    /// <summary>
    /// Round cooler glass driven by pushed frames. Not one model's resolution: the panel
    /// record carries the real pixel size.
    /// </summary>
    public const string LcdRound = "lcd-round";

    /// <summary>Square cooler glass on the same pushed-JPEG path as <see cref="LcdRound"/>.</summary>
    public const string LcdSquare = "lcd-square";

    /// <summary>
    /// Wide cooler glass on the same pushed-frame path as <see cref="LcdSquare"/>, split
    /// out because the single tile these surfaces carry is sized by the surface, not the
    /// record: a square panel wants a 2x2 and a 1600x720 Thermalright Wonder Vision a 4x2.
    /// </summary>
    public const string LcdWide = "lcd-wide";

    /// <summary>
    /// Surfaces that are exactly one physical panel per host. They self-register
    /// over <c>POST /panel/devices</c> (no OS displayId to key on) and rely on
    /// the kiosk WebView's localStorage to reuse their record. The Q-series OEM
    /// shell drops that cache across reconnects, which would accrete a record
    /// every connect, so <see cref="Panel.PanelDeviceRegistry.Allocate"/> reuses
    /// existing record for these instead of minting a new one. Phones are
    /// multi-instance (many pair); promoted monitors are multi-instance and
    /// keyed by displayId.
    /// </summary>
    public static readonly IReadOnlySet<string> SingleInstance =
        new HashSet<string>(StringComparer.Ordinal) { Y70, Q60, LcdRound, LcdSquare, LcdWide };

    public static bool IsSingleInstance(string? surface) =>
        Canonical(surface) is { } canonical && SingleInstance.Contains(canonical);

    /// <summary>The surface a stored value means today: <see cref="LegacyKraken"/> reads as <see cref="LcdRound"/>.</summary>
    public static string? Canonical(string? surface) =>
        string.Equals(surface, LegacyKraken, StringComparison.Ordinal) ? LcdRound : surface;
}

/// <summary>Canonical <c>PanelDeviceRecord.WidgetSize</c> values.</summary>
public static class PanelWidgetSizes
{
    public const string Large = "large";
    public const string MidLarge = "midlarge";
    public const string Small = "small";
    public const string Medium = "medium";
    public const string XSmall = "xsmall";
    public const string Compact = "compact";
}
