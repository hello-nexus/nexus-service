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

    public static PerfOverlayDeviceDto Cpu(IReadOnlyList<HardwareSensor> cpu, (double Warn, double Critical) tempLimits)
    {
        var none = Array.Empty<HardwareSensor>();
        var temp = Finite(SummarySensors.ValueFrom(cpu, none, none, SummarySensorKind.CpuTemp));
        return new PerfOverlayDeviceDto
        {
            TempC = temp,
            TempLevel = Level(temp, tempLimits),
            LoadPct = Finite(SummarySensors.ValueFrom(cpu, none, none, SummarySensorKind.CpuUsage)),
            ClockMhz = Finite(SummarySensors.ValueFrom(cpu, none, none, SummarySensorKind.CpuClock)),
            PowerW = Finite(Find(cpu, "Power", "Package")?.Value),
        };
    }

    public static PerfOverlayDeviceDto Gpu(IReadOnlyList<HardwareSensor> gpu, (double Warn, double Critical) tempLimits)
    {
        var none = Array.Empty<HardwareSensor>();
        var temp = Finite(SummarySensors.ValueFrom(none, gpu, none, SummarySensorKind.GpuTemp));
        var power = Find(gpu, "Power", "Package") ?? Find(gpu, "Power", "Board") ?? Find(gpu, "Power", null);
        return new PerfOverlayDeviceDto
        {
            TempC = temp,
            TempLevel = Level(temp, tempLimits),
            LoadPct = Finite(SummarySensors.ValueFrom(none, gpu, none, SummarySensorKind.GpuUsage)),
            ClockMhz = Finite(SummarySensors.ValueFrom(none, gpu, none, SummarySensorKind.GpuClock)),
            PowerW = Finite(power?.Value),
        };
    }

    /// <summary>RAM in use; the memory provider reports Data sensors in GB.</summary>
    public static PerfOverlayRamDto Ram(IReadOnlyList<HardwareSensor> memory)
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
        return new PerfOverlayRamDto
        {
            UsedMb = usedGb is { } gb ? Math.Round(gb * MbPerGb) : null,
            Level = Level(load, (RamWarnPct, RamCriticalPct)),
        };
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
