using System;
using System.Collections.Generic;
using System.Threading;
using Nexus.Service.Persistence;
using Nexus.Service.Sensors;
using Xunit;

namespace Nexus.Service.Tests;

public class SpdReadPolicyTests
{
    private int _firstPass;

    // Past the cap the sequence stops waiting for the first pass, so a starved thread pool may not have run it yet.
    private void AssertFirstPassRan(int expected)
    {
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref _firstPass) >= expected, TimeSpan.FromSeconds(5)));
        Assert.Equal(expected, Volatile.Read(ref _firstPass));
    }

    [Fact]
    public void ReadRamTemperatures_DefaultsFalse() => Assert.False(new NexusSettings().ReadRamTemperatures);

    [Fact]
    public void ReadRamTemperatures_PreferencesDefaultsFalse() => Assert.False(new Preferences().ReadRamTemperatures);

    [Fact]
    public void ReadRamTemperatures_MissingFromRawJson_DeserializesFalse()
    {
        var parsed = System.Text.Json.JsonSerializer.Deserialize(
            "{\"startupDelaySeconds\":7}", Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings);
        Assert.NotNull(parsed);
        Assert.False(parsed!.ReadRamTemperatures);
        Assert.Equal(7, parsed.StartupDelaySeconds);
    }

    [Fact]
    public void ReadRamTemperatures_RoundTripsAsCamelCase()
    {
        var jsonFalse = System.Text.Json.JsonSerializer.Serialize(
            new NexusSettings { ReadRamTemperatures = false }, Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings);
        Assert.Matches("\"readRamTemperatures\":\\s*false", jsonFalse);
        var jsonTrue = System.Text.Json.JsonSerializer.Serialize(
            new NexusSettings { ReadRamTemperatures = true }, Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings);
        Assert.Matches("\"readRamTemperatures\":\\s*true", jsonTrue);
        var back = System.Text.Json.JsonSerializer.Deserialize(jsonTrue, Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings);
        Assert.True(back!.ReadRamTemperatures);
    }

    [Fact]
    public void ReadRamTemperatures_PatchRoundTripsThroughWireContext()
    {
        var patch = System.Text.Json.JsonSerializer.Deserialize(
            "{\"readRamTemperatures\":true}", Nexus.Service.Serialization.AppJsonContext.Default.PreferencesPatch);
        Assert.True(patch!.ReadRamTemperatures);
        var json = System.Text.Json.JsonSerializer.Serialize(
            new Preferences { ReadRamTemperatures = false }, Nexus.Service.Serialization.AppJsonContext.Default.Preferences);
        Assert.Matches("\"readRamTemperatures\":\\s*false", json);
    }

    [Fact]
    public void PowerMonitorsEnabled_DefaultsTrue() => Assert.True(new NexusSettings().PowerMonitorsEnabled);

    [Fact]
    public void PowerMonitorsEnabled_MissingFromOldSettingsFile_IsTrue()
    {
        var parsed = System.Text.Json.JsonSerializer.Deserialize(
            "{\"startupDelaySeconds\":7}", Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings);
        Assert.True(parsed!.PowerMonitorsEnabled);
    }

    [Fact]
    public void PowerMonitorsEnabled_RoundTripsAsCamelCase()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(
            new NexusSettings { PowerMonitorsEnabled = false }, Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings);
        Assert.Matches("\"powerMonitorsEnabled\":\\s*false", json);
        var back = System.Text.Json.JsonSerializer.Deserialize(json, Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings);
        Assert.False(back!.PowerMonitorsEnabled);
    }

    [Fact]
    public void PowerMonitorsEnabled_PatchRoundTripsThroughWireContext()
    {
        var patch = System.Text.Json.JsonSerializer.Deserialize(
            "{\"powerMonitorsEnabled\":false}", Nexus.Service.Serialization.AppJsonContext.Default.PreferencesPatch);
        Assert.False(patch!.PowerMonitorsEnabled);
        var json = System.Text.Json.JsonSerializer.Serialize(
            new Preferences { PowerMonitorsEnabled = false }, Nexus.Service.Serialization.AppJsonContext.Default.Preferences);
        Assert.Matches("\"powerMonitorsEnabled\":\\s*false", json);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void ReadingEnabled_RequiresBothGates(bool gate, bool setting, bool expected) =>
        Assert.Equal(expected, SpdReadPolicy.ReadingEnabled(gate, setting));

    [Theory]
    [InlineData(true, true, "setting are on")]
    [InlineData(true, false, "monitoring RAM temperature setting is off")]
    [InlineData(false, true, "memory device is off")]
    public void Decide_NamesTheReason(bool gate, bool setting, string fragment) =>
        Assert.Contains(fragment, SpdReadPolicy.Decide(gate, setting, currentlyActive: true).Reason);

    [Fact]
    public void Decide_LiveToggleOfSetting_FlipsAndThenSettles()
    {
        var off = SpdReadPolicy.Decide(gateEnabled: true, readRamTemperatures: false, currentlyActive: true);
        Assert.True(off.Changed);
        Assert.False(off.Wanted);

        Assert.False(SpdReadPolicy.Decide(true, false, currentlyActive: false).Changed);

        var on = SpdReadPolicy.Decide(true, true, currentlyActive: false);
        Assert.True(on.Changed);
        Assert.True(on.Wanted);
    }

    [Fact]
    public void Decide_GateToggleWhileSettingOff_ChangesNothing() =>
        Assert.False(SpdReadPolicy.Decide(gateEnabled: true, readRamTemperatures: false, currentlyActive: false).Changed);

    private sealed class FakeBus : ISpdBus
    {
        public Dictionary<(byte, byte), int> Regs = new();
        public List<string> Calls = new();
        public int ReadByte(byte address, byte register)
        {
            Calls.Add($"r{address:X2}.{register}");
            return Regs.TryGetValue((address, register), out var v) ? v : -1;
        }
        public bool ResetDdr5Page(byte address) { Calls.Add($"d5reset{address:X2}"); return true; }
        public void SelectDdr4Page0() => Calls.Add("spa0");
        public FakeBus Ddr5(byte a) { Regs[(a, 0)] = 0x51; Regs[(a, 1)] = 0x18; return this; }
        public FakeBus Ddr4(byte a) { Regs[(a, 0)] = 0x23; Regs[(a, 1)] = 0x10; return this; }
    }

    private static readonly byte[] Slots = { 0x50, 0x52 };

    [Fact]
    public void Reset_Ddr5_UsesMr11PathAndNeverSpa0()
    {
        var bus = new FakeBus().Ddr5(0x50).Ddr5(0x52);
        Assert.Equal(2, SpdPageReset.Run(new[] { bus }, Slots, () => false));
        Assert.Contains("d5reset50", bus.Calls);
        Assert.DoesNotContain("spa0", bus.Calls);
    }

    [Fact]
    public void Reset_Ddr4_IssuesOneSpa0PerBus()
    {
        var bus = new FakeBus().Ddr4(0x50).Ddr4(0x52);
        Assert.Equal(2, SpdPageReset.Run(new[] { bus }, Slots, () => false));
        Assert.Single(bus.Calls, c => c == "spa0");
        Assert.DoesNotContain(bus.Calls, c => c.StartsWith("d5reset"));
    }

    [Fact]
    public void Reset_FailedRead_SkipsAddressWithoutWriting()
    {
        var bus = new FakeBus();
        Assert.Equal(0, SpdPageReset.Run(new[] { bus }, Slots, () => false));
        Assert.DoesNotContain("spa0", bus.Calls);
        Assert.DoesNotContain(bus.Calls, c => c.StartsWith("d5reset"));
    }

    [Fact]
    public void Reset_OnlyTouchesGivenAddresses()
    {
        var bus = new FakeBus().Ddr5(0x50).Ddr5(0x51);
        SpdPageReset.Run(new[] { bus }, new byte[] { 0x50 }, () => false);
        Assert.DoesNotContain(bus.Calls, c => c.Contains("51"));
    }

    [Fact]
    public void Reset_NoAddresses_IsNoOp()
    {
        var bus = new FakeBus();
        Assert.Equal(0, SpdPageReset.Run(new[] { bus }, Array.Empty<byte>(), () => false));
        Assert.Empty(bus.Calls);
    }

    [Fact]
    public void Reset_DdrBusWithoutDdr4_GetsNoSpa0OnOtherBus()
    {
        var ddr5 = new FakeBus().Ddr5(0x50);
        var ddr4 = new FakeBus().Ddr4(0x50);
        SpdPageReset.Run(new[] { ddr5, ddr4 }, new byte[] { 0x50 }, () => false);
        Assert.DoesNotContain("spa0", ddr5.Calls);
        Assert.Contains("spa0", ddr4.Calls);
    }

    [Fact]
    public void Reset_PastDeadline_StopsIssuingTransactions()
    {
        var bus = new FakeBus().Ddr4(0x50).Ddr4(0x52);
        Assert.Equal(0, SpdPageReset.Run(new[] { bus }, Slots, () => true));
        Assert.Empty(bus.Calls);

        var reads = 0;
        var late = new FakeBus().Ddr4(0x50).Ddr4(0x52);
        SpdPageReset.Run(new[] { late }, Slots, () => ++reads > 2);
        Assert.DoesNotContain("spa0", late.Calls);
    }

    [Fact]
    public void ResetRunner_Inactive_IsNoOp()
    {
        var called = false;
        var count = SpdPageResetRunner.Run(false, _ => { called = true; return 3; }, TimeSpan.FromSeconds(1), _ => { });
        Assert.Equal(0, count);
        Assert.False(called);
    }

    [Fact]
    public void ResetRunner_Active_RunsAndLogsCount()
    {
        var lines = new List<string>();
        var count = SpdPageResetRunner.Run(true, _ => 4, TimeSpan.FromSeconds(5), lines.Add);
        Assert.Equal(4, count);
        Assert.Contains("4 DIMM", Assert.Single(lines));
    }

    [Fact]
    public void ResetRunner_Throwing_DoesNotThrow()
    {
        var lines = new List<string>();
        var count = SpdPageResetRunner.Run(true, _ => throw new InvalidOperationException("bus gone"), TimeSpan.FromSeconds(5), lines.Add);
        Assert.Equal(0, count);
        Assert.Contains("bus gone", Assert.Single(lines));
    }

    [Fact]
    public void ResetRunner_WedgedBus_ReturnsWithinBudgetAndExpiresProbe()
    {
        var release = new ManualResetEventSlim();
        Func<bool>? probe = null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var count = SpdPageResetRunner.Run(true, expired => { probe = expired; release.Wait(); return 1; }, TimeSpan.FromMilliseconds(100), _ => { });
        Assert.Equal(0, count);
        Assert.True(sw.ElapsedMilliseconds < 3000);
        Assert.True(probe!());
        release.Set();
    }

    [Fact]
    public void LhmDimmBackoff_GuardTimeoutMarksStaleImmediatelyAndTripsPauseAfterThreeWalks()
    {
        long now = 1_000;
        var backoff = new LhmDimmBackoff(() => now);

        // A timed-out read below the slow-stick threshold still marks Paused immediately so stale temps do not publish.
        backoff.BeginWalk();
        backoff.RecordStick(1_500, timedOut: true);
        Assert.Equal(LhmDimmBackoff.Outcome.None, backoff.EndWalk());
        Assert.True(backoff.Paused);

        backoff.BeginWalk();
        backoff.RecordStick(1_500, timedOut: true);
        Assert.Equal(LhmDimmBackoff.Outcome.None, backoff.EndWalk());
        Assert.True(backoff.Paused);

        // Consecutive timed-out walks trip the pause window.
        backoff.BeginWalk();
        backoff.RecordStick(1_500, timedOut: true);
        Assert.Equal(LhmDimmBackoff.Outcome.Paused, backoff.EndWalk());
        Assert.True(backoff.ShouldSkip);
        Assert.True(backoff.Paused);
    }

    [Fact]
    public async Task ShutdownSpdSequence_RunsResetStrictlyAfterBlankAndDaemonStop()
    {
        var order = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var releaseLights = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var daemonStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDaemon = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TimeSpan? seenBudget = null;

        var lightsOff = Task.Run(async () =>
        {
            await releaseLights.Task;
            order.Enqueue("lightsOff");
        });
        var fanRelease = Task.Run(async () =>
        {
            await releaseFan.Task;
            order.Enqueue("fanRelease");
        });

        var run = ShutdownSpdSequence.RunAsync(
            lightsOff,
            fanRelease,
            async () =>
            {
                daemonStarted.SetResult();
                await releaseDaemon.Task;
                order.Enqueue("stopDaemon");
                return true;
            },
            () => order.Enqueue("fenceWalks"),
            () => Interlocked.Increment(ref _firstPass),
            budget =>
            {
                seenBudget = budget;
                order.Enqueue("resetSpd");
            },
            () => TimeSpan.FromMilliseconds(300),
            teardownCap: TimeSpan.FromMilliseconds(4000),
            maxSpdBudget: TimeSpan.FromMilliseconds(1200));

        Assert.False(daemonStarted.Task.IsCompleted);
        releaseLights.SetResult();
        releaseFan.SetResult();
        await daemonStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        Assert.Null(seenBudget);

        releaseDaemon.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(5));

        var events = order.ToArray();
        Assert.Equal(new[] { "fanRelease", "lightsOff" }, events[..2].OrderBy(e => e, StringComparer.Ordinal));
        Assert.Equal("fenceWalks", events[2]);
        Assert.Equal("resetSpd", events[^1]);
        Assert.Equal("stopDaemon", events[^2]);
        Assert.Equal(TimeSpan.FromMilliseconds(1200), seenBudget);
        Assert.Equal(1, Volatile.Read(ref _firstPass));
    }

    [Fact]
    public async Task ShutdownSpdSequence_ClampsToRemainingBudgetAndSkipsResetOnDaemonError()
    {
        TimeSpan? seenBudget = null;
        await ShutdownSpdSequence.RunAsync(
            Task.CompletedTask,
            Task.CompletedTask,
            () => Task.FromResult(true),
            () => { },
            () => Interlocked.Increment(ref _firstPass),
            budget => seenBudget = budget,
            () => TimeSpan.FromMilliseconds(3700),
            teardownCap: TimeSpan.FromMilliseconds(4000),
            maxSpdBudget: TimeSpan.FromMilliseconds(1200));

        Assert.Equal(TimeSpan.FromMilliseconds(300), seenBudget);

        var calledAfterError = false;
        var fenced = false;
        await ShutdownSpdSequence.RunAsync(
            Task.FromException(new InvalidOperationException("fan hand-back failed")),
            Task.CompletedTask,
            () => throw new InvalidOperationException("daemon stuck"),
            () => fenced = true,
            () => Interlocked.Increment(ref _firstPass),
            _ => calledAfterError = true,
            () => TimeSpan.FromMilliseconds(300),
            teardownCap: TimeSpan.FromMilliseconds(4000),
            maxSpdBudget: TimeSpan.FromMilliseconds(1200));

        Assert.True(fenced);
        Assert.False(calledAfterError);
        // The first pass still ran although the hand-back faulted and the daemon stop threw.
        Assert.Equal(2, Volatile.Read(ref _firstPass));

        var calledWhenExpired = false;
        await ShutdownSpdSequence.RunAsync(
            Task.CompletedTask,
            Task.CompletedTask,
            () => Task.FromResult(true),
            () => { },
            () => Interlocked.Increment(ref _firstPass),
            _ => calledWhenExpired = true,
            () => TimeSpan.FromMilliseconds(4500),
            teardownCap: TimeSpan.FromMilliseconds(4000),
            maxSpdBudget: TimeSpan.FromMilliseconds(1200));

        Assert.False(calledWhenExpired);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task ShutdownSpdSequence_RunsTheFinalResetOnlyAfterAConfirmedDaemonExit(bool exitConfirmed, int finalResets)
    {
        var resets = 0;
        await ShutdownSpdSequence.RunAsync(
            Task.CompletedTask,
            Task.CompletedTask,
            () => Task.FromResult(exitConfirmed),
            () => { },
            () => Interlocked.Increment(ref _firstPass),
            _ => resets++,
            () => TimeSpan.FromMilliseconds(300),
            teardownCap: TimeSpan.FromMilliseconds(4000),
            maxSpdBudget: TimeSpan.FromMilliseconds(1200));

        Assert.Equal(finalResets, resets);
        Assert.Equal(1, Volatile.Read(ref _firstPass));
    }

    [Fact]
    public async Task ShutdownSpdSequence_HungDaemonStop_ReturnsAtTheCapWithoutResetting()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var resetCalled = false;
        var hung = new TaskCompletionSource<bool>();

        await ShutdownSpdSequence.RunAsync(
            Task.CompletedTask,
            Task.CompletedTask,
            () => hung.Task,
            () => { },
            () => Interlocked.Increment(ref _firstPass),
            _ => resetCalled = true,
            () => clock.Elapsed,
            teardownCap: TimeSpan.FromMilliseconds(300),
            maxSpdBudget: TimeSpan.FromMilliseconds(1200)).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.InRange(clock.Elapsed, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(2));
        Assert.False(resetCalled);
        AssertFirstPassRan(1);
    }

    [Fact]
    public async Task ShutdownSpdSequence_HungFanHandBack_ReturnsAtTheCapWithoutStoppingOrResetting()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var daemonStopped = false;
        var resetCalled = false;

        await ShutdownSpdSequence.RunAsync(
            Task.CompletedTask,
            new TaskCompletionSource().Task,
            () => { daemonStopped = true; return Task.FromResult(true); },
            () => { },
            () => Interlocked.Increment(ref _firstPass),
            _ => resetCalled = true,
            () => clock.Elapsed,
            teardownCap: TimeSpan.FromMilliseconds(300),
            maxSpdBudget: TimeSpan.FromMilliseconds(1200)).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.InRange(clock.Elapsed, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(2));
        Assert.False(daemonStopped);
        Assert.False(resetCalled);
        AssertFirstPassRan(1);
    }

    [Fact]
    public async Task ShutdownSpdSequence_HungFirstPass_StillRunsTheSecondPassAndReturnsAtTheCap()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var release = new ManualResetEventSlim();
        var secondPass = false;
        try
        {
            await ShutdownSpdSequence.RunAsync(
                Task.CompletedTask,
                Task.CompletedTask,
                () => Task.FromResult(true),
                () => { },
                () => release.Wait(TimeSpan.FromSeconds(10)),
                _ => secondPass = true,
                () => clock.Elapsed,
                teardownCap: TimeSpan.FromMilliseconds(300),
                maxSpdBudget: TimeSpan.FromMilliseconds(1200)).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.InRange(clock.Elapsed, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(2));
            Assert.True(secondPass);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public void DaemonStopBudget_ReservesSpdResetBudget()
    {
        var cap = TimeSpan.FromSeconds(4);
        var elapsed = TimeSpan.FromMilliseconds(500);
        var withoutReserve = Nexus.Service.Lighting.Rgb.DaemonStopBudget.Deadline(cap, elapsed, TimeSpan.FromSeconds(10));
        var withReserve = Nexus.Service.Lighting.Rgb.DaemonStopBudget.Deadline(
            cap,
            elapsed,
            TimeSpan.FromSeconds(10),
            reserve: Nexus.Service.Lighting.Rgb.DaemonStopBudget.SpdResetReserve);

        Assert.NotNull(withoutReserve);
        Assert.NotNull(withReserve);
        Assert.Equal(Nexus.Service.Lighting.Rgb.DaemonStopBudget.SpdResetReserve, withoutReserve!.Value - withReserve!.Value);
        // No reserve (RAM temperatures off) keeps today's deadline.
        Assert.Equal(withoutReserve, Nexus.Service.Lighting.Rgb.DaemonStopBudget.Deadline(cap, elapsed, TimeSpan.FromSeconds(10), reserve: null));
    }

    [Fact]
    public void SpdResetUnderLock_BusyLock_WritesNothing()
    {
        var resetRan = false;
        TimeSpan? waited = null;
        var logs = new List<string>();

        var count = SpdResetUnderLock.Run(
            () => { resetRan = true; return 2; },
            TimeSpan.FromMilliseconds(400),
            (Func<int> reset, out int result, TimeSpan timeout) => { waited = timeout; result = 0; return false; },
            logs.Add);

        Assert.Equal(0, count);
        Assert.False(resetRan);
        Assert.Equal(TimeSpan.FromMilliseconds(400), waited);
        Assert.Contains(logs, l => l.Contains("SMBus lock busy"));
    }

    [Fact]
    public void SpdResetUnderLock_RunsTheWholeResetInsideOneLockHold()
    {
        var inside = false;
        var resetSawLock = false;

        var count = SpdResetUnderLock.Run(
            () => { resetSawLock = inside; return 2; },
            TimeSpan.FromMilliseconds(400),
            (Func<int> reset, out int result, TimeSpan timeout) =>
            {
                inside = true;
                try { result = reset(); } finally { inside = false; }
                return true;
            },
            _ => { });

        Assert.Equal(2, count);
        Assert.True(resetSawLock);
    }

    [Fact]
    public void SpdResetUnderLock_NoBudgetLeft_NeitherWaitsNorWrites()
    {
        var lockTried = false;

        var count = SpdResetUnderLock.Run(
            () => 2,
            TimeSpan.Zero,
            (Func<int> reset, out int result, TimeSpan timeout) => { lockTried = true; result = reset(); return true; },
            _ => { });

        Assert.Equal(0, count);
        Assert.False(lockTried);
    }

    [Fact]
    public void SpdFinalReset_WaitsForDetectionEvenWhenSpdReadingIsInactive()
    {
        var order = new List<string>();
        var budget = TimeSpan.FromSeconds(30);

        var count = SpdFinalReset.Run(
            wait =>
            {
                Assert.Equal(budget, wait);
                order.Add("detection stopped");
                return true;
            },
            remaining =>
            {
                Assert.InRange(remaining, TimeSpan.Zero, budget);
                order.Add("reset");
                return SpdPageResetRunner.Run(active: false, _ => 1, remaining, _ => { });
            },
            budget,
            _ => { });

        Assert.Equal(0, count);
        Assert.Equal(new[] { "detection stopped", "reset" }, order);
    }

    [Fact]
    public void SpdFinalReset_DetectionStillBusy_SkipsTheReset()
    {
        var resetCalled = false;
        var logs = new List<string>();

        var count = SpdFinalReset.Run(
            _ => false,
            _ =>
            {
                resetCalled = true;
                return 1;
            },
            TimeSpan.FromMilliseconds(100),
            logs.Add);

        Assert.Equal(0, count);
        Assert.False(resetCalled);
        Assert.Contains("RAM detection busy", Assert.Single(logs), StringComparison.Ordinal);
    }

    [Fact]
    public void SpdFinalReset_WaitUsedUpTheBudget_PassesZeroNotANegativeBudget()
    {
        TimeSpan? seen = null;
        SpdFinalReset.Run(
            _ =>
            {
                Thread.Sleep(20);
                return true;
            },
            remaining =>
            {
                seen = remaining;
                return 0;
            },
            TimeSpan.FromMilliseconds(1),
            _ => { });

        Assert.Equal(TimeSpan.Zero, seen);
    }

#if WINDOWS
    [Fact]
    public async Task LhmComputer_FenceWalks_StopsLaterSensorWalks()
    {
        Environment.SetEnvironmentVariable("NEXUS_TEST_HOST", "1");
        var store = new InMemoryConfigStore();
        using var lhm = new LhmComputer(store, new Nexus.Service.Devices.DeviceControlGate(store));
        var openTask = (Task)typeof(LhmComputer).GetField("_openTask", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(lhm)!;
        await openTask.WaitAsync(TimeSpan.FromSeconds(10));
        var updateCore = typeof(LhmComputer).GetMethod("UpdateCore", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        Assert.True((bool)updateCore.Invoke(lhm, new object?[] { SensorRefresh.Force, TimeSpan.FromSeconds(5) })!);

        lhm.FenceWalks();

        Assert.False((bool)updateCore.Invoke(lhm, new object?[] { SensorRefresh.Force, TimeSpan.FromSeconds(5) })!);
        Assert.False((bool)updateCore.Invoke(lhm, new object?[] { SensorRefresh.Normal, TimeSpan.FromSeconds(5) })!);
    }
#endif
}
