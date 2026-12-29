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
        Action<ConflictAppDefinition>? kill = null)
    {
        var shutdown = new ConflictStartupShutdown(
            store,
            detector,
            NullLogger<ConflictStartupShutdown>.Instance,
            kill ?? (_ => { }),
            _ => false,
            dynamicLightingOff: () => null,
            smbusKillGate: gate);
        gate.ArmStartup(shutdown.HasStartupSmbusTarget);
        return shutdown;
    }

    // With nothing on the SMBus to end, the sensor open and the daemon spawn pass at once, sweep or no sweep.
    [Theory]
    [InlineData(null, true)]
    [InlineData("logitech-ghub", true)]
    [InlineData("razer-synapse", true)]
    [InlineData("icue", true)]
    [InlineData("msi-center", false)]
    public void A_boot_with_no_smbus_app_to_end_never_waits(string? running, bool onboarded)
    {
        var store = onboarded ? OnboardedStore() : new InMemoryConfigStore();
        store.Update(s => s.Ui.ConflictAutoKillExclusions = new List<string> { "icue" });
        var detector = new FakeDetector
        {
            Conflicts = running is null ? Array.Empty<DetectedConflict>() : new[] { App(running) },
        };
        var gate = new SmbusKillGate();
        Shutdown(store, detector, gate);

        Assert.True(gate.WaitIfActiveAsync().IsCompletedSuccessfully);
        Assert.False(gate.IsActive);
        Assert.Equal(TimeSpan.Zero, gate.StartupExtraWait);
    }

    [Fact]
    public void Arming_runs_no_check_until_something_reaches_the_gate()
    {
        var gate = new SmbusKillGate();
        var checks = 0;

        gate.ArmStartup(() => { checks++; return false; });
        Assert.Equal(0, checks);

        Assert.False(gate.IsActive);
        Assert.False(gate.IsActive);
        Assert.Equal(1, checks);
    }

    [Fact]
    public void A_gate_reached_after_the_sweep_is_done_runs_no_check()
    {
        var gate = new SmbusKillGate();
        var checks = 0;
        gate.ArmStartup(() => { checks++; return true; });

        gate.ReleaseStartup();

        Assert.False(gate.IsActive);
        Assert.Equal(0, checks);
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

    [Fact]
    public void A_wait_cap_is_extended_only_when_the_boot_was_held()
    {
        var gate = new SmbusKillGate();
        gate.ArmStartup(() => true);

        Assert.Equal(SmbusKillGate.DefaultWaitBound, gate.StartupExtraWait);
        gate.ReleaseStartup();
        Assert.Equal(SmbusKillGate.DefaultWaitBound, gate.StartupExtraWait);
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
