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
    string? GpuBadge);

public static partial class TryxRkProtocol
{
    /// <summary>Suffix of a 1120x1080 split clip on the panel.</summary>
    public const string SplitMediaSuffix = ".h264_1120x1080";

    public const int SplitAreaWidth = 1120;

    public static bool IsSplitMediaFile(string? name)
        => name is not null && name.EndsWith(SplitMediaSuffix, StringComparison.Ordinal);

    // Geometry captured from Kanali: stat widgets sit 60 right of the area origin, 1000 wide, 160
    // tall, 280 apart from y 170. The badge widget sits 70 in from the origin and the top.
    private const int SplitStatInsetX = 60;
    private const int SplitStatFirstY = 170;
    private const int SplitStatStepY = 280;
    private const int SplitStatWidth = 1000;
    private const int SplitStatHeight = 160;
    private const int SplitBadgeInset = 70;
    private const int SplitLabelSize = 30;
    private const int SplitValueSize = 160;
    private const int SplitUnitSize = 36;
    private const int SplitLabelRoboto = 26;
    // Text colors: Kanali's black swatch sends no f10; white is 0xDCDCDC. The badge text is always
    // 0xDCDCDC, even on the area whose stats are black.
    private const int SplitWhiteRgb = 0xDCDCDC;
    // Badge gradient ends (f6 start, f7 end) and the GPU element's f4, as captured.
    private const int SplitCpuBadgeFrom = 0xA92F2C, SplitCpuBadgeTo = 0xCB6236;
    private const int SplitGpuBadgeFrom = 0x629A00, SplitGpuBadgeTo = 0x79AB51;
    private const int SplitGpuBadgeF4 = 20;
    private const int SplitBadgeStyle = 3;
    private const int SplitBadgeWidgetF7 = 2;
    private const int SplitBadgeWidgetId = 300;
    private const int SplitBadgeWidgetStep = 100;
    private const int SplitBadgeSize = 30;

    /// <summary>
    /// f201 for the two split areas: per area its stat widgets then its badge widget (the order Kanali
    /// sends). Alignment only changes the widget's f6, never its box (captured for right; center and
    /// left are inferred the same way). Both areas empty gives the empty f201 that clears the overlay.
    /// </summary>
    public static byte[] BuildSplitOverlay(TryxSplitAreaOverlay left, TryxSplitAreaOverlay right)
    {
        var body = new List<byte>();
        AppendSplitArea(body, area: 1, left);
        AppendSplitArea(body, area: 2, right);
        var payload = new List<byte>();
        WriteLengthDelimited(payload, fieldNumber: 1, Array.Empty<byte>());
        WriteLengthDelimited(payload, fieldNumber: 201, body.ToArray());
        return WrapFrame(payload);
    }

    private static void AppendSplitArea(List<byte> f201Body, int area, TryxSplitAreaOverlay cfg)
    {
        var originX = (area - 1) * SplitAreaWidth;
        var alignF6 = cfg.Align switch
        {
            "center" => OverlayAlignCenterF6,
            "right" => OverlayAlignRightF6,
            _ => OverlayAlignLeftF6,
        };
        var colorRgb = cfg.WhiteText ? SplitWhiteRgb : -1;
        var roboto = cfg.Font.StartsWith("roboto", StringComparison.Ordinal);

        for (var slot = 0; slot < cfg.Stats.Count; slot++)
        {
            var stat = cfg.Stats[slot];
            var widget = new List<byte>();
            WriteVarintField(widget, 1, (ulong)(100 * area + stat.SensorIndex));
            WriteVarintField(widget, 2, (ulong)(originX + SplitStatInsetX));
            WriteVarintField(widget, 3, (ulong)(SplitStatFirstY + slot * SplitStatStepY));
            WriteVarintField(widget, 4, SplitStatWidth);
            WriteVarintField(widget, 5, SplitStatHeight);
            WriteVarintField(widget, 6, (ulong)alignF6);
            WriteVarintField(widget, 7, OverlayWidgetF7);
            var elemBase = 100 * area + 3 * stat.SensorIndex;
            WriteLengthDelimited(widget, 8, SplitTextElement(elemBase + 1, true, roboto, cfg.Font, SplitLabelSize, colorRgb, stat.Label));
            WriteLengthDelimited(widget, 8, SplitTextElement(elemBase + 2, false, roboto, cfg.Font, SplitValueSize, colorRgb, stat.Value));
            WriteLengthDelimited(widget, 8, SplitTextElement(elemBase + 3, false, roboto, cfg.Font, SplitUnitSize, colorRgb, stat.Unit));
            WriteLengthDelimited(f201Body, 1, widget.ToArray());
        }

        if (cfg.CpuBadge is null && cfg.GpuBadge is null)
        {
            return;
        }
        // The right area's badge ids (400 series) were never captured; they follow the left's 300 series.
        var badgeId = SplitBadgeWidgetId + (area - 1) * SplitBadgeWidgetStep;
        var badge = new List<byte>();
        WriteVarintField(badge, 1, (ulong)badgeId);
        WriteVarintField(badge, 2, (ulong)(originX + SplitBadgeInset));
        WriteVarintField(badge, 3, SplitBadgeInset);
        WriteVarintField(badge, 4, SplitStatWidth);
        WriteVarintField(badge, 6, OverlayAlignLeftF6);
        WriteVarintField(badge, 7, SplitBadgeWidgetF7);
        if (cfg.CpuBadge is not null)
        {
            WriteLengthDelimited(badge, 8, SplitBadgeElement(badgeId + 1, 0, SplitCpuBadgeFrom, SplitCpuBadgeTo, cfg.Font, cfg.CpuBadge));
        }
        if (cfg.GpuBadge is not null)
        {
            WriteLengthDelimited(badge, 8, SplitBadgeElement(badgeId + 2, SplitGpuBadgeF4, SplitGpuBadgeFrom, SplitGpuBadgeTo, cfg.Font, cfg.GpuBadge));
        }
        WriteLengthDelimited(f201Body, 1, badge.ToArray());
    }

    // elem { f1 id, f2 1 (label), f4 26 (label, roboto only), f8 font, f9 size, f10 color?, f11 text }
    private static byte[] SplitTextElement(int id, bool label, bool roboto, string font, int size, int colorRgb, string text)
    {
        var elem = new List<byte>();
        WriteVarintField(elem, 1, (ulong)id);
        if (label)
        {
            WriteVarintField(elem, 2, 1);
            if (roboto)
            {
                WriteVarintField(elem, 4, SplitLabelRoboto);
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

    // elem { f1 id, f4?, f5 3, f6 from, f7 to, f8 font, f9 30, f10 0xDCDCDC, f11 "  name  " }
    private static byte[] SplitBadgeElement(int id, int f4, int from, int to, string font, string name)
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
        WriteLengthDelimited(elem, 8, Encoding.UTF8.GetBytes(font));
        WriteVarintField(elem, 9, SplitBadgeSize);
        WriteVarintField(elem, 10, SplitWhiteRgb);
        WriteLengthDelimited(elem, 11, Encoding.UTF8.GetBytes("  " + name + "  "));
        return elem.ToArray();
    }
}
