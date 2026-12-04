using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Nexus.Service.Persistence;

namespace Nexus.Service.PerfOverlay;

/// <summary>Allowed values of the performance overlay settings, and the clamp every read and write goes through.</summary>
public static partial class PerfOverlayRules
{
    public const int MinScalePercent = 50;
    public const int MaxScalePercent = 200;
    /// <summary>Offsets are percent: 100 is a quarter of the display's work-area width (X) or height (Y).</summary>
    public const int MaxOffsetPercent = 100;
    public const int MaxDisplayIdLength = 256;
    public const int MaxSavedPresets = 20;
    public const int MaxPresetNameLength = 40;
    public const int MaxPresetIdLength = 64;

    public static readonly string[] Corners = { "top-left", "top-center", "top-right", "bottom-left", "bottom-center", "bottom-right" };
    public static readonly string[] Layouts = { "stacked", "strip" };
    public static readonly string[] GraphSizes = { "small", "medium", "large" };

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex HexColor();

    /// <summary>
    /// A copy with every choice pulled back into its allowed set; a config from the first version gets its item list here.
    /// The look always belongs to the selected preset: a look that differs from it is stored into that preset (a built-in's
    /// override, or the saved preset), which also migrates the retired "custom" selection to <c>standard</c>.
    /// </summary>
    public static PerfOverlaySettings Normalized(PerfOverlaySettings? source, Func<string, string?>? sensorType = null)
    {
        var s = source ?? new PerfOverlaySettings();
        var saved = NormalizedSaved(s.SavedPresets);
        var overrides = NormalizedOverrides(s.PresetOverrides);
        var names = NormalizedNames(s.PresetNames);
        var look = s.Items is null ? MigratedLook(s) : NormalizedLook(LookOf(s), sensorType);
        var preset = s.Items is null ? MigratedPresetId(s) : s.Preset ?? "";
        if (preset == PerfOverlayPresets.LegacyCustom)
        {
            preset = PerfOverlayPresets.Default;
        }
        else if (!IsKnownPreset(preset, saved))
        {
            preset = PerfOverlayPresets.Default;
            look = NormalizedLook(PresetLook(preset, overrides, saved));
        }
        StoreIntoPreset(preset, look, overrides, saved);
        return new PerfOverlaySettings
        {
            Enabled = s.Enabled,
            DisplayId = (s.DisplayId ?? "").Length <= MaxDisplayIdLength ? s.DisplayId ?? "" : "",
            HideFromCapture = s.HideFromCapture,
            Corner = Array.IndexOf(Corners, s.Corner) >= 0 ? s.Corner : Corners[0],
            OffsetX = Math.Clamp(s.OffsetX, 0, MaxOffsetPercent),
            OffsetY = Math.Clamp(s.OffsetY, 0, MaxOffsetPercent),
            ScalePercent = Math.Clamp(s.ScalePercent, MinScalePercent, MaxScalePercent),
            Preset = preset,
            Layout = look.Layout,
            ValueColor = look.ValueColor,
            LabelColor = look.LabelColor,
            Outline = look.Outline,
            PlateOpacity = look.PlateOpacity,
            ThresholdColors = look.ThresholdColors,
            GraphSize = look.GraphSize,
            Items = look.Items,
            SavedPresets = saved,
            PresetOverrides = overrides,
            PresetNames = names,
        };
    }

    // A built-in keeps a differing look as its override (dropped again when the look returns to the built-in's); a saved preset is updated in place.
    private static void StoreIntoPreset(string preset, PerfOverlayLook look, Dictionary<string, PerfOverlayLook> overrides, List<PerfOverlaySavedPreset> saved)
    {
        if (PerfOverlayPresets.BuiltIn(preset) is { } builtIn)
        {
            if (SameLook(look, builtIn)) overrides.Remove(preset);
            else if (!overrides.TryGetValue(preset, out var current) || !SameLook(look, current)) overrides[preset] = NormalizedLook(look);
            return;
        }
        var target = saved.Find(p => p.Id == preset);
        if (target is not null && !SameLook(look, target.Config)) target.Config = NormalizedLook(look);
    }

    /// <summary>A built-in's custom name when it is a valid name that differs from the id; the id itself is the default and is never stored.</summary>
    private static Dictionary<string, string> NormalizedNames(Dictionary<string, string>? source)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (source is null) return result;
        foreach (var id in PerfOverlayPresets.BuiltInIds)
        {
            if (source.TryGetValue(id, out var raw) && CleanName(raw) is { } name && !string.Equals(name, id, StringComparison.OrdinalIgnoreCase))
                result[id] = name;
        }
        return result;
    }

    private static Dictionary<string, PerfOverlayLook> NormalizedOverrides(Dictionary<string, PerfOverlayLook>? source)
    {
        var result = new Dictionary<string, PerfOverlayLook>(StringComparer.Ordinal);
        if (source is null) return result;
        foreach (var id in PerfOverlayPresets.BuiltInIds)
        {
            if (!source.TryGetValue(id, out var look) || look is null) continue;
            var compact = NormalizedLook(look);
            if (!SameLook(compact, PerfOverlayPresets.BuiltIn(id)!)) result[id] = compact;
        }
        return result;
    }

    /// <summary>The preset-covered fields of the settings, as a standalone look.</summary>
    public static PerfOverlayLook LookOf(PerfOverlaySettings s) => new()
    {
        Layout = s.Layout,
        Items = s.Items is null ? new List<PerfOverlayItem>() : new List<PerfOverlayItem>(s.Items),
        ValueColor = s.ValueColor,
        LabelColor = s.LabelColor,
        Outline = s.Outline,
        Plate = s.Plate,
        PlateOpacity = s.PlateOpacity,
        ThresholdColors = s.ThresholdColors,
        GraphSize = s.GraphSize,
    };

    /// <summary>Replaces the preset-covered fields of <paramref name="s"/> with <paramref name="look"/>; every other field stays.</summary>
    public static void ApplyLook(PerfOverlaySettings s, PerfOverlayLook look)
    {
        var l = NormalizedLook(look);
        s.Layout = l.Layout;
        s.Items = l.Items;
        s.ValueColor = l.ValueColor;
        s.LabelColor = l.LabelColor;
        s.Outline = l.Outline;
        s.Plate = null;
        s.PlateOpacity = l.PlateOpacity;
        s.ThresholdColors = l.ThresholdColors;
        s.GraphSize = l.GraphSize;
    }

    /// <summary>The plate opacity of a look, 0 to 100. A look from before the plate had a single slider (it carries the old on switch) migrates: off is 0, on keeps its opacity (60, the old default, when none was stored).</summary>
    private static int PlateOpacityOf(PerfOverlayLook l)
    {
        if (l.Plate is not { } on) return Math.Clamp(l.PlateOpacity, 0, 100);
        return on ? (l.PlateOpacity > 0 ? Math.Clamp(l.PlateOpacity, 0, 100) : 60) : 0;
    }

    public static PerfOverlayLook NormalizedLook(PerfOverlayLook? source, Func<string, string?>? sensorType = null)
    {
        var l = source ?? new PerfOverlayLook();
        return new PerfOverlayLook
        {
            Layout = Array.IndexOf(Layouts, l.Layout) >= 0 ? l.Layout : Layouts[0],
            Items = NormalizedItems(l.Items, sensorType),
            ValueColor = Color(l.ValueColor) ?? PerfOverlayPresets.DefaultValueColor,
            LabelColor = Color(l.LabelColor) ?? PerfOverlayPresets.DefaultLabelColor,
            Outline = l.Outline,
            PlateOpacity = PlateOpacityOf(l),
            ThresholdColors = l.ThresholdColors,
            GraphSize = Array.IndexOf(GraphSizes, l.GraphSize) >= 0 ? l.GraphSize : "medium",
        };
    }

    public const int MaxItems = 32;
    public const int MaxLabelLength = 6;
    public const int MaxRowIdLength = 24;
    public const int MaxSensorIdLength = 256;

    /// <summary>
    /// The shown items in order, at most <see cref="MaxItems"/>. An item needs a row id (made up when missing) and a source: a catalog
    /// metric (Auto), a sensor id, or both, in which case the sensor wins and the metric is the Auto fallback. A mode the effective
    /// source does not allow falls back to number or the metric's default.
    /// <paramref name="sensorType"/> maps a sensor id to its type where known (null when not), so bars stay on percent sensors.
    /// An entry from an earlier dev build (a bare metric id, or on:false) is migrated here.
    /// </summary>
    public static List<PerfOverlayItem> NormalizedItems(IEnumerable<PerfOverlayItem?>? items, Func<string, string?>? sensorType = null)
    {
        var result = new List<PerfOverlayItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items ?? Array.Empty<PerfOverlayItem?>())
        {
            if (result.Count >= MaxItems) break;
            if (item is null || item.On == false) continue;
            // A metric is the Auto source and a sensor id overrides it; an item needs at least one. An invalid sensor id is
            // dropped when a metric remains to fall back on, and an unknown metric is dropped when a sensor remains.
            var metricId = item.Metric is { Length: > 0 } && PerfOverlayCatalog.Find(item.Metric) is not null ? item.Metric : null;
            var sensorId = item.Sensor is { Length: > 0 } && item.Sensor.Length <= MaxSensorIdLength ? item.Sensor : null;
            // A list from the first customization builds named only the metric, in the row id.
            if (metricId is null && sensorId is null && PerfOverlayCatalog.Find(item.Id) is not null) metricId = item.Id;
            if (metricId is null && sensorId is null) continue;

            // The modes are those of the effective source: the sensor when set, else the metric.
            string mode;
            if (sensorId is not null)
            {
                mode = item.Show is PerfOverlayModes.Number or PerfOverlayModes.Graph ? item.Show
                    : item.Show == PerfOverlayModes.Bar && (sensorType?.Invoke(sensorId) is not { } type || PerfOverlaySensorKind.Of(type).Percent) ? PerfOverlayModes.Bar
                    : PerfOverlayModes.Number;
            }
            else
            {
                var metric = PerfOverlayCatalog.Find(metricId)!;
                mode = item.Show is { Length: > 0 } && Array.IndexOf(metric.Modes, item.Show) >= 0 ? item.Show : metric.DefaultMode;
            }
            var defaultLabel = metricId is null ? "" : PerfOverlayCatalog.Find(metricId)!.DefaultLabel;

            var id = item.Id?.Trim() ?? "";
            if (id.Length > MaxRowIdLength) id = id[..MaxRowIdLength];
            if (id.Length == 0) id = (metricId ?? "s") + "-" + (result.Count + 1);
            if (!seen.Add(id)) continue;
            result.Add(new PerfOverlayItem
            {
                Id = id,
                Label = item.Label is null ? defaultLabel : CleanLabel(item.Label),
                Metric = metricId,
                Sensor = sensorId,
                Show = mode,
                Color = Color(item.Color),
            });
        }
        return result;
    }

    /// <summary>A trimmed label of at most <see cref="MaxLabelLength"/> characters with control characters removed; empty is allowed (an unlabeled line).</summary>
    public static string CleanLabel(string? label)
    {
        var clean = new System.Text.StringBuilder();
        foreach (var c in (label ?? "").Trim())
        {
            if (!char.IsControl(c)) clean.Append(c);
        }
        var text = clean.ToString().Trim();
        return text.Length > MaxLabelLength ? text[..MaxLabelLength].TrimEnd() : text;
    }

    /// <summary>"#RRGGBB" upper-cased, or null when <paramref name="value"/> is not one.</summary>
    public static string? Color(string? value) => value is not null && HexColor().IsMatch(value) ? value.ToUpperInvariant() : null;

    /// <summary>Compares everything a preset covers. Items compare by content (label, source, mode, color), not by row id.</summary>
    public static bool SameLook(PerfOverlayLook a, PerfOverlayLook b)
    {
        if (a.Layout != b.Layout || a.ValueColor != b.ValueColor || a.LabelColor != b.LabelColor || a.Outline != b.Outline
            || a.PlateOpacity != b.PlateOpacity
            || a.ThresholdColors != b.ThresholdColors || a.GraphSize != b.GraphSize)
        {
            return false;
        }
        return SameItems(a.Items, b.Items);
    }

    public static bool SameItems(IReadOnlyList<PerfOverlayItem> x, IReadOnlyList<PerfOverlayItem> y)
    {
        if (x.Count != y.Count) return false;
        for (var i = 0; i < x.Count; i++)
        {
            if (x[i].Label != y[i].Label || x[i].Metric != y[i].Metric || x[i].Sensor != y[i].Sensor
                || x[i].Show != y[i].Show || x[i].Color != y[i].Color)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>The effective look of a preset id: a built-in's override when it has one, else the built-in; a saved preset's own; null for any other id.</summary>
    public static PerfOverlayLook? PresetLook(string? id, IReadOnlyDictionary<string, PerfOverlayLook> overrides, IReadOnlyList<PerfOverlaySavedPreset> saved)
    {
        if (PerfOverlayPresets.BuiltIn(id) is { } builtIn)
            return id is not null && overrides.TryGetValue(id, out var edited) ? NormalizedLook(edited) : builtIn;
        foreach (var p in saved)
        {
            if (p.Id == id) return NormalizedLook(p.Config);
        }
        return null;
    }

    private static bool IsKnownPreset(string id, IReadOnlyList<PerfOverlaySavedPreset> saved)
    {
        if (PerfOverlayPresets.IsBuiltIn(id)) return true;
        foreach (var p in saved)
        {
            if (p.Id == id) return true;
        }
        return false;
    }

    private static List<PerfOverlaySavedPreset> NormalizedSaved(List<PerfOverlaySavedPreset>? source)
    {
        var result = new List<PerfOverlaySavedPreset>();
        if (source is null) return result;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in source)
        {
            if (result.Count >= MaxSavedPresets) break;
            var name = CleanName(p?.Name);
            if (p is null || name is null || string.IsNullOrEmpty(p.Id) || p.Id.Length > MaxPresetIdLength
                || PerfOverlayPresets.IsBuiltIn(p.Id) || p.Id == PerfOverlayPresets.LegacyCustom || !seen.Add(p.Id))
            {
                continue;
            }
            result.Add(new PerfOverlaySavedPreset { Id = p.Id, Name = name, Config = NormalizedLook(p.Config) });
        }
        return result;
    }

    /// <summary>A trimmed name of 1 to <see cref="MaxPresetNameLength"/> characters, or null.</summary>
    public static string? CleanName(string? name)
    {
        var trimmed = name?.Trim();
        return string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxPresetNameLength ? null : trimmed;
    }

    // The first version's row switches: start from the standard look and drop what was off.
    private static PerfOverlayLook MigratedLook(PerfOverlaySettings s)
    {
        var look = PerfOverlayPresets.BuiltIn(PerfOverlayPresets.Default)!;
        look.Plate = s.Plate;
        look.PlateOpacity = s.PlateOpacity;
        look.Items.RemoveAll(item => DroppedByLegacy(s, item.Id));
        return NormalizedLook(look);
    }

    private static string MigratedPresetId(PerfOverlaySettings s) =>
        s.ShowGpu is false || s.ShowCpu is false || s.ShowRam is false || s.ShowFps is false
            || s.ShowFrametime is false || s.ShowClock is false || s.ShowPower is false
            ? PerfOverlayPresets.LegacyCustom
            : PerfOverlayPresets.Default;

    private static bool DroppedByLegacy(PerfOverlaySettings s, string id) =>
        (s.ShowGpu is false && id.StartsWith("gpu.", StringComparison.Ordinal))
        || (s.ShowCpu is false && id.StartsWith("cpu.", StringComparison.Ordinal))
        || (s.ShowRam is false && id == "ram.used")
        || (s.ShowFps is false && id is "fps" or "fps.low1" or "fps.avg")
        || (s.ShowFrametime is false && id == PerfOverlayCatalog.FrametimeId)
        || (s.ShowClock is false && id is "gpu.clock" or "cpu.clock")
        || (s.ShowPower is false && id is "gpu.power" or "cpu.power");

    /// <summary>Whether the overlay needs fps capture: any fps metric or the frame-time graph reads it.</summary>
    public static bool WantsFps(PerfOverlaySettings s)
    {
        if (s.Items is null) return false;
        foreach (var item in s.Items)
        {
            if (item.Sensor is null && item.Metric is not null && PerfOverlayCatalog.IsFpsMetric(item.Metric)) return true;
        }
        return false;
    }

    /// <summary>Exclusion from screen capture needs Windows 10 2004 (build 19041).</summary>
    public static bool CaptureExclusionSupported(OperatingSystem os) =>
        os.Platform == PlatformID.Win32NT && os.Version.Major >= 10 && os.Version.Build >= 19041;
}
