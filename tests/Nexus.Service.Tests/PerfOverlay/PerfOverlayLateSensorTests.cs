using Nexus.Service.Fps;
using Nexus.Service.Models.PerfOverlay;
using Nexus.Service.Models.Sensors;
using Nexus.Service.PerfOverlay;
using Nexus.Service.Persistence;
using Nexus.Service.Tests.Integration;

namespace Nexus.Service.Tests.PerfOverlay;

/// <summary>Shown sensors that turn up after the index was built, driven one tick a second on a fake clock.</summary>
public class PerfOverlayLateSensorTests
{
    private const string PsuPower = "/psu/msi/0/power/9";
    private const string DimmTemp = "/memory/dimm/2/temperature/0";

    private sealed class NoFps : IFpsProvider
    {
        public void SetDemand(string source, bool wanted) { }
        public HardwareComponent GetComponent() => new();
        public bool TryReadCurrentFps(out double fps) { fps = 0; return false; }
        public bool TryReadFramePacing(TimeSpan window, out FramePacing? pacing) { pacing = null; return false; }
        public bool TryReadFramesSince(long cursor, TimeSpan maxAge, out LiveFrames? frames) { frames = null; return false; }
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

    private sealed class Rig
    {
        private long _nowMs = 1_000_000;
        private long _revision;
        public readonly Store Store = new();
        public readonly StubSensorProvider Sensors = new() { Extras = new SensorExtras() };
        public readonly PerfOverlayFeed Feed;

        public Rig(params string[] sensorIds)
        {
            Sensors.HardwareRevision = () => _revision;
            Feed = new PerfOverlayFeed(Sensors, new NoFps(), Store, nowMs: () => _nowMs);
            Show(sensorIds);
        }

        /// <summary>One extras read per rebuild, as long as no shown item reads an extras list itself.</summary>
        public int Rebuilds => Sensors.ExtrasReads;

        private string[] _rows = Array.Empty<string>();

        private void Show(string[] sensorIds)
        {
            _rows = sensorIds;
            Store.Update(s =>
            {
                s.PerfOverlay.Mode = PerfOverlayRules.ModeAlways;
                s.PerfOverlay.Items = sensorIds.Select((id, row) => new PerfOverlayItem { Id = "row" + row, Label = "X", Sensor = id, Show = "number" }).ToList();
            });
        }

        /// <summary>One second passes and the overlay reads; returns the sensor ids that had a reading.</summary>
        public string[] Tick()
        {
            _nowMs += 1_000;
            var shown = Feed.Read().Items.Select(i => _rows[int.Parse(i.Id["row".Length..])]).ToArray();
            Assert.True(Feed.SensorIndex.Search.Wait(TimeSpan.FromSeconds(10)));
            return shown;
        }

        public void Ticks(int count)
        {
            for (var i = 0; i < count; i++) Tick();
        }

        /// <summary>Seconds until the id is shown; fails when it takes too long.</summary>
        public int SecondsUntilShown(string id)
        {
            for (var second = 1; second <= 5; second++)
            {
                if (Tick().Contains(id)) return second;
            }
            Assert.Fail(id + " was not shown within 5 s");
            return 0;
        }

        public void Attach(List<HardwareComponent> list, string hardwareId, string sensorId, string type, bool signal = true)
        {
            list.Add(new HardwareComponent { Id = hardwareId, Name = hardwareId, Sensors = { new HardwareSensor { Id = sensorId, Name = "S", Type = type, Value = 38 } } });
            if (signal) _revision++;
        }
    }

    [Fact]
    public void Sensors_missing_from_the_first_build_are_shown_seconds_after_the_sensors_open()
    {
        var rig = new Rig(DimmTemp, "cpu/load");
        var open = new TaskCompletionSource();
        rig.Sensors.Ready = open.Task;
        rig.Ticks(30);
        Assert.Equal(1, rig.Rebuilds);

        rig.Attach(rig.Sensors.Extras!.MemoryModules, "/memory/dimm/2", DimmTemp, "Temperature");
        open.SetResult();

        Assert.InRange(rig.SecondsUntilShown(DimmTemp), 1, 3);
        Assert.Equal("Temperature", rig.Feed.SensorIndex.TypeOf(DimmTemp));
    }

    [Fact]
    public void Hardware_that_arrives_minutes_later_is_shown_within_seconds()
    {
        var rig = new Rig(PsuPower);
        rig.Ticks(600);
        rig.Attach(rig.Sensors.Extras!.Psus, "/psu/msi/0", PsuPower, "Power");
        Assert.InRange(rig.SecondsUntilShown(PsuPower), 1, 3);
    }

    [Fact]
    public void A_sensor_the_provider_cannot_signal_is_found_by_the_retries()
    {
        var rig = new Rig(PsuPower);
        rig.Ticks(3);
        rig.Attach(rig.Sensors.Extras!.Psus, "/psu/msi/0", PsuPower, "Power", signal: false);
        rig.Ticks(6);
        Assert.Contains(PsuPower, rig.Tick());
    }

    [Fact]
    public void A_sensor_that_never_turns_up_is_searched_a_fixed_number_of_times()
    {
        var rig = new Rig("ghost/1", "cpu/load");
        rig.Ticks(3_600);
        Assert.Equal(1 + PerfOverlaySensorIndex.MaxSearches, rig.Rebuilds);
    }

    [Fact]
    public void After_the_searches_a_settings_change_allows_one_more_in_the_background_at_most_every_30_seconds()
    {
        var rig = new Rig(PsuPower);
        rig.Ticks(600);
        var before = rig.Rebuilds;
        rig.Attach(rig.Sensors.Extras!.Psus, "/psu/msi/0", "/psu/msi/0/other", "Power", signal: false);

        rig.Store.Update(s => s.PerfOverlay.ScalePercent = 120);
        Assert.Equal(before, rig.Rebuilds);
        rig.Ticks(600);
        Assert.Equal(before + 1, rig.Rebuilds);

        for (var second = 0; second < 300; second++)
        {
            rig.Store.Update(s => s.PerfOverlay.ScalePercent = 100 + second % 2);
            rig.Tick();
        }
        Assert.InRange(rig.Rebuilds - before - 1, 9, 10);

        rig.Attach(rig.Sensors.Extras.Psus, "/psu/msi/1", PsuPower, "Power", signal: false);
        rig.Ticks(30);
        rig.Store.Update(s => s.Cooling.PreferredGpuId = "RTX 3060");
        Assert.Contains(PsuPower, new[] { rig.Tick(), rig.Tick() }.SelectMany(shown => shown));
    }

    [Theory]
    [InlineData("ghost/1", false)]
    [InlineData("storage/D:/free", true)]
    public void Only_a_search_for_a_volume_reads_the_volumes(string missing, bool reads)
    {
        var rig = new Rig(missing, "cpu/load");
        Assert.Equal(1, rig.Sensors.StorageReads);
        rig.Ticks(600);
        Assert.Equal(reads ? 1 + PerfOverlaySensorIndex.MaxSearches : 1, rig.Sensors.StorageReads);
    }

    [Fact]
    public void A_failing_hardware_revision_still_ends_the_search()
    {
        var rig = new Rig("ghost/1");
        var asked = 0;
        rig.Sensors.HardwareRevision = () => ++asked % 2 == 0 ? throw new InvalidOperationException() : 7;
        rig.Ticks(600);
        Assert.Equal(1 + PerfOverlaySensorIndex.MaxSearches, rig.Rebuilds);
    }

    [Fact]
    public void With_every_sensor_known_nothing_is_rebuilt_or_asked()
    {
        var rig = new Rig("cpu/load", "mem/usage");
        rig.Sensors.HardwareRevision = () => throw new InvalidOperationException("asked");
        rig.Sensors.Ready = Task.FromException(new InvalidOperationException());
        rig.Ticks(600);
        Assert.Equal(1, rig.Rebuilds);
        Assert.True(rig.Feed.SensorIndex.Search.IsCompletedSuccessfully);
    }

    [Fact]
    public void With_the_overlay_off_a_missing_sensor_is_not_searched()
    {
        var rig = new Rig("ghost/1");
        rig.Store.Update(s => s.PerfOverlay.Mode = PerfOverlayRules.ModeOff);
        rig.Ticks(600);
        Assert.Equal(1, rig.Rebuilds);
    }

    [Fact]
    public void Hardware_that_was_away_during_a_rebuild_is_shown_again_when_it_returns()
    {
        var rig = new Rig("ghost/1", PsuPower);
        rig.Attach(rig.Sensors.Extras!.Psus, "/psu/msi/0", PsuPower, "Power");
        rig.SecondsUntilShown(PsuPower);

        var psu = rig.Sensors.Extras!.Psus.Single();
        rig.Sensors.Extras.Psus.Clear();
        rig.Feed.ReadSources();
        Assert.DoesNotContain(PsuPower, rig.Tick());

        rig.Sensors.Extras.Psus.Add(psu);
        Assert.Contains(PsuPower, rig.Tick());
    }

    [Fact]
    public async Task A_tick_does_not_wait_for_a_running_search_or_start_a_second_one_and_the_picker_waits_its_turn()
    {
        long now = 1_000_000;
        using var entered = new SemaphoreSlim(0);
        using var release = new SemaphoreSlim(0);
        var block = false;
        var rebuilds = 0;
        // The preferred GPU is read once per rebuild, so it can hold one open.
        var index = new PerfOverlaySensorIndex(new StubSensorProvider(), () =>
        {
            Interlocked.Increment(ref rebuilds);
            if (Volatile.Read(ref block))
            {
                entered.Release();
                release.Wait(TimeSpan.FromSeconds(10));
            }
            return null;
        }, () => now);
        index.EnsureBuilt();
        Volatile.Write(ref block, true);

        now += 60_000;
        index.SearchInBackground(1, volumes: false);
        Assert.True(await entered.WaitAsync(TimeSpan.FromSeconds(10)));
        for (var i = 0; i < 20; i++)
        {
            now += 60_000;
            index.SearchInBackground(1, volumes: false);
        }
        var picker = Task.Run(index.Rebuild);
        Assert.False(await entered.WaitAsync(100));
        Assert.Equal(2, Volatile.Read(ref rebuilds));

        Volatile.Write(ref block, false);
        release.Release();
        await index.Search.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotEmpty(await picker.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(3, Volatile.Read(ref rebuilds));
    }
}
