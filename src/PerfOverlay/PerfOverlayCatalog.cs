using System;
using System.Collections.Generic;

namespace Nexus.Service.PerfOverlay;

/// <summary>One metric the overlay can show: its group and the modes it can be drawn in (the first is the default).</summary>
public sealed record PerfOverlayMetric(string Id, string Group, string[] Modes)
{
    public string DefaultMode => Modes[0];
}

public static class PerfOverlayModes
{
    public const string Number = "number";
    public const string Bar = "bar";
    public const string Graph = "graph";
}

/// <summary>
/// Every metric the overlay offers, defined once. Each one is supplied by the existing sensor pipeline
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
        new("fps", "fps", N),
        new("fps.low1", "fps", N),
        new("fps.avg", "fps", N),
        new(FrametimeId, "fps", new[] { PerfOverlayModes.Graph, PerfOverlayModes.Number }),
        new("gpu.load", "gpu", NBG),
        new("gpu.temp", "gpu", NG),
        new("gpu.hotspot", "gpu", N),
        new("gpu.memtemp", "gpu", N),
        new("gpu.clock", "gpu", N),
        new("gpu.power", "gpu", NG),
        new("gpu.vram", "gpu", NB),
        new("gpu.fan", "gpu", N),
        new("cpu.load", "cpu", NBG),
        new("cpu.temp", "cpu", NG),
        new("cpu.clock", "cpu", N),
        new("cpu.power", "cpu", NG),
        new(CoresId, "cpu", new[] { PerfOverlayModes.Bar }),
        new("ram.used", "memory", NB),
        new(TimeId, "system", N),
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
