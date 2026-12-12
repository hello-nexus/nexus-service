using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Cooling;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Xunit;

namespace Nexus.Service.Tests.Cooling;

public class CoolingConfigLintTests
{
    private const string GpuFan = "/gpu-nvidia/0/control/1";
    private const string Fan1 = "/lpc/it8696e/0/control/0";
    private static readonly string[] Followers = { "/lpc/it8696e/0/control/1", "/lpc/it8696e/0/control/2", "/lpc/it8696e/0/control/4" };

    private static FanChannel Mobo(string id, string name) => new() { Id = id, Name = name };

    private static List<FanChannel> T1Channels()
    {
        var list = new List<FanChannel>
        {
            new() { Id = GpuFan, Name = "GPU Fan 1", IsGpu = true, DeviceId = "/gpu-nvidia/0" },
            Mobo(Fan1, "Fan #1"),
        };
        for (var i = 0; i < Followers.Length; i++)
        {
            list.Add(Mobo(Followers[i], $"Fan #{i + 2}"));
        }
        return list;
    }

    private static List<TemperatureSource> Sources() => new()
    {
        new() { Id = "/amdcpu/0/temperature/2", Name = "Core (Tctl/Tdie)", Category = "CPU", Value = 40 },
        new() { Id = "/nvme/0/temperature/0", Name = "NVMe", Category = "Storage", Value = 40 },
    };

    private static List<CurveDocument> T1Curves() => new()
    {
        new CurveDocument
        {
            Id = "preset-silent", Name = "Silent", Type = "Sync", Preset = "silent",
            Sync = new SyncCurveData { SourceChannelId = GpuFan },
            Outputs = { new CurveOutputDocument { Id = Fan1, Type = "Fan" } },
        },
        new CurveDocument
        {
            Id = "sync-fan1", Name = "Sync Curve Fan 1", Type = "Sync",
            Sync = new SyncCurveData { SourceChannelId = Fan1 },
            Outputs = Followers.Select(f => new CurveOutputDocument { Id = f, Type = "Fan" }).ToList(),
        },
    };

    private static LintInput Input(List<CurveDocument> curves, double limit = 95, LintScope scope = LintScope.Severe) => new()
    {
        Curves = curves,
        Scope = scope,
        Channels = T1Channels(),
        Sources = Sources(),
        LimitC = limit,
    };

    private static string Json(IEnumerable<CurveDocument> curves) => JsonSerializer.Serialize(
        new SetCurvesBody { Curves = curves.Select(CurveWireMapper.ToWire).ToList() },
        AppJsonContext.Default.SetCurvesBody);

    [Fact]
    public void AnalyzeAndHeal_NullCurveEntryAndNullOutputs_MatchTheCleanInput()
    {
        var clean = T1Curves();
        clean.Add(new CurveDocument { Id = "mix", Name = "Mix", Type = "Mixed", Mixed = new MixedCurveData { CurveIds = { "broken", "sync-fan1" } } });
        clean.Add(new CurveDocument { Id = "broken", Name = "Broken", Type = "Flat", Flat = new FlatCurveData { Speed = 50 } });

        var dirty = T1Curves();
        dirty.Insert(0, null!);
        dirty.Add(new CurveDocument { Id = "mix", Name = "Mix", Type = "Mixed", Mixed = new MixedCurveData { CurveIds = { "broken", "sync-fan1" } } });
        dirty.Add(new CurveDocument { Id = "broken", Name = "Broken", Type = "Flat", Flat = new FlatCurveData { Speed = 50 }, Outputs = null! });

        var expected = CoolingConfigLint.Analyze(Input(clean));
        var actual = CoolingConfigLint.Analyze(Input(dirty));
        Assert.Equal(expected, actual);
        Assert.NotEmpty(actual);

        var healedClean = CoolingConfigLint.Heal(Input(clean), expected)!;
        var healedDirty = CoolingConfigLint.Heal(Input(dirty), actual)!;
        Assert.Equal(healedClean.Healed, healedDirty.Healed);
        Assert.Equal(Json(healedClean.Curves), Json(healedDirty.Curves));
    }

    [Fact]
    public void T1Config_SyncChainRootedAtGpuFan_FlagsEveryMotherboardFan()
    {
        var hazards = CoolingConfigLint.Analyze(Input(T1Curves()));

        Assert.Equal(4, hazards.Count);
        Assert.All(hazards, h =>
        {
            Assert.Equal(CoolingHazardKinds.FollowsStoppableSource, h.Kind);
            Assert.Equal(GpuFan, h.RootId);
            Assert.Equal("GPU Fan 1", h.RootName);
        });
        Assert.Contains(hazards, h => h.ChannelId == Fan1 && h.ChannelName == "Fan #1");
    }

    [Fact]
    public void SyncToBiosManagedFan_IsStoppable()
    {
        var curves = new List<CurveDocument>
        {
            new() { Id = "s", Name = "s", Type = "Sync", Sync = new SyncCurveData { SourceChannelId = Followers[0] },
                    Outputs = { new CurveOutputDocument { Id = Fan1 } } },
        };
        var hazards = CoolingConfigLint.Analyze(Input(curves));
        Assert.Single(hazards);
        Assert.Equal(Followers[0], hazards[0].RootId);
    }

    [Fact]
    public void SyncToCpuCurveDrivenFan_IsSafe()
    {
        var curves = new List<CurveDocument>
        {
            Graph("cpu", "/amdcpu/0/temperature/2", Fan1, (30, 30), (70, 70), (90, 100)),
            new() { Id = "s", Name = "s", Type = "Sync", Sync = new SyncCurveData { SourceChannelId = Fan1 },
                    Outputs = { new CurveOutputDocument { Id = Followers[0] } } },
        };
        Assert.Empty(CoolingConfigLint.Analyze(Input(curves)));
    }

    [Fact]
    public void NonCpuSensorCurve_IsFlaggedOnSaveOnlyWhenItCanStopTheFan()
    {
        var stops = new List<CurveDocument> { Graph("nvme", "/nvme/0/temperature/0", Fan1, (30, 0), (90, 100)) };
        var h = Assert.Single(CoolingConfigLint.Analyze(Input(stops)));
        Assert.Equal(CoolingHazardKinds.NonCpuSensor, h.Kind);
        Assert.Equal("/nvme/0/temperature/0", h.RootId);

        var spins = new List<CurveDocument> { Graph("nvme", "/nvme/0/temperature/0", Fan1, (30, 30), (90, 100)) };
        Assert.Empty(CoolingConfigLint.Analyze(Input(spins)));
        Assert.Equal(CoolingHazardKinds.NonCpuSensor, Assert.Single(CoolingConfigLint.Analyze(Input(spins, scope: LintScope.AfterTrip))).Kind);
    }

    [Fact]
    public void LiquidTemperatureCurve_IsFlaggedOnSaveOnlyWhenItNeverPassesTheStopSpeed()
    {
        LintInput Liquid(params (double Temp, double Speed)[] points) => new()
        {
            Curves = new List<CurveDocument> { Graph("liquid", "kraken:liquid", Fan1, points) },
            Channels = T1Channels(),
            Sources = new List<TemperatureSource> { new() { Id = "kraken:liquid", Name = "Liquid", Category = "Cooler", Value = 30 } },
        };
        Assert.Empty(CoolingConfigLint.Analyze(Liquid((25, 0), (40, 100))));
        Assert.Equal(CoolingHazardKinds.LowCeiling, Assert.Single(CoolingConfigLint.Analyze(Liquid((25, 0), (40, 10)))).Kind);
    }

    [Fact]
    public void LowCeilingAtLimit_IsFlaggedOnSaveOnlyBelowTheStopSpeed()
    {
        var quiet = new List<CurveDocument> { Graph("low", "/amdcpu/0/temperature/2", Fan1, (30, 20), (95, 50)) };
        Assert.Empty(CoolingConfigLint.Analyze(Input(quiet)));
        Assert.Equal(CoolingHazardKinds.LowCeiling, Assert.Single(CoolingConfigLint.Analyze(Input(quiet, scope: LintScope.AfterTrip))).Kind);

        var stalled = new List<CurveDocument> { Graph("low", "/amdcpu/0/temperature/2", Fan1, (30, 0), (95, 10)) };
        Assert.Equal(CoolingHazardKinds.LowCeiling, Assert.Single(CoolingConfigLint.Analyze(Input(stalled))).Kind);
    }

    [Fact]
    public void FixedSpeedCurve_IsFlaggedOnSaveOnlyBelowTheStopSpeed()
    {
        CurveDocument Fixed(int speed) => new()
        {
            Id = "fixed", Name = "fixed", Type = "Flat", Flat = new FlatCurveData { Speed = speed },
            Outputs = { new CurveOutputDocument { Id = Fan1, Type = "Fan" } },
        };
        Assert.Empty(CoolingConfigLint.Analyze(Input(new List<CurveDocument> { Fixed(40) })));
        Assert.Single(CoolingConfigLint.Analyze(Input(new List<CurveDocument> { Fixed(40) }, scope: LintScope.AfterTrip)));
        Assert.Equal(CoolingHazardKinds.LowCeiling, Assert.Single(CoolingConfigLint.Analyze(Input(new List<CurveDocument> { Fixed(0) }))).Kind);
    }

    [Fact]
    public void ManualLowWithNoCurve_IsFlagged_AndManualHighIsNot()
    {
        var input = new LintInput
        {
            Channels = T1Channels(),
            Sources = Sources(),
            ManualSpeeds = new Dictionary<string, int> { [Fan1] = 10, [Followers[0]] = 25 },
        };
        var h = Assert.Single(CoolingConfigLint.Analyze(input));
        Assert.Equal(CoolingHazardKinds.ManualLow, h.Kind);
        Assert.Equal(Fan1, h.ChannelId);

        var afterTrip = new LintInput { Channels = input.Channels, Sources = input.Sources, ManualSpeeds = input.ManualSpeeds, Scope = LintScope.AfterTrip };
        Assert.Equal(2, CoolingConfigLint.Analyze(afterTrip).Count);
    }

    [Fact]
    public void OnlyGpuFansAreNotCpuCooling_UnknownCountsAsCpuCooling()
    {
        var roles = new Dictionary<string, string>();
        Assert.False(CoolingConfigLint.IsCpuCooling(new FanChannel { Id = "g", IsGpu = true }, roles));
        Assert.True(CoolingConfigLint.IsCpuCooling(new FanChannel { Id = "h", DeviceId = "np50:1" }, roles));
        Assert.True(CoolingConfigLint.IsCpuCooling(new FanChannel { Id = "p", Kind = FanKinds.Pump, DeviceId = "q:1" }, roles));
        Assert.True(CoolingConfigLint.IsCpuCooling(new FanChannel { Id = "m" }, roles));
        var gpuRole = new Dictionary<string, string> { ["m"] = FanRoleKind.Gpu, ["h"] = FanRoleKind.Gpu };
        Assert.False(CoolingConfigLint.IsCpuCooling(new FanChannel { Id = "m" }, gpuRole));
        Assert.False(CoolingConfigLint.IsCpuCooling(new FanChannel { Id = "h", DeviceId = "np50:1" }, gpuRole));
    }

    private static (double Temp, double Speed)[] Points(CurveDocument c) =>
        c.Graph!.Points.Select(p => (p.Temp, p.Speed)).ToArray();

    [Fact]
    public void Heal_MovesEveryFlaggedChannelOntoOneSharedCurve_AndLeavesNoHazards()
    {
        var input = Input(T1Curves());
        var result = CoolingConfigLint.Heal(input, CoolingConfigLint.Analyze(input))!;

        var guard = Assert.Single(result.Curves, c => c.Id == CoolingConfigLint.GuardCurveId);
        Assert.Equal("Thermal guard", guard.Name);
        Assert.Equal("Graph", guard.Type);
        Assert.Equal("/amdcpu/0/temperature/2", guard.Input.Id);
        Assert.Equal(4, guard.Outputs.Count);
        Assert.Equal(
            new[] { Fan1 }.Concat(Followers).OrderBy(x => x),
            guard.Outputs.Select(o => o.Id).OrderBy(x => x));
        Assert.Equal(1.5, guard.Graph!.ResponseTime);
        Assert.Equal(4, result.Healed.Count);

        // Nothing else drives those channels, and no per-channel curves exist.
        Assert.All(result.Curves.Where(c => c.Id != CoolingConfigLint.GuardCurveId), c => Assert.Empty(c.Outputs));
        Assert.DoesNotContain(result.Curves, c => c.Type == "Mixed");

        var after = new LintInput { Curves = result.Curves, Channels = input.Channels, Sources = input.Sources, LimitC = input.LimitC };
        Assert.Empty(CoolingConfigLint.Analyze(after));
    }

    [Fact]
    public void TheSharedCurve_IsABalancedCurveRelativeToTheLimit()
    {
        var input = Input(T1Curves(), 95);
        var guard = CoolingConfigLint.Heal(input, CoolingConfigLint.Analyze(input))!.Curves.Single(c => c.Id == CoolingConfigLint.GuardCurveId);
        Assert.Equal(new (double, double)[] { (40, 30), (55, 40), (70, 60), (85, 85), (95, 100) }, Points(guard));

        var raised = Input(T1Curves(), 100);
        var guard100 = CoolingConfigLint.Heal(raised, CoolingConfigLint.Analyze(raised))!.Curves.Single(c => c.Id == CoolingConfigLint.GuardCurveId);
        Assert.Equal(new (double, double)[] { (45, 30), (60, 40), (75, 60), (90, 85), (100, 100) }, Points(guard100));
    }

    [Fact]
    public void TheSharedCurve_KeepsAFixedResponseTime_IndependentOfTheBalancedPreset()
    {
        var cpu = Sources()[0];
        var stored = new CurveDocument { Id = CoolingConfigLint.GuardCurveId, Outputs = { new CurveOutputDocument { Id = Fan1, Type = "Fan" } } };
        CoolingConfigLint.ApplyGuardCurve(stored, cpu, 95);

        // A guard curve written by an earlier build at 1.5 s still matches, so it is not rewritten.
        Assert.Equal(1.5, stored.Graph!.ResponseTime);
        Assert.NotEqual(1.5, FanProfiles.PresetDefaults.For("balanced").ResponseTime);
        Assert.True(CoolingConfigLint.GuardCurveMatches(stored, cpu, 95));
    }

    [Fact]
    public void Heal_ManualLowChannelJoinsTheSharedCurve_AndItsManualSpeedIsDropped()
    {
        var input = new LintInput
        {
            Channels = T1Channels(),
            Sources = Sources(),
            ManualSpeeds = new Dictionary<string, int> { [Fan1] = 10 },
        };
        var result = CoolingConfigLint.Heal(input, CoolingConfigLint.Analyze(input))!;

        var guard = Assert.Single(result.Curves);
        Assert.Equal(Fan1, Assert.Single(guard.Outputs).Id);
        Assert.Equal(new[] { Fan1 }, result.ManualDrops);
    }

    [Fact]
    public void ASecondHeal_AddsToTheSameCurve()
    {
        var input = Input(T1Curves());
        var first = CoolingConfigLint.Heal(input, CoolingConfigLint.Analyze(input))!;

        var extra = new List<FanChannel>(T1Channels()) { Mobo("/lpc/it8696e/0/control/5", "Fan #6") };
        var second = new LintInput
        {
            Curves = first.Curves,
            Channels = extra,
            Sources = Sources(),
            ManualSpeeds = new Dictionary<string, int> { ["/lpc/it8696e/0/control/5"] = 10 },
            LimitC = 95,
        };
        var result = CoolingConfigLint.Heal(second, CoolingConfigLint.Analyze(second))!;

        Assert.Single(result.Curves, c => c.Id == CoolingConfigLint.GuardCurveId);
        Assert.Equal(5, result.Curves.Single(c => c.Id == CoolingConfigLint.GuardCurveId).Outputs.Count);
    }

    [Fact]
    public void LeftoverPerChannelCurvesFromAnEarlierDesign_AreRemovedAndTheirChannelsJoinTheSharedCurve()
    {
        var curves = new List<CurveDocument>
        {
            new() { Id = "guard-safe-cpu", Name = "x", Type = "Graph" },
            new() { Id = "guard-mix-" + Fan1, Name = "x", Type = "Mixed", Outputs = { new CurveOutputDocument { Id = Fan1, Type = "Fan" } } },
            new() { Id = "guard-manual-" + Followers[0], Name = "x", Type = "Flat", Flat = new FlatCurveData { Speed = 20 } },
        };
        var input = Input(curves);
        var result = CoolingConfigLint.Heal(input, new List<LintHazard>())!;

        Assert.DoesNotContain(result.Curves, c => c.Id.StartsWith("guard-mix-") || c.Id.StartsWith("guard-manual-") || c.Id == "guard-safe-cpu");
        Assert.Contains(Fan1, result.Curves.Single(c => c.Id == CoolingConfigLint.GuardCurveId).Outputs.Select(o => o.Id));
    }

    [Fact]
    public void TheSharedCurve_IsLintedByContent_AnIntactOnePassesAndABrokenOneIsFlaggedAndRebuilt()
    {
        var input = Input(T1Curves());
        var healed = CoolingConfigLint.Heal(input, CoolingConfigLint.Analyze(input))!;
        var after = new LintInput { Curves = healed.Curves, Channels = input.Channels, Sources = input.Sources, LimitC = input.LimitC };
        Assert.Empty(CoolingConfigLint.Analyze(after));

        // A hand edit that drops the ceiling below the stop speed at the limit.
        var broken = healed.Curves.Select(CoolingConfigLint.CloneCurve).ToList();
        broken.Single(c => c.Id == CoolingConfigLint.GuardCurveId).Graph!.Points.ForEach(p => p.Speed = 10);
        var brokenInput = new LintInput { Curves = broken, Channels = input.Channels, Sources = input.Sources, LimitC = input.LimitC };
        var hazards = CoolingConfigLint.Analyze(brokenInput);
        Assert.Equal(4, hazards.Count);
        Assert.All(hazards, h => Assert.Equal(CoolingHazardKinds.LowCeiling, h.Kind));

        var rebuilt = CoolingConfigLint.Heal(brokenInput, hazards)!;
        var guard = rebuilt.Curves.Single(c => c.Id == CoolingConfigLint.GuardCurveId);
        Assert.Equal(100, guard.Graph!.Points[^1].Speed);
        Assert.Equal(4, guard.Outputs.Count);
        Assert.Empty(CoolingConfigLint.Analyze(new LintInput { Curves = rebuilt.Curves, Channels = input.Channels, Sources = input.Sources, LimitC = input.LimitC }));
    }

    [Fact]
    public void Heal_DoesNotMutateTheInputCurves()
    {
        var curves = T1Curves();
        var before = Json(curves);
        var input = Input(curves);
        CoolingConfigLint.Heal(input, CoolingConfigLint.Analyze(input));
        Assert.Equal(before, Json(curves));
    }

    [Fact]
    public void Heal_WithoutACpuTemperatureSource_IsNotAvailable()
    {
        var input = new LintInput { Curves = T1Curves(), Channels = T1Channels(), Sources = new List<TemperatureSource>() };
        Assert.Null(CoolingConfigLint.Heal(input, CoolingConfigLint.Analyze(input)));
    }

    [Fact]
    public void ControllerHealThenUndo_RestoresTheSnapshotExactly()
    {
        var fans = new LintFans(T1Channels(), Sources());
        var store = new InMemoryConfigStore();
        store.Update(s => s.Cooling.Curves.AddRange(T1Curves()));
        var before = Json(store.Load().Cooling.Curves);
        var controller = new ThermalGuardController(fans, store);

        var healed = controller.HealNow(automatic: false);

        Assert.True(healed.UndoAvailable);
        Assert.Equal(4, healed.Channels.Count);
        Assert.NotEqual(before, Json(store.Load().Cooling.Curves));

        var undone = controller.Undo();

        Assert.False(undone.UndoAvailable);
        Assert.Empty(undone.Channels);
        Assert.Equal(before, Json(store.Load().Cooling.Curves));
    }

    [Fact]
    public void ControllerHeal_WithANullCurveEntry_HealsAndSnapshotsWithoutIt()
    {
        var fans = new LintFans(T1Channels(), Sources());
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Cooling.Curves.Add(null!);
            s.Cooling.Curves.AddRange(T1Curves());
        });
        var controller = new ThermalGuardController(fans, store);

        var healed = controller.HealNow(automatic: false);

        Assert.True(healed.UndoAvailable);
        Assert.Equal(4, healed.Channels.Count);
        var cooling = store.Load().Cooling;
        Assert.DoesNotContain(null, cooling.Curves);
        Assert.DoesNotContain(null, cooling.HealSnapshot!);
    }

    [Fact]
    public void ControllerHeal_AfterATripAlsoTakesWeakCurves_AFixFromTheSavePromptDoesNot()
    {
        var fans = new LintFans(T1Channels(), Sources());
        var store = new InMemoryConfigStore();
        store.Update(s => s.Cooling.Curves.Add(Graph("quiet", "/amdcpu/0/temperature/2", Fan1, (30, 20), (95, 50))));
        var controller = new ThermalGuardController(fans, store);

        Assert.Empty(controller.HealNow(automatic: false).Channels);
        Assert.Equal(Fan1, Assert.Single(controller.HealNow(automatic: true).Channels).Id);
    }

    [Fact]
    public void GuardState_ListsTheSavedConfigsHazards_FromWhatTheLastTickSaw()
    {
        var fans = new LintFans(T1Channels(), Sources());
        var store = new InMemoryConfigStore();
        store.Update(s => s.Cooling.Curves.AddRange(T1Curves()));
        var controller = new ThermalGuardController(fans, store);
        Assert.Empty(controller.GetState().Hazards);

        var settings = store.Load();
        controller.Evaluate(0, settings, settings.Cooling.Curves, new Dictionary<string, int>(), T1Channels(), Sources());
        var hazards = controller.GetState().Hazards;
        Assert.Equal(4, hazards.Count);
        Assert.All(hazards, h => Assert.Equal(CoolingHazardKinds.FollowsStoppableSource, h.Kind));

        store.Update(s => s.Cooling.CurveLintWarnings = false);
        Assert.Empty(controller.GetState().Hazards);

        store.Update(s => s.Cooling.CurveLintWarnings = true);
        controller.NotifyIdle();
        Assert.Empty(controller.GetState().Hazards);
    }

    [Fact]
    public void ControllerLint_ReportsHazardsAndFixAvailability()
    {
        var fans = new LintFans(T1Channels(), Sources());
        var store = new InMemoryConfigStore();
        var controller = new ThermalGuardController(fans, store);
        var body = new SetCurvesBody { Curves = T1Curves().Select(CurveWireMapper.ToWire).ToList() };

        var response = controller.Lint(body);

        Assert.Equal(4, response.Hazards.Count);
        Assert.True(response.FixAvailable);
        Assert.Contains(response.Hazards, h => h.Kind == CoolingHazardKinds.FollowsStoppableSource && h.RootId == GpuFan);
    }

    private static CurveDocument Graph(string id, string sensor, string output, params (double Temp, double Speed)[] points) => new()
    {
        Id = id,
        Name = id,
        Type = "Graph",
        Input = new CurveInputDocument { Id = sensor, Type = "Temperature" },
        Outputs = { new CurveOutputDocument { Id = output, Type = "Fan" } },
        Graph = new GraphCurveData { Points = points.Select(p => new Nexus.Service.Persistence.GraphPoint { Temp = p.Temp, Speed = p.Speed }).ToList() },
    };

    private sealed class LintFans : IFanControlProvider
    {
        private readonly List<FanChannel> _channels;
        private readonly List<TemperatureSource> _sources;
        public LintFans(List<FanChannel> channels, List<TemperatureSource> sources)
        {
            _channels = channels;
            _sources = sources;
        }
        public IReadOnlyList<FanChannel> GetFanChannels() => _channels;
        public IReadOnlyList<TemperatureSource> GetTemperatureSources() => _sources;
        public float? ReadTemperature(string sensorId) => null;
        public int SetFanSpeed(string channelId, int dutyPercent) => dutyPercent;
        public void DriveFanSpeed(string channelId, int dutyPercent) { }
        public void ReleaseFan(string channelId) { }
        public void ReleaseAll() { }
        public System.Threading.Tasks.Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, System.IProgress<FanCalibrationProgress> progress, System.Threading.CancellationToken ct)
            => System.Threading.Tasks.Task.FromResult<IReadOnlyList<FanCalibration>>(new List<FanCalibration>());
    }

    [Fact]
    public void AnAutomaticHealRecordsTheChannelCountAndAManualOneDoesNot()
    {
        using var capture = new Nexus.Service.Tests.Monitoring.Events.HandledEventsCapture();
        var fans = new LintFans(T1Channels(), Sources());
        var store = new InMemoryConfigStore();
        store.Update(s => s.Cooling.Curves.Add(Graph("quiet", "/amdcpu/0/temperature/2", Fan1, (30, 20), (95, 50))));
        var controller = new ThermalGuardController(fans, store);

        controller.HealNow(automatic: false);
        Assert.Empty(capture.Of("auto.fan-curve-healed"));

        controller.HealNow(automatic: true);

        Assert.Equal("1", Assert.Single(capture.Of("auto.fan-curve-healed")).Detail);
    }
}
