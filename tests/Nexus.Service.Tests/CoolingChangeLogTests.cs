using Nexus.Service.Cooling;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Persistence;

namespace Nexus.Service.Tests;

public sealed class CoolingChangeLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-test-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonConfigStore _store;
    private readonly FakeFans _fans = new();
    private readonly List<string> _lines = new();

    public CoolingChangeLogTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new JsonConfigStore(Path.Combine(_dir, "settings.json"));
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private void StartSeeded()
    {
        FanProfiles.SeedDefaultPresetCurves(_fans, _store);
        _ = new CoolingChangeLog(_store, _lines.Add);
    }

    private void AddCurve(string id, string name, params string[] fans) => _store.Update(s => s.Cooling.Curves.Add(new CurveDocument
    {
        Id = id,
        Name = name,
        Type = "Flat",
        Outputs = fans.Select(f => new CurveOutputDocument { Id = f, Type = "Fan" }).ToList(),
    }));

    private void Attach(string fan, string curveId) =>
        _store.Update(s => s.Cooling.Curves.Single(c => c.Id == curveId).Outputs.Add(new CurveOutputDocument { Id = fan, Type = "Fan" }));

    [Fact]
    public void BlankInstall_LogsTheDefaultPresetOnce()
    {
        _ = new CoolingChangeLog(_store, _lines.Add);
        Assert.Equal(new[] { "[cooling] preset none -> off, cause: install default" }, _lines);

        // The next start finds the preset curves seeded.
        FanProfiles.SeedDefaultPresetCurves(_fans, _store);
        _lines.Clear();
        _ = new CoolingChangeLog(_store, _lines.Add);
        Assert.Empty(_lines);
    }

    [Fact]
    public void PresetApply_LogsThePresetAndEachFanWithTheCause()
    {
        StartSeeded();

        using (CoolingChangeCause.Begin(CoolingChangeCause.User))
        {
            FanProfiles.Apply("balanced", _fans, _store);
        }

        Assert.Equal(new[]
        {
            "[cooling] preset off -> balanced, cause: user",
            "[cooling] fan fan1 curve none -> balanced, cause: user",
            "[cooling] fan fan2 curve none -> balanced, cause: user",
        }, _lines);
    }

    [Fact]
    public void ReapplyingTheSamePreset_LogsNothing()
    {
        StartSeeded();
        FanProfiles.Apply("balanced", _fans, _store);
        _lines.Clear();

        using (CoolingChangeCause.Begin(CoolingChangeCause.StartupRestore))
        {
            FanProfiles.Apply("balanced", _fans, _store);
        }

        Assert.Empty(_lines);
    }

    [Fact]
    public void SpeedOffsetCurveEditAndRename_LogNothing()
    {
        StartSeeded();
        AddCurve("c1", "Night", "fan1");
        _lines.Clear();

        for (var duty = 30; duty < 60; duty++)
        {
            _store.Update(s => s.Cooling.ManualSpeeds["fan2"] = duty);
        }
        _store.Update(s => s.Cooling.FanOffsets["fan1"] = 5);
        _store.Update(s =>
        {
            var curve = s.Cooling.Curves.Single(c => c.Id == "c1");
            curve.Name = "Late night";
            curve.Flat = new FlatCurveData { Speed = 70 };
        });
        _store.Update(s => s.StartupDelaySeconds = 5);

        Assert.Empty(_lines);
    }

    [Fact]
    public void ChangeInSeveralUpdates_IsLoggedOnceWithTheFinalValue()
    {
        StartSeeded();
        AddCurve("c1", "Night", "fan1");
        AddCurve("c2", "Day");
        _lines.Clear();

        using (CoolingChangeCause.Begin(CoolingChangeCause.User))
        {
            FanProfiles.DetachFanFromCurves("fan1", _store);
            Attach("fan1", "c2");
            Assert.Empty(_lines);
        }

        Assert.Equal(new[] { "[cooling] fan fan1 curve «r1:curve|Night (c1)» -> «r1:curve|Day (c2)», cause: user" }, _lines);
    }

    [Fact]
    public void FanMovedToAManualSpeed_SaysSo()
    {
        StartSeeded();
        AddCurve("c1", "Night", "fan1");
        _lines.Clear();

        using (CoolingChangeCause.Begin(CoolingChangeCause.User))
        {
            FanProfiles.DetachFanFromCurves("fan1", _store);
            _store.Update(s => s.Cooling.ManualSpeeds["fan1"] = 45);
        }

        Assert.Equal(new[] { "[cooling] fan fan1 curve «r1:curve|Night (c1)» -> none (manual speed), cause: user" }, _lines);
    }

    [Fact]
    public void FanReleasedToAuto_DoesNotKeepTheManualLabel()
    {
        StartSeeded();
        AddCurve("c1", "Night", "fan1");
        _store.Update(s => s.Cooling.ManualSpeeds["fan1"] = 45);
        _lines.Clear();

        using (CoolingChangeCause.Begin(CoolingChangeCause.User))
        {
            FanProfiles.DetachFanFromCurves("fan1", _store);
            _store.Update(s => s.Cooling.ManualSpeeds.Remove("fan1"));
        }

        Assert.Equal(new[] { "[cooling] fan fan1 curve «r1:curve|Night (c1)» -> none, cause: user" }, _lines);
    }

    [Fact]
    public void NullCoolingSettings_DoNotStopStartup()
    {
        _store.Update(s =>
        {
            s.Cooling.Curves = null!;
            s.Cooling.ManualSpeeds = null!;
            s.Cooling.Presets = null!;
            s.Cooling.ActivePresetId = "p1";
        });
        _ = new CoolingChangeLog(_store, _lines.Add);
        _store.Update(s => s.Cooling = null!);
        _ = new CoolingChangeLog(_store, _lines.Add);
    }

    [Fact]
    public void SwitchingBetweenSavedPresets_IsAPresetChange()
    {
        StartSeeded();
        _store.Update(s =>
        {
            s.Cooling.Presets.Add(new CoolingPreset { Id = "p1", Name = "Quiet", Mode = "silent" });
            s.Cooling.Presets.Add(new CoolingPreset { Id = "p2", Name = "Quieter", Mode = "silent" });
        });
        CoolingPresets.Activate("p1", _store, _fans);
        _lines.Clear();

        using (CoolingChangeCause.Begin(CoolingChangeCause.UserKey))
        {
            CoolingPresets.Activate("p2", _store, _fans);
        }

        Assert.Equal(new[]
        {
            "[cooling] preset silent (saved preset «r1:cooling-preset|Quiet») -> silent (saved preset «r1:cooling-preset|Quieter»), cause: user (deck key or hotkey)",
        }, _lines);
    }

    [Fact]
    public void InnerScopeNamesTheCause()
    {
        StartSeeded();

        using (CoolingChangeCause.Begin(CoolingChangeCause.User))
        {
            using (CoolingChangeCause.Begin(CoolingChangeCause.ForProfileSwitch("route")))
            {
                _store.Update(s => s.Cooling.ActivePreset = "turbo");
            }
        }

        Assert.Equal(new[] { "[cooling] preset off -> turbo, cause: user (profile switch)" }, _lines);
    }

    [Fact]
    public async Task WorkThatOutlivesItsScope_IsNotBlamedOnIt()
    {
        StartSeeded();
        var scopeEnded = new TaskCompletionSource();
        Task background;
        using (CoolingChangeCause.Begin(CoolingChangeCause.User))
        {
            background = Task.Run(async () =>
            {
                await scopeEnded.Task;
                _store.Update(s => s.Cooling.ActivePreset = "max");
            });
        }
        scopeEnded.SetResult();
        await background;

        Assert.Equal(new[] { "[cooling] preset off -> max, cause: unknown" }, _lines);
    }

    [Fact]
    public void UpdateFromAnotherFlow_DoesNotTakeOverAnOpenScopesChange()
    {
        StartSeeded();
        AddCurve("c1", "Night", "fan1");
        _lines.Clear();

        using (CoolingChangeCause.Begin(CoolingChangeCause.User))
        {
            _store.Update(s => s.Cooling.ActivePreset = "silent");
            FanProfiles.DetachFanFromCurves("fan1", _store);
            OnAnotherFlow(() => _store.Update(s => s.StartupDelaySeconds = 5));
            OnAnotherFlow(() =>
            {
                using (CoolingChangeCause.Begin(CoolingChangeCause.StartupRestore))
                {
                    _store.Update(s => s.StartupDelaySeconds = 6);
                }
            });
            Assert.Empty(_lines);
            _store.Update(s => s.Cooling.ManualSpeeds["fan1"] = 45);
        }

        Assert.Equal(new[]
        {
            "[cooling] preset off -> silent, cause: user",
            "[cooling] fan fan1 curve «r1:curve|Night (c1)» -> none (manual speed), cause: user",
        }, _lines);
    }

    [Fact]
    public void InterleavedChanges_EachKeepTheirOwnCauseAndValues()
    {
        StartSeeded();

        using (CoolingChangeCause.Begin(CoolingChangeCause.User))
        {
            _store.Update(s => s.Cooling.ActivePreset = "silent");
            OnAnotherFlow(() =>
            {
                using (CoolingChangeCause.Begin(CoolingChangeCause.ThermalGuard))
                {
                    _store.Update(s => s.Cooling.ActivePreset = "custom");
                }
            });
            _store.Update(s => s.Cooling.ActivePreset = "off");
        }

        Assert.Equal(new[]
        {
            "[cooling] preset silent -> custom, cause: automation (thermal guard)",
            "[cooling] preset off -> silent, cause: user",
            "[cooling] preset custom -> off, cause: user",
        }, _lines);
    }

    [Fact]
    public void ConcurrentFlows_AreNeverCreditedWithEachOthersChanges()
    {
        StartSeeded();
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        _ = new CoolingChangeLog(_store, lines.Enqueue);

        void Toggle(string fan, string cause)
        {
            for (var i = 0; i < 300; i++)
            {
                using (CoolingChangeCause.Begin(cause))
                {
                    _store.Update(s => s.Cooling.Curves.Add(new CurveDocument { Id = fan, Name = fan, Outputs = { new CurveOutputDocument { Id = fan } } }));
                }
                using (CoolingChangeCause.Begin(cause))
                {
                    _store.Update(s => s.Cooling.Curves.RemoveAll(c => c.Id == fan));
                }
            }
        }
        var other = new Thread(() => Toggle("fanB", CoolingChangeCause.CloudSync));
        other.Start();
        Toggle("fanA", CoolingChangeCause.User);
        other.Join();

        Assert.Equal(1200, lines.Count);
        Assert.All(lines, l => Assert.EndsWith(l.Contains("fan fanA ") ? "cause: user" : "cause: automation (cloud sync)", l));
    }

    private static void OnAnotherFlow(Action work)
    {
        using (ExecutionContext.SuppressFlow())
        {
            Task.Run(work).Wait();
        }
    }

    [Fact]
    public void CurvesWithoutOutputs_DoNotBreakLaterSubscribers()
    {
        StartSeeded();
        var reached = false;
        _store.OnChanged += () => reached = true;

        _store.Update(s =>
        {
            s.Cooling.Curves.Add(new CurveDocument { Id = "bad", Outputs = null! });
            s.Cooling.Curves.Add(null!);
        });

        Assert.True(reached);
        Assert.Empty(_lines);
    }

    private sealed class FakeFans : IFanControlProvider
    {
        public IReadOnlyList<FanChannel> GetFanChannels() => new List<FanChannel>
        {
            new() { Id = "fan1", Name = "Fan 1" },
            new() { Id = "fan2", Name = "Fan 2" },
        };
        public IReadOnlyList<TemperatureSource> GetTemperatureSources() => new List<TemperatureSource>
        {
            new() { Id = "cpu-package", Name = "CPU Package", Category = "CPU" },
        };
        public float? ReadTemperature(string sensorId) => null;
        public int SetFanSpeed(string channelId, int dutyPercent) => dutyPercent;
        public void DriveFanSpeed(string channelId, int dutyPercent) { }
        public void ReleaseFan(string channelId) { }
        public void ReleaseAll() { }
        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds,
            IProgress<FanCalibrationProgress> progress,
            CancellationToken ct)
            => Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());
    }
}
