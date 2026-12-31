using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Cooling;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Monitoring;

namespace Nexus.Service.Tests.Monitoring;

/// <summary>
/// Covers the projection that puts cooling-hub probes into the monitoring extras topic, which is
/// what makes them selectable in the widget sensor picker's Cooler category.
/// </summary>
public class HubCoolerSensorsTests
{
    private static TemperatureSource Src(string id, string name, float value, string? deviceId, string? deviceName) =>
        new() { Id = id, Name = name, Category = "Hub", Value = value, DeviceId = deviceId, DeviceName = deviceName };

    [Fact]
    public void Groups_sources_into_one_component_per_device_preserving_order()
    {
        var components = HubCoolerSensors.Build(new[]
        {
            Src("np50:A:legacy:cable", "NP50 cable probe", 33f, "np50:A", "HYTE NP50"),
            Src("np50:A:port1:dev1:temp", "FP12 probe (Port 1 #1)", 35f, "np50:A", "HYTE NP50"),
            Src("qseries:B:coolant-in", "Coolant in", 30f, "qseries:B", "HYTE Q60"),
        });

        Assert.Collection(components,
            np50 =>
            {
                Assert.Equal("np50:A", np50.Id);
                Assert.Equal("HYTE NP50", np50.Name);
                Assert.Equal(new[] { "NP50 cable probe", "FP12 probe (Port 1 #1)" }, np50.Sensors.Select(s => s.Name));
            },
            q =>
            {
                Assert.Equal("qseries:B", q.Id);
                Assert.Equal("HYTE Q60", q.Name);
                Assert.Equal("Coolant in", Assert.Single(q.Sensors).Name);
            });
    }

    [Fact]
    public void Sensor_keeps_the_curve_source_id_and_is_typed_as_a_temperature()
    {
        var sensor = Assert.Single(Assert.Single(HubCoolerSensors.Build(new[]
        {
            Src("np50:A:port1:dev1:temp", "FP12 probe (Port 1 #1)", 35.4f, "np50:A", "HYTE NP50"),
        })).Sensors);

        // Same id as the curve picker, so one probe is one sensor in both places.
        Assert.Equal("np50:A:port1:dev1:temp", sensor.Id);
        Assert.Equal("Temperature", sensor.Type);
        Assert.Equal("°C", sensor.Units);
        Assert.Equal(35.4f, sensor.Value);
        Assert.Equal("35.4 °C", sensor.Formatted);
        Assert.Equal("np50:A", sensor.Parent.Id);
        Assert.Equal("HYTE NP50", sensor.Parent.Name);
    }

    [Fact]
    public void Skips_motherboard_and_cpu_sources_that_carry_no_device()
    {
        // The platform sensor provider already reports these; re-emitting would duplicate them.
        Assert.Empty(HubCoolerSensors.Build(new[]
        {
            Src("/lpc/nct6687d/temperature/0", "CPU", 53f, null, null),
            Src("/amdcpu/0/temperature/2", "Core (Tctl/Tdie)", 46f, "", ""),
        }));
    }

    [Fact]
    public void Drops_a_non_finite_reading_rather_than_failing_the_whole_envelope()
    {
        var components = HubCoolerSensors.Build(new[]
        {
            Src("np50:A:port1:dev1:temp", "bad", float.NaN, "np50:A", "HYTE NP50"),
            Src("np50:A:port1:dev2:temp", "good", 31f, "np50:A", "HYTE NP50"),
        });

        Assert.Equal("good", Assert.Single(Assert.Single(components).Sensors).Name);
    }

    [Fact]
    public void Falls_back_to_the_device_id_when_no_product_name_is_supplied()
    {
        var component = Assert.Single(HubCoolerSensors.Build(new[]
        {
            Src("corsair:ch1:temp", "QX probe (Fan 1)", 28f, "corsair:hub", null),
        }));

        Assert.Equal("corsair:hub", component.Name);
    }

    [Fact]
    public void Handles_an_empty_source_list()
    {
        Assert.Empty(HubCoolerSensors.Build(new List<TemperatureSource>()));
    }

    [Fact]
    public void A_device_pump_joins_its_coolant_probe_as_an_rpm_sensor()
    {
        var component = Assert.Single(HubCoolerSensors.Build(
            new[] { Src("lianli-galahad2-lcd:coolant", "Liquid", 31.4f, "lianli-galahad2-lcd", "Lian Li Galahad II LCD") },
            new[]
            {
                new FanChannel
                {
                    Id = "lianli-galahad2-lcd:pump", Name = "Galahad II LCD Pump", Rpm = 3580, Kind = FanKinds.Pump,
                    DeviceId = "lianli-galahad2-lcd", DeviceName = "Lian Li Galahad II LCD",
                },
            }));

        Assert.Equal(new[] { "Liquid", "Galahad II LCD Pump" }, component.Sensors.Select(s => s.Name));
        var pump = component.Sensors[1];
        Assert.Equal("lianli-galahad2-lcd:pump", pump.Id);
        Assert.Equal("Fan", pump.Type);
        Assert.Equal("RPM", pump.Units);
        Assert.Equal(3580f, pump.Value);
        Assert.Equal("3580 RPM", pump.Formatted);
    }

    [Fact]
    public void A_pump_without_a_device_or_a_readable_speed_is_skipped()
    {
        Assert.Empty(HubCoolerSensors.Build(
            new List<TemperatureSource>(),
            new[]
            {
                new FanChannel { Id = "/lpc/nct6687d/control/1", Name = "Pump Fan #1", Rpm = 2127, Kind = FanKinds.Pump },
                new FanChannel { Id = "minihub:pump", Name = "Pump", Kind = FanKinds.Pump, DeviceId = "minihub", RpmUnavailable = true },
            }));
    }
    // ── Pre-change snapshot ──

    /// <summary>A rig with every row kind the bridge emitted before device fans joined it, plus device fans and a GPU fan.</summary>
    private sealed class Rig : IFanControlProvider
    {
        public int FanReads { get; private set; }

        public IReadOnlyList<FanChannel> GetFanChannels()
        {
            FanReads++;
            return new[]
            {
                new FanChannel { Id = "/lpc/nct6687d/control/1", Name = "Pump Fan #1", Rpm = 2127, Kind = FanKinds.Pump },
                new FanChannel { Id = "lianli-galahad2-lcd:pump", Name = "Galahad II LCD Pump", Rpm = 3580, Kind = FanKinds.Pump, DeviceId = "lianli-galahad2-lcd", DeviceName = "Lian Li Galahad II LCD" },
                new FanChannel { Id = "minihub:pump", Name = "Pump", Kind = FanKinds.Pump, DeviceId = "minihub", RpmUnavailable = true },
                new FanChannel { Id = "lianli-wireless:AA:port0", Name = "Wireless Fan 1", Rpm = 1200, DeviceId = "lianli-wireless:AA", DeviceName = "Lian Li Wireless Fan" },
                new FanChannel { Id = "corsair:hub:ch1", Name = "QX fan", Rpm = 900, DeviceId = "corsair:hub", DeviceName = "Corsair iCUE LINK" },
                new FanChannel { Id = "/lpc/nct6687d/control/2", Name = "Fan #2", Rpm = 800 },
                new FanChannel { Id = "nvidia:0:0", Name = "RTX fan", Rpm = 1500, DeviceId = "nvidia:0", DeviceName = "RTX", IsGpu = true },
            };
        }

        public IReadOnlyList<TemperatureSource> GetTemperatureSources() => new[]
        {
            new TemperatureSource { Id = "/lpc/nct6687d/temperature/0", Name = "CPU", Value = 53f },
            new TemperatureSource { Id = "lianli-galahad2-lcd:coolant", Name = "Liquid", Value = 31.4f, DeviceId = "lianli-galahad2-lcd", DeviceName = "Lian Li Galahad II LCD" },
            new TemperatureSource { Id = "np50:A:legacy:cable", Name = "NP50 cable probe", Value = 33f, DeviceId = "np50:A", DeviceName = "HYTE NP50" },
            new TemperatureSource { Id = "np50:A:port1:dev1:temp", Name = "bad", Value = float.PositiveInfinity, DeviceId = "np50:A", DeviceName = "HYTE NP50" },
            new TemperatureSource { Id = "corsair:hub:ch1:temp", Name = "QX fan (Port 1)", Value = 24.5f, DeviceId = "corsair:hub", DeviceName = "Corsair iCUE LINK", FanProbe = true },
        };

        public float? ReadTemperature(string sensorId) => null;
        public int SetFanSpeed(string channelId, int dutyPercent) => dutyPercent;
        public void DriveFanSpeed(string channelId, int dutyPercent) { }
        public void ReleaseFan(string channelId) { }
        public void ReleaseAll() { }
        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());
    }

    private static string Dump(IEnumerable<HardwareComponent> components, Func<HardwareSensor, bool>? only = null) =>
        string.Join("\n", components.SelectMany(c => c.Sensors.Where(s => only is null || only(s)).Select(s =>
            $"{c.Id}|{c.Name}|{s.Id}|{s.Name}|{s.Type}|{s.Value:R}|{s.Min}|{s.Max}|{s.Units}|{s.Formatted}|{s.FormattedMin}|{s.FormattedMax}|{s.Parent.Id}|{s.Parent.Name}|{s.HistoryId}|{s.Stale}")));

    // The expected text is what the bridge produced before device fans existed (checked against origin/main 6ffb39b7a).
    [Fact]
    public void Cooler_rows_and_fan_probe_rows_are_unchanged_by_device_fans()
    {
        var extras = new SensorExtras();
        HubCoolerSensors.Merge(extras, new Rig());

        Assert.Equal(
            "lianli-galahad2-lcd|Lian Li Galahad II LCD|lianli-galahad2-lcd:coolant|Liquid|Temperature|31.4|0|0|°C|31.4 °C|||lianli-galahad2-lcd|Lian Li Galahad II LCD||False\n" +
            "lianli-galahad2-lcd|Lian Li Galahad II LCD|lianli-galahad2-lcd:pump|Galahad II LCD Pump|Fan|3580|0|0|RPM|3580 RPM|||lianli-galahad2-lcd|Lian Li Galahad II LCD||False\n" +
            "np50:A|HYTE NP50|np50:A:legacy:cable|NP50 cable probe|Temperature|33|0|0|°C|33.0 °C|||np50:A|HYTE NP50||False",
            Dump(extras.Coolers));
        Assert.Equal(
            "corsair:hub|Corsair iCUE LINK|corsair:hub:ch1:temp|QX fan (Port 1)|Temperature|24.5|0|0|°C|24.5 °C|||corsair:hub|Corsair iCUE LINK||False",
            Dump(extras.FanSensors, s => s.Type == "Temperature"));
    }
    // ── Device fans ──

    private static FanChannel Fan(string id, string name, int rpm, string? deviceId, string? deviceName, bool rpmUnavailable = false) =>
        new() { Id = id, Name = name, Rpm = rpm, DeviceId = deviceId, DeviceName = deviceName, RpmUnavailable = rpmUnavailable };

    [Fact]
    public void Merge_lists_device_fans_as_rpm_rows_under_fan_sensors_keyed_by_channel_id()
    {
        var extras = new SensorExtras();
        HubCoolerSensors.Merge(extras, new Rig());

        Assert.Equal(
            "corsair:hub|Corsair iCUE LINK|corsair:hub:ch1:temp|QX fan (Port 1)|Temperature|24.5|0|0|°C|24.5 °C|||corsair:hub|Corsair iCUE LINK||False\n" +
            "corsair:hub|Corsair iCUE LINK|corsair:hub:ch1|QX fan (Corsair iCUE LINK)|Fan|900|0|0|RPM|900 RPM|||corsair:hub|Corsair iCUE LINK||False\n" +
            "lianli-wireless:AA|Lian Li Wireless Fan|lianli-wireless:AA:port0|Wireless Fan 1 (Lian Li Wireless Fan)|Fan|1200|0|0|RPM|1200 RPM|||lianli-wireless:AA|Lian Li Wireless Fan||False",
            Dump(extras.FanSensors));
        // Motherboard headers and the GPU fan stay in their own categories.
        Assert.DoesNotContain(extras.FanSensors.SelectMany(c => c.Sensors), s => s.Id.StartsWith("/lpc/") || s.Id.StartsWith("nvidia:"));
        Assert.DoesNotContain(extras.Coolers.SelectMany(c => c.Sensors), s => s.Id == "lianli-wireless:AA:port0");
    }

    [Fact]
    public void Merge_reads_the_fan_channels_once_for_pumps_and_fans()
    {
        var rig = new Rig();
        HubCoolerSensors.Merge(new SensorExtras(), rig);

        Assert.Equal(1, rig.FanReads);
    }

    [Fact]
    public void A_fan_without_a_device_or_a_readable_speed_is_skipped()
    {
        Assert.Empty(HubCoolerSensors.BuildFanSensors(
            new List<TemperatureSource>(),
            new[]
            {
                Fan("/lpc/nct6687d/control/2", "Fan #2", 800, null, null),
                Fan("minihub:port2", "Port 2 Fan", 0, "minihub:A", "iBUYPOWER MiniHub", rpmUnavailable: true),
                Fan("lianli-wireless:BB:port0", "Wireless Fan 1", 0, "lianli-wireless:BB", "Lian Li Wireless Fan", rpmUnavailable: true),
            }));
    }

    [Fact]
    public void A_non_finite_probe_beside_device_fans_is_still_dropped()
    {
        var component = Assert.Single(HubCoolerSensors.BuildFanSensors(
            new[] { new TemperatureSource { Id = "corsair:hub:ch1:temp", Name = "QX fan (Port 1)", Value = float.NaN, DeviceId = "corsair:hub", DeviceName = "Corsair iCUE LINK", FanProbe = true } },
            new[] { Fan("corsair:hub:ch1", "QX fan", 900, "corsair:hub", "Corsair iCUE LINK") }));

        var row = Assert.Single(component.Sensors);
        Assert.Equal("corsair:hub:ch1", row.Id);
        Assert.True(float.IsFinite(row.Value));
    }

    [Fact]
    public void Wireless_chains_with_one_product_name_are_numbered_by_device_id()
    {
        var components = HubCoolerSensors.BuildFanSensors(
            new List<TemperatureSource>(),
            new[]
            {
                Fan("lianli-wireless:BB:port0", "Wireless Fan 1", 1100, "lianli-wireless:BB", "Lian Li Wireless Fan"),
                Fan("lianli-wireless:AA:port0", "Wireless Fan 1", 1200, "lianli-wireless:AA", "Lian Li Wireless Fan"),
                Fan("lianli-wireless:AA:port1", "Wireless Fan 2", 1210, "lianli-wireless:AA", "Lian Li Wireless Fan"),
                Fan("nzxt-fan-controller:fan0", "Fan 1", 700, "nzxt-fan-controller", "NZXT RGB & Fan Controller"),
            });

        var names = components.SelectMany(c => c.Sensors).ToDictionary(s => s.Id, s => s.Name);
        Assert.Equal("Wireless Fan 1 (Lian Li Wireless Fan #2)", names["lianli-wireless:BB:port0"]);
        Assert.Equal("Wireless Fan 1 (Lian Li Wireless Fan #1)", names["lianli-wireless:AA:port0"]);
        Assert.Equal("Wireless Fan 2 (Lian Li Wireless Fan #1)", names["lianli-wireless:AA:port1"]);
        Assert.Equal("Fan 1 (NZXT RGB & Fan Controller)", names["nzxt-fan-controller:fan0"]);
        Assert.Equal(names.Count, names.Values.Distinct().Count());
        Assert.Equal(new[] { "lianli-wireless:BB", "lianli-wireless:AA", "nzxt-fan-controller" }, components.Select(c => c.Id));
    }

    [Fact]
    public void A_cooling_rename_labels_the_fan_and_a_device_rename_labels_its_chain()
    {
        var names = new Dictionary<string, string>
        {
            ["lianli-wireless:AA:port0"] = " Front intake ",
            ["lianli-wireless:BB"] = "Top chain",
            ["lianli-wireless:CC:port0"] = "  ",
        };
        var rows = HubCoolerSensors.BuildFanSensors(
            new List<TemperatureSource>(),
            new[]
            {
                Fan("lianli-wireless:AA:port0", "Wireless Fan 1", 1200, "lianli-wireless:AA", "Lian Li Wireless Fan"),
                Fan("lianli-wireless:BB:port0", "Wireless Fan 1", 1100, "lianli-wireless:BB", "Lian Li Wireless Fan"),
                Fan("lianli-wireless:CC:port0", "Wireless Fan 1", 1000, "lianli-wireless:CC", "Lian Li Wireless Fan"),
            },
            names).SelectMany(c => c.Sensors).ToDictionary(s => s.Id, s => s.Name);

        Assert.Equal("Front intake", rows["lianli-wireless:AA:port0"]);
        Assert.Equal("Wireless Fan 1 (Top chain)", rows["lianli-wireless:BB:port0"]);
        // A blank rename is no rename; the two chains still sharing the product name are numbered.
        Assert.Equal("Wireless Fan 1 (Lian Li Wireless Fan #2)", rows["lianli-wireless:CC:port0"]);
    }

    [Fact]
    public void A_channel_name_that_already_names_its_device_is_kept()
    {
        var row = Assert.Single(Assert.Single(HubCoolerSensors.BuildFanSensors(
            new List<TemperatureSource>(),
            new[] { Fan("lianli-aio:fan", "Lian Li Galahad II Fan", 1500, "lianli-aio", "Lian Li Galahad II") })).Sensors);

        Assert.Equal("Lian Li Galahad II Fan", row.Name);
    }

    [Fact]
    public void Fans_of_a_source_the_platform_already_lists_are_left_out_but_its_pump_stays()
    {
        var extras = new SensorExtras();
        HubCoolerSensors.Merge(extras, new ListedKraken());

        Assert.Empty(extras.FanSensors);
        Assert.Equal("nzxt-kraken:pump", Assert.Single(Assert.Single(extras.Coolers).Sensors).Id);
    }

    private sealed class ListedKraken : IFanControlProvider, IPlatformListedFans
    {
        public bool PlatformListsFans => true;

        public IReadOnlyList<FanChannel> GetFanChannels() => new[]
        {
            new FanChannel { Id = "nzxt-kraken:fan", Name = "Kraken Fans", Rpm = 1000, DeviceId = "nzxt-kraken", DeviceName = "NZXT Kraken" },
            new FanChannel { Id = "nzxt-kraken:pump", Name = "Kraken Pump", Rpm = 2400, Kind = FanKinds.Pump, DeviceId = "nzxt-kraken", DeviceName = "NZXT Kraken" },
        };

        public IReadOnlyList<TemperatureSource> GetTemperatureSources() => Array.Empty<TemperatureSource>();
        public float? ReadTemperature(string sensorId) => null;
        public int SetFanSpeed(string channelId, int dutyPercent) => dutyPercent;
        public void DriveFanSpeed(string channelId, int dutyPercent) { }
        public void ReleaseFan(string channelId) { }
        public void ReleaseAll() { }
        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());
    }

    [Theory]
    [InlineData(true, 0x300E, true)]
    [InlineData(true, 0x3012, true)]
    [InlineData(true, 0x2007, true)]
    [InlineData(true, 0x3014, false)] // Kraken Plus V2: not in LHM's NZXT group
    [InlineData(false, 0x300E, false)] // no LHM off Windows
    public void A_kraken_counts_as_platform_listed_only_where_LHM_builds_a_cooler_for_it(bool windows, int productId, bool listed)
    {
        Assert.Equal(listed, KrakenCoolingProvider.ListedByLhm(windows, productId));
    }
}
