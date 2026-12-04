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
    public const int MaxOffsetPx = 400;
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
    public static PerfOverlaySettings Normalized(PerfOverlaySettings? source)
    {
        var s = source ?? new PerfOverlaySettings();
        var saved = NormalizedSaved(s.SavedPresets);
        var overrides = NormalizedOverrides(s.PresetOverrides);
        var look = s.Items is null ? MigratedLook(s) : NormalizedLook(LookOf(s));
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
            OffsetX = Math.Clamp(s.OffsetX, 0, MaxOffsetPx),
            OffsetY = Math.Clamp(s.OffsetY, 0, MaxOffsetPx),
            ScalePercent = Math.Clamp(s.ScalePercent, MinScalePercent, MaxScalePercent),
            Preset = preset,
            Layout = look.Layout,
            ValueColor = look.ValueColor,
            LabelColor = look.LabelColor,
            Outline = look.Outline,
            Plate = look.Plate,
            PlateOpacity = look.PlateOpacity,
            PlateColor = look.PlateColor,
            ThresholdColors = look.ThresholdColors,
            GraphSize = look.GraphSize,
            Items = look.Items,
            SavedPresets = saved,
            PresetOverrides = overrides,
        };
    }

    // A built-in keeps a differing look as its override (dropped again when the look returns to the built-in's); a saved preset is updated in place.
    private static void StoreIntoPreset(string preset, PerfOverlayLook look, Dictionary<string, PerfOverlayLook> overrides, List<PerfOverlaySavedPreset> saved)
    {
        if (PerfOverlayPresets.BuiltIn(preset) is { } builtIn)
        {
            if (SameLook(look, builtIn)) overrides.Remove(preset);
            else if (!overrides.TryGetValue(preset, out var current) || !SameLook(look, current)) overrides[preset] = Compact(look);
            return;
        }
        var target = saved.Find(p => p.Id == preset);
        if (target is not null && !SameLook(look, target.Config)) target.Config = Compact(look);
    }

    private static Dictionary<string, PerfOverlayLook> NormalizedOverrides(Dictionary<string, PerfOverlayLook>? source)
    {
        var result = new Dictionary<string, PerfOverlayLook>(StringComparer.Ordinal);
        if (source is null) return result;
        foreach (var id in PerfOverlayPresets.BuiltInIds)
        {
            if (!source.TryGetValue(id, out var look) || look is null) continue;
            var compact = Compact(look);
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
        PlateColor = s.PlateColor,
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
        s.Plate = l.Plate;
        s.PlateOpacity = l.PlateOpacity;
        s.PlateColor = l.PlateColor;
        s.ThresholdColors = l.ThresholdColors;
        s.GraphSize = l.GraphSize;
    }

    public static PerfOverlayLook NormalizedLook(PerfOverlayLook? source)
    {
        var l = source ?? new PerfOverlayLook();
        return new PerfOverlayLook
        {
            Layout = Array.IndexOf(Layouts, l.Layout) >= 0 ? l.Layout : Layouts[0],
            Items = NormalizedItems(l.Items),
            ValueColor = Color(l.ValueColor) ?? PerfOverlayPresets.DefaultValueColor,
            LabelColor = Color(l.LabelColor) ?? PerfOverlayPresets.DefaultLabelColor,
            Outline = l.Outline,
            Plate = l.Plate,
            PlateOpacity = Math.Clamp(l.PlateOpacity, 0, 100),
            PlateColor = Color(l.PlateColor) ?? PerfOverlayPresets.DefaultPlateColor,
            ThresholdColors = l.ThresholdColors,
            GraphSize = Array.IndexOf(GraphSizes, l.GraphSize) >= 0 ? l.GraphSize : "medium",
        };
    }

    /// <summary>
    /// The full catalog in the user's order: unknown ids and repeats are dropped, a mode the metric does not allow falls back to its default (position, color and on flag kept), and every
    /// catalog id missing from the list is appended off with its default mode. An entry without an on flag reads as on.
    /// </summary>
    public static List<PerfOverlayItem> NormalizedItems(IEnumerable<PerfOverlayItem?>? items)
    {
        var result = new List<PerfOverlayItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items ?? Array.Empty<PerfOverlayItem?>())
        {
            if (item is null || PerfOverlayCatalog.Find(item.Id) is not { } metric) continue;
            if (!seen.Add(metric.Id)) continue;
            var mode = item.Show is { Length: > 0 } && Array.IndexOf(metric.Modes, item.Show) >= 0 ? item.Show : metric.DefaultMode;
            result.Add(new PerfOverlayItem { Id = metric.Id, Show = mode, Color = Color(item.Color), On = item.On ?? true });
        }
        foreach (var metric in PerfOverlayCatalog.All)
        {
            if (seen.Contains(metric.Id)) continue;
            result.Add(new PerfOverlayItem { Id = metric.Id, Show = metric.DefaultMode, On = false });
        }
        return result;
    }

    public static bool IsOn(PerfOverlayItem item) => item.On != false;

    /// <summary>The items the overlay shows, in order.</summary>
    public static List<PerfOverlayItem> OnItems(IEnumerable<PerfOverlayItem>? items)
    {
        var result = new List<PerfOverlayItem>();
        foreach (var item in items ?? Array.Empty<PerfOverlayItem>())
        {
            if (IsOn(item)) result.Add(new PerfOverlayItem { Id = item.Id, Show = item.Show, Color = item.Color, On = true });
        }
        return result;
    }

    /// <summary>A look carrying only its on items, the compact form presets are stored and listed in.</summary>
    public static PerfOverlayLook Compact(PerfOverlayLook look)
    {
        var copy = NormalizedLook(look);
        copy.Items = OnItems(copy.Items);
        return copy;
    }

    /// <summary>"#RRGGBB" upper-cased, or null when <paramref name="value"/> is not one.</summary>
    public static string? Color(string? value) => value is not null && HexColor().IsMatch(value) ? value.ToUpperInvariant() : null;

    /// <summary>Compares everything a preset covers; of the items only the on ones count, so off items never mark a preset edited.</summary>
    public static bool SameLook(PerfOverlayLook a, PerfOverlayLook b)
    {
        if (a.Layout != b.Layout || a.ValueColor != b.ValueColor || a.LabelColor != b.LabelColor || a.Outline != b.Outline
            || a.Plate != b.Plate || a.PlateOpacity != b.PlateOpacity || a.PlateColor != b.PlateColor
            || a.ThresholdColors != b.ThresholdColors || a.GraphSize != b.GraphSize)
        {
            return false;
        }
        var x = OnItems(a.Items);
        var y = OnItems(b.Items);
        if (x.Count != y.Count) return false;
        for (var i = 0; i < x.Count; i++)
        {
            if (x[i].Id != y[i].Id || x[i].Show != y[i].Show || x[i].Color != y[i].Color) return false;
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
            result.Add(new PerfOverlaySavedPreset { Id = p.Id, Name = name, Config = Compact(p.Config) });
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
            if (IsOn(item) && PerfOverlayCatalog.IsFpsMetric(item.Id)) return true;
        }
        return false;
    }

    /// <summary>Exclusion from screen capture needs Windows 10 2004 (build 19041).</summary>
    public static bool CaptureExclusionSupported(OperatingSystem os) =>
        os.Platform == PlatformID.Win32NT && os.Version.Major >= 10 && os.Version.Build >= 19041;
}
