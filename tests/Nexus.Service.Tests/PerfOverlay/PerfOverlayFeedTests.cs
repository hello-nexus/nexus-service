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

    private static (PerfOverlayFeed feed, FakeFps fps, Store store, PerfOverlayRuntime runtime) Build()
    {
        var fps = new FakeFps();
        var store = new Store();
        var runtime = new PerfOverlayRuntime(() => 0);
        var sensors = new StubSensorProvider
        {
            Gpus =
            {
                new GpuReadout { Id = "igpu", Integrated = true, Sensors = { new HardwareSensor { Type = "Temperature", Name = "GPU Core", Value = 70 } } },
                new GpuReadout { Id = "dgpu", Integrated = false, Sensors = { new HardwareSensor { Type = "Temperature", Name = "GPU Core", Value = 41 } } },
            },
        };
        return (new PerfOverlayFeed(sensors, fps, store, runtime), fps, store, runtime);
    }

    [Fact]
    public void Off_and_not_previewing_reads_nothing_and_wants_no_capture()
    {
        var (feed, fps, _, _) = Build();
        var r = feed.Read(100);
        Assert.False(r.Preview);
        Assert.Null(r.Cpu);
        Assert.Null(r.Gpu);
        Assert.Null(r.Fps);
        Assert.False(fps.Demand[PerfOverlayFeed.FpsDemandSource]);
    }

    [Fact]
    public void On_reads_every_row_and_the_primary_gpu()
    {
        var (feed, fps, store, _) = Build();
        fps.Pacing = new FramePacing { Fps = 180.04, FrameMs = 5.554, FrameTimesMs = new[] { 5.554f } };
        store.Update(s => s.PerfOverlay.Enabled = true);
        var r = feed.Read(100);
        Assert.Equal(42, r.Cpu!.LoadPct);
        Assert.Equal(41, r.Gpu!.TempC);
        Assert.NotNull(r.Ram);
        Assert.Equal(180.0, r.Fps!.Fps);
        Assert.Equal(5.55, r.Fps.FrameMs);
        Assert.Equal(new[] { 5.55f }, r.Fps.FrameTimesMs);
        Assert.Equal(100, fps.LastGraphFrames);
        Assert.True(fps.Demand[PerfOverlayFeed.FpsDemandSource]);
    }

    [Fact]
    public void Rows_turned_off_are_not_read()
    {
        var (feed, fps, store, _) = Build();
        store.Update(s =>
        {
            s.PerfOverlay.Enabled = true;
            s.PerfOverlay.ShowCpu = false;
            s.PerfOverlay.ShowGpu = false;
            s.PerfOverlay.ShowRam = false;
            s.PerfOverlay.ShowFrametime = false;
        });
        var r = feed.Read(100);
        Assert.Null(r.Cpu);
        Assert.Null(r.Gpu);
        Assert.Null(r.Ram);
        Assert.Equal(0, fps.LastGraphFrames);
    }

    [Fact]
    public void The_graph_request_is_capped()
    {
        var (feed, fps, store, _) = Build();
        store.Update(s => s.PerfOverlay.Enabled = true);
        feed.Read(100_000);
        Assert.Equal(PerfOverlayFeed.MaxGraphFrames, fps.LastGraphFrames);
    }

    [Fact]
    public void Preview_reads_while_the_setting_is_off_and_wants_capture()
    {
        var (feed, fps, _, runtime) = Build();
        runtime.SetPreview(true);
        var r = feed.Read(50);
        Assert.True(r.Preview);
        Assert.NotNull(r.Cpu);
        Assert.True(fps.Demand[PerfOverlayFeed.FpsDemandSource]);
    }

    [Fact]
    public void Turning_the_overlay_off_drops_the_capture_demand_without_a_poll()
    {
        var (feed, fps, store, _) = Build();
        store.Update(s => s.PerfOverlay.Enabled = true);
        feed.Read(10);
        store.Update(s => s.PerfOverlay.Enabled = false);
        Assert.False(fps.Demand[PerfOverlayFeed.FpsDemandSource]);
    }

    [Fact]
    public void Hidden_by_the_shortcut_wants_no_capture()
    {
        var (_, fps, store, _) = Build();
        store.Update(s => s.PerfOverlay.Enabled = true);
        Assert.True(fps.Demand[PerfOverlayFeed.FpsDemandSource]);
        store.Update(s => s.PerfOverlay.Hidden = true);
        Assert.False(fps.Demand[PerfOverlayFeed.FpsDemandSource]);
    }

    [Fact]
    public void Always_with_no_fps_row_or_graph_wants_no_capture()
    {
        var (_, fps, store, _) = Build();
        store.Update(s =>
        {
            s.PerfOverlay.Enabled = true;
            s.PerfOverlay.Show = PerfOverlayRules.ShowAlways;
            s.PerfOverlay.ShowFps = false;
            s.PerfOverlay.ShowFrametime = false;
        });
        Assert.False(fps.Demand[PerfOverlayFeed.FpsDemandSource]);
    }

    [Fact]
    public void Without_focus_details_nothing_counts_as_a_game()
    {
        var (feed, _, store, _) = Build();
        store.Update(s => s.PerfOverlay.Enabled = true);
        Assert.False(feed.Read(10).Game);
    }
}
