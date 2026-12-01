using System;
using System.Collections.Generic;
using System.Text;

namespace Nexus.Service.Peripherals.Tryx.Panorama;

/// <summary>One stat line of a split area: catalog index (see <see cref="TryxSplitSensors"/>), its label,
/// the live value text and the unit text.</summary>
public readonly record struct TryxSplitStat(int SensorIndex, string Label, string Value, string Unit);

/// <summary>Everything the f201 encoder needs for one split area. <see cref="Stats"/> are drawn top to
/// bottom in the order given; a null badge name leaves that badge out.</summary>
public sealed record TryxSplitAreaOverlay(
    IReadOnlyList<TryxSplitStat> Stats,
    bool WhiteText,
    string Align,
    string Font,
    string? CpuBadge,
    string? GpuBadge,
    bool LargeBadge = false);

public static partial class TryxRkProtocol
{
    /// <summary>Suffix that marks a split-area clip on the panel.</summary>
    public const string SplitMediaSuffix = ".h264_1120x1080";

    public const int SplitAreaWidth = 1120;

    public static bool IsSplitMediaFile(string? name)
        => name is not null && name.EndsWith(SplitMediaSuffix, StringComparison.Ordinal);

    // Geometry as captured from Kanali; stat widgets are inset from their area origin, the badge more so.
    private const int SplitStatInsetX = 60;
    private const int SplitOrbitronOffsetY = 25;
    private const int SplitOrbitronValueSize = 110;
    private const string SplitOrbitronFont = "Orbitron-Regular";
    private const int SplitStatWidth = 1000;
    private const int SplitStatHeight = 160;
    private const int SplitBadgeInset = 70;
    private const int SplitLabelSize = 30;
    private const int SplitValueSize = 160;
    private const int SplitUnitSize = 36;
    private const int SplitLabelF4 = 26;
    // Kanali's black swatch sends no f10. The badge text is always the light color, even on a black area.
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
    // The badge keeps this font whatever font the area uses.
    private const string SplitBadgeFont = "roboto-regular";

    // Stat tops by how many stats the area shows. Two and three are captured; a single stat is
    // inferred at the middle slot of three.
    private static readonly int[][] SplitStatTops = [[450], [260, 630], [170, 450, 730]];

    private static int SplitStatTopY(int count, int slot) => SplitStatTops[Math.Clamp(count, 1, 3) - 1][slot];

    /// <summary>
    /// f201 for the two split areas: per area its stat widgets then its badge widget (the order Kanali
    /// sends). Alignment only changes f6 of the stat widgets and the badge, never their box. Both areas empty gives the empty f201 that clears the overlay.
    /// For <paramref name="rotation"/> 180 every box is mirrored across the panel, left/right alignment
    /// swaps and the areas trade sides, as the full-screen overlay does (inferred, not captured).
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
        var originX = (area - 1) * SplitAreaWidth;
        var alignF6 = cfg.Align switch
        {
            "center" => OverlayAlignCenterF6,
            "right" => mirror ? OverlayAlignLeftF6 : OverlayAlignRightF6,
            _ => mirror ? OverlayAlignRightF6 : OverlayAlignLeftF6,
        };
        var colorRgb = cfg.WhiteText ? SplitWhiteRgb : -1;
        // The label's f4 appears only on a left-aligned area, whatever the font.
        var labelF4 = alignF6 == OverlayAlignLeftF6;
        var orbitron = cfg.Font == SplitOrbitronFont;
        var valueSize = orbitron ? SplitOrbitronValueSize : SplitValueSize;

        for (var slot = 0; slot < cfg.Stats.Count; slot++)
        {
            var stat = cfg.Stats[slot];
            var widget = new List<byte>();
            WriteVarintField(widget, 1, (ulong)(100 * area + stat.SensorIndex));
            var statX = originX + SplitStatInsetX;
            var statY = SplitStatTopY(cfg.Stats.Count, slot) + (orbitron ? SplitOrbitronOffsetY : 0);
            if (mirror)
            {
                (statX, statY) = (OverlayPanelWidth - (statX + SplitStatWidth), OverlayPanelHeight - (statY + SplitStatHeight));
            }
            WriteVarintField(widget, 2, (ulong)statX);
            WriteVarintField(widget, 3, (ulong)statY);
            WriteVarintField(widget, 4, SplitStatWidth);
            WriteVarintField(widget, 5, SplitStatHeight);
            WriteVarintField(widget, 6, (ulong)alignF6);
            WriteVarintField(widget, 7, OverlayWidgetF7);
            var elemBase = 100 * area + 3 * stat.SensorIndex;
            WriteLengthDelimited(widget, 8, SplitTextElement(elemBase + 1, true, labelF4, cfg.Font, SplitLabelSize, colorRgb, stat.Label));
            WriteLengthDelimited(widget, 8, SplitTextElement(elemBase + 2, false, labelF4, cfg.Font, valueSize, colorRgb, stat.Value));
            if (stat.Unit.Length > 0)
            {
                WriteLengthDelimited(widget, 8, SplitTextElement(elemBase + 3, false, labelF4, cfg.Font, SplitUnitSize, colorRgb, stat.Unit));
            }
            WriteLengthDelimited(f201Body, 1, widget.ToArray());
        }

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
            // The badge has no captured height, so only its origin is mirrored.
            (badgeX, badgeY) = (OverlayPanelWidth - (badgeX + SplitStatWidth), OverlayPanelHeight - badgeY);
        }
        WriteVarintField(badge, 2, (ulong)badgeX);
        WriteVarintField(badge, 3, (ulong)badgeY);
        WriteVarintField(badge, 4, SplitStatWidth);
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

    // elem { f1 id, f2 1 (label), f4 26 (label, left-aligned areas only), f8 font, f9 size, f10 color?, f11 text }
    private static byte[] SplitTextElement(int id, bool label, bool labelF4, string font, int size, int colorRgb, string text)
    {
        var elem = new List<byte>();
        WriteVarintField(elem, 1, (ulong)id);
        if (label)
        {
            WriteVarintField(elem, 2, 1);
            if (labelF4)
            {
                WriteVarintField(elem, 4, SplitLabelF4);
            }
        }
        WriteLengthDelimited(elem, 8, Encoding.UTF8.GetBytes(font));
        WriteVarintField(elem, 9, (ulong)size);
        if (colorRgb >= 0)
        {
            WriteVarintField(elem, 10, (ulong)colorRgb);
        }
        WriteLengthDelimited(elem, 11, Encoding.UTF8.GetBytes(text));
        return elem.ToArray();
    }

    // elem { f1 id, f4?, f5 3, f6 from, f7 to, f8 font, f9 size, f10 0xDCDCDC, f11 "  name  " }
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
