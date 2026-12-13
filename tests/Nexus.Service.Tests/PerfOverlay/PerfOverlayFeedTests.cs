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
        public LiveFrames? Frames;
        public long LastCursor = -1;
        public bool TryReadFramesSince(long cursor, TimeSpan maxAge, out LiveFrames? frames)
        {
            LastCursor = cursor;
            frames = Frames;
            return Frames is not null;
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
        s.PerfOverlay.Mode = PerfOverlayRules.ModeAlways;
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
        fps.Pacing = new FramePacing { Fps = 180.04, FrameMs = 5.554 };
        Show(store, "fps", "gpu.temp", "cpu.load", "frametime:graph");
        var r = feed.Read();
        Assert.Equal(new[] { "fps", "gpu.temp", "cpu.load", "frametime" }, r.Items.Select(i => i.Id));
        Assert.Equal(180.0, r.Items[0].V);
        Assert.Equal(41, r.Items[1].V);
        Assert.Equal(42, r.Items[2].V);
        Assert.Equal(5.55, r.Items[3].V);
        Assert.True(r.Presenting);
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
        fps.Pacing = new FramePacing { Fps = 100, FrameMs = 10 };
        Show(store, "cpu.load");
        var r = feed.Read();
        Assert.Equal(0, fps.PacingReads);
        Assert.False(r.Presenting);
    }

    [Fact]
    public void The_median_is_sent_only_while_a_frame_time_graph_is_shown()
    {
        var (feed, fps, store, _) = Build();
        fps.Pacing = new FramePacing { Fps = 100, FrameMs = 10, MedianMs = 9.5 };
        Show(store, "frametime:number");
        var number = feed.Read();
        Assert.Equal(10, number.Items[0].V);
        Assert.Null(number.MedianMs);

        Show(store, "frametime:graph");
        var graph = feed.Read();
        Assert.Equal(10, graph.Items[0].V);
        Assert.Equal(9.5, graph.MedianMs);
    }

    [Fact]
    public void Live_frames_are_read_only_while_a_frame_time_graph_is_shown()
    {
        var (feed, fps, store, _) = Build();
        fps.Frames = new LiveFrames { Cursor = 99, AgoMs = new[] { 20f, 4f }, FrameMs = new[] { 16.6f, 16.7f } };
        Show(store, "frametime:number");
        Assert.Empty(feed.ReadFrames(5).Ms);
        Assert.Equal(-1, fps.LastCursor);

        Show(store, "frametime:graph");
        var r = feed.ReadFrames(5);
        Assert.Equal(5, fps.LastCursor);
        Assert.Equal(99, r.Cursor);
        Assert.Equal(new[] { 16.6f, 16.7f }, r.Ms);
        Assert.Equal(new[] { 20f, 4f }, r.Ago);
        var json = System.Text.Json.JsonSerializer.Serialize(r, Nexus.Service.Serialization.AppJsonContext.Default.PerfOverlayFramesResponse);
        Assert.Contains("\"cursor\":99", json);
        Assert.Contains("\"ms\":[16.6,16.7]", json);

        store.Update(s => s.PerfOverlay.Mode = PerfOverlayRules.ModeOff);
        Assert.Empty(feed.ReadFrames(5).Ms);
    }

    [Fact]
    public void A_read_never_asks_for_per_frame_samples_one_pacing_read_per_tick()
    {
        var (feed, fps, store, _) = Build();
        fps.Pacing = new FramePacing { Fps = 100, FrameMs = 10 };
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
        store.Update(s => s.PerfOverlay.Mode = PerfOverlayRules.ModeOff);
        Assert.False(fps.Demand[PerfOverlayFeed.FpsDemandSource]);
    }

    [Fact]
    public void Games_mode_demands_fps_even_without_fps_items()
    {
        var (feed, fps, store, _) = Build();
        store.Update(s =>
        {
            s.PerfOverlay.Mode = PerfOverlayRules.ModeGames;
            s.PerfOverlay.Items = new List<PerfOverlayItem> { new() { Id = "cpu.load", Label = "CPU", Metric = "cpu.load", Show = "number" } };
        });
        feed.Read();
        Assert.True(fps.Demand[PerfOverlayFeed.FpsDemandSource]);
    }

    [Fact]
    public void Editing_lease_reads_items_even_when_mode_is_off()
    {
        var sensors = new StubSensorProvider();
        var fps = new FakeFps();
        var store = new Store();
        var editing = new PerfOverlayEditing();
        var feed = new PerfOverlayFeed(sensors, fps, store, editing: editing);
        store.Update(s =>
        {
            s.PerfOverlay.Mode = PerfOverlayRules.ModeOff;
            s.PerfOverlay.Items = new List<PerfOverlayItem> { new() { Id = "cpu.load", Label = "CPU", Metric = "cpu.load", Show = "number" } };
        });
        Assert.Empty(feed.Read().Items);
        editing.Set(true, "c1");
        Assert.Single(feed.Read().Items);
        editing.Set(false, "c1");
        Assert.Empty(feed.Read().Items);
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
        s.PerfOverlay.Mode = PerfOverlayRules.ModeAlways;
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
        store.Update(s => { s.PerfOverlay.Mode = PerfOverlayRules.ModeAlways; s.PerfOverlay.Items = new List<PerfOverlayItem> { new() { Id = "a", Label = "CPU", Metric = "cpu.load", Show = "number" } }; });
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
    public void Network_lists_the_dashboard_totals_instead_of_each_adapter_and_reads_their_sum()
    {
        static HardwareSensor S(string id, string name, float value) => new() { Id = id, Name = name, Type = "Throughput", Value = value };
        var sensors = new StubSensorProvider
        {
            Extras = new SensorExtras
            {
                Nics =
                {
                    new HardwareComponent { Id = "/nic/{A}", Name = "Ethernet", Sensors = { S("/nic/{A}/throughput/7", "Upload Speed", 500_000), S("/nic/{A}/throughput/8", "Download Speed", 2_000_000) } },
                    new HardwareComponent { Id = "/nic/{B}", Name = "Wi-Fi", Sensors = { S("/nic/{B}/throughput/7", "Upload Speed", 250_000), S("/nic/{B}/throughput/8", "Download Speed", 1_000_000) } },
                    new HardwareComponent { Id = "/nic/{C}", Name = "Ethernet-QoS Packet Scheduler-0000", Sensors = { new HardwareSensor { Id = "/nic/{C}/load/1", Name = "Network Utilization", Type = "Load", Value = 3 } } },
                },
            },
        };
        var store = new Store();
        var feed = new PerfOverlayFeed(sensors, new FakeFps(), store);

        var network = Assert.Single(feed.ReadSources().Hardware, h => h.Kind == "network");
        Assert.Equal(new[] { "network-total", "network-in", "network-out" }, network.Sensors.Select(s => s.Id));
        Assert.Equal(new[] { "Network Total", "Network In", "Network Out" }, network.Sensors.Select(s => s.Name));
        Assert.All(network.Sensors, s => Assert.Equal("MB/s", s.Unit));

        ShowItems(store, Sensor("in", "network-in"), Sensor("out", "network-out"), Sensor("total", "network-total"));
        Assert.Equal(new double?[] { 3.0, 0.75, 3.75 }, feed.Read().Items.Select(i => i.V));
    }

    [Fact]
    public void The_motherboard_group_leaves_out_the_linux_interface_rates_the_network_totals_cover()
    {
        var sensors = new StubSensorProvider
        {
            MotherboardSensors =
            {
                new HardwareSensor { Id = "mobo/temp/0", Name = "System", Type = "Temperature", Value = 33 },
                new HardwareSensor { Id = "mobo/nic/enp5s0/rx", Name = "enp5s0 RX", Type = "Throughput", Value = 1_000_000 },
                new HardwareSensor { Id = "mobo/nic/enp5s0/tx", Name = "enp5s0 TX", Type = "Throughput", Value = 200_000 },
            },
        };
        var feed = new PerfOverlayFeed(sensors, new FakeFps(), new Store());

        var mobo = Assert.Single(feed.ReadSources().Hardware, h => h.Kind == "motherboard");
        Assert.Equal("mobo/temp/0", Assert.Single(mobo.Sensors).Id);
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

    private static GpuReadout Gpu(string id, string name, bool integrated, float temp) =>
        new() { Id = id, Name = name, Integrated = integrated, Sensors = { new HardwareSensor { Id = id + "/temp", Type = "Temperature", Name = "GPU Core", Value = temp } } };

    private static string[] Split(IReadOnlyList<GpuReadout> gpus, string? preferred)
    {
        var primary = PerfOverlayGpu.Primary(gpus, preferred);
        return gpus.Select(g => g.Id + "=" + string.Join("+", PerfOverlayGpu.Categories(g, primary, gpus))).ToArray();
    }

    [Fact]
    public void The_gpu_split_matches_the_dashboard_picker()
    {
        var dual = new[] { Gpu("i", "Radeon iGPU", true, 50), Gpu("d", "RTX 4080", false, 60), Gpu("d2", "RTX 3060", false, 40) };
        Assert.Equal(new[] { "i=igpu", "d=gpu", "d2=gpu2" }, Split(dual, null));
        Assert.Equal(new[] { "i=igpu", "d=gpu2", "d2=gpu" }, Split(dual, "RTX 3060"));
        Assert.Equal(new[] { "i=gpu+igpu", "d=gpu2", "d2=gpu2" }, Split(dual, "Radeon iGPU"));
        Assert.Equal(new[] { "i=igpu", "d=gpu", "d2=gpu2" }, Split(dual, "A card no longer present"));
        var twoIntegrated = new[] { Gpu("a", "iGPU A", true, 50), Gpu("b", "iGPU B", true, 50) };
        Assert.Equal(new[] { "a=gpu", "b=" }, Split(twoIntegrated, null));
        Assert.Equal(new[] { "a=", "b=gpu" }, Split(twoIntegrated, "iGPU B"));
    }

    [Fact]
    public void A_preferred_gpu_change_moves_the_gpu_metrics_their_availability_and_the_gpu_category()
    {
        var d = Gpu("d", "RTX 4080", false, 60);
        d.Sensors.Add(new HardwareSensor { Id = "d/fan", Type = "Fan", Name = "GPU Fan", Value = 1200 });
        var sensors = new StubSensorProvider { Gpus = { d, Gpu("d2", "RTX 3060", false, 40) } };
        var store = new Store();
        var feed = new PerfOverlayFeed(sensors, new FakeFps(), store);
        Show(store, "gpu.temp");
        Assert.Equal(60, feed.Read().Items.Single().V);
        Assert.True(feed.ReadSources().Metrics.Single(m => m.Metric == "gpu.fan").Available);

        store.Update(s => s.Cooling.PreferredGpuId = "RTX 3060");
        Assert.Equal(40, feed.Read().Items.Single().V);
        var sources = feed.ReadSources();
        Assert.False(sources.Metrics.Single(m => m.Metric == "gpu.fan").Available);
        Assert.Null(sources.Metrics.Single(m => m.Metric == "gpu.fan").ResolvedName);
        Assert.Equal("gpu", sources.Hardware.Single(h => h.Id == "gpu:d2").Kind);
        Assert.Equal("gpu2", sources.Hardware.Single(h => h.Id == "gpu:d").Kind);
        Assert.Equal("d2/temp", sources.Hardware.Single(h => h.Kind == "gpu").Sensors.Single().Id);
    }

    /// <summary>nexus-web keeps a byte-identical copy of this fixture and builds its picker test from it; update both together.</summary>
    [Fact]
    public void The_sources_response_matches_the_fixture_the_web_picker_is_tested_against()
    {
        static HardwareSensor S(string id, string name, string type, float value) => new() { Id = id, Name = name, Type = type, Value = value };
        static HardwareComponent C(string id, string name, params HardwareSensor[] sensors) => new() { Id = id, Name = name, Sensors = sensors.ToList() };
        var sensors = new StubSensorProvider
        {
            CpuSensors = new[]
            {
                S("/amdcpu/0/load/0", "CPU Total", "Load", 23), S("/amdcpu/0/temperature/2", "Core (Tctl/Tdie)", "Temperature", 61),
                S("/amdcpu/0/clock/1", "Core #1", "Clock", 4800), S("/amdcpu/0/power/0", "Package", "Power", 88),
            },
            Gpus =
            {
                new GpuReadout { Id = "gpu-nvidia-0", Name = "NVIDIA GeForce RTX 4080", Sensors = { S("/gpu-nvidia/0/load/0", "GPU Core", "Load", 97), S("/gpu-nvidia/0/temperature/0", "GPU Core", "Temperature", 66), S("/gpu-nvidia/0/fan/1", "GPU Fan 1", "Fan", 1450) } },
                new GpuReadout { Id = "gpu-nvidia-1", Name = "NVIDIA GeForce RTX 3060", Sensors = { S("/gpu-nvidia/1/load/0", "GPU Core", "Load", 4) } },
                new GpuReadout { Id = "gpu-amd-0", Name = "AMD Radeon(TM) Graphics", Integrated = true, Sensors = { S("/gpu-amd/0/load/0", "GPU Core", "Load", 2) } },
            },
            MotherboardSensors = { S("/lpc/nct6799d/0/temperature/1", "System", "Temperature", 33) },
            StorageComponents =
            {
                ["C:"] = new StorageComponent { Id = "C:", Name = "Windows (C:)", Sensors = { new HardwareSensor { Id = "storage/C:/used", Name = "Used Space", Type = "Load", Value = 41, Parent = new SensorParent { Id = "C:", Name = "C:" } } } },
                ["/Volumes/Games"] = new StorageComponent { Id = "/Volumes/Games", Name = "Games", Sensors = { new HardwareSensor { Id = "storage/games/used", Name = "Used Space", Type = "Load", Value = 63, Parent = new SensorParent { Id = "/Volumes/Games", Name = "/Volumes/Games" } } } },
                ["smart/nvme/0"] = new StorageComponent { Id = "smart/nvme/0", Name = "Samsung SSD 990 PRO 2TB", Sensors = { S("/nvme/0/temperature/0", "Composite Temperature", "Temperature", 44) } },
            },
            Extras = new SensorExtras
            {
                Batteries = { C("/battery/0", "UPS", S("/battery/0/level/0", "Charge Level", "Level", 100)) },
                Nics =
                {
                    C("/nic/{7C1A2B3D-4E5F-4A6B-8C9D-0E1F2A3B4C5D}", "Ethernet", S("/nic/{7C1A2B3D-4E5F-4A6B-8C9D-0E1F2A3B4C5D}/throughput/7", "Upload Speed", "Throughput", 250_000), S("/nic/{7C1A2B3D-4E5F-4A6B-8C9D-0E1F2A3B4C5D}/throughput/8", "Download Speed", "Throughput", 1_250_000)),
                    C("/nic/{0F3E2D1C-5B4A-4987-A6B5-C4D3E2F1A0B9}", "Ethernet-WFP Native MAC Layer LightWeight Filter-0000", S("/nic/{0F3E2D1C-5B4A-4987-A6B5-C4D3E2F1A0B9}/throughput/8", "Download Speed", "Throughput", 0)),
                },
                Coolers = { C("/nzxt/kraken/0", "NZXT Kraken Elite", S("/nzxt/kraken/0/temperature/0", "Liquid", "Temperature", 31), S("/nzxt/kraken/0/fan/0", "Pump", "Fan", 2400)) },
                FanSensors = { C("/corsair/qx/0", "iCUE LINK QX120", S("/corsair/qx/0/temperature/0", "Fan Probe", "Temperature", 29)) },
                Psus = { C("/psu/corsair/0", "Corsair HX1000i", S("/psu/corsair/0/power/0", "Total", "Power", 412)) },
                NvmeStorage = { C("/nvme/0", "Samsung SSD 990 PRO 2TB", S("/nvme/0/temperature/0", "Composite Temperature", "Temperature", 44)) },
                EmbeddedControllers = { C("/lpc/ec/0", "ASUS EC", S("/lpc/ec/0/temperature/0", "T_Sensor", "Temperature", 27)) },
                MemoryModules = { C("/memory/dimm/0", "DIMM #1", S("/memory/dimm/0/temperature/0", "Temperature", "Temperature", 38)) },
            },
        };
        var feed = new PerfOverlayFeed(sensors, new FakeFps(), new Store());
        var indented = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
        var actual = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(feed.ReadSources(), Nexus.Service.Serialization.AppJsonContext.Default.PerfOverlaySourcesResponse))!.ToJsonString(indented) + "\n";
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "perf-overlay-sources.json");
        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), actual.ReplaceLineEndings("\n"));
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
