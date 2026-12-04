using System;
using System.Collections.Generic;
using System.Text;

namespace Nexus.Service.Peripherals.Tryx.Panorama;

/// <summary>Everything the f201 encoder needs for one split area: the same overlay the full screen draws
/// (value/label lines with normalized positions inside the area, color, font, size, align) plus the
/// optional badge names. A null badge name leaves that badge out.</summary>
public sealed record TryxSplitAreaOverlay(
    IReadOnlyList<TryxOverlayLine> Lines,
    IReadOnlyList<(double X, double Y)> Positions,
    int ColorRgb,
    string Font,
    int SizePercent,
    string Align,
    string? CpuBadge,
    string? GpuBadge,
    bool LargeBadge = false)
{
    /// <summary>An area with no lines and no badges, in the default look.</summary>
    public static TryxSplitAreaOverlay Empty { get; } = new(
        Array.Empty<TryxOverlayLine>(), Array.Empty<(double X, double Y)>(), 0xFFFFFF, "roboto-regular", 100, "left", null, null);
}

public static partial class TryxRkProtocol
{
    /// <summary>Suffix that marks a split-area clip on the panel.</summary>
    public const string SplitMediaSuffix = ".h264_1120x1080";

    public const int SplitAreaWidth = 1120;

    public static bool IsSplitMediaFile(string? name)
        => name is not null && name.EndsWith(SplitMediaSuffix, StringComparison.Ordinal);

    // Geometry as captured from Kanali; stat widgets are inset from their area origin, the badge more so.
    private const int SplitBadgeWidth = 1000;
    private const int SplitBadgeInset = 70;
    // The badge text is always the light color, whatever color the area's overlay uses.
    private const int SplitWhiteRgb = 0xDCDCDC;
    // Badge gradient ends (f6 start, f7 end) and the GPU element's f4, copied from the capture.
    private const int SplitCpuBadgeFrom = 0xA92F2C, SplitCpuBadgeTo = 0xCB6236;
    private const int SplitGpuBadgeFrom = 0x629A00, SplitGpuBadgeTo = 0x79AB51;
    private const int SplitGpuBadgeF4 = 20;
    private const int SplitBadgeStyle = 3;
    private const int SplitBadgeWidgetF7 = 2;
    private const int SplitBadgeWidgetId = 300;
    private const int SplitBadgeWidgetStep = 100;
    private const int SplitBadgeSize = 30;
    private const int SplitBadgeSizeLarge = 45;
    // A badge row (text plus its pill padding) is drawn about twice as tall as its text size.
    private const int SplitBadgeRowHeightFactor = 2;
    // The badge keeps this font whatever font the area uses.
    private const string SplitBadgeFont = "roboto-regular";

    /// <summary>
    /// f201 for the two split areas: per area its overlay widgets (the full-screen layout inside the area's
    /// own box) then its badge widget. Both areas empty gives the empty f201 that clears the overlay.
    /// For <paramref name="rotation"/> 180 the areas trade sides and each area's layout is mirrored, as the
    /// full-screen overlay is (inferred, not captured); 90 and 270 are not turned.
    /// </summary>
    public static byte[] BuildSplitOverlay(TryxSplitAreaOverlay left, TryxSplitAreaOverlay right, int rotation = 0)
    {
        var mirror = NormalizeRotation(rotation) == 180;
        var body = new List<byte>();
        AppendSplitArea(body, area: 1, left, mirror);
        AppendSplitArea(body, area: 2, right, mirror);
        var payload = new List<byte>();
        WriteLengthDelimited(payload, fieldNumber: 1, Array.Empty<byte>());
        WriteLengthDelimited(payload, fieldNumber: 201, body.ToArray());
        return WrapFrame(payload);
    }

    private static void AppendSplitArea(List<byte> f201Body, int area, TryxSplitAreaOverlay cfg, bool mirror)
    {
        // Each area's widget ids start at a hundred per area, clear of the badge widget ids.
        var originX = (mirror ? 2 - area : area - 1) * SplitAreaWidth;
        AppendOverlayItems(
            f201Body, cfg.Lines, cfg.Positions, cfg.ColorRgb, cfg.Font, cfg.SizePercent, cfg.Align,
            mirror ? 180 : 0, SplitAreaWidth, OverlayPanelHeight, originX, idBase: 100 * area);

        var alignF6 = cfg.Align switch
        {
            "center" => OverlayAlignCenterF6,
            "right" => mirror ? OverlayAlignLeftF6 : OverlayAlignRightF6,
            _ => mirror ? OverlayAlignRightF6 : OverlayAlignLeftF6,
        };
        // The badge is placed from the area's own origin, as before.
        originX = (area - 1) * SplitAreaWidth;
        if (cfg.CpuBadge is null && cfg.GpuBadge is null)
        {
            return;
        }
        var badgeSize = cfg.LargeBadge ? SplitBadgeSizeLarge : SplitBadgeSize;
        var badgeId = SplitBadgeWidgetId + (area - 1) * SplitBadgeWidgetStep;
        var badge = new List<byte>();
        WriteVarintField(badge, 1, (ulong)badgeId);
        var badgeX = originX + SplitBadgeInset;
        var badgeY = SplitBadgeInset;
        if (mirror)
        {
            // The badge has no height on the wire, so mirror its top edge by the rows it draws.
            var rows = (cfg.CpuBadge is not null ? 1 : 0) + (cfg.GpuBadge is not null ? 1 : 0);
            var badgeHeight = rows * SplitBadgeRowHeightFactor * badgeSize;
            (badgeX, badgeY) = (OverlayPanelWidth - (badgeX + SplitBadgeWidth), Math.Max(0, OverlayPanelHeight - (badgeY + badgeHeight)));
        }
        WriteVarintField(badge, 2, (ulong)badgeX);
        WriteVarintField(badge, 3, (ulong)badgeY);
        WriteVarintField(badge, 4, SplitBadgeWidth);
        WriteVarintField(badge, 6, (ulong)alignF6);
        WriteVarintField(badge, 7, SplitBadgeWidgetF7);
        if (cfg.CpuBadge is not null)
        {
            WriteLengthDelimited(badge, 8, SplitBadgeElement(badgeId + 1, 0, SplitCpuBadgeFrom, SplitCpuBadgeTo, cfg.CpuBadge, badgeSize));
        }
        if (cfg.GpuBadge is not null)
        {
            WriteLengthDelimited(badge, 8, SplitBadgeElement(badgeId + 2, SplitGpuBadgeF4 * badgeSize / SplitBadgeSize, SplitGpuBadgeFrom, SplitGpuBadgeTo, cfg.GpuBadge, badgeSize));
        }
        WriteLengthDelimited(f201Body, 1, badge.ToArray());
    }

    // elem { f1 id, f4?, f5 3, f6 from, f7 to, f8 font, f9 size, f10 light text, f11 padded name }
    private static byte[] SplitBadgeElement(int id, int f4, int from, int to, string name, int size)
    {
        var elem = new List<byte>();
        WriteVarintField(elem, 1, (ulong)id);
        if (f4 > 0)
        {
            WriteVarintField(elem, 4, (ulong)f4);
        }
        WriteVarintField(elem, 5, SplitBadgeStyle);
        WriteVarintField(elem, 6, (ulong)from);
        WriteVarintField(elem, 7, (ulong)to);
        WriteLengthDelimited(elem, 8, Encoding.UTF8.GetBytes(SplitBadgeFont));
        WriteVarintField(elem, 9, (ulong)size);
        WriteVarintField(elem, 10, SplitWhiteRgb);
        WriteLengthDelimited(elem, 11, Encoding.UTF8.GetBytes("  " + name + "  "));
        return elem.ToArray();
    }
}
