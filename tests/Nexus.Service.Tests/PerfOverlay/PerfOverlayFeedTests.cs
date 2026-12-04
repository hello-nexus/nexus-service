using Nexus.Service.Fps;
using Nexus.Service.Models.Sensors;
using Nexus.Service.PerfOverlay;
using Nexus.Service.Persistence;
using Nexus.Service.Tests.Integration;

namespace Nexus.Service.Tests.PerfOverlay;

public class PerfOverlayFeedTests
{
    private sealed class FakeFps : IFpsProvider
    {
        public readonly Dictionary<string, bool> Demand = new();
        public FramePacing? Pacing;
        public int PacingReads;
        public void SetDemand(string source, bool wanted) => Demand[source] = wanted;
        public HardwareComponent GetComponent() => new();
        public bool TryReadCurrentFps(out double fps) { fps = Pacing?.Fps ?? 0; return Pacing is not null; }
        public bool TryReadFramePacing(TimeSpan window, out FramePacing? pacing)
        {
            PacingReads++;
            pacing = Pacing;
            return Pacing is not null;
        }
        public void Dispose() { }
    }

    private sealed class Store : IConfigStore
    {
        private readonly NexusSettings _settings = new();
        public string SettingsPath => ":memory:";
        public NexusSettings Load() => _settings;
        public void Update(Action<NexusSettings> mutator) { mutator(_settings); OnChanged?.Invoke(); }
        public void Reload() { }
        public void FlushNow() { }
        public event Action? OnChanged;
    }

    private static (PerfOverlayFeed feed, FakeFps fps, Store store, StubSensorProvider sensors) Build()
    {
        var fps = new FakeFps();
        var store = new Store();
        var sensors = new StubSensorProvider
        {
            Gpus =
            {
                new GpuReadout { Id = "igpu", Integrated = true, Sensors = { new HardwareSensor { Type = "Temperature", Name = "GPU Core", Value = 70 } } },
                new GpuReadout { Id = "dgpu", Integrated = false, Sensors = { new HardwareSensor { Type = "Temperature", Name = "GPU Core", Value = 41 }, new HardwareSensor { Type = "Load", Name = "GPU Core", Value = 9 } } },
            },
        };
        return (new PerfOverlayFeed(sensors, fps, store), fps, store, sensors);
    }

    private static void Show(Store store, params string[] specs) => store.Update(s =>
    {
        s.PerfOverlay.Enabled = true;
        s.PerfOverlay.Items = specs.Select(spec =>
        {
            var parts = spec.Split(':');
            return new PerfOverlayItem { Id = parts[0], Metric = parts[0], Label = PerfOverlayCatalog.Find(parts[0])!.DefaultLabel, Show = parts.Length > 1 ? parts[1] : PerfOverlayCatalog.Find(parts[0])!.DefaultMode };
        }).ToList();
    });

    [Fact]
    public void Off_reads_nothing_and_wants_no_capture()
    {
        var (feed, fps, _, sensors) = Build();
        var r = feed.Read();
        Assert.Empty(r.Items);
        Assert.False(r.Presenting);
        Assert.False(fps.Demand[PerfOverlayFeed.FpsDemandSource]);
        Assert.Equal(0, sensors.CpuSensorReads + sensors.MemorySensorReads + sensors.GpuReads);
    }

    [Fact]
    public void On_returns_one_reading_per_configured_item_in_order_from_the_primary_gpu()
    {
        var (feed, fps, store, _) = Build();
        fps.Pacing = new FramePacing { Fps = 180.04, FrameMs = 5.554, PeakMs = 21.456 };
        Show(store, "fps", "gpu.temp", "cpu.load", "frametime:graph");
        var r = feed.Read();
        Assert.Equal(new[] { "fps", "gpu.temp", "cpu.load", "frametime" }, r.Items.Select(i => i.Id));
        Assert.Equal(180.0, r.Items[0].V);
        Assert.Equal(41, r.Items[1].V);
        Assert.Equal(42, r.Items[2].V);
        Assert.Equal(5.55, r.Items[3].V);
        Assert.True(r.Presenting);
        Assert.Equal(21.46, r.Items[3].Peak);
        Assert.Null(r.Items[0].Peak);
        Assert.True(fps.Demand[PerfOverlayFeed.FpsDemandSource]);
    }

    [Fact]
    public void Only_the_sensor_lists_the_items_need_are_read()
    {
        var (feed, _, store, sensors) = Build();
        Show(store, "gpu.temp", "gpu.load");
        feed.Read();
        Assert.Equal(1, sensors.GpuReads);
        Assert.Equal(0, sensors.CpuSensorReads);
        Assert.Equal(0, sensors.MemorySensorReads);

        Show(store, "cpu.load");
        feed.Read();
        Assert.Equal(1, sensors.GpuReads);
        Assert.Equal(1, sensors.CpuSensorReads);

        Show(store, "ram.used");
        feed.Read();
        Assert.Equal(1, sensors.MemorySensorReads);
        Assert.Equal(1, sensors.CpuSensorReads);
        Assert.Equal(1, sensors.GpuReads);
    }

    [Fact]
    public void The_clock_and_items_without_a_reading_add_no_entry()
    {
        var (feed, _, store, sensors) = Build();
        Show(store, "system.time", "gpu.fan");
        var r = feed.Read();
        Assert.Empty(r.Items);
        Assert.Equal(0, sensors.CpuSensorReads + sensors.MemorySensorReads);
    }

    [Fact]
    public void Without_fps_items_the_pacing_is_not_read()
    {
        var (feed, fps, store, _) = Build();
        fps.Pacing = new FramePacing { Fps = 100, FrameMs = 10, PeakMs = 10 };
        Show(store, "cpu.load");
        var r = feed.Read();
        Assert.Equal(0, fps.PacingReads);
        Assert.False(r.Presenting);
    }

    [Fact]
    public void The_frame_time_item_carries_the_worst_frame_of_the_second_and_the_median_only_while_a_graph_is_shown()
    {
        var (feed, fps, store, _) = Build();
        fps.Pacing = new FramePacing { Fps = 100, FrameMs = 10, MedianMs = 9.5, PeakMs = 48.25 };
        Show(store, "frametime:number");
        var number = feed.Read();
        Assert.Equal(10, number.Items[0].V);
        Assert.Equal(48.25, number.Items[0].Peak);
        Assert.Null(number.MedianMs);

        Show(store, "frametime:graph");
        var graph = feed.Read();
        Assert.Equal(10, graph.Items[0].V);
        Assert.Equal(48.25, graph.Items[0].Peak);
        Assert.Equal(9.5, graph.MedianMs);
    }

    [Fact]
    public void A_read_never_asks_for_per_frame_samples_one_pacing_read_per_tick()
    {
        var (feed, fps, store, _) = Build();
        fps.Pacing = new FramePacing { Fps = 100, FrameMs = 10, PeakMs = 12 };
        Show(store, "fps", "frametime:graph", "fps.low1");
        feed.Read();
        Assert.Equal(1, fps.PacingReads);
        feed.Read();
        Assert.Equal(2, fps.PacingReads);
        var json = System.Text.Json.JsonSerializer.Serialize(feed.Read(), Nexus.Service.Serialization.AppJsonContext.Default.PerfOverlayFeedResponse);
        Assert.DoesNotContain("frameTimesMs", json);
    }

    [Fact]
    public void Turning_the_overlay_off_drops_the_capture_demand_without_a_poll()
    {
        var (feed, fps, store, _) = Build();
        Show(store, "fps");
        feed.Read();
        Assert.True(fps.Demand[PerfOverlayFeed.FpsDemandSource]);
        store.Update(s => s.PerfOverlay.Enabled = false);
        Assert.False(fps.Demand[PerfOverlayFeed.FpsDemandSource]);
    }

    [Fact]
    public void No_fps_item_wants_no_capture()
    {
        var (_, fps, store, _) = Build();
        Show(store, "cpu.load", "system.time");
        Assert.False(fps.Demand[PerfOverlayFeed.FpsDemandSource]);
    }

    [Fact]
    public void Without_focus_details_nothing_counts_as_a_game()
    {
        var (feed, _, store, _) = Build();
        Show(store, "fps");
        Assert.False(feed.Read().Game);
    }

    private static void ShowItems(Store store, params PerfOverlayItem[] items) => store.Update(s =>
    {
        s.PerfOverlay.Enabled = true;
        s.PerfOverlay.Items = items.ToList();
    });

    private static PerfOverlayItem Sensor(string row, string sensor, string show = "number") => new() { Id = row, Label = "X", Sensor = sensor, Show = show };

    [Fact]
    public void A_sensor_item_reads_its_value_keyed_by_the_row_id_from_only_its_source()
    {
        var (feed, _, store, sensors) = Build();
        ShowItems(store, Sensor("row-a", "cpu/load"));
        feed.Read();
        var cpu = sensors.CpuSensorReads;
        var mem = sensors.MemorySensorReads;
        var gpu = sensors.GpuReads;
        var r = feed.Read();
        var reading = Assert.Single(r.Items);
        Assert.Equal("row-a", reading.Id);
        Assert.Equal(42, reading.V);
        Assert.Equal(cpu + 1, sensors.CpuSensorReads);
        Assert.Equal(mem, sensors.MemorySensorReads);
        Assert.Equal(gpu, sensors.GpuReads);
    }

    [Fact]
    public void A_sensor_from_memory_and_one_from_the_cpu_read_one_list_each_once_per_tick()
    {
        var (feed, _, store, sensors) = Build();
        ShowItems(store, Sensor("a", "cpu/load"), Sensor("b", "mem/usage"), Sensor("c", "cpu/load"));
        feed.Read();
        var cpuBefore = sensors.CpuSensorReads;
        var memBefore = sensors.MemorySensorReads;
        var r = feed.Read();
        Assert.Equal(new[] { "a", "b", "c" }, r.Items.Select(i => i.Id));
        Assert.Equal(cpuBefore + 1, sensors.CpuSensorReads);
        Assert.Equal(memBefore + 1, sensors.MemorySensorReads);
        Assert.Equal(30, r.Items[1].V);
    }

    [Fact]
    public void A_row_with_a_sensor_reads_the_sensor_not_the_metric_and_back_on_auto_reads_the_metric()
    {
        var (feed, _, store, sensors) = Build();
        ShowItems(store, new PerfOverlayItem { Id = "r", Label = "CPU", Metric = "cpu.load", Sensor = "mem/usage", Show = "number" });
        var viaSensor = feed.Read().Items.Single();
        Assert.Equal(("r", 30), (viaSensor.Id, viaSensor.V));

        ShowItems(store, new PerfOverlayItem { Id = "r", Label = "CPU", Metric = "cpu.load", Show = "number" });
        var auto = feed.Read().Items.Single();
        Assert.Equal(("r", 42), (auto.Id, auto.V));
    }

    [Fact]
    public void A_metric_row_overridden_by_a_sensor_does_not_ask_for_fps_or_the_metrics_hardware()
    {
        var (feed, fps, store, sensors) = Build();
        ShowItems(store, new PerfOverlayItem { Id = "r", Label = "FPS", Metric = "fps", Sensor = "mem/usage", Show = "number" });
        feed.Read();
        var before = sensors.CpuSensorReads;
        feed.Read();
        Assert.False(fps.Demand[PerfOverlayFeed.FpsDemandSource]);
        Assert.Equal(0, fps.PacingReads);
        Assert.Equal(before, sensors.CpuSensorReads);
    }

    private sealed class CountingStore : IConfigStore
    {
        private readonly NexusSettings _settings = new();
        public int Loads;
        public string SettingsPath => ":memory:";
        public NexusSettings Load() { Loads++; return _settings; }
        public void Update(Action<NexusSettings> mutator) { mutator(_settings); OnChanged?.Invoke(); }
        public void Reload() { }
        public void FlushNow() { }
        public event Action? OnChanged;
    }

    [Fact]
    public void A_tick_reads_the_cached_shown_items_and_a_settings_change_rebuilds_them_once()
    {
        var sensors = new StubSensorProvider();
        var store = new CountingStore();
        var feed = new PerfOverlayFeed(sensors, new FakeFps(), store);
        store.Update(s => { s.PerfOverlay.Enabled = true; s.PerfOverlay.Items = new List<PerfOverlayItem> { new() { Id = "a", Label = "CPU", Metric = "cpu.load", Show = "number" } }; });
        feed.Read();
        var loads = store.Loads;
        for (var i = 0; i < 6; i++) Assert.Single(feed.Read().Items);
        Assert.Equal(loads, store.Loads);

        store.Update(s => s.PerfOverlay.Items = new List<PerfOverlayItem> { new() { Id = "a", Label = "CPU", Metric = "cpu.load", Show = "number" }, new() { Id = "b", Label = "CPU", Metric = "cpu.load", Show = "number" } });
        Assert.Equal(2, feed.Read().Items.Count);
    }

    [Fact]
    public void A_missing_sensor_never_walks_the_hardware_on_a_tick()
    {
        var (feed, _, store, sensors) = Build();
        ShowItems(store, Sensor("a", "ghost/1"), Sensor("b", "cpu/load"));
        feed.Read();
        var extras = sensors.ExtrasReads;
        var storage = sensors.StorageReads;
        var mobo = sensors.MotherboardCachedReads + sensors.MotherboardReads;
        for (var i = 0; i < 20; i++) Assert.Equal(new[] { "b" }, feed.Read().Items.Select(r => r.Id));
        Assert.Equal((extras, storage, mobo), (sensors.ExtrasReads, sensors.StorageReads, sensors.MotherboardCachedReads + sensors.MotherboardReads));
    }

    [Fact]
    public void An_unknown_sensor_has_no_reading_and_does_not_rebuild_the_index_on_every_tick()
    {
        var (feed, _, store, sensors) = Build();
        ShowItems(store, Sensor("a", "ghost/1"));
        Assert.Empty(feed.Read().Items);
        var extrasAfterFirst = sensors.ExtrasReads;
        for (var i = 0; i < 5; i++) Assert.Empty(feed.Read().Items);
        Assert.Equal(extrasAfterFirst, sensors.ExtrasReads);
    }

    [Fact]
    public void A_known_sensor_never_walks_the_hardware_again()
    {
        var (feed, _, store, sensors) = Build();
        ShowItems(store, Sensor("a", "cpu/load"));
        feed.Read();
        var extras = sensors.ExtrasReads;
        for (var i = 0; i < 5; i++) feed.Read();
        Assert.Equal(extras, sensors.ExtrasReads);
    }

    [Fact]
    public void Throughput_is_reported_in_megabytes_per_second()
    {
        var sensors = new StubSensorProvider
        {
            CpuSensors = new[] { new HardwareSensor { Id = "net/up", Name = "Upload", Type = "Throughput", Value = 2_500_000 } },
        };
        var store = new Store();
        var feed = new PerfOverlayFeed(sensors, new FakeFps(), store);
        ShowItems(store, Sensor("n", "net/up"));
        Assert.Equal(2.5, feed.Read().Items.Single().V);
    }

    [Fact]
    public void Sensor_items_and_fps_demand_do_not_interfere()
    {
        var (feed, fps, store, _) = Build();
        ShowItems(store, Sensor("a", "cpu/load"));
        feed.Read();
        Assert.False(fps.Demand[PerfOverlayFeed.FpsDemandSource]);
        Assert.Equal(0, fps.PacingReads);
    }

    [Fact]
    public void The_sources_list_has_frame_stats_smart_metrics_with_what_they_resolve_to_and_every_sensor_by_hardware()
    {
        var (feed, _, _, _) = Build();
        var sources = feed.ReadSources();
        Assert.Equal(new[] { "fps", "fps.low1", "fps.avg", "frametime" }, sources.Frame.Select(m => m.Metric));
        Assert.DoesNotContain(sources.Metrics, m => m.Metric.StartsWith("fps"));
        var temp = sources.Metrics.Single(m => m.Metric == "gpu.temp");
        Assert.Equal("GPU Core", temp.ResolvedName);
        Assert.Equal("°C", temp.Unit);
        Assert.Null(sources.Metrics.Single(m => m.Metric == "gpu.fan").ResolvedName);
        var cpu = sources.Hardware.Single(h => h.Id == "cpu");
        Assert.Equal("CPU", cpu.Group);
        var load = cpu.Sensors.Single(x => x.Id == "cpu/load");
        Assert.Equal(("Load", "%"), (load.Type, load.Unit));
        Assert.Contains("bar", load.Modes);
        Assert.Contains(sources.Hardware, h => h.Id == "gpu:dgpu" && h.Group == "GPU");
        Assert.Contains(sources.Hardware, h => h.Id == "mem" && h.Group == "RAM");
    }

    [Fact]
    public void The_sensor_type_lookup_builds_the_index_once_when_a_sensor_item_exists()
    {
        var (feed, _, _, sensors) = Build();
        var none = feed.SensorTypeFor(new PerfOverlaySettings { Items = new List<PerfOverlayItem> { new() { Id = "a", Metric = "fps" } } });
        Assert.Equal(0, sensors.ExtrasReads);
        Assert.Null(none("cpu/load"));
        var lookup = feed.SensorTypeFor(new PerfOverlaySettings { Items = new List<PerfOverlayItem> { new() { Id = "a", Sensor = "cpu/load" } } });
        Assert.Equal("Load", lookup("cpu/load"));
        Assert.Equal(1, sensors.ExtrasReads);
        feed.SensorTypeFor(new PerfOverlaySettings { Items = new List<PerfOverlayItem> { new() { Id = "a", Sensor = "cpu/load" } } });
        Assert.Equal(1, sensors.ExtrasReads);
    }

    private static (PerfOverlayFeed feed, Store store, StubSensorProvider sensors) BuildWithIds()
    {
        var sensors = new StubSensorProvider
        {
            CpuSensors = new[]
            {
                new HardwareSensor { Id = "cpu/load", Name = "CPU Total", Type = "Load", Value = 42 },
                new HardwareSensor { Id = "cpu/temp", Name = "CPU Package", Type = "Temperature", Value = 61 },
                new HardwareSensor { Id = "cpu/fan", Name = "CPU Fan", Type = "Fan", Value = 900 },
            },
            Gpus =
            {
                new GpuReadout
                {
                    Id = "dgpu", Integrated = false,
                    Sensors =
                    {
                        new HardwareSensor { Id = "gpu/temp", Name = "GPU Core", Type = "Temperature", Value = 41 },
                        new HardwareSensor { Id = "gpu/fan", Name = "GPU Fan", Type = "Fan", Value = 1450 },
                    },
                },
            },
            MotherboardSensors = { new HardwareSensor { Id = "mobo/sys", Name = "System", Type = "Temperature", Value = 33 } },
        };
        var store = new Store();
        return (new PerfOverlayFeed(sensors, new FakeFps(), store), store, sensors);
    }

    private static (int Cpu, int Mem, int Gpu, int Mobo, int MoboCached, int Storage, int Extras) Counts(StubSensorProvider s) =>
        (s.CpuSensorReads, s.MemorySensorReads, s.GpuReads, s.MotherboardReads, s.MotherboardCachedReads, s.StorageReads, s.ExtrasReads);

    [Fact]
    public void Six_items_across_cpu_gpu_and_memory_read_each_hardware_list_once_per_tick_and_nothing_else()
    {
        var (feed, store, sensors) = BuildWithIds();
        ShowItems(store,
            new PerfOverlayItem { Id = "m1", Label = "CPU", Metric = "cpu.load", Show = "number" },
            Sensor("s1", "cpu/temp"),
            new PerfOverlayItem { Id = "m2", Label = "GPU", Metric = "gpu.temp", Show = "number" },
            Sensor("s2", "gpu/fan"),
            new PerfOverlayItem { Id = "m3", Label = "RAM", Metric = "ram.used", Show = "number" },
            Sensor("s3", "mem/usage"));
        feed.Read();
        var before = Counts(sensors);
        var r = feed.Read();
        var after = Counts(sensors);
        Assert.Equal(before.Cpu + 1, after.Cpu);
        Assert.Equal(before.Gpu + 1, after.Gpu);
        Assert.Equal(before.Mem + 1, after.Mem);
        Assert.Equal((before.Mobo, before.MoboCached, before.Storage, before.Extras), (after.Mobo, after.MoboCached, after.Storage, after.Extras));
        Assert.Contains(r.Items, i => i.Id == "s2" && i.V == 1450);
        Assert.Contains(r.Items, i => i.Id == "s1" && i.V == 61);
    }

    [Fact]
    public void Hardware_no_shown_item_uses_is_never_read()
    {
        var (feed, store, sensors) = BuildWithIds();
        ShowItems(store, Sensor("s1", "cpu/load"), Sensor("s2", "cpu/temp"));
        feed.Read();
        var before = Counts(sensors);
        feed.Read();
        var after = Counts(sensors);
        Assert.Equal(before.Cpu + 1, after.Cpu);
        Assert.Equal((before.Mem, before.Gpu, before.Mobo, before.MoboCached, before.Storage, before.Extras), (after.Mem, after.Gpu, after.Mobo, after.MoboCached, after.Storage, after.Extras));
    }

    [Fact]
    public void A_motherboard_sensor_reads_the_cached_list_once_and_never_forces_the_superio_refresh()
    {
        var (feed, store, sensors) = BuildWithIds();
        ShowItems(store, Sensor("a", "mobo/sys"), Sensor("b", "mobo/sys"));
        feed.Read();
        var before = Counts(sensors);
        var r = feed.Read();
        var after = Counts(sensors);
        Assert.Equal(before.MoboCached + 1, after.MoboCached);
        Assert.Equal(before.Mobo, after.Mobo);
        Assert.Equal(new[] { "a", "b" }, r.Items.Select(i => i.Id));
        Assert.Equal(33, r.Items[0].V);
    }

    [Fact]
    public void Metric_items_alone_read_only_the_lists_their_metrics_need()
    {
        var (feed, store, sensors) = BuildWithIds();
        ShowItems(store, new PerfOverlayItem { Id = "a", Label = "RAM", Metric = "ram.used", Show = "number" });
        feed.Read();
        var before = Counts(sensors);
        feed.Read();
        var after = Counts(sensors);
        Assert.Equal(before.Mem + 1, after.Mem);
        Assert.Equal((before.Cpu, before.Gpu, before.Mobo, before.MoboCached, before.Storage, before.Extras), (after.Cpu, after.Gpu, after.Mobo, after.MoboCached, after.Storage, after.Extras));
    }

    [Fact]
    public void Availability_follows_the_sensors_and_is_cached()
    {
        var (feed, _, _, sensors) = Build();
        var first = feed.Availability();
        Assert.True(first["gpu.temp"]);
        Assert.True(first["gpu.load"]);
        Assert.False(first["gpu.fan"]);
        Assert.False(first["gpu.vram"]);
        Assert.True(first["fps"]);
        Assert.True(first["system.time"]);
        var reads = sensors.GpuReads;
        feed.Availability();
        Assert.Equal(reads, sensors.GpuReads);
    }
}
