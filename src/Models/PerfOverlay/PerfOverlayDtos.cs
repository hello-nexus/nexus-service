using System.Collections.Generic;
using Nexus.Service.PerfOverlay;
using Nexus.Service.Persistence;

namespace Nexus.Service.Models.PerfOverlay;

/// <summary>
/// GET /overlay/perf: one tick of the performance overlay, polled by nexus-overlay once a second.
/// One reading per configured item the service supplies, so the feed stays as small as the overlay's own list.
/// </summary>
public sealed class PerfOverlayFeedResponse
{
    /// <summary>The focused window's exe resolves to an installed game.</summary>
    public bool Game { get; set; }
    /// <summary>The focused app presents frames (the fps pacing read succeeded).</summary>
    public bool Presenting { get; set; }
    /// <summary>In the order of the configured items; an item the service cannot read has no entry or a null value.</summary>
    public List<PerfOverlayReading> Items { get; set; } = new();
    /// <summary>The median frame time over the stats window, for the graph's scale and stutter rule; only sent while a frame-time graph is shown.</summary>
    public double? MedianMs { get; set; }
}

/// <summary>GET /overlay/perf/frames: the presents since the overlay's cursor, polled continuously while a frame-time graph is shown.</summary>
public sealed class PerfOverlayFramesResponse
{
    /// <summary>Passed back as ?after= so the next poll gets only newer presents; 0 when nothing is presenting.</summary>
    public long Cursor { get; set; }
    /// <summary>Per present, oldest first: ms between it and this response.</summary>
    public float[] Ago { get; set; } = System.Array.Empty<float>();
    /// <summary>Per present, oldest first: its frame time in ms.</summary>
    public float[] Ms { get; set; } = System.Array.Empty<float>();
}

/// <summary>One configured item's current reading.</summary>
public sealed class PerfOverlayReading
{
    public string Id { get; set; } = "";
    /// <summary>The value in the metric's unit (%, degC, MHz, W, MB, RPM, fps, ms); null has no reading.</summary>
    public double? V { get; set; }
    /// <summary>Capacity for a bar (total MB); null for an item with no such bound.</summary>
    public double? Total { get; set; }
    /// <summary>"ok" | "warn" | "critical"; only set for graded metrics (temperatures, RAM).</summary>
    public string? Level { get; set; }
    /// <summary>Per-core load in percent (cpu.cores only).</summary>
    public double[]? Cores { get; set; }
}

public static class PerfOverlayLevels
{
    public const string Ok = "ok";
    public const string Warn = "warn";
    public const string Critical = "critical";
}

/// <summary>The perfOverlay block of GET /overlay/state: everything the overlay compiles its layout from.</summary>
public sealed class PerfOverlayStateDto
{
    public string Mode { get; set; } = PerfOverlayRules.ModeOff;
    /// <summary>The on/off switch read by clients from before <see cref="Mode"/>.</summary>
    public bool Enabled => Mode == PerfOverlayRules.ModeAlways;
    public string DisplayId { get; set; } = "";
    public bool HideFromCapture { get; set; }
    public string Corner { get; set; } = "top-left";
    /// <summary>Percent of a quarter of the work-area width, inward from the anchored edge; the overlay turns it into pixels.</summary>
    public int OffsetX { get; set; }
    /// <summary>Percent of a quarter of the work-area height.</summary>
    public int OffsetY { get; set; }
    public int ScalePercent { get; set; } = 100;
    public string Layout { get; set; } = "stacked";
    public string ValueColor { get; set; } = PerfOverlayPresets.DefaultValueColor;
    public string LabelColor { get; set; } = PerfOverlayPresets.DefaultLabelColor;
    public bool Outline { get; set; } = true;
    /// <summary>Backing plate opacity in percent; zero draws none. The plate color is fixed.</summary>
    public int PlateOpacity { get; set; }
    public bool ThresholdColors { get; set; } = true;
    public string GraphSize { get; set; } = "medium";
    /// <summary>The shown items in order, each with what the overlay needs to draw it.</summary>
    public List<PerfOverlayStateItem> Items { get; set; } = new();
    /// <summary>The Customize modal holds the editing lease: the overlay draws placeholders for items without a reading.</summary>
    public bool Editing { get; set; }
}

/// <summary>One shown item of /overlay/state: the row id readings are keyed by, plus label, unit, tags and text format.</summary>
public sealed class PerfOverlayStateItem
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>The catalog metric id for a metric item (the overlay treats frametime, cpu.cores and system.time specially); null for a sensor item.</summary>
    public string? Metric { get; set; }
    public string Show { get; set; } = "number";
    public string? Color { get; set; }
    public string Unit { get; set; } = "";
    /// <summary>The short tag a bar or graph line carries before its track.</summary>
    public string SubLabel { get; set; } = "";
    /// <summary>A small muted word before the value (HOT, MEM).</summary>
    public string Prefix { get; set; } = "";
    /// <summary>"whole" | "percent" | "tenths" | "hundredths" | "time".</summary>
    public string Format { get; set; } = "whole";
    /// <summary>The widest text the value column reserves.</summary>
    public string Template { get; set; } = "9999";
}

/// <summary>GET /perf-overlay: the stored settings plus what this machine supports.</summary>
public sealed class PerfOverlaySettingsResponse
{
    public bool Supported { get; set; }
    public bool CaptureExclusionSupported { get; set; }
    public string Mode { get; set; } = PerfOverlayRules.ModeOff;
    /// <summary>The on/off switch read by clients from before <see cref="Mode"/>.</summary>
    public bool Enabled => Mode == PerfOverlayRules.ModeAlways;
    public string DisplayId { get; set; } = "";
    public bool HideFromCapture { get; set; }
    public string Corner { get; set; } = "top-left";
    /// <summary>Percent of a quarter of the work-area width, inward from the anchored edge; the overlay turns it into pixels.</summary>
    public int OffsetX { get; set; }
    /// <summary>Percent of a quarter of the work-area height.</summary>
    public int OffsetY { get; set; }
    public int ScalePercent { get; set; } = 100;
    public string Preset { get; set; } = "standard";
    public string Layout { get; set; } = "stacked";
    public string ValueColor { get; set; } = PerfOverlayPresets.DefaultValueColor;
    public string LabelColor { get; set; } = PerfOverlayPresets.DefaultLabelColor;
    public bool Outline { get; set; } = true;
    /// <summary>Backing plate opacity in percent; zero draws none. The plate color is fixed.</summary>
    public int PlateOpacity { get; set; }
    public bool ThresholdColors { get; set; } = true;
    public string GraphSize { get; set; } = "medium";
    public List<PerfOverlayItem> Items { get; set; } = new();
    /// <summary>Which tabs differ from the selected built-in's shipped values (position from the global defaults); always false for data and look on a saved preset.</summary>
    public PerfOverlayResettable Resettable { get; set; } = new();
    public List<PerfOverlayCatalogEntry> Catalog { get; set; } = new();
    public List<PerfOverlayPresetDto> Presets { get; set; } = new();
}

/// <summary>A metric the overlay can show on this machine, with the modes it allows.</summary>
public sealed class PerfOverlayCatalogEntry
{
    public string Id { get; set; } = "";
    public string Group { get; set; } = "";
    public string[] Modes { get; set; } = System.Array.Empty<string>();
    public bool Available { get; set; }
}

public sealed class PerfOverlayPresetDto
{
    public string Id { get; set; } = "";
    public bool BuiltIn { get; set; }
    /// <summary>Null for a built-in the user has not renamed (the dashboard localizes its name from the id).</summary>
    public string? Name { get; set; }
    /// <summary>The effective look: a built-in's override if it has one, else the built-in. Items are the shown ones.</summary>
    public PerfOverlayLook Config { get; set; } = new();
}

/// <summary>POST /perf-overlay: only the fields present change. Order of effect: preset, scalars, items. Look fields are stored into the selected preset.</summary>
public sealed class PerfOverlaySettingsPatch
{
    public string? Mode { get; set; }
    /// <summary>The on/off switch a client from before <see cref="Mode"/> sends; ignored when a mode is present.</summary>
    public bool? Enabled { get; set; }
    public string? DisplayId { get; set; }
    public bool? HideFromCapture { get; set; }
    public string? Corner { get; set; }
    /// <summary>Percent (see the GET body).</summary>
    public int? OffsetX { get; set; }
    public int? OffsetY { get; set; }
    public int? ScalePercent { get; set; }
    /// <summary>Applies a built-in or saved preset's look and selects it.</summary>
    public string? Preset { get; set; }
    public string? Layout { get; set; }
    public string? ValueColor { get; set; }
    public string? LabelColor { get; set; }
    public bool? Outline { get; set; }
    public int? PlateOpacity { get; set; }
    public bool? ThresholdColors { get; set; }
    public string? GraphSize { get; set; }
    /// <summary>Replaces the whole list.</summary>
    public List<PerfOverlayItem>? Items { get; set; }
}

public sealed class PerfOverlayResettable
{
    public bool Data { get; set; }
    public bool Look { get; set; }
    public bool Position { get; set; }
}

/// <summary>POST /perf-overlay/reset.</summary>
public sealed class PerfOverlayResetBody
{
    /// <summary>"data" | "look" | "position".</summary>
    public string? Part { get; set; }
}

/// <summary>GET /perf-overlay/sources: everything the picker can offer, read on demand.</summary>
public sealed class PerfOverlaySourcesResponse
{
    public List<PerfOverlayMetricSource> Frame { get; set; } = new();
    public List<PerfOverlayMetricSource> Metrics { get; set; } = new();
    public List<PerfOverlayHardwareSource> Hardware { get; set; } = new();
}

public sealed class PerfOverlayMetricSource
{
    public string Metric { get; set; } = "";
    public string Name { get; set; } = "";
    public string Group { get; set; } = "";
    public string Unit { get; set; } = "";
    public string[] Modes { get; set; } = System.Array.Empty<string>();
    public bool Available { get; set; }
    /// <summary>For a smart metric, the sensor it resolves to right now.</summary>
    public string? ResolvedName { get; set; }
}

public sealed class PerfOverlayHardwareSource
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    /// <summary>The short group a new item's label starts with: GPU, CPU, RAM, MB, DISK, NET, else the first characters of the name.</summary>
    public string Group { get; set; } = "";
    public List<PerfOverlaySensorSource> Sensors { get; set; } = new();
}

public sealed class PerfOverlaySensorSource
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string Unit { get; set; } = "";
    public string[] Modes { get; set; } = System.Array.Empty<string>();
    /// <summary>The sensor's parent name: a drive's mount, which the dashboard appends to a volume name that lacks it.</summary>
    public string Parent { get; set; } = "";
}

/// <summary>POST /perf-overlay/editing: the Customize modal's lease heartbeat.</summary>
public sealed class PerfOverlayEditingBody
{
    public bool Editing { get; set; }
    /// <summary>A string the dashboard generates per modal open, so several open modals hold the lease independently; absent means one anonymous holder.</summary>
    public string? Client { get; set; }
}

/// <summary>POST and PATCH /perf-overlay/presets: the name of the preset to save or rename.</summary>
public sealed class PerfOverlayPresetBody
{
    public string? Name { get; set; }
}
