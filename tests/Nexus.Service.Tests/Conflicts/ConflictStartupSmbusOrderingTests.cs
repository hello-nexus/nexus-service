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

    private static ConflictStartupShutdown Shutdown(
        InMemoryConfigStore store,
        FakeDetector detector,
        SmbusKillGate gate,
        Action<ConflictAppDefinition>? kill = null) => new(
            store,
            detector,
            NullLogger<ConflictStartupShutdown>.Instance,
            kill ?? (_ => { }),
            _ => false,
            dynamicLightingOff: () => null,
            smbusKillGate: gate);

    private static Dictionary<string, List<(int Pid, string? Path)>> Running(string? process)
    {
        var index = new Dictionary<string, List<(int Pid, string? Path)>>(StringComparer.OrdinalIgnoreCase);
        if (process is not null) index[process] = new() { (100, null) };
        return index;
    }

    private static readonly ConflictSignerGate AnySigner = new(_ => null, _ => default, hasIdentitySource: false);

    // With nothing on the SMBus to end, the gate is open again as soon as the check is done, sweep or no sweep.
    [Theory]
    [InlineData(null, true)]
    [InlineData("lghub", true)]
    [InlineData("Razer Synapse 3", true)]
    [InlineData("iCUE", true)]
    [InlineData("MSI.CentralServer", false)]
    public async Task A_boot_with_no_smbus_app_to_end_is_not_held(string? process, bool onboarded)
    {
        var store = onboarded ? OnboardedStore() : new InMemoryConfigStore();
        store.Update(s => s.Ui.ConflictAutoKillExclusions = new List<string> { "icue" });
        var gate = new SmbusKillGate();

        gate.ArmStartup(() => ConflictStartupShutdown.HasStartupSmbusTarget(store.Load(), Running(process), AnySigner));
        await gate.StartupCheck.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(gate.WaitIfActiveAsync().IsCompletedSuccessfully);
        Assert.False(gate.IsActive);
        Assert.Equal(TimeSpan.Zero, gate.StartupExtraWait);
    }

    // iCUE is asked to close first, which outlasts the hold, so a boot does not wait for it.
    [Fact]
    public async Task An_app_that_is_asked_to_close_first_does_not_hold_the_boot()
    {
        var store = OnboardedStore();
        store.Update(s => s.Ui.ConflictAutoKillExclusions = new List<string>());
        var gate = new SmbusKillGate();

        gate.ArmStartup(() => ConflictStartupShutdown.HasStartupSmbusTarget(store.Load(), Running("iCUE"), AnySigner));
        await gate.StartupCheck.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(gate.IsActive);
    }

    [Theory]
    [InlineData("MSI.CentralServer")]
    [InlineData("LEDKeeper2")]
    public async Task A_running_msi_app_holds_the_boot_and_extends_the_wait_caps(string process)
    {
        var store = OnboardedStore();
        var gate = new SmbusKillGate();

        gate.ArmStartup(() => ConflictStartupShutdown.HasStartupSmbusTarget(store.Load(), Running(process), AnySigner));
        await gate.StartupCheck.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(gate.IsActive);
        gate.ReleaseStartup();
        Assert.False(gate.IsActive);
        Assert.Equal(SmbusKillGate.DefaultWaitBound, gate.StartupExtraWait);
    }

    [Fact]
    public async Task The_check_starts_when_armed_and_a_finished_sweep_overrides_it()
    {
        var gate = new SmbusKillGate();
        using var started = new ManualResetEventSlim();
        using var answer = new ManualResetEventSlim();

        gate.ArmStartup(() =>
        {
            started.Set();
            Assert.True(answer.Wait(TimeSpan.FromSeconds(5)));
            return true;
        });

        Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(gate.IsActive);
        gate.ReleaseStartup();
        answer.Set();
        await gate.StartupCheck.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(gate.IsActive);
        Assert.Equal(TimeSpan.Zero, gate.StartupExtraWait);
    }

    [Fact]
    public async Task The_sensor_open_waits_until_the_smbus_app_is_ended()
    {
        var detector = new FakeDetector { Conflicts = new[] { App("msi-center", 101) } };
        var gate = new SmbusKillGate();
        using var killStarted = new ManualResetEventSlim();
        using var allowKillFinish = new ManualResetEventSlim();
        var shutdown = Shutdown(OnboardedStore(), detector, gate, _ =>
        {
            killStarted.Set();
            Assert.True(allowKillFinish.Wait(TimeSpan.FromSeconds(5)));
        });
        gate.ArmStartup(() => true);
        await gate.StartupCheck.WaitAsync(TimeSpan.FromSeconds(5));

        var sensorOpen = gate.WaitIfActiveAsync(TimeSpan.FromSeconds(10));
        Assert.False(sensorOpen.IsCompleted);

        await shutdown.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(killStarted.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(sensorOpen.IsCompleted);

            allowKillFinish.Set();
            await sensorOpen.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(gate.IsActive);
        }
        finally
        {
            allowKillFinish.Set();
            await shutdown.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("razer-synapse", false)]
    [InlineData("msi-center", true)]
    public async Task Only_a_boot_that_ended_an_smbus_app_waits_longer_to_reclaim(string? running, bool longer)
    {
        var detector = new FakeDetector
        {
            Conflicts = running is null ? Array.Empty<DetectedConflict>() : new[] { App(running) },
        };
        var gate = new SmbusKillGate();
        var swept = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shutdown = Shutdown(OnboardedStore(), detector, gate);
        shutdown.AppsTerminated += _ => swept.TrySetResult();

        shutdown.EndRunningApps(onSmbusTargetsDone: gate.ReleaseStartup);
        if (running is not null) await swept.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(longer ? SmbusMutexReclaimer.StartupKillWait : SmbusMutexReclaimer.WaitTimeout, gate.ReclaimWait);
    }

    [Fact]
    public void An_smbus_app_ended_after_boot_leaves_the_reclaim_wait_alone()
    {
        var detector = new FakeDetector { Conflicts = new[] { App("msi-center") } };
        var gate = new SmbusKillGate();

        Shutdown(OnboardedStore(), detector, gate).EndRunningApps();

        Assert.Equal(SmbusMutexReclaimer.WaitTimeout, gate.ReclaimWait);
    }

    [Fact]
    public async Task The_hold_is_released_before_an_app_that_does_not_use_the_smbus_is_ended()
    {
        var detector = new FakeDetector { Conflicts = new[] { App("razer-synapse", 201), App("msi-center", 202) } };
        var gate = new SmbusKillGate();
        using var otherStarted = new ManualResetEventSlim();
        using var allowOtherFinish = new ManualResetEventSlim();
        var order = new List<string>();
        var shutdown = Shutdown(OnboardedStore(), detector, gate, def =>
        {
            lock (order) { order.Add(def.Id); }
            if (def.Id == "razer-synapse")
            {
                otherStarted.Set();
                Assert.True(allowOtherFinish.Wait(TimeSpan.FromSeconds(5)));
            }
        });
        gate.ArmStartup(() => true);
        await gate.StartupCheck.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(gate.IsActive);

        await shutdown.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(otherStarted.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(gate.IsActive);
            lock (order) { Assert.Equal(new[] { "msi-center", "razer-synapse" }, order); }
        }
        finally
        {
            allowOtherFinish.Set();
            await shutdown.StopAsync(CancellationToken.None);
        }
    }
}
