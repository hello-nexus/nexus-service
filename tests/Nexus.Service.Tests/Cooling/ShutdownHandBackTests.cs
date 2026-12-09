using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Cooling;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Peripherals.Hyte.MiniHub;
using Nexus.Service.Peripherals.Hyte.Np50;
using Nexus.Service.Plugins;
using Xunit;

namespace Nexus.Service.Tests.Cooling;

public class ShutdownHandBackTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_budget_leaves_the_daemon_stop_a_graceful_deadline_even_with_realistic_overhead(bool osShutdown)
    {
        var cap = osShutdown ? HostShutdown.OsShutdownTeardownBudget : HostShutdown.FastTeardownBudget;
        var budget = ShutdownHandBack.FastTeardownBudget(osShutdown);
        var overhead = TimeSpan.FromMilliseconds(50);

        Assert.True(budget >= TimeSpan.Zero);
        Assert.True(budget < cap);
        // The hand-back may overrun its budget by scheduling and logging slack; the daemon is still not killed.
        Assert.NotNull(DaemonStopBudget.Deadline(cap, budget + overhead, RgbBridge.DaemonExitDeadline));
        var formula = cap - (RgbBridge.DaemonExitDeadline + DaemonStopBudget.KillTail + TimeSpan.FromMilliseconds(100));
        if (budget == formula)
        {
            // Where the cap has room, the daemon keeps its whole deadline.
            Assert.Equal(RgbBridge.DaemonExitDeadline, DaemonStopBudget.Deadline(cap, budget + overhead, RgbBridge.DaemonExitDeadline));
        }
    }

    [Fact]
    public void Every_source_is_handed_back_and_each_gets_what_is_left_of_the_shared_budget()
    {
        var motherboard = new Source();
        var first = new Source();
        var second = new Source();
        var composite = Build(motherboard, first, second);

        composite.HandBackForShutdown(TimeSpan.FromSeconds(5));

        Assert.Equal(1, motherboard.HandBacks);
        Assert.Equal(1, first.HandBacks);
        Assert.Equal(1, second.HandBacks);
        // What is left of the shared budget when the source starts.
        Assert.InRange(first.Budget, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Sources_hand_back_in_parallel_not_one_after_another()
    {
        // Each source waits for the other to have started; run one after another, neither could finish.
        using var both = new Barrier(3);
        var motherboard = new Source { OnHandBack = () => Assert.True(both.SignalAndWait(TimeSpan.FromSeconds(5))) };
        var first = new Source { OnHandBack = () => Assert.True(both.SignalAndWait(TimeSpan.FromSeconds(5))) };
        var second = new Source { OnHandBack = () => Assert.True(both.SignalAndWait(TimeSpan.FromSeconds(5))) };
        var composite = Build(motherboard, first, second);

        composite.HandBackForShutdown(TimeSpan.FromSeconds(10));

        Assert.Equal(1, motherboard.Completed);
        Assert.Equal(1, first.Completed);
        Assert.Equal(1, second.Completed);
    }

    [Fact]
    public void A_stalled_source_cannot_starve_the_others_and_the_call_returns_at_the_deadline()
    {
        using var release = new ManualResetEventSlim(false);
        var motherboard = new Source { OnHandBack = () => release.Wait(TimeSpan.FromSeconds(30)) };
        var healthy = new Source();
        var composite = Build(motherboard, healthy, new Source());

        var watch = Stopwatch.StartNew();
        composite.HandBackForShutdown(TimeSpan.FromMilliseconds(300));
        watch.Stop();

        Assert.Equal(1, healthy.Completed);
        Assert.Equal(0, motherboard.Completed);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"waited {watch.Elapsed}");
        release.Set();
    }

    [Fact]
    public void A_source_that_throws_does_not_stop_the_rest()
    {
        var motherboard = new Source { Throw = true };
        var healthy = new Source();
        var composite = Build(motherboard, healthy);

        composite.HandBackForShutdown(TimeSpan.FromSeconds(5));

        Assert.Equal(1, healthy.Completed);
    }

    [Fact]
    public void A_source_that_does_not_override_falls_back_to_the_keep_driven_ports_release()
    {
        var plain = new PlainSource();
        IFanControlProvider provider = plain;

        provider.HandBackForShutdown(TimeSpan.FromSeconds(1));

        Assert.Equal(1, plain.KeepingPortsReleases);
    }

    [Fact]
    public void A_source_that_is_overrunning_is_skipped_and_the_others_still_hand_back()
    {
        using var open = new ManualResetEventSlim(false);
        var stuck = new Wedgeable { Open = open };
        var healthy = new Source();
        var composite = Build(new Source(), stuck, healthy);
        composite.CallBudget = TimeSpan.FromMilliseconds(50);
        composite.GetFanChannels();

        composite.HandBackForShutdown(TimeSpan.FromSeconds(2));

        Assert.Equal(0, stuck.HandBacks);
        Assert.Equal(1, healthy.Completed);
        open.Set();
    }

    [Fact]
    public async Task A_source_replaying_its_missed_releases_is_handed_back_after_the_replay_ends()
    {
        using var open = new ManualResetEventSlim(false);
        using var replayHeld = new ManualResetEventSlim(false);
        using var replayEntered = new ManualResetEventSlim(false);
        var recovering = new Wedgeable { Open = open, ReplayHeld = replayHeld, ReplayEntered = replayEntered };
        var composite = Build(new Source(), recovering);
        composite.CallBudget = TimeSpan.FromMilliseconds(50);
        composite.GetFanChannels();
        composite.ReleaseAll();
        open.Set();
        Assert.True(replayEntered.Wait(TimeSpan.FromSeconds(5)));

        using var waiting = new ManualResetEventSlim(false);
        composite.WaitingHook = _ => waiting.Set();
        var handBack = Task.Run(() => composite.HandBackForShutdown(TimeSpan.FromSeconds(5)));
        Assert.True(waiting.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, recovering.HandBacks);
        replayHeld.Set();
        await handBack.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, recovering.HandBacks);
        Assert.True(recovering.ReplayDoneAtHandBack);
    }

    [Fact]
    public void A_source_still_replaying_at_the_deadline_is_skipped_not_overwritten()
    {
        using var open = new ManualResetEventSlim(false);
        using var replayHeld = new ManualResetEventSlim(false);
        using var replayEntered = new ManualResetEventSlim(false);
        var recovering = new Wedgeable { Open = open, ReplayHeld = replayHeld, ReplayEntered = replayEntered };
        var composite = Build(new Source(), recovering);
        composite.CallBudget = TimeSpan.FromMilliseconds(50);
        composite.GetFanChannels();
        composite.ReleaseAll();
        open.Set();
        Assert.True(replayEntered.Wait(TimeSpan.FromSeconds(5)));

        composite.HandBackForShutdown(TimeSpan.FromMilliseconds(200));

        Assert.Equal(0, recovering.HandBacks);
        replayHeld.Set();
    }

    [Fact]
    public void A_source_skipped_at_stop_that_recovers_is_handed_back_late_and_its_replay_dropped()
    {
        using var open = new ManualResetEventSlim(false);
        var stalled = new Wedgeable { Open = open };
        var composite = Build(new Source(), stalled);
        composite.CallBudget = TimeSpan.FromMilliseconds(50);
        composite.GetFanChannels();
        composite.ReleaseAll();
        composite.HandBackForShutdown(TimeSpan.FromSeconds(2));

        open.Set();
        // The source reads again only once its recovery, replay included, has finished.
        Assert.True(SpinWait.SpinUntil(() => composite.GetFanChannels().Count > 0, TimeSpan.FromSeconds(5)));

        Assert.Equal(0, stalled.ReleaseAlls);
        Assert.Equal(1, stalled.HandBacks);
    }

    [Fact]
    public async Task A_source_skipped_for_a_write_in_flight_is_handed_back_late_when_the_write_lands()
    {
        using var entered = new ManualResetEventSlim(false);
        using var proceed = new ManualResetEventSlim(false);
        var log = new List<string>();
        var motherboard = new Slow { Entered = entered, Proceed = proceed, Log = log };
        var composite = Build(motherboard);
        var drive = Task.Run(() => composite.DriveFanSpeed("mb:fan0", 30));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

        // The deadline passes with the write still blocked: the motherboard is skipped, and the skip is observed before the write lands.
        using var skipped = new ManualResetEventSlim(false);
        composite.SkippedHook = _ => skipped.Set();
        composite.HandBackForShutdown(TimeSpan.FromMilliseconds(100));
        Assert.True(skipped.Wait(TimeSpan.FromSeconds(5)));
        lock (log) Assert.DoesNotContain("handBack", log);
        proceed.Set();
        await drive.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(SpinWait.SpinUntil(() => { lock (log) return log.Contains("handBack"); }, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task A_resume_retake_and_a_calibration_are_refused_after_the_hand_back()
    {
        var motherboard = new Counting();
        var extra = new Counting();
        var composite = Build(motherboard, extra);
        composite.HandBackForShutdown(TimeSpan.FromSeconds(2));

        composite.RetakeControlAfterResume();
        var calibrated = await composite.CalibrateAsync(Array.Empty<string>(), new Progress<FanCalibrationProgress>(), CancellationToken.None);

        Assert.Empty(calibrated);
        Assert.Equal(0, extra.Calls);
        Assert.Equal(0, motherboard.Calls);
        Assert.Equal(0, motherboard.Calibrations);
    }

    [Fact]
    public async Task A_wedged_source_does_not_use_up_the_budget_of_the_others()
    {
        using var entered = new ManualResetEventSlim(false);
        using var proceed = new ManualResetEventSlim(false);
        var motherboard = new Slow { Entered = entered, Proceed = proceed, Log = new List<string>() };
        var healthy = new Source();
        var composite = Build(motherboard, healthy);
        var drive = Task.Run(() => composite.DriveFanSpeed("mb:fan0", 30));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

        composite.HandBackForShutdown(TimeSpan.FromSeconds(2));

        Assert.Equal(1, healthy.Completed);
        Assert.True(healthy.Budget > TimeSpan.FromSeconds(1), $"budget {healthy.Budget}");
        proceed.Set();
        await drive.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_drive_still_in_flight_lands_before_the_hand_back_starts()
    {
        using var entered = new ManualResetEventSlim(false);
        using var proceed = new ManualResetEventSlim(false);
        var log = new List<string>();
        var motherboard = new Slow { Entered = entered, Proceed = proceed, Log = log };
        var composite = Build(motherboard);
        var drive = Task.Run(() => composite.DriveFanSpeed("mb:fan0", 30));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

        using var waiting = new ManualResetEventSlim(false);
        composite.WaitingHook = _ => waiting.Set();
        var handBack = Task.Run(() => composite.HandBackForShutdown(TimeSpan.FromSeconds(5)));
        // The hand-back thread reports that it is parked on the in-flight drive; only then is the drive let go.
        Assert.True(waiting.Wait(TimeSpan.FromSeconds(5)));
        proceed.Set();
        await drive.WaitAsync(TimeSpan.FromSeconds(10));
        await handBack.WaitAsync(TimeSpan.FromSeconds(10));

        lock (log) Assert.Equal(new[] { "drive", "handBack" }, log);
    }

    [Fact]
    public void Drive_and_release_calls_after_the_hand_back_never_reach_a_source()
    {
        var motherboard = new Source();
        var extra = new Counting();
        var composite = Build(motherboard, extra);
        composite.HandBackForShutdown(TimeSpan.FromSeconds(2));

        composite.DriveFanSpeed("ext0:fan", 20);
        composite.SetFanSpeed("ext0:fan", 20);
        composite.ReleaseFan("ext0:fan");
        composite.ReleaseAll();
        composite.ReleaseAllKeepingDrivenPorts();
        composite.DriveFansToFull(new[] { "ext0:fan" });

        Assert.Equal(0, extra.Calls);
    }

    private static CompositeFanControlProvider Build(IFanControlProvider motherboard, params IFanControlProvider[] extras)
    {
        var noPorts = new NoPorts();
        var sources = new List<CompositeFanControlProvider.FanSource>();
        for (var i = 0; i < extras.Length; i++)
        {
            var prefix = $"ext{i}:";
            sources.Add(new CompositeFanControlProvider.FanSource(id => id.StartsWith(prefix, StringComparison.Ordinal), extras[i]));
        }
        return new CompositeFanControlProvider(
            motherboard,
            new Np50CoolingProvider(new Np50Hub(noPorts, _ => null!)),
            new MiniHubCoolingProvider(new MiniHubHub(noPorts, _ => null!)),
            new PluginProviderRegistry(),
            sources.ToArray());
    }

    private sealed class Wedgeable : IFanControlProvider
    {
        public ManualResetEventSlim? Open;
        public ManualResetEventSlim? ReplayHeld;
        public ManualResetEventSlim? ReplayEntered;
        public int HandBacks;
        public bool ReplayDoneAtHandBack;
        public int ReleaseAlls;
        public TimeSpan LastBudget;
        private volatile bool _replayDone;
        private int _released;
        public IReadOnlyList<FanChannel> GetFanChannels()
        {
            Open?.Wait(TimeSpan.FromSeconds(30));
            return new[] { new FanChannel { Id = "ext1:fan", Name = "ext" } };
        }
        public IReadOnlyList<TemperatureSource> GetTemperatureSources() => Array.Empty<TemperatureSource>();
        public float? ReadTemperature(string sensorId) => null;
        public int SetFanSpeed(string channelId, int dutyPercent) => dutyPercent;
        public void DriveFanSpeed(string channelId, int dutyPercent) { }
        public void ReleaseFan(string channelId) { }
        public void ReleaseAll()
        {
            Interlocked.Increment(ref ReleaseAlls);
            if (Interlocked.Increment(ref _released) > 0)
            {
                ReplayEntered?.Set();
                ReplayHeld?.Wait(TimeSpan.FromSeconds(30));
                _replayDone = true;
            }
        }
        public void HandBackForShutdown(TimeSpan budget)
        {
            ReplayDoneAtHandBack = _replayDone;
            LastBudget = budget;
            Interlocked.Increment(ref HandBacks);
        }
        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());
    }

    private sealed class Slow : IFanControlProvider
    {
        public ManualResetEventSlim? Entered;
        public ManualResetEventSlim? Proceed;
        public List<string> Log = new();
        public IReadOnlyList<FanChannel> GetFanChannels() => Array.Empty<FanChannel>();
        public IReadOnlyList<TemperatureSource> GetTemperatureSources() => Array.Empty<TemperatureSource>();
        public float? ReadTemperature(string sensorId) => null;
        public int SetFanSpeed(string channelId, int dutyPercent) => dutyPercent;
        public void DriveFanSpeed(string channelId, int dutyPercent)
        {
            Entered?.Set();
            Proceed?.Wait(TimeSpan.FromSeconds(30));
            lock (Log) Log.Add("drive");
        }
        public void ReleaseFan(string channelId) { }
        public void ReleaseAll() { }
        public void HandBackForShutdown(TimeSpan budget) { lock (Log) Log.Add("handBack"); }
        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());
    }

    private sealed class Counting : IFanControlProvider
    {
        public int Calls;
        public int Calibrations;
        public IReadOnlyList<FanChannel> GetFanChannels() => Array.Empty<FanChannel>();
        public IReadOnlyList<TemperatureSource> GetTemperatureSources() => Array.Empty<TemperatureSource>();
        public float? ReadTemperature(string sensorId) => null;
        public int SetFanSpeed(string channelId, int dutyPercent) { Calls++; return dutyPercent; }
        public void DriveFanSpeed(string channelId, int dutyPercent) => Calls++;
        public void ReleaseFan(string channelId) => Calls++;
        public void ReleaseAll() => Calls++;
        public void ReleaseAllKeepingDrivenPorts() => Calls++;
        public void HandBackForShutdown(TimeSpan budget) { }
        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct)
        {
            Calibrations++;
            return Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());
        }
        public void DriveFansToFull(IReadOnlyList<string> channelIds) => Calls++;
        public void RetakeControlAfterResume() => Calls++;
    }

    private sealed class NoPorts : INp50PortDiscovery
    {
        public IReadOnlyList<Np50PortInfo> Discover() => Array.Empty<Np50PortInfo>();
    }

    private class PlainSource : IFanControlProvider
    {
        public int KeepingPortsReleases;
        public IReadOnlyList<FanChannel> GetFanChannels() => Array.Empty<FanChannel>();
        public IReadOnlyList<TemperatureSource> GetTemperatureSources() => Array.Empty<TemperatureSource>();
        public float? ReadTemperature(string sensorId) => null;
        public int SetFanSpeed(string channelId, int dutyPercent) => dutyPercent;
        public void DriveFanSpeed(string channelId, int dutyPercent) { }
        public void ReleaseFan(string channelId) { }
        public void ReleaseAll() { }
        public void ReleaseAllKeepingDrivenPorts() => KeepingPortsReleases++;
        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());
    }

    private sealed class Source : PlainSource, IFanControlProvider
    {
        public int HandBacks;
        public int Completed;
        public TimeSpan Budget;
        public bool Throw;
        public Action? OnHandBack;

        public void HandBackForShutdown(TimeSpan budget)
        {
            Interlocked.Increment(ref HandBacks);
            Budget = budget;
            if (Throw) throw new InvalidOperationException("device error");
            OnHandBack?.Invoke();
            Interlocked.Increment(ref Completed);
        }
    }
}
