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
        public int LastGraphFrames = -1;
        public void SetDemand(string source, bool wanted) => Demand[source] = wanted;
        public HardwareComponent GetComponent() => new();
        public bool TryReadCurrentFps(out double fps) { fps = Pacing?.Fps ?? 0; return Pacing is not null; }
        public bool TryReadFramePacing(TimeSpan window, int graphFrames, out FramePacing? pacing)
        {
            LastGraphFrames = graphFrames;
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
            return new PerfOverlayItem { Id = parts[0], Show = parts.Length > 1 ? parts[1] : PerfOverlayCatalog.Find(parts[0])!.DefaultMode };
        }).ToList();
    });

    [Fact]
    public void Off_reads_nothing_and_wants_no_capture()
    {
        var (feed, fps, _, sensors) = Build();
        var r = feed.Read(100);
        Assert.Empty(r.Items);
        Assert.False(r.Presenting);
        Assert.False(fps.Demand[PerfOverlayFeed.FpsDemandSource]);
        Assert.Equal(0, sensors.CpuSensorReads + sensors.MemorySensorReads + sensors.GpuReads);
    }

    [Fact]
    public void On_returns_one_reading_per_configured_item_in_order_from_the_primary_gpu()
    {
        var (feed, fps, store, _) = Build();
        fps.Pacing = new FramePacing { Fps = 180.04, FrameMs = 5.554, FrameTimesMs = new[] { 5.554f } };
        Show(store, "fps", "gpu.temp", "cpu.load", "frametime:graph");
        var r = feed.Read(100);
        Assert.Equal(new[] { "fps", "gpu.temp", "cpu.load", "frametime" }, r.Items.Select(i => i.Id));
        Assert.Equal(180.0, r.Items[0].V);
        Assert.Equal(41, r.Items[1].V);
        Assert.Equal(42, r.Items[2].V);
        Assert.Equal(5.55, r.Items[3].V);
        Assert.True(r.Presenting);
        Assert.Equal(new[] { 5.55f }, r.FrameTimesMs);
        Assert.Equal(100, fps.LastGraphFrames);
        Assert.True(fps.Demand[PerfOverlayFeed.FpsDemandSource]);
    }

    [Fact]
    public void Only_the_sensor_lists_the_items_need_are_read()
    {
        var (feed, _, store, sensors) = Build();
        Show(store, "gpu.temp", "gpu.load");
        feed.Read(100);
        Assert.Equal(1, sensors.GpuReads);
        Assert.Equal(0, sensors.CpuSensorReads);
        Assert.Equal(0, sensors.MemorySensorReads);

        Show(store, "cpu.load");
        feed.Read(100);
        Assert.Equal(1, sensors.GpuReads);
        Assert.Equal(1, sensors.CpuSensorReads);

        Show(store, "ram.used");
        feed.Read(100);
        Assert.Equal(1, sensors.MemorySensorReads);
        Assert.Equal(1, sensors.CpuSensorReads);
        Assert.Equal(1, sensors.GpuReads);
    }

    [Fact]
    public void Off_items_are_not_read_and_do_not_ask_for_fps_capture()
    {
        var (feed, fps, store, sensors) = Build();
        store.Update(s =>
        {
            s.PerfOverlay.Enabled = true;
            s.PerfOverlay.Items = new List<PerfOverlayItem>
            {
                new() { Id = "cpu.load", Show = "number", On = false },
                new() { Id = "fps", Show = "number", On = false },
                new() { Id = "gpu.load", Show = "number", On = true },
            };
        });
        var r = feed.Read(10);
        Assert.Equal(new[] { "gpu.load" }, r.Items.Select(i => i.Id));
        Assert.Equal(0, sensors.CpuSensorReads);
        Assert.False(fps.Demand[PerfOverlayFeed.FpsDemandSource]);
        Assert.Equal(-1, fps.LastGraphFrames);
    }

    [Fact]
    public void The_clock_and_items_without_a_reading_add_no_entry()
    {
        var (feed, _, store, sensors) = Build();
        Show(store, "system.time", "gpu.fan");
        var r = feed.Read(100);
        Assert.Empty(r.Items);
        Assert.Equal(0, sensors.CpuSensorReads + sensors.MemorySensorReads);
    }

    [Fact]
    public void Without_fps_items_the_pacing_is_not_read()
    {
        var (feed, fps, store, _) = Build();
        fps.Pacing = new FramePacing { Fps = 100, FrameMs = 10, FrameTimesMs = new[] { 10f } };
        Show(store, "cpu.load");
        var r = feed.Read(100);
        Assert.Equal(-1, fps.LastGraphFrames);
        Assert.False(r.Presenting);
    }

    [Fact]
    public void Frame_times_are_sent_only_for_the_graph_mode_and_the_request_is_capped()
    {
        var (feed, fps, store, _) = Build();
        fps.Pacing = new FramePacing { Fps = 100, FrameMs = 10, FrameTimesMs = new[] { 10f, 11f } };
        Show(store, "frametime:number");
        var number = feed.Read(100);
        Assert.Equal(0, fps.LastGraphFrames);
        Assert.Empty(number.FrameTimesMs);
        Assert.Equal(10, number.Items[0].V);

        Show(store, "frametime:graph");
        feed.Read(100_000);
        Assert.Equal(PerfOverlayFeed.MaxGraphFrames, fps.LastGraphFrames);
    }

    [Fact]
    public void Turning_the_overlay_off_drops_the_capture_demand_without_a_poll()
    {
        var (feed, fps, store, _) = Build();
        Show(store, "fps");
        feed.Read(10);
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
        Assert.False(feed.Read(10).Game);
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
