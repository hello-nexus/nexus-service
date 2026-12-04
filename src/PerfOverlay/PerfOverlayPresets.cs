using System;
using System.Collections.Generic;
using Nexus.Service.Persistence;

namespace Nexus.Service.PerfOverlay;

/// <summary>
/// The built-in presets, the only place they are defined. Names are localized by the dashboard from the id.
/// A preset covers the look only: never the enable switch, display, capture exclusion, anchor, offsets or scale.
/// </summary>
public static class PerfOverlayPresets
{
    /// <summary>The pseudo-preset earlier builds selected after an edit; a stored selection of it migrates to <see cref="Default"/>.</summary>
    public const string LegacyCustom = "custom";
    public const string Default = "standard";
    public const string DefaultValueColor = "#FF8A1F";
    public const string DefaultLabelColor = "#C9CED8";
    public const string DefaultPlateColor = "#000000";

    public static readonly string[] BuiltInIds = { "fps", "frames", "strip", "standard", "detailed" };

    private static PerfOverlayItem[] Items(params string[] spec)
    {
        // "id", "id:mode" or either with "@label"; the label defaults to the metric's group name and the mode to its default.
        var items = new PerfOverlayItem[spec.Length];
        for (var i = 0; i < spec.Length; i++)
        {
            var text = spec[i];
            string? label = null;
            var at = text.IndexOf('@');
            if (at >= 0)
            {
                label = text[(at + 1)..];
                text = text[..at];
            }
            var colon = text.IndexOf(':');
            var id = colon < 0 ? text : text[..colon];
            var metric = PerfOverlayCatalog.Find(id)!;
            items[i] = new PerfOverlayItem
            {
                Id = id,
                Label = label ?? metric.DefaultLabel,
                Metric = id,
                Show = colon < 0 ? metric.DefaultMode : text[(colon + 1)..],
            };
        }
        return items;
    }

    private static PerfOverlayLook Look(string layout, PerfOverlayItem[] items, bool plate = false, int plateOpacity = 60, string graphSize = "medium") => new()
    {
        Layout = layout,
        Items = new List<PerfOverlayItem>(items),
        ValueColor = DefaultValueColor,
        LabelColor = DefaultLabelColor,
        Outline = true,
        Plate = plate,
        PlateOpacity = plateOpacity,
        PlateColor = DefaultPlateColor,
        ThresholdColors = true,
        GraphSize = graphSize,
    };

    /// <summary>A fresh copy of a built-in preset's look, or null for any other id.</summary>
    public static PerfOverlayLook? BuiltIn(string? id) => id switch
    {
        "fps" => Look("stacked", Items("fps")),
        "frames" => Look("stacked", Items("fps", "fps.low1", "fps.avg", "frametime:graph")),
        "strip" => Look("strip", Items("fps", "fps.low1", "frametime:graph", "gpu.load", "gpu.temp", "cpu.load", "cpu.temp", "ram.used", "gpu.vram@VRAM"), plate: true, plateOpacity: 60),
        "standard" => Look("stacked", Items(
            "gpu.temp", "gpu.load", "gpu.clock", "gpu.power",
            "cpu.temp", "cpu.load", "cpu.clock", "cpu.power",
            "ram.used", "fps", "fps.low1", "fps.avg", "frametime:graph")),
        "detailed" => Look("stacked", Items(
            "gpu.load:bar", "gpu.temp", "gpu.hotspot", "gpu.memtemp", "gpu.clock", "gpu.power", "gpu.fan", "gpu.vram:bar",
            "cpu.load:bar", "cpu.temp", "cpu.clock", "cpu.power", "cpu.cores:bar",
            "ram.used:bar",
            "fps", "fps.low1", "fps.avg", "frametime:graph",
            "system.time"), plate: true, plateOpacity: 70, graphSize: "large"),
        _ => null,
    };

    public static bool IsBuiltIn(string? id) => id is not null && Array.IndexOf(BuiltInIds, id) >= 0;
}
