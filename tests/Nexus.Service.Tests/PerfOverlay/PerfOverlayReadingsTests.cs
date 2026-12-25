using Nexus.Service.Models.PerfOverlay;
using Nexus.Service.Models.Sensors;
using Nexus.Service.PerfOverlay;
using Nexus.Service.Persistence;

namespace Nexus.Service.Tests.PerfOverlay;

public class PerfOverlayReadingsTests
{
    private static HardwareSensor S(string type, string name, float value) => new() { Type = type, Name = name, Value = value };

    private static readonly (double, double) Defaults = (PerfOverlayReadings.DefaultTempWarnC, PerfOverlayReadings.DefaultTempCriticalC);

    private static PerfOverlayReadings.Sources Src(HardwareSensor[]? cpu = null, HardwareSensor[]? gpu = null, HardwareSensor[]? memory = null) =>
        new(cpu, gpu, memory, Defaults, Defaults);

    private static PerfOverlayReading Read(string id, PerfOverlayReadings.Sources src) => PerfOverlayReadings.Read(id, src);

    [Fact]
    public void Cpu_metrics_read_package_temp_total_load_average_clock_and_package_power()
    {
        var src = Src(cpu: new[]
        {
            S("Temperature", "Core #1", 50),
            S("Temperature", "CPU Package", 61),
            S("Load", "CPU Core #1", 10),
            S("Load", "CPU Total", 83),
            S("Clock", "Bus Speed", 100),
            S("Clock", "Core Average", 4800),
            S("Power", "CPU Cores", 40),
            S("Power", "CPU Package", 88.2f),
        });
        Assert.Equal(61, Read("cpu.temp", src).V);
        Assert.Equal(PerfOverlayLevels.Ok, Read("cpu.temp", src).Level);
        Assert.Equal(83, Read("cpu.load", src).V);
        Assert.Equal(4800, Read("cpu.clock", src).V);
        Assert.Equal(88.2, Read("cpu.power", src).V!.Value, 3);
    }

    [Fact]
    public void Missing_sensors_read_null()
    {
        var src = Src(cpu: Array.Empty<HardwareSensor>(), gpu: Array.Empty<HardwareSensor>(), memory: Array.Empty<HardwareSensor>());
        foreach (var metric in PerfOverlayCatalog.All)
        {
            if (!PerfOverlayCatalog.NeedsServiceRead(metric.Id) || PerfOverlayCatalog.IsFpsMetric(metric.Id)) continue;
            var reading = Read(metric.Id, src);
            Assert.Null(reading.V);
            Assert.Null(reading.Cores);
        }
    }

    [Fact]
    public void An_unread_source_reads_null()
    {
        Assert.Null(Read("gpu.load", Src(cpu: new[] { S("Load", "CPU Total", 5) })).V);
    }

    [Fact]
    public void Non_finite_readings_read_null()
    {
        Assert.Null(Read("cpu.temp", Src(cpu: new[] { S("Temperature", "CPU Package", float.NaN) })).V);
    }

    [Fact]
    public void Gpu_metrics_read_core_temp_hotspot_memory_temp_load_clock_power_and_fan()
    {
        var src = Src(gpu: new[]
        {
            S("Temperature", "GPU Hot Spot", 60),
            S("Temperature", "GPU Memory Junction", 52),
            S("Temperature", "GPU Core", 41),
            S("Load", "GPU Core", 14),
            S("Clock", "GPU Memory", 10000),
            S("Clock", "GPU Core", 2550),
            S("Power", "GPU Package", 120.5f),
            S("Fan", "GPU Fan", 1450),
        });
        Assert.Equal(41, Read("gpu.temp", src).V);
        Assert.Equal(60, Read("gpu.hotspot", src).V);
        Assert.Equal(52, Read("gpu.memtemp", src).V);
        Assert.Equal(14, Read("gpu.load", src).V);
        Assert.Equal(2550, Read("gpu.clock", src).V);
        Assert.Equal(120.5, Read("gpu.power", src).V!.Value, 3);
        Assert.Equal(1450, Read("gpu.fan", src).V);
    }

    [Fact]
    public void Vram_reads_used_with_its_capacity()
    {
        var used = new HardwareSensor { Type = "SmallData", Name = "GPU Memory Used", Value = 6000, TheoreticalMaximum = 16384 };
        var reading = Read("gpu.vram", Src(gpu: new[] { used }));
        Assert.Equal(6000, reading.V);
        Assert.Equal(16384, reading.Total);
    }

    [Fact]
    public void Cores_read_per_core_load_without_the_total()
    {
        var src = Src(cpu: new[]
        {
            S("Load", "CPU Total", 30),
            S("Load", "CPU Core #1", 10),
            S("Load", "CPU Core #2", 50),
            S("Load", "CPU Core Max", 99),
            S("Temperature", "CPU Core #1", 55),
        });
        var reading = Read("cpu.cores", src);
        Assert.Equal(new[] { 10.0, 50.0 }, reading.Cores);
        Assert.Equal(30, reading.V);
    }

    [Fact]
    public void Smt_thread_loads_collapse_to_one_bar_per_physical_core()
    {
        var src = Src(cpu: new[]
        {
            S("Load", "CPU Total", 30),
            S("Load", "CPU Core #1 Thread #1", 10),
            S("Load", "CPU Core #1 Thread #2", 70),
            S("Load", "CPU Core #2 Thread #1", 20),
            S("Load", "CPU Core #2 Thread #2", 5),
            S("Load", "CPU Core #3", 40),
            S("Load", "CPU Core Max", 99),
        });
        Assert.Equal(new[] { 70.0, 20.0, 40.0 }, Read("cpu.cores", src).Cores);
    }

    [Fact]
    public void Ram_reads_physical_used_in_mb_with_its_capacity_and_grades_the_load()
    {
        var used = new HardwareSensor { Type = "Data", Name = "Memory Used", Value = 9.4443359375f, TheoreticalMaximum = 32 };
        var reading = Read("ram.used", Src(memory: new[]
        {
            S("Data", "Virtual Memory Used", 20),
            used,
            S("Load", "Memory", 92),
        }));
        Assert.Equal(9671, reading.V);
        Assert.Equal(32768, reading.Total);
        Assert.Equal(PerfOverlayLevels.Warn, reading.Level);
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
