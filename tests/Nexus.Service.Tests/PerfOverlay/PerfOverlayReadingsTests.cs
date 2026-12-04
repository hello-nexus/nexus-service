using Nexus.Service.Models.PerfOverlay;
using Nexus.Service.Models.Sensors;
using Nexus.Service.PerfOverlay;
using Nexus.Service.Persistence;

namespace Nexus.Service.Tests.PerfOverlay;

public class PerfOverlayReadingsTests
{
    private static HardwareSensor S(string type, string name, float value) => new() { Type = type, Name = name, Value = value };

    private static readonly (double, double) Defaults = (PerfOverlayReadings.DefaultTempWarnC, PerfOverlayReadings.DefaultTempCriticalC);

    [Fact]
    public void Cpu_row_reads_package_temp_total_load_average_clock_and_package_power()
    {
        var cpu = PerfOverlayReadings.Cpu(new[]
        {
            S("Temperature", "Core #1", 50),
            S("Temperature", "CPU Package", 61),
            S("Load", "CPU Core #1", 10),
            S("Load", "CPU Total", 83),
            S("Clock", "Bus Speed", 100),
            S("Clock", "Core Average", 4800),
            S("Power", "CPU Cores", 40),
            S("Power", "CPU Package", 88.2f),
        }, Defaults);
        Assert.Equal(61, cpu.TempC);
        Assert.Equal(83, cpu.LoadPct);
        Assert.Equal(4800, cpu.ClockMhz);
        Assert.Equal(88.2, cpu.PowerW!.Value, 3);
        Assert.Equal(PerfOverlayLevels.Ok, cpu.TempLevel);
    }

    [Fact]
    public void Missing_sensors_read_null()
    {
        var cpu = PerfOverlayReadings.Cpu(Array.Empty<HardwareSensor>(), Defaults);
        Assert.Null(cpu.TempC);
        Assert.Null(cpu.LoadPct);
        Assert.Null(cpu.ClockMhz);
        Assert.Null(cpu.PowerW);
    }

    [Fact]
    public void Non_finite_readings_read_null()
    {
        var cpu = PerfOverlayReadings.Cpu(new[] { S("Temperature", "CPU Package", float.NaN) }, Defaults);
        Assert.Null(cpu.TempC);
    }

    [Fact]
    public void Gpu_power_prefers_package_then_board_then_any()
    {
        Assert.Equal(52.9, PerfOverlayReadings.Gpu(new[] { S("Power", "GPU Core", 30), S("Power", "GPU Package", 52.9f) }, Defaults).PowerW!.Value, 3);
        Assert.Equal(70, PerfOverlayReadings.Gpu(new[] { S("Power", "GPU Core", 30), S("Power", "GPU Board Power", 70) }, Defaults).PowerW);
        Assert.Equal(30, PerfOverlayReadings.Gpu(new[] { S("Power", "GPU Core", 30) }, Defaults).PowerW);
    }

    [Fact]
    public void Gpu_row_reads_core_temp_load_and_clock()
    {
        var gpu = PerfOverlayReadings.Gpu(new[]
        {
            S("Temperature", "GPU Hot Spot", 60),
            S("Temperature", "GPU Core", 41),
            S("Load", "GPU Core", 14),
            S("Clock", "GPU Memory", 10000),
            S("Clock", "GPU Core", 2550),
        }, Defaults);
        Assert.Equal(41, gpu.TempC);
        Assert.Equal(14, gpu.LoadPct);
        Assert.Equal(2550, gpu.ClockMhz);
    }

    [Fact]
    public void Ram_reads_physical_used_in_mb_and_grades_the_load()
    {
        var ram = PerfOverlayReadings.Ram(new[]
        {
            S("Data", "Virtual Memory Used", 20),
            S("Data", "Memory Used", 9.4443359375f),
            S("Load", "Memory", 92),
        });
        Assert.Equal(9671, ram.UsedMb);
        Assert.Equal(PerfOverlayLevels.Warn, ram.Level);
    }

    [Theory]
    [InlineData(84.9, "ok")]
    [InlineData(85, "warn")]
    [InlineData(94.9, "warn")]
    [InlineData(95, "critical")]
    public void Temperatures_grade_against_the_defaults(double temp, string expected)
    {
        Assert.Equal(expected, PerfOverlayReadings.Level(temp, Defaults));
    }

    [Fact]
    public void A_null_reading_is_ok()
    {
        Assert.Equal(PerfOverlayLevels.Ok, PerfOverlayReadings.Level(null, Defaults));
    }

    [Fact]
    public void An_enabled_built_in_alert_limit_is_red_and_amber_sits_below_it()
    {
        var rules = new List<SensorAlertRule> { new() { Id = PerfOverlayReadings.CpuRuleId, Enabled = true, High = 90 } };
        Assert.Equal((80.0, 90.0), PerfOverlayReadings.TempLimits(rules, PerfOverlayReadings.CpuRuleId));
    }

    [Fact]
    public void A_disabled_or_limitless_alert_falls_back_to_the_defaults()
    {
        var rules = new List<SensorAlertRule>
        {
            new() { Id = PerfOverlayReadings.CpuRuleId, Enabled = false, High = 70 },
            new() { Id = PerfOverlayReadings.GpuRuleId("gpu-0"), Enabled = true, High = null },
        };
        Assert.Equal(Defaults, PerfOverlayReadings.TempLimits(rules, PerfOverlayReadings.CpuRuleId));
        Assert.Equal(Defaults, PerfOverlayReadings.TempLimits(rules, PerfOverlayReadings.GpuRuleId("gpu-0")));
        Assert.Equal(Defaults, PerfOverlayReadings.TempLimits(null, PerfOverlayReadings.CpuRuleId));
    }

    [Fact]
    public void Gpu_rule_ids_match_the_built_in_alert_ids()
    {
        Assert.Equal("builtin:gpu-temp:" + Nexus.Service.Monitoring.History.MetricsHistory.SanitizeId("/gpu-nvidia/0"),
            PerfOverlayReadings.GpuRuleId("/gpu-nvidia/0"));
        Assert.Equal("builtin:cpu-temp", PerfOverlayReadings.CpuRuleId);
    }
}
