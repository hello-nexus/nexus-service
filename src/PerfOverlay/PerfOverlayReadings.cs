using System;
using System.Collections.Generic;
using Nexus.Service.Diagnostics.Alerts;
using Nexus.Service.Models.PerfOverlay;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Persistence;
using Nexus.Service.Sensors;

namespace Nexus.Service.PerfOverlay;

/// <summary>Picks the overlay's readings from live sensor lists and grades them against the alert thresholds.</summary>
public static class PerfOverlayReadings
{
    /// <summary>Used when no enabled built-in temperature alert covers a device.</summary>
    public const double DefaultTempWarnC = 85;
    public const double DefaultTempCriticalC = 95;
    /// <summary>Amber starts this far below a user's alert limit, which is red.</summary>
    public const double WarnBelowLimitC = 10;
    public const double RamWarnPct = 90;
    public const double RamCriticalPct = 95;

    private const double MbPerGb = 1024;

    /// <summary>The sensor lists a read works from; a list is null when no configured item needs it, so it was never read.</summary>
    public readonly record struct Sources(
        IReadOnlyList<HardwareSensor>? Cpu,
        IReadOnlyList<HardwareSensor>? Gpu,
        IReadOnlyList<HardwareSensor>? Memory,
        (double Warn, double Critical) CpuTempLimits,
        (double Warn, double Critical) GpuTempLimits);

    /// <summary>The reading of one sensor-backed catalog id; fps and clock ids are not read here.</summary>
    public static PerfOverlayReading Read(string id, in Sources src)
    {
        var none = Array.Empty<HardwareSensor>();
        var cpu = src.Cpu ?? none;
        var gpu = src.Gpu ?? none;
        var reading = new PerfOverlayReading { Id = id };
        switch (id)
        {
            case "cpu.load":
                reading.V = Finite(SummarySensors.ValueFrom(cpu, none, none, SummarySensorKind.CpuUsage));
                break;
            case "cpu.temp":
                reading.V = Finite(SummarySensors.ValueFrom(cpu, none, none, SummarySensorKind.CpuTemp));
                reading.Level = Level(reading.V, src.CpuTempLimits);
                break;
            case "cpu.clock":
                reading.V = Finite(SummarySensors.ValueFrom(cpu, none, none, SummarySensorKind.CpuClock));
                break;
            case "cpu.power":
                reading.V = Finite(Find(cpu, "Power", "Package")?.Value);
                break;
            case PerfOverlayCatalog.CoresId:
                reading.Cores = CoreLoads(cpu);
                reading.V = reading.Cores is { Length: > 0 } c ? Math.Round(Average(c), 1) : null;
                break;
            case "gpu.load":
                reading.V = Finite(SummarySensors.ValueFrom(none, gpu, none, SummarySensorKind.GpuUsage));
                break;
            case "gpu.temp":
                reading.V = Finite(SummarySensors.ValueFrom(none, gpu, none, SummarySensorKind.GpuTemp));
                reading.Level = Level(reading.V, src.GpuTempLimits);
                break;
            case "gpu.hotspot":
                reading.V = Finite((Find(gpu, "Temperature", "Hot Spot") ?? Find(gpu, "Temperature", "Hotspot"))?.Value);
                break;
            case "gpu.memtemp":
                reading.V = Finite(Find(gpu, "Temperature", "Memory")?.Value);
                break;
            case "gpu.clock":
                reading.V = Finite(SummarySensors.ValueFrom(none, gpu, none, SummarySensorKind.GpuClock));
                break;
            case "gpu.power":
                reading.V = Finite((Find(gpu, "Power", "Package") ?? Find(gpu, "Power", "Board") ?? Find(gpu, "Power", null))?.Value);
                break;
            case "gpu.vram":
                var vram = Find(gpu, "SmallData", "Used");
                reading.V = Finite(vram?.Value);
                reading.Total = vram is { TheoreticalMaximum: > 0f } ? Finite(vram.TheoreticalMaximum) : null;
                break;
            case "gpu.fan":
                reading.V = Finite(Find(gpu, "Fan", null)?.Value);
                break;
            case "ram.used":
                var ram = Ram(src.Memory ?? none);
                reading.V = ram.UsedMb;
                reading.Total = ram.TotalMb;
                reading.Level = ram.Level;
                break;
        }
        return reading;
    }

    /// <summary>The name of the sensor a smart metric resolves to right now, so the picker can show what "Auto" means; null when none.</summary>
    public static string? ResolvedName(string id, in Sources src)
    {
        var none = Array.Empty<HardwareSensor>();
        var cpu = src.Cpu ?? none;
        var gpu = src.Gpu ?? none;
        var mem = src.Memory ?? none;
        return id switch
        {
            "cpu.load" => SummarySensors.PickFor(cpu, none, none, SummarySensorKind.CpuUsage)?.Name,
            "cpu.temp" => SummarySensors.PickFor(cpu, none, none, SummarySensorKind.CpuTemp)?.Name,
            "cpu.clock" => SummarySensors.PickFor(cpu, none, none, SummarySensorKind.CpuClock)?.Name,
            "cpu.power" => Find(cpu, "Power", "Package")?.Name,
            PerfOverlayCatalog.CoresId => Find(cpu, "Load", "CPU Core #") is null ? null : "Per-core load",
            "gpu.load" => SummarySensors.PickFor(none, gpu, none, SummarySensorKind.GpuUsage)?.Name,
            "gpu.temp" => SummarySensors.PickFor(none, gpu, none, SummarySensorKind.GpuTemp)?.Name,
            "gpu.hotspot" => (Find(gpu, "Temperature", "Hot Spot") ?? Find(gpu, "Temperature", "Hotspot"))?.Name,
            "gpu.memtemp" => Find(gpu, "Temperature", "Memory")?.Name,
            "gpu.clock" => SummarySensors.PickFor(none, gpu, none, SummarySensorKind.GpuClock)?.Name,
            "gpu.power" => (Find(gpu, "Power", "Package") ?? Find(gpu, "Power", "Board") ?? Find(gpu, "Power", null))?.Name,
            "gpu.vram" => Find(gpu, "SmallData", "Used")?.Name,
            "gpu.fan" => Find(gpu, "Fan", null)?.Name,
            "ram.used" => Find(mem, "Data", "Used")?.Name,
            _ => null,
        };
    }

    /// <summary>A hardware sensor's reading in its display unit (an adapter's Throughput and the network totals' Rate, both B/s, in MB/s); null when it is not finite.</summary>
    public static double? SensorValue(HardwareSensor sensor)
    {
        var v = Finite(sensor.Value);
        if (v is null) return null;
        var bytesPerSecond = string.Equals(sensor.Type, "Throughput", StringComparison.OrdinalIgnoreCase) || string.Equals(sensor.Type, "Rate", StringComparison.OrdinalIgnoreCase);
        return bytesPerSecond ? v / 1_000_000.0 : v;
    }

    /// <summary>Per-core load in percent, one entry per physical core in sensor order; an SMT core's thread loads ("CPU Core #N Thread #M") collapse to the busiest.</summary>
    private static double[]? CoreLoads(IReadOnlyList<HardwareSensor> cpu)
    {
        const string prefix = "CPU Core #";
        List<int>? ids = null;
        List<double>? loads = null;
        foreach (var s in cpu)
        {
            if (!string.Equals(s.Type, "Load", StringComparison.OrdinalIgnoreCase)) continue;
            if (!s.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = s.Name.AsSpan(prefix.Length);
            var digits = 0;
            while (digits < rest.Length && char.IsAsciiDigit(rest[digits])) digits++;
            if (digits == 0 || !int.TryParse(rest[..digits], out var core)) continue;
            var tail = rest[digits..];
            if (tail.Length > 0 && !tail.StartsWith(" Thread #", StringComparison.OrdinalIgnoreCase)) continue;
            var load = Finite(s.Value) is { } v ? Math.Clamp(v, 0, 100) : 0;
            ids ??= new List<int>();
            loads ??= new List<double>();
            var at = ids.IndexOf(core);
            if (at < 0)
            {
                ids.Add(core);
                loads.Add(load);
            }
            else
            {
                loads[at] = Math.Max(loads[at], load);
            }
        }
        return loads?.ToArray();
    }

    private static double Average(double[] values)
    {
        double sum = 0;
        foreach (var v in values) sum += v;
        return sum / values.Length;
    }

    /// <summary>RAM in use and its capacity; the memory provider reports Data sensors in GB.</summary>
    private static (double? UsedMb, double? TotalMb, string Level) Ram(IReadOnlyList<HardwareSensor> memory)
    {
        HardwareSensor? used = null;
        foreach (var s in memory)
        {
            if (!string.Equals(s.Type, "Data", StringComparison.OrdinalIgnoreCase)) continue;
            if (!s.Name.Contains("Used", StringComparison.OrdinalIgnoreCase)) continue;
            if (s.Name.Contains("Virtual", StringComparison.OrdinalIgnoreCase)) continue;
            used = s;
            break;
        }
        var load = Finite(Find(memory, "Load", null)?.Value);
        var usedGb = Finite(used?.Value);
        var totalGb = used is { TheoreticalMaximum: > 0f } ? Finite(used.TheoreticalMaximum) : null;
        return (
            usedGb is { } gb ? Math.Round(gb * MbPerGb) : null,
            totalGb is { } t ? Math.Round(t * MbPerGb) : null,
            Level(load, (RamWarnPct, RamCriticalPct)));
    }

    /// <summary>Warn and critical temperatures for one device: its enabled built-in alert limit when set, else the defaults.</summary>
    public static (double Warn, double Critical) TempLimits(IReadOnlyList<SensorAlertRule>? rules, string ruleId)
    {
        if (rules is not null)
        {
            foreach (var rule in rules)
            {
                if (rule.Id != ruleId) continue;
                if (rule.Enabled && rule.High is { } high && double.IsFinite(high))
                    return (high - WarnBelowLimitC, high);
                break;
            }
        }
        return (DefaultTempWarnC, DefaultTempCriticalC);
    }

    /// <summary>The built-in alert rule id of a GPU's temperature.</summary>
    public static string GpuRuleId(string gpuId) =>
        BuiltInSensorRules.RuleId(BuiltInSensorRules.GpuSeriesPrefix + Nexus.Service.Monitoring.History.MetricsHistory.SanitizeId(gpuId));

    public static string CpuRuleId => BuiltInSensorRules.RuleId(BuiltInSensorRules.CpuSeriesId);

    public static string Level(double? value, (double Warn, double Critical) limits) =>
        value is not { } v ? PerfOverlayLevels.Ok
        : v >= limits.Critical ? PerfOverlayLevels.Critical
        : v >= limits.Warn ? PerfOverlayLevels.Warn
        : PerfOverlayLevels.Ok;

    private static double? Finite(float? value) => value is { } v && float.IsFinite(v) ? v : null;

    private static double? Finite(double? value) => value is { } v && double.IsFinite(v) ? v : null;

    private static HardwareSensor? Find(IReadOnlyList<HardwareSensor> sensors, string type, string? nameContains)
    {
        foreach (var s in sensors)
        {
            if (!string.Equals(s.Type, type, StringComparison.OrdinalIgnoreCase)) continue;
            if (nameContains is null || s.Name.Contains(nameContains, StringComparison.OrdinalIgnoreCase)) return s;
        }
        return null;
    }
}
