using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Cooling;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Peripherals.Ibp.MiniHub;
using Nexus.Service.Peripherals.Hyte.Np50;
using Nexus.Service.Persistence;
using Nexus.Service.Plugins;
using Xunit;

namespace Nexus.Service.Tests.Cooling;

public class CompositeFanControlProviderTests
{
    // Empty fanIds means "calibrate everything" to the motherboard provider, so
    // a selection that filters down to nothing must never reach it.
    [Fact]
    public async Task CalibrateAsync_hub_only_selection_does_not_calibrate_the_motherboard()
    {
        var noPorts = new NoPorts();
        var motherboard = new RecordingFans();
        var composite = new CompositeFanControlProvider(
            motherboard,
            new Np50CoolingProvider(new Np50Hub(noPorts, _ => null!)),
            new MiniHubCoolingProvider(new MiniHubHub(noPorts, _ => null!)),
            new PluginProviderRegistry());

        var results = await composite.CalibrateAsync(
            new[] { "np50:fan0" }, new Progress<FanCalibrationProgress>(), CancellationToken.None);

        Assert.Empty(results);
        Assert.Empty(motherboard.Calls);
    }

    [Fact]
    public async Task CalibrateAsync_empty_selection_still_means_all()
    {
        var noPorts = new NoPorts();
        var motherboard = new RecordingFans();
        var composite = new CompositeFanControlProvider(
            motherboard,
            new Np50CoolingProvider(new Np50Hub(noPorts, _ => null!)),
            new MiniHubCoolingProvider(new MiniHubHub(noPorts, _ => null!)),
            new PluginProviderRegistry());

        await composite.CalibrateAsync(
            Array.Empty<string>(), new Progress<FanCalibrationProgress>(), CancellationToken.None);

        Assert.Single(motherboard.Calls);
        Assert.Empty(motherboard.Calls[0]);
    }

    [Fact]
    public void ReadTemperature_passes_a_blocked_ram_read_through()
    {
        var noPorts = new NoPorts();
        IFanControlProvider composite = new CompositeFanControlProvider(
            new BlockedRam(),
            new Np50CoolingProvider(new Np50Hub(noPorts, _ => null!)),
            new MiniHubCoolingProvider(new MiniHubHub(noPorts, _ => null!)),
            new PluginProviderRegistry());

        Assert.Null(composite.ReadTemperature("/memory/dimm/0/temperature/0", out var blocked));
        Assert.True(blocked);
        composite.ReadTemperature("np50:temp", out blocked);
        Assert.False(blocked);
    }

    // Regression guard: Extras() must iterate _extras (the platform sources), NOT
    // itself. A self-call recursed infinitely and stack-overflowed the live app on
    // the first GetFanChannels - invisible to other tests because they never build
    // and enumerate the real composite.
    [Fact]
    public void GetFanChannels_aggregates_all_sources_without_recursing()
    {
        var noPorts = new NoPorts();
        var np50 = new Np50CoolingProvider(new Np50Hub(noPorts, _ => null!));
        var miniHub = new MiniHubCoolingProvider(new MiniHubHub(noPorts, _ => null!));

        var registry = new PluginProviderRegistry();
        registry.Add(new RegisteredProvider("aaa", "plugin:aaa:", CapabilityGrant.FirstParty("aaa"),
            Fans: new FakeFans("plugin:aaa:fan0")));

        var composite = new CompositeFanControlProvider(
            new FakeFans("mb:fan0"), np50, miniHub, registry,
            new CompositeFanControlProvider.FanSource(
                id => id.StartsWith("ext:", StringComparison.Ordinal), new FakeFans("ext:fan0")));

        var ids = composite.GetFanChannels().Select(c => c.Id).ToList();

        Assert.Contains("mb:fan0", ids);          // motherboard
        Assert.Contains("ext:fan0", ids);         // platform extra (_extras)
        Assert.Contains("plugin:aaa:fan0", ids);  // registry plugin source
    }

    // A generic provider surfacing an AIO pump head by name (e.g. a Tryx pump
    // wired to a mobo header) is reclassified as a pump; a normal fan and a
    // channel a provider already typed are left alone.
    [Fact]
    public void GetFanChannels_infers_pump_kind_from_hardware_name()
    {
        var noPorts = new NoPorts();
        var np50 = new Np50CoolingProvider(new Np50Hub(noPorts, _ => null!));
        var miniHub = new MiniHubCoolingProvider(new MiniHubHub(noPorts, _ => null!));

        var motherboard = new NamedFans(
            new FanChannel { Id = "mb:fan0", Name = "CPU Fan" },
            new FanChannel { Id = "mb:fan1", Name = "AIO Pump" },
            new FanChannel { Id = "mb:fan2", Name = "water pump 2" });

        var composite = new CompositeFanControlProvider(
            motherboard, np50, miniHub, new PluginProviderRegistry());

        var channels = composite.GetFanChannels().ToDictionary(c => c.Id);

        Assert.Equal(FanKinds.Fan, channels["mb:fan0"].Kind);
        Assert.Equal(FanKinds.Pump, channels["mb:fan1"].Kind);
        Assert.Equal(FanKinds.Pump, channels["mb:fan2"].Kind);
    }

    // A cooler that reads its pump over USB (Tryx) while CPU_FAN drives the pump: once the
    // header has tracked the reported speed it is labeled, and the name inference makes it a pump.
    [Fact]
    public void GetFanChannels_labels_the_header_a_coolers_pump_runs_on()
    {
        var noPorts = new NoPorts();
        var cpu = new FanChannel { Id = "mb:fan0", Name = "CPU Fan" };
        var tach = new PumpTachFans();
        var composite = new CompositeFanControlProvider(
            new NamedFans(cpu, new FanChannel { Id = "mb:fan1", Name = "System Fan #1", Rpm = 900 }),
            new Np50CoolingProvider(new Np50Hub(noPorts, _ => null!)),
            new MiniHubCoolingProvider(new MiniHubHub(noPorts, _ => null!)),
            new PluginProviderRegistry(),
            new CompositeFanControlProvider.FanSource(id => id.StartsWith("cooler:", StringComparison.Ordinal), tach));

        IReadOnlyList<FanChannel> channels = Array.Empty<FanChannel>();
        foreach (var rpm in new[] { 2910, 2880, 2850 })
        {
            cpu.Rpm = rpm;
            tach.PumpRpm = rpm;
            channels = composite.GetFanChannels();
        }

        var header = Assert.Single(channels, c => c.Id == "mb:fan0");
        Assert.Equal("CPU Fan / Pump", header.Name);
        Assert.Equal(FanKinds.Pump, header.Kind);
        Assert.Equal(FanKinds.Fan, Assert.Single(channels, c => c.Id == "mb:fan1").Kind);
    }

    [Fact]
    public void ReleaseAll_AttemptsEveryProvider_EvenWhenOneThrows_AndRethrowsNothing()
    {
        var noPorts = new NoPorts();
        var extra = new CountingRelease();
        var composite = new CompositeFanControlProvider(
            new ThrowingRelease(),
            new Np50CoolingProvider(new Np50Hub(noPorts, _ => null!)),
            new MiniHubCoolingProvider(new MiniHubHub(noPorts, _ => null!)),
            new PluginProviderRegistry(),
            new CompositeFanControlProvider.FanSource(_ => false, extra));

        composite.ReleaseAll();

        Assert.Equal(1, extra.Releases);
    }

    private static CompositeFanControlProvider WithExtra(IFanControlProvider extra, TimeSpan? budget = null)
    {
        var noPorts = new NoPorts();
        return new CompositeFanControlProvider(
            new FakeFans("mb:fan0"),
            new Np50CoolingProvider(new Np50Hub(noPorts, _ => null!)),
            new MiniHubCoolingProvider(new MiniHubHub(noPorts, _ => null!)),
            new PluginProviderRegistry(),
            new CompositeFanControlProvider.FanSource(
                id => id.StartsWith("ext:", StringComparison.Ordinal), extra))
        { CallBudget = budget ?? TimeSpan.FromMilliseconds(100) };
    }

    [Fact]
    public void A_source_that_stops_answering_reads_as_disconnected_and_is_not_called_again_until_it_answers()
    {
        var extra = new WedgingFans();
        var composite = WithExtra(extra);
        extra.Wedge();

        var ids = composite.GetFanChannels().Select(c => c.Id).ToList();
        Assert.Equal(new[] { "mb:fan0" }, ids);
        Assert.Equal(1, extra.Reads);

        Assert.Equal(new[] { "mb:fan0" }, composite.GetFanChannels().Select(c => c.Id));
        Assert.Null(composite.ReadTemperature("ext:temp"));
        composite.DriveFanSpeed("ext:fan0", 70);
        Assert.Equal(1, extra.Reads);
        Assert.Empty(extra.Driven);

        extra.Unwedge();
        Assert.True(SpinWait.SpinUntil(() => composite.GetFanChannels().Any(c => c.Id == "ext:fan0"), 5000));
    }

    [Fact]
    public void Releases_skipped_while_a_source_is_stalled_run_before_it_reads_as_connected_again()
    {
        var extra = new WedgingFans();
        var composite = WithExtra(extra);
        extra.Wedge();
        composite.GetFanChannels();

        composite.ReleaseFan("ext:fan0");
        composite.ReleaseAll();
        Assert.Equal(0, extra.ReleaseAlls);

        extra.Unwedge();
        Assert.True(SpinWait.SpinUntil(() =>
        {
            composite.GetFanChannels();
            lock (extra.Log) return extra.Log.Count >= 3;
        }, 5000));

        Assert.Equal(1, extra.ReleaseAlls);
        lock (extra.Log) Assert.Equal(new[] { "read", "releaseAll", "read" }, extra.Log.Take(3));
    }

    [Fact]
    public void Releases_skipped_while_a_source_is_stalled_run_when_it_answers_without_another_call()
    {
        var extra = new WedgingFans();
        var composite = WithExtra(extra);
        extra.Wedge();
        composite.GetFanChannels();
        composite.ReleaseAll();

        extra.Unwedge();

        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref extra.ReleaseAlls) == 1, 5000));
    }

    [Fact]
    public void A_write_skipped_after_a_skipped_release_cancels_that_release()
    {
        var extra = new WedgingFans();
        var composite = WithExtra(extra);
        extra.Wedge();
        composite.GetFanChannels();
        composite.ReleaseFan("ext:fan0");
        composite.SetFanSpeed("ext:fan0", 60);

        extra.Unwedge();
        Assert.True(SpinWait.SpinUntil(() => composite.GetFanChannels().Any(c => c.Id == "ext:fan0"), 5000));

        lock (extra.Log) Assert.DoesNotContain("releaseFan", extra.Log);
    }

    [Fact]
    public void A_source_that_answers_within_budget_keeps_its_exceptions()
    {
        var extra = new WedgingFans { Throw = true };
        var composite = WithExtra(extra, TimeSpan.FromSeconds(30));

        Assert.Throws<InvalidOperationException>(() => composite.GetFanChannels());
    }

    /// <summary>An extra source whose reads block while wedged, like a WinUSB transfer to a hung device.</summary>
    private sealed class WedgingFans : IFanControlProvider
    {
        private readonly ManualResetEventSlim _open = new(true);
        public int Reads;
        public int ReleaseAlls;
        public bool Throw;
        public readonly List<int> Driven = new();
        public readonly List<string> Log = new();
        public void Wedge() => _open.Reset();
        public void Unwedge() => _open.Set();
        public IReadOnlyList<FanChannel> GetFanChannels()
        {
            Interlocked.Increment(ref Reads);
            _open.Wait();
            lock (Log) Log.Add("read");
            if (Throw) throw new InvalidOperationException("device error");
            return new[] { new FanChannel { Id = "ext:fan0", Name = "ext" } };
        }
        public IReadOnlyList<TemperatureSource> GetTemperatureSources() => Array.Empty<TemperatureSource>();
        public float? ReadTemperature(string sensorId) => 40f;
        public int SetFanSpeed(string channelId, int dutyPercent) => dutyPercent;
        public void DriveFanSpeed(string channelId, int dutyPercent) { lock (Driven) Driven.Add(dutyPercent); }
        public void ReleaseFan(string channelId) { lock (Log) Log.Add("releaseFan"); }
        public void ReleaseAll()
        {
            Interlocked.Increment(ref ReleaseAlls);
            lock (Log) Log.Add("releaseAll");
        }
        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());
    }

    private class CountingRelease : IFanControlProvider
    {
        public int Releases;
        public IReadOnlyList<FanChannel> GetFanChannels() => Array.Empty<FanChannel>();
        public IReadOnlyList<TemperatureSource> GetTemperatureSources() => Array.Empty<TemperatureSource>();
        public float? ReadTemperature(string sensorId) => null;
        public int SetFanSpeed(string channelId, int dutyPercent) => dutyPercent;
        public void DriveFanSpeed(string channelId, int dutyPercent) { }
        public void ReleaseFan(string channelId) { }
        public virtual void ReleaseAll() => Releases++;
        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());
    }

    private sealed class ThrowingRelease : CountingRelease
    {
        public override void ReleaseAll() => throw new InvalidOperationException("provider failed");
    }

    private sealed class NoPorts : INp50PortDiscovery
    {
        public IReadOnlyList<Np50PortInfo> Discover() => Array.Empty<Np50PortInfo>();
    }

    private sealed class NamedFans : IFanControlProvider
    {
        private readonly FanChannel[] _channels;
        public NamedFans(params FanChannel[] channels) => _channels = channels;
        public IReadOnlyList<FanChannel> GetFanChannels() => _channels;
        public IReadOnlyList<TemperatureSource> GetTemperatureSources() => Array.Empty<TemperatureSource>();
        public float? ReadTemperature(string sensorId) => null;
        public int SetFanSpeed(string channelId, int dutyPercent) => dutyPercent;
        public void DriveFanSpeed(string channelId, int dutyPercent) { }
        public void ReleaseFan(string channelId) { }
        public void ReleaseAll() { }
        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());
    }

    /// <summary>A cooler with no channels of its own that reports its pump's speed.</summary>
    private sealed class PumpTachFans : IFanControlProvider, IPumpTachSource
    {
        public int? PumpRpm { get; set; }
        public IReadOnlyList<FanChannel> GetFanChannels() => Array.Empty<FanChannel>();
        public IReadOnlyList<TemperatureSource> GetTemperatureSources() => Array.Empty<TemperatureSource>();
        public float? ReadTemperature(string sensorId) => null;
        public int SetFanSpeed(string channelId, int dutyPercent) => dutyPercent;
        public void DriveFanSpeed(string channelId, int dutyPercent) { }
        public void ReleaseFan(string channelId) { }
        public void ReleaseAll() { }
        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());
    }

    [Fact]
    public void Device_cooling_channels_split_pumps_and_fans_and_leave_out_fans_the_platform_lists()
    {
        var noPorts = new NoPorts();
        var store = new MemoryStore();
        store.Load().Cooling.FanNames["ext:a:fan0"] = "Front intake";
        var composite = new CompositeFanControlProvider(
            new DeviceFans(new FanChannel { Id = "mb:fan0", Name = "Fan #1", DeviceId = "should-not-be-read" }),
            new Np50CoolingProvider(new Np50Hub(noPorts, _ => null!)),
            new MiniHubCoolingProvider(new MiniHubHub(noPorts, _ => null!)),
            new PluginProviderRegistry(),
            store,
            new CompositeFanControlProvider.FanSource(id => id.StartsWith("ext:", StringComparison.Ordinal), new DeviceFans(
                new FanChannel { Id = "ext:a:fan0", Name = "Fan 1", DeviceId = "ext:a" },
                new FanChannel { Id = "ext:a:pumpfan", Name = "AIO Pump", DeviceId = "ext:a" },
                new FanChannel { Id = "ext:gpu:0", Name = "GPU fan", DeviceId = "ext:gpu", IsGpu = true },
                new FanChannel { Id = "ext:nodev", Name = "Fan 9" })),
            new CompositeFanControlProvider.FanSource(id => id.StartsWith("listed:", StringComparison.Ordinal), new ListedFans(
                new FanChannel { Id = "listed:fan", Name = "Kraken Fans", DeviceId = "listed" },
                new FanChannel { Id = "listed:pump", Name = "Kraken Pump", Kind = FanKinds.Pump, DeviceId = "listed" })));

        var channels = composite.GetDeviceCoolingChannels();

        // A pump named only by its hardware name is still inferred, as GetDevicePumpChannels always did.
        Assert.Equal(new[] { "ext:a:pumpfan", "listed:pump" }, channels.Pumps.Select(c => c.Id));
        Assert.Equal(new[] { "ext:a:fan0" }, channels.Fans.Select(c => c.Id));
        Assert.Equal("Front intake", channels.FanNames!["ext:a:fan0"]);
        Assert.Equal(channels.Pumps.Select(c => c.Id), composite.GetDevicePumpChannels().Select(c => c.Id));
    }

    private class DeviceFans : IFanControlProvider
    {
        private readonly FanChannel[] _channels;
        public DeviceFans(params FanChannel[] channels) => _channels = channels;
        public IReadOnlyList<FanChannel> GetFanChannels() => _channels;
        public IReadOnlyList<TemperatureSource> GetTemperatureSources() => Array.Empty<TemperatureSource>();
        public float? ReadTemperature(string sensorId) => null;
        public int SetFanSpeed(string channelId, int dutyPercent) => dutyPercent;
        public void DriveFanSpeed(string channelId, int dutyPercent) { }
        public void ReleaseFan(string channelId) { }
        public void ReleaseAll() { }
        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());
    }

    private sealed class ListedFans : DeviceFans, IFanSensorOmissions
    {
        public ListedFans(params FanChannel[] channels) : base(channels) { }
        public bool OmitsFanSensor(FanChannel channel) => true;
    }

    [Fact]
    public void Device_cooling_channels_hand_out_a_copy_of_the_renames()
    {
        var noPorts = new NoPorts();
        var store = new MemoryStore();
        var live = store.Load().Cooling.FanNames;
        live["ext:a:fan0"] = "Front intake";
        var composite = new CompositeFanControlProvider(
            new DeviceFans(),
            new Np50CoolingProvider(new Np50Hub(noPorts, _ => null!)),
            new MiniHubCoolingProvider(new MiniHubHub(noPorts, _ => null!)),
            new PluginProviderRegistry(),
            store,
            new CompositeFanControlProvider.FanSource(id => id.StartsWith("ext:", StringComparison.Ordinal), new DeviceFans(
                new FanChannel { Id = "ext:a:fan0", Name = "Fan 1", DeviceId = "ext:a" })));

        var names = composite.GetDeviceCoolingChannels().FanNames!;
        // A rename route edits the live map while a monitoring tick reads the one it was handed.
        live["ext:a:fan0"] = "Rear exhaust";
        live["ext:a"] = "Top chain";

        Assert.NotSame(live, names);
        Assert.Equal("Front intake", names["ext:a:fan0"]);
        Assert.False(names.ContainsKey("ext:a"));
    }

    private sealed class MemoryStore : IConfigStore
    {
        private readonly NexusSettings _settings = new();
        public string SettingsPath => ":memory:";
        public NexusSettings Load() => _settings;
        public void Update(Action<NexusSettings> mutator) { mutator(_settings); OnChanged?.Invoke(); }
        public void Reload() { }
        public void FlushNow() { }
        public event Action? OnChanged;
    }

    private sealed class FakeFans : IFanControlProvider
    {
        private readonly string _id;
        public FakeFans(string id) => _id = id;
        public IReadOnlyList<FanChannel> GetFanChannels() => new[] { new FanChannel { Id = _id, Name = _id } };
        public IReadOnlyList<TemperatureSource> GetTemperatureSources() => Array.Empty<TemperatureSource>();
        public float? ReadTemperature(string sensorId) => null;
        public int SetFanSpeed(string channelId, int dutyPercent) => dutyPercent;
        public void DriveFanSpeed(string channelId, int dutyPercent) { }
        public void ReleaseFan(string channelId) { }
        public void ReleaseAll() { }
        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());
    }

    /// <summary>A motherboard side whose RAM reads are refused.</summary>
    private sealed class BlockedRam : IFanControlProvider
    {
        public IReadOnlyList<FanChannel> GetFanChannels() => Array.Empty<FanChannel>();
        public IReadOnlyList<TemperatureSource> GetTemperatureSources() => Array.Empty<TemperatureSource>();
        public float? ReadTemperature(string sensorId) => null;
        public float? ReadTemperature(string sensorId, out bool ramReadsBlocked)
        {
            ramReadsBlocked = true;
            return null;
        }
        public int SetFanSpeed(string channelId, int dutyPercent) => dutyPercent;
        public void DriveFanSpeed(string channelId, int dutyPercent) { }
        public void ReleaseFan(string channelId) { }
        public void ReleaseAll() { }
        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());
    }

    /// <summary>Records what the motherboard side was asked to calibrate.</summary>
    private sealed class RecordingFans : IFanControlProvider
    {
        public List<IReadOnlyList<string>> Calls { get; } = new();
        public IReadOnlyList<FanChannel> GetFanChannels() => Array.Empty<FanChannel>();
        public IReadOnlyList<TemperatureSource> GetTemperatureSources() => Array.Empty<TemperatureSource>();
        public float? ReadTemperature(string sensorId) => null;
        public int SetFanSpeed(string channelId, int dutyPercent) => dutyPercent;
        public void DriveFanSpeed(string channelId, int dutyPercent) { }
        public void ReleaseFan(string channelId) { }
        public void ReleaseAll() { }
        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct)
        {
            Calls.Add(fanIds);
            return Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());
        }
    }
}
