using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Cooling;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;
using Xunit;

namespace Nexus.Service.Tests;

/// <summary>
/// Tick-level tests for the curve types that are not a pure function of one
/// temperature: Mixed reads other curves, Sync reads a fan channel, and both
/// depend on evaluation order. Mixed in particular was persisted and shown in
/// the UI for a long time while the engine never evaluated it, so "the curve
/// actually reaches hardware" is the assertion that matters here.
/// </summary>
public class CurveEngineModeTests
{
    private sealed class FakeFanProvider : IFanControlProvider
    {
        public readonly HashSet<string> Present = new();
        public readonly List<(string Id, int Duty)> Driven = new();
        public readonly Dictionary<string, int> Duty = new();
        public float Temperature = 50f;

        public IReadOnlyList<FanChannel> GetFanChannels() =>
            Present.Select(id => new FanChannel
            {
                Id = id,
                Name = id,
                DutyPercent = Duty.TryGetValue(id, out var d) ? d : 0,
            }).ToList();

        public IReadOnlyList<TemperatureSource> GetTemperatureSources() =>
            Array.Empty<TemperatureSource>();

        public float? ReadTemperature(string sensorId) => Temperature;

        public int SetFanSpeed(string channelId, int dutyPercent)
        {
            Duty[channelId] = dutyPercent;
            return dutyPercent;
        }

        public void DriveFanSpeed(string channelId, int dutyPercent)
        {
            Driven.Add((channelId, dutyPercent));
            Duty[channelId] = dutyPercent;
        }

        public void ReleaseFan(string channelId) { }
        public void ReleaseAll() { }

        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());
    }

    private static (CurveEngine Engine, FakeFanProvider Fans, InMemoryConfigStore Store) Build()
    {
        var fans = new FakeFanProvider();
        var store = new InMemoryConfigStore();
        return (new CurveEngine(fans, store, new MultiplexHub()), fans, store);
    }

    private static CurveDocument Flat(string id, string outputId, int speed) => new()
    {
        Id = id,
        Name = id,
        Type = "Flat",
        Input = new CurveInputDocument { Id = "t", Type = "Temperature" },
        Outputs = { new CurveOutputDocument { Id = outputId, Type = "Fan" } },
        Flat = new FlatCurveData { Speed = speed },
    };

    private static CurveDocument Sourceless(string id, string type, string outputId) => new()
    {
        Id = id,
        Name = id,
        Type = type,
        Input = new CurveInputDocument(),
        Outputs = { new CurveOutputDocument { Id = outputId, Type = "Fan" } },
    };

    [Fact]
    public void Mixed_DrivesItsOutput()
    {
        var (engine, fans, store) = Build();
        var mix = Sourceless("mix", "Mixed", "out");
        mix.Mixed = new MixedCurveData { CurveIds = { "a", "b" }, Fn = "max" };
        store.Update(s =>
        {
            s.Cooling.Curves.Add(Flat("a", "fan-a", 30));
            s.Cooling.Curves.Add(Flat("b", "fan-b", 70));
            s.Cooling.Curves.Add(mix);
        });
        fans.Present.UnionWith(new[] { "fan-a", "fan-b", "out" });

        engine.Tick();

        Assert.Contains(("out", 70), fans.Driven);
    }

    [Fact]
    public void Mixed_EvaluatesEvenWhenListedBeforeItsMembers()
    {
        var (engine, fans, store) = Build();
        var mix = Sourceless("mix", "Mixed", "out");
        mix.Mixed = new MixedCurveData { CurveIds = { "a" }, Fn = "max" };
        store.Update(s =>
        {
            s.Cooling.Curves.Add(mix);
            s.Cooling.Curves.Add(Flat("a", "fan-a", 45));
        });
        fans.Present.UnionWith(new[] { "fan-a", "out" });

        engine.Tick();

        Assert.Contains(("out", 45), fans.Driven);
    }

    [Fact]
    public void Sync_FollowsAChannelDrivenByAnotherCurveInTheSameTick()
    {
        var (engine, fans, store) = Build();
        var sync = Sourceless("sync", "Sync", "out");
        sync.Sync = new SyncCurveData { SourceChannelId = "fan-a", Offset = 10 };
        store.Update(s =>
        {
            // Sync listed first: the ordering pass has to move it after "a".
            s.Cooling.Curves.Add(sync);
            s.Cooling.Curves.Add(Flat("a", "fan-a", 40));
        });
        fans.Present.UnionWith(new[] { "fan-a", "out" });

        engine.Tick();

        Assert.Contains(("out", 50), fans.Driven);
    }

    [Fact]
    public void Sync_FollowsAManualChannelsLiveDuty()
    {
        var (engine, fans, store) = Build();
        var sync = Sourceless("sync", "Sync", "out");
        sync.Sync = new SyncCurveData { SourceChannelId = "fan-a" };
        store.Update(s => s.Cooling.Curves.Add(sync));
        fans.Present.UnionWith(new[] { "fan-a", "out" });
        fans.Duty["fan-a"] = 62;

        engine.Tick();

        Assert.Contains(("out", 62), fans.Driven);
    }

    [Fact]
    public void Sync_AbsentSourceChannel_DrivesNothing()
    {
        var (engine, fans, store) = Build();
        var sync = Sourceless("sync", "Sync", "out");
        sync.Sync = new SyncCurveData { SourceChannelId = "gone" };
        store.Update(s => s.Cooling.Curves.Add(sync));
        fans.Present.Add("out");

        engine.Tick();

        Assert.Empty(fans.Driven);
    }

    [Fact]
    public void Sync_DoesNotCompoundTheGlobalModifier()
    {
        var (engine, fans, store) = Build();
        var sync = Sourceless("sync", "Sync", "out");
        sync.Sync = new SyncCurveData { SourceChannelId = "fan-a" };
        store.Update(s =>
        {
            s.Cooling.GlobalSpeedModifier = 1.5;
            s.Cooling.Curves.Add(Flat("a", "fan-a", 40));
            s.Cooling.Curves.Add(sync);
        });
        fans.Present.UnionWith(new[] { "fan-a", "out" });

        engine.Tick();

        // The source already carries the boost (40 * 1.5); the mirror must not
        // apply it a second time.
        Assert.Contains(("fan-a", 60), fans.Driven);
        Assert.Contains(("out", 60), fans.Driven);
    }

    [Fact]
    public void Trigger_DrivesItsOutput()
    {
        var (engine, fans, store) = Build();
        var trigger = new CurveDocument
        {
            Id = "trig",
            Name = "trig",
            Type = "Trigger",
            Input = new CurveInputDocument { Id = "t", Type = "Temperature" },
            Outputs = { new CurveOutputDocument { Id = "out", Type = "Fan" } },
            Trigger = new TriggerCurveData { IdleTemp = 40, LoadTemp = 60, IdleSpeed = 25, LoadSpeed = 85 },
        };
        store.Update(s => s.Cooling.Curves.Add(trigger));
        fans.Present.Add("out");
        fans.Temperature = 70f;

        engine.Tick();

        Assert.Contains(("out", 85), fans.Driven);
    }

    [Fact]
    public void Trigger_RetypedInPlace_ReinitializesFromCurrentTemperature()
    {
        var (engine, fans, store) = Build();
        long now = 1000;
        engine.Clock = () => now;
        var triggerData = new TriggerCurveData { IdleTemp = 40, LoadTemp = 60, IdleSpeed = 25, LoadSpeed = 85, ResponseTime = 5 };
        store.Update(s => s.Cooling.Curves.Add(new CurveDocument
        {
            Id = "trig",
            Name = "trig",
            Type = "Trigger",
            Input = new CurveInputDocument { Id = "t", Type = "Temperature" },
            Outputs = { new CurveOutputDocument { Id = "out", Type = "Fan" } },
            Trigger = triggerData,
        }));
        fans.Present.Add("out");
        fans.Temperature = 70f;

        engine.Tick();
        Assert.Equal(("out", 85), fans.Driven[^1]);

        now += 1000;
        store.Update(s =>
        {
            s.Cooling.Curves.Clear();
            s.Cooling.Curves.Add(Flat("trig", "out", 50));
        });
        engine.Tick();
        Assert.Equal(("out", 50), fans.Driven[^1]);

        // Back to Trigger with temp in the deadband: the old load latch was
        // pruned on the Flat tick, so it seeds idle (25) instead of 85.
        now += 1000;
        fans.Temperature = 50f;
        store.Update(s =>
        {
            s.Cooling.Curves.Clear();
            s.Cooling.Curves.Add(new CurveDocument
            {
                Id = "trig",
                Name = "trig",
                Type = "Trigger",
                Input = new CurveInputDocument { Id = "t", Type = "Temperature" },
                Outputs = { new CurveOutputDocument { Id = "out", Type = "Fan" } },
                Trigger = triggerData,
            });
        });
        engine.Tick();
        Assert.Equal(("out", 25), fans.Driven[^1]);
    }

    [Fact]
    public void Trigger_UnchangedCurve_KeepsLatchAcrossManyTicksInDeadband()
    {
        var (engine, fans, store) = Build();
        long now = 1000;
        engine.Clock = () => now;
        store.Update(s => s.Cooling.Curves.Add(new CurveDocument
        {
            Id = "trig",
            Name = "trig",
            Type = "Trigger",
            Input = new CurveInputDocument { Id = "t", Type = "Temperature" },
            Outputs = { new CurveOutputDocument { Id = "out", Type = "Fan" } },
            Trigger = new TriggerCurveData { IdleTemp = 40, LoadTemp = 60, IdleSpeed = 25, LoadSpeed = 85, ResponseTime = 5 },
        }));
        fans.Present.Add("out");
        fans.Temperature = 70f;

        engine.Tick();
        Assert.Equal(85, fans.Duty["out"]);

        // Move into the deadband for many ticks: ForgetStateNotIn runs every
        // tick and must keep the Trigger latch alive while id and Type match.
        fans.Temperature = 50f;
        for (int i = 0; i < 10; i++)
        {
            now += 1000;
            engine.Tick();
            Assert.Equal(85, fans.Duty["out"]);
        }
    }

    [Fact]
    public void Trigger_ConfigPersistsAndFreshEngineEvaluatesFromCurrentTemp()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nexus-trigger-persist-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        try
        {
            using (var store = new JsonConfigStore(path))
            {
                store.Update(s => s.Cooling.Curves.Add(new CurveDocument
                {
                    Id = "trig",
                    Name = "trig",
                    Type = "Trigger",
                    Input = new CurveInputDocument { Id = "t", Type = "Temperature" },
                    Outputs = { new CurveOutputDocument { Id = "out", Type = "Fan" } },
                    Trigger = new TriggerCurveData
                    {
                        IdleTemp = 32,
                        LoadTemp = 58,
                        IdleSpeed = 22,
                        LoadSpeed = 84,
                        ResponseTime = 4.5,
                    },
                }));
            }

            using var reopened = new JsonConfigStore(path);
            var saved = Assert.Single(reopened.Load().Cooling.Curves);
            Assert.Equal("Trigger", saved.Type);
            Assert.NotNull(saved.Trigger);
            Assert.Equal(32, saved.Trigger!.IdleTemp);
            Assert.Equal(58, saved.Trigger.LoadTemp);
            Assert.Equal(22, saved.Trigger.IdleSpeed);
            Assert.Equal(84, saved.Trigger.LoadSpeed);
            Assert.Equal(4.5, saved.Trigger.ResponseTime);

            // Simulated restart: a fresh engine seeds from current temperature
            // (temp > LoadTemp => LoadSpeed, else IdleSpeed).
            var hotFans = new FakeFanProvider { Temperature = 65f };
            hotFans.Present.Add("out");
            var hotEngine = new CurveEngine(hotFans, reopened, new MultiplexHub());
            hotEngine.Tick();
            Assert.Equal(84, hotFans.Duty["out"]);

            var coolFans = new FakeFanProvider { Temperature = 50f };
            coolFans.Present.Add("out");
            var coolEngine = new CurveEngine(coolFans, reopened, new MultiplexHub());
            coolEngine.Tick();
            Assert.Equal(22, coolFans.Duty["out"]);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void FlatAndAuto_NextToTrigger_KeepStateAcrossTicks()
    {
        var (engine, fans, store) = Build();
        long now = 1000;
        engine.Clock = () => now;
        var triggerData = new TriggerCurveData { IdleTemp = 40, LoadTemp = 60, IdleSpeed = 25, LoadSpeed = 85, ResponseTime = 5 };
        store.Update(s =>
        {
            s.Cooling.Curves.Add(Flat("flat", "fan-flat", 40));
            s.Cooling.Curves.Add(new CurveDocument
            {
                Id = "auto",
                Name = "auto",
                Type = "Auto",
                Input = new CurveInputDocument { Id = "t", Type = "Temperature" },
                Outputs = { new CurveOutputDocument { Id = "fan-auto", Type = "Fan" } },
                Auto = new AutoCurveData { IdleTemp = 40, LoadTemp = 70, MinSpeed = 20, MaxSpeed = 100, Step = 10, Deadband = 2, ResponseTime = 1 },
            });
            s.Cooling.Curves.Add(new CurveDocument
            {
                Id = "trig",
                Name = "trig",
                Type = "Trigger",
                Input = new CurveInputDocument { Id = "t", Type = "Temperature" },
                Outputs = { new CurveOutputDocument { Id = "fan-trig", Type = "Fan" } },
                Trigger = triggerData,
            });
        });
        fans.Present.UnionWith(new[] { "fan-flat", "fan-auto", "fan-trig" });
        fans.Temperature = 75f;

        // Tick 1 seeds Auto at MaxSpeed (100); Tick 2 latches Auto._underLoad = true.
        engine.Tick();
        now += 1000;
        engine.Tick();
        Assert.Equal(40, fans.Duty["fan-flat"]);
        Assert.Equal(100, fans.Duty["fan-auto"]);
        Assert.Equal(85, fans.Duty["fan-trig"]);

        // Edit Trigger LoadSpeed and drop temp to 50 C (Trigger deadband, below
        // Auto's under-load threshold). Flat holds 40, Trigger applies 90
        // immediately, and Auto keeps its under-load latch (100) rather than
        // dropping to the linear ramp (47) as a pruned AutoCurveState would.
        triggerData.LoadSpeed = 90;
        fans.Temperature = 50f;
        now += 1000;
        engine.Tick();

        Assert.Equal(40, fans.Duty["fan-flat"]);
        Assert.Equal(100, fans.Duty["fan-auto"]);
        Assert.Equal(90, fans.Duty["fan-trig"]);
    }

    [Fact]
    public void Auto_DrivesItsOutput()
    {
        var (engine, fans, store) = Build();
        var auto = new CurveDocument
        {
            Id = "auto",
            Name = "auto",
            Type = "Auto",
            Input = new CurveInputDocument { Id = "t", Type = "Temperature" },
            Outputs = { new CurveOutputDocument { Id = "out", Type = "Fan" } },
            Auto = new AutoCurveData { IdleTemp = 40, LoadTemp = 70, MinSpeed = 20, MaxSpeed = 100, Step = 5, Deadband = 2 },
        };
        store.Update(s => s.Cooling.Curves.Add(auto));
        fans.Present.Add("out");
        fans.Temperature = 30f;

        engine.Tick();

        Assert.Contains(("out", 20), fans.Driven);
    }

    [Fact]
    public void FanOffset_ShiftsTheAppliedDuty()
    {
        var (engine, fans, store) = Build();
        store.Update(s =>
        {
            s.Cooling.Curves.Add(Flat("a", "fan-a", 40));
            s.Cooling.FanOffsets["fan-a"] = 15;
        });
        fans.Present.Add("fan-a");

        engine.Tick();

        Assert.Contains(("fan-a", 55), fans.Driven);
    }

    [Fact]
    public void FanOffset_ClampsAtFullDuty()
    {
        var (engine, fans, store) = Build();
        store.Update(s =>
        {
            s.Cooling.Curves.Add(Flat("a", "fan-a", 95));
            s.Cooling.FanOffsets["fan-a"] = 20;
        });
        fans.Present.Add("fan-a");

        engine.Tick();

        Assert.Contains(("fan-a", 100), fans.Driven);
    }

    [Fact]
    public void DependencyCycle_DoesNotHangOrThrow()
    {
        var (engine, fans, store) = Build();
        // Two Sync curves each following the channel the other drives.
        var s1 = Sourceless("s1", "Sync", "fan-a");
        s1.Sync = new SyncCurveData { SourceChannelId = "fan-b" };
        var s2 = Sourceless("s2", "Sync", "fan-b");
        s2.Sync = new SyncCurveData { SourceChannelId = "fan-a" };
        store.Update(s =>
        {
            s.Cooling.Curves.Add(s1);
            s.Cooling.Curves.Add(s2);
        });
        fans.Present.UnionWith(new[] { "fan-a", "fan-b" });
        fans.Duty["fan-a"] = 30;
        fans.Duty["fan-b"] = 30;

        engine.Tick();
        engine.Tick();

        // Both still evaluate against the last known duty rather than dropping out.
        Assert.Contains(fans.Driven, d => d.Id == "fan-a");
        Assert.Contains(fans.Driven, d => d.Id == "fan-b");
    }
}
