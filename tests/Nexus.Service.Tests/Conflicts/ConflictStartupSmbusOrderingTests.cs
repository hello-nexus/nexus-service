using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Service.Conflicts;
using Nexus.Service.Models.Conflicts;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Xunit;

namespace Nexus.Service.Tests.Conflicts;

public class ConflictStartupSmbusOrderingTests
{
    private sealed class FakeDetector : IConflictDetector
    {
        public IReadOnlyList<DetectedConflict> Conflicts = Array.Empty<DetectedConflict>();
        public bool IsAppRunning(string appId) => Conflicts.Any(c => c.Id == appId);
        public IReadOnlyList<DetectedConflict> GetConflicts() => Conflicts;
        public IReadOnlyList<DetectedConflict> GetAllRunning() => Conflicts;
        public bool CanAutoEnd(ConflictAppDefinition def) => true;
        public bool DetectionReady => true;
    }

    private static DetectedConflict App(string id, int pid = 100) => new() { Id = id, DisplayName = id, Pid = pid };

    private static InMemoryConfigStore OnboardedStore()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.OnboardingCompleted = true;
            s.FeaturesOnboardingCompleted = true;
            s.LightingOnboardingCompleted = true;
        });
        return store;
    }

    [Fact]
    public async Task Startup_sweep_holds_smbus_gate_until_smbus_conflict_kill_completes()
    {
        var store = OnboardedStore();
        var detector = new FakeDetector { Conflicts = new[] { App("msi-center", 101) } };
        var gate = new SmbusKillGate();
        using var killStarted = new ManualResetEventSlim();
        using var allowKillFinish = new ManualResetEventSlim();
        var events = new List<string>();
        var eventsLock = new object();
        void Record(string e) { lock (eventsLock) { events.Add(e); } }

        var shutdown = new ConflictStartupShutdown(
            store,
            detector,
            NullLogger<ConflictStartupShutdown>.Instance,
            def =>
            {
                Record($"kill-start:{def.Id}");
                killStarted.Set();
                Assert.True(allowKillFinish.Wait(TimeSpan.FromSeconds(5)));
                Record($"kill-end:{def.Id}");
            },
            _ => false,
            dynamicLightingOff: () => null,
            smbusKillGate: gate);

        shutdown.ArmStartupSmbusGate();
        Assert.True(gate.IsActive);
        var lhmWait = gate.WaitIfActiveAsync(TimeSpan.FromSeconds(5));
        Assert.False(lhmWait.IsCompleted);

        await shutdown.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(killStarted.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(gate.IsActive);
            Assert.False(lhmWait.IsCompleted);

            allowKillFinish.Set();
            await lhmWait.WaitAsync(TimeSpan.FromSeconds(5));
            Record("lhm-open");

            Assert.False(gate.IsActive);
            Assert.Equal(new[] { "kill-start:msi-center", "kill-end:msi-center", "lhm-open" }, events);
        }
        finally
        {
            allowKillFinish.Set();
            await shutdown.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Startup_sweep_releases_smbus_gate_before_non_smbus_kills_and_dynamic_lighting()
    {
        var store = OnboardedStore();
        var detector = new FakeDetector
        {
            Conflicts = new[]
            {
                App("razer-synapse", 201),
                App("msi-center", 202),
            },
        };
        var gate = new SmbusKillGate();
        using var nonSmbusStarted = new ManualResetEventSlim();
        using var allowNonSmbusFinish = new ManualResetEventSlim();
        var dynamicLightingCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var killOrder = new List<string>();
        var orderLock = new object();

        var shutdown = new ConflictStartupShutdown(
            store,
            detector,
            NullLogger<ConflictStartupShutdown>.Instance,
            def =>
            {
                lock (orderLock) { killOrder.Add(def.Id); }
                if (def.Id == "razer-synapse")
                {
                    nonSmbusStarted.Set();
                    Assert.True(allowNonSmbusFinish.Wait(TimeSpan.FromSeconds(5)));
                }
            },
            _ => false,
            dynamicLightingOff: () =>
            {
                dynamicLightingCalled.TrySetResult();
                return null;
            },
            smbusKillGate: gate);

        await shutdown.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(nonSmbusStarted.Wait(TimeSpan.FromSeconds(5)));

            // Gate must already be released while the non-SMBus app is still being ended.
            Assert.False(gate.IsActive);
            Assert.True(gate.WaitIfActiveAsync(TimeSpan.FromSeconds(5)).IsCompletedSuccessfully);
            Assert.False(dynamicLightingCalled.Task.IsCompleted);

            allowNonSmbusFinish.Set();
            await dynamicLightingCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(new[] { "msi-center", "razer-synapse" }, killOrder);
        }
        finally
        {
            allowNonSmbusFinish.Set();
            await shutdown.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task No_conflict_boot_releases_smbus_gate_immediately_without_kills_or_extra_logs()
    {
        var store = OnboardedStore();
        var detector = new FakeDetector { Conflicts = Array.Empty<DetectedConflict>() };
        var gate = new SmbusKillGate();
        var kills = new List<string>();
        var dynamicLightingCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var shutdown = new ConflictStartupShutdown(
            store,
            detector,
            NullLogger<ConflictStartupShutdown>.Instance,
            def => kills.Add(def.Id),
            _ => false,
            dynamicLightingOff: () =>
            {
                dynamicLightingCalled.TrySetResult();
                return null;
            },
            smbusKillGate: gate);

        await shutdown.StartAsync(CancellationToken.None);
        try
        {
            await gate.WaitIfActiveAsync(TimeSpan.FromSeconds(5)).WaitAsync(TimeSpan.FromSeconds(5));
            await dynamicLightingCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(gate.IsActive);
            Assert.True(gate.WaitIfActiveAsync().IsCompletedSuccessfully);
            Assert.Empty(kills);

            var tracker = new SmbusHolderTracker(() => 1000);
            var infos = new List<string>();
            var warns = new List<string>();
            SmbusMutexReclaimer.LogOutcome("before sensor open", SmbusMutexReclaimer.Outcome.Clean, logSummary: false, tracker, infos.Add, warns.Add);
            SmbusMutexReclaimer.LogOutcome("before OpenRGB spawn", SmbusMutexReclaimer.Outcome.NotPresent, logSummary: false, tracker, infos.Add, warns.Add);

            Assert.False(tracker.TryDescribeActive(out _));
            Assert.Empty(infos);
            Assert.Empty(warns);
        }
        finally
        {
            await shutdown.StopAsync(CancellationToken.None);
        }
    }
}
