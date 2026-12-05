using System;
using System.Collections.Generic;

namespace Nexus.Service.PerfOverlay;

/// <summary>How a reading becomes text; the overlay formats with it.</summary>
public static class PerfOverlayFormats
{
    public const string Whole = "whole";
    public const string Percent = "percent";
    public const string Tenths = "tenths";
    public const string Hundredths = "hundredths";
    public const string Time = "time";
}

/// <summary>
/// One catalog metric: where it groups, the modes it can be drawn in (the first is the default) and how the overlay shows it.
/// <see cref="Template"/> is the widest text its column reserves.
/// </summary>
public sealed record PerfOverlayMetric(string Id, string Group, string[] Modes, string Name, string Unit, string Template, string Format, string SubLabel = "", string Prefix = "")
{
    public string DefaultMode => Modes[0];

    /// <summary>The label a new item of this metric starts with: its group's short name; the clock has none.</summary>
    public string DefaultLabel => Group switch
    {
        "fps" => "FPS",
        "gpu" => "GPU",
        "cpu" => "CPU",
        "memory" => "RAM",
        _ => "",
    };
}

public static class PerfOverlayModes
{
    public const string Number = "number";
    public const string Bar = "bar";
    public const string Graph = "graph";
}

/// <summary>
/// Every metric the overlay offers by name, defined once. Each one is supplied by the existing sensor pipeline
/// (<see cref="PerfOverlayReadings"/>) or by the frame feed; the clock is drawn by the overlay itself.
/// </summary>
public static class PerfOverlayCatalog
{
    public const string FrametimeId = "frametime";
    public const string TimeId = "system.time";
    public const string CoresId = "cpu.cores";

    private static readonly string[] N = { PerfOverlayModes.Number };
    private static readonly string[] NBG = { PerfOverlayModes.Number, PerfOverlayModes.Bar, PerfOverlayModes.Graph };
    private static readonly string[] NG = { PerfOverlayModes.Number, PerfOverlayModes.Graph };
    private static readonly string[] NB = { PerfOverlayModes.Number, PerfOverlayModes.Bar };

    public static readonly PerfOverlayMetric[] All =
    {
        new("fps", "fps", N, "FPS", "", "999", PerfOverlayFormats.Whole),
        new("fps.low1", "fps", N, "1% low", "1%", "999", PerfOverlayFormats.Whole),
        new("fps.avg", "fps", N, "Average FPS", "AVG", "999", PerfOverlayFormats.Whole),
        new(FrametimeId, "fps", new[] { PerfOverlayModes.Graph, PerfOverlayModes.Number }, "Frame time", "ms", "99.9", PerfOverlayFormats.Tenths, "FRAME"),
        new("gpu.load", "gpu", NBG, "GPU load", "%", "100", PerfOverlayFormats.Percent, "LOAD"),
        new("gpu.temp", "gpu", NG, "GPU temperature", "°C", "100", PerfOverlayFormats.Whole, "TEMP"),
        new("gpu.hotspot", "gpu", N, "GPU hotspot", "°C", "100", PerfOverlayFormats.Whole, "", "HOT"),
        new("gpu.memtemp", "gpu", N, "GPU memory temperature", "°C", "100", PerfOverlayFormats.Whole, "", "MEM"),
        new("gpu.clock", "gpu", N, "GPU clock", "MHz", "9999", PerfOverlayFormats.Whole),
        new("gpu.power", "gpu", NG, "GPU power", "W", "99.9", PerfOverlayFormats.Tenths, "PWR"),
        new("gpu.vram", "gpu", NB, "GPU memory used", "MB", "99999", PerfOverlayFormats.Whole, "VRAM"),
        new("gpu.fan", "gpu", N, "GPU fan", "RPM", "9999", PerfOverlayFormats.Whole),
        new("cpu.load", "cpu", NBG, "CPU load", "%", "100", PerfOverlayFormats.Percent, "LOAD"),
        new("cpu.temp", "cpu", NG, "CPU temperature", "°C", "100", PerfOverlayFormats.Whole, "TEMP"),
        new("cpu.clock", "cpu", N, "CPU clock", "MHz", "9999", PerfOverlayFormats.Whole),
        new("cpu.power", "cpu", NG, "CPU power", "W", "99.9", PerfOverlayFormats.Tenths, "PWR"),
        new(CoresId, "cpu", new[] { PerfOverlayModes.Bar }, "CPU cores", "", "", PerfOverlayFormats.Percent, "CORES"),
        new("ram.used", "memory", NB, "Memory used", "MB", "99999", PerfOverlayFormats.Whole, "USED"),
        new(TimeId, "system", N, "Clock", "", "00:00", PerfOverlayFormats.Time),
    };

    private static readonly Dictionary<string, PerfOverlayMetric> ById = BuildIndex();

    private static Dictionary<string, PerfOverlayMetric> BuildIndex()
    {
        var map = new Dictionary<string, PerfOverlayMetric>(StringComparer.Ordinal);
        foreach (var m in All) map[m.Id] = m;
        return map;
    }

    public static PerfOverlayMetric? Find(string? id) => id is not null && ById.TryGetValue(id, out var m) ? m : null;

    public static bool IsFpsMetric(string id) => id.StartsWith("fps", StringComparison.Ordinal) || id == FrametimeId;

    /// <summary>The overlay draws the clock itself; the service sends no reading for it.</summary>
    public static bool NeedsServiceRead(string id) => id != TimeId;
}

/// <summary>How a hardware sensor type reads and draws: unit, text template, format and the short tag a graph or bar line carries.</summary>
public sealed record PerfOverlaySensorKind(string Type, string Unit, string Template, string Format, string Tag, bool Percent)
{
    private static readonly Dictionary<string, PerfOverlaySensorKind> Kinds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Temperature"] = new("Temperature", "°C", "100", PerfOverlayFormats.Whole, "TEMP", false),
        ["Load"] = new("Load", "%", "100", PerfOverlayFormats.Percent, "LOAD", true),
        ["Control"] = new("Control", "%", "100", PerfOverlayFormats.Percent, "CTRL", true),
        ["Level"] = new("Level", "%", "100", PerfOverlayFormats.Percent, "LVL", true),
        ["Clock"] = new("Clock", "MHz", "9999", PerfOverlayFormats.Whole, "CLK", false),
        ["Power"] = new("Power", "W", "99.9", PerfOverlayFormats.Tenths, "PWR", false),
        ["Fan"] = new("Fan", "RPM", "9999", PerfOverlayFormats.Whole, "FAN", false),
        ["Voltage"] = new("Voltage", "V", "9.99", PerfOverlayFormats.Hundredths, "VOLT", false),
        ["Data"] = new("Data", "GB", "99.9", PerfOverlayFormats.Tenths, "DATA", false),
        ["SmallData"] = new("SmallData", "MB", "99999", PerfOverlayFormats.Whole, "DATA", false),
        ["Throughput"] = new("Throughput", "MB/s", "99.9", PerfOverlayFormats.Tenths, "RATE", false),
        ["Rate"] = new("Rate", "MB/s", "99.9", PerfOverlayFormats.Tenths, "RATE", false),
        ["Flow"] = new("Flow", "L/h", "99.9", PerfOverlayFormats.Tenths, "FLOW", false),
        ["Frequency"] = new("Frequency", "Hz", "9999", PerfOverlayFormats.Whole, "FREQ", false),
    };

    /// <summary>The kind of a sensor type; a type with no entry draws as a plain number with no unit.</summary>
    public static PerfOverlaySensorKind Of(string? type)
    {
        if (type is not null && Kinds.TryGetValue(type, out var kind)) return kind;
        var tag = (type ?? "").ToUpperInvariant();
        return new PerfOverlaySensorKind(type ?? "", "", "9999", PerfOverlayFormats.Whole, tag.Length > 4 ? tag[..4] : tag, false);
    }

    /// <summary>Number always, graph for any numeric sensor, bar only for percent types.</summary>
    public string[] Modes => Percent ? new[] { PerfOverlayModes.Number, PerfOverlayModes.Bar, PerfOverlayModes.Graph } : new[] { PerfOverlayModes.Number, PerfOverlayModes.Graph };
}
