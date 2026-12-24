using System.Text.Json.Nodes;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Handlers;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Sensors;

namespace Nexus.Service.Tests.Lighting.Rgb;

/// <summary>A stuck RAM bus holds the RAM detectors off for the daemon of that run only: never in the real config, the settings or the Memory switch.</summary>
[Collection(StuckRamBusCollection.Name)]
public class OpenRgbStuckRamBusTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("openrgb-stuck-").FullName;
    private readonly string _dir;
    private readonly InMemoryConfigStore _store = new();
    private readonly DeviceControlGate _gate;
    private readonly RamBusState _bus = new();
    private bool _stuck;

    public OpenRgbStuckRamBusTests()
    {
        _dir = Path.Combine(_root, "openrgb-config");
        Directory.CreateDirectory(_dir);
        _gate = new DeviceControlGate(_store);
        _bus.Connect(() => _stuck, () => { });
    }

    public void Dispose()
    {
        // Back to the real directory for whatever runs next in this process.
        _stuck = false;
        Manager().PrepareConfig(_dir);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private OpenRgbProcessManager Manager(RamBusState? bus = null)
        => new(Path.Combine(_root, "missing"), _store, _gate, ramBus: bus ?? _bus) { ConfigDirOverride = _dir };

    private static JsonObject Read(string dir) => (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "OpenRGB.json")))!;

    private static bool IsOff(JsonNode detectors, string name) => detectors["detectors"]![name] is JsonValue v && !v.GetValue<bool>();

    private static void Write(string dir, string json) => File.WriteAllText(Path.Combine(dir, "OpenRGB.json"), json);

    private void AssertRealConfigClean()
    {
        var detectors = Read(_dir)["Detectors"]!;
        Assert.All(OpenRgbProcessManager.SmbusDramDetectors, name => Assert.False(IsOff(detectors, name), name));
        Assert.Empty(detectors["bus_disabled"] as JsonArray ?? new JsonArray());
    }

    [Fact]
    public void A_stuck_start_runs_on_a_copy_with_only_the_ram_detectors_off()
    {
        Manager().PrepareConfig(_dir);
        var healthy = Read(_dir);
        _stuck = true;

        var run = Manager().PrepareConfig(_dir);

        Assert.NotEqual(_dir, run);
        Assert.Equal(run, OpenRgbProcessManager.ActiveConfigDir);
        var detectors = (JsonObject)Read(run)["Detectors"]!;
        Assert.All(OpenRgbProcessManager.SmbusDramDetectors, name => Assert.True(IsOff(detectors, name), name));
        foreach (var name in OpenRgbProcessManager.SmbusDramDetectors)
        {
            ((JsonObject)detectors["detectors"]!).Remove(name);
        }
        Assert.True(JsonNode.DeepEquals(healthy["Detectors"], detectors));
        Assert.True(JsonNode.DeepEquals(healthy, Read(_dir)));
    }

    [Fact]
    public void Nothing_saved_holds_the_ram_detectors_off_while_stuck()
    {
        var before = System.Text.Json.JsonSerializer.Serialize(_store.Load(), Nexus.Service.Serialization.AppJsonContext.Default.NexusSettings);
        _stuck = true;
        var proc = Manager();

        proc.PrepareConfig(_dir);
        var pushed = JsonNode.Parse(proc.RefreshDetectorOverrides(out _)!)!;

        Assert.All(OpenRgbProcessManager.SmbusDramDetectors, name => Assert.True(IsOff(pushed, name), name));
        AssertRealConfigClean();
        Assert.Empty(proc.ResolveBusDisabledDetectors());
        Assert.True(_gate.IsEnabled(SmbusDramHandler.HandlerId));
        Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(_store.Load(), Nexus.Service.Serialization.AppJsonContext.Default.NexusSettings));
    }

    [Fact]
    public void A_restart_or_crash_on_a_healthy_bus_starts_with_the_ram_detectors_on()
    {
        _stuck = true;
        var run = Manager().PrepareConfig(_dir);
        // The daemon saves its whole settings, detectors included, then everything dies at once.
        Write(run, Read(run).ToJsonString());

        var next = Manager(new RamBusState()).PrepareConfig(_dir);

        Assert.Equal(_dir, next);
        Assert.False(Directory.Exists(run));
        AssertRealConfigClean();
    }

    [Fact]
    public void A_recovered_bus_gives_the_detectors_back_except_those_held_off_by_the_user()
    {
        _store.Update(s => s.Devices.OpenRgbDetectorExclusions = new(StringComparer.Ordinal)
        {
            ["x"] = new() { DetectorName = "Corsair DRAM" },
        });
        _stuck = true;
        var proc = Manager();
        proc.PrepareConfig(_dir);
        Assert.False(proc.RamScanOwed);

        _stuck = false;
        Assert.True(proc.RamDetectorsStale);
        _bus.ReportRecovered();
        Assert.True(proc.RamScanOwed);
        var pushed = JsonNode.Parse(proc.RefreshDetectorOverrides(out _)!)!;

        Assert.All(OpenRgbProcessManager.SmbusDramDetectors, name => Assert.Equal(name == "Corsair DRAM", IsOff(pushed, name)));
        Assert.False(proc.RamScanOwed);
        Assert.False(proc.RamDetectorsStale);
    }

    [Fact]
    public void Memory_off_keeps_the_ram_detectors_off_through_a_recovery()
    {
        _stuck = true;
        var proc = Manager();
        proc.PrepareConfig(_dir);
        _gate.SetEnabled(SmbusDramHandler.HandlerId, false);
        _stuck = false;
        _bus.ReportRecovered();

        var pushed = JsonNode.Parse(proc.RefreshDetectorOverrides(out _)!)!;

        Assert.All(OpenRgbProcessManager.SmbusDramDetectors, name => Assert.True(IsOff(pushed, name), name));
        Assert.Equal(OpenRgbProcessManager.SmbusDramDetectors.Length, ((JsonArray)pushed["bus_disabled"]!).Count);
    }

    [Fact]
    public void A_bus_that_gets_stuck_under_a_running_daemon_is_not_told_to_a_daemon_on_the_real_config()
    {
        var proc = Manager();
        proc.PrepareConfig(_dir);
        _stuck = true;

        var pushed = JsonNode.Parse(proc.RefreshDetectorOverrides(out _)!)!;

        Assert.All(OpenRgbProcessManager.SmbusDramDetectors, name => Assert.False(IsOff(pushed, name), name));
    }

    [Fact]
    public void A_recovery_while_the_launch_is_prepared_stays_owed()
    {
        var proc = Manager();
        // The bus recovers between the two reads PrepareConfig makes.
        _bus.Connect(() => { _bus.ReportRecovered(); return false; }, () => { });

        Assert.Equal(_dir, proc.PrepareConfig(_dir));
        Assert.True(proc.RamScanOwed);
    }

    [Fact]
    public void What_the_daemon_saved_during_a_stuck_run_comes_back_but_never_its_detectors()
    {
        Write(_dir, """{"Kept":{"a":1},"Edited":{"a":1},"Both":{"a":1}}""");
        Directory.CreateDirectory(Path.Combine(_dir, "profiles"));
        File.WriteAllText(Path.Combine(_dir, "profiles", "old.json"), "old");
        _stuck = true;
        var run = Manager().PrepareConfig(_dir);
        Assert.Equal("old", File.ReadAllText(Path.Combine(run, "profiles", "old.json")));

        var daemon = Read(run);
        daemon["Edited"] = JsonNode.Parse("""{"a":2}""");
        daemon["Both"] = JsonNode.Parse("""{"a":2}""");
        daemon["Added"] = 5;
        Write(run, daemon.ToJsonString());
        File.WriteAllText(Path.Combine(run, "held-devices.json"), "held");
        var real = Read(_dir);
        real["Both"] = JsonNode.Parse("""{"a":3}""");
        Write(_dir, real.ToJsonString());

        _stuck = false;
        Manager().PrepareConfig(_dir);

        var result = Read(_dir);
        Assert.Equal(1, result["Kept"]!["a"]!.GetValue<int>());
        Assert.Equal(2, result["Edited"]!["a"]!.GetValue<int>());
        Assert.Equal(3, result["Both"]!["a"]!.GetValue<int>());
        Assert.Equal(5, result["Added"]!.GetValue<int>());
        Assert.Null(result["LogManager"]);
        Assert.Equal("held", File.ReadAllText(Path.Combine(_dir, "held-devices.json")));
        AssertRealConfigClean();
    }

    [Theory]
    [InlineData("{}", "OpenRGB_#.log")]
    [InlineData("""{"LogManager":{"logfile":"mine_#.log"}}""", "mine_#.log")]
    public void Daemon_logs_stay_in_the_real_config_directory(string config, string expected)
    {
        Write(_dir, config);
        Directory.CreateDirectory(Path.Combine(_dir, "logs"));
        File.WriteAllText(Path.Combine(_dir, "logs", "OpenRGB_1.log"), "x");
        _stuck = true;

        var run = Manager().PrepareConfig(_dir);

        Assert.Equal(Path.Combine(_dir, "logs", expected), Read(run)["LogManager"]!["logfile"]!.GetValue<string>());
        Assert.False(Directory.Exists(Path.Combine(run, "logs")));
    }

    [Fact]
    public void An_unreadable_config_falls_back_to_the_real_directory()
    {
        Write(_dir, "{ torn");
        _stuck = true;
        var proc = Manager();

        Assert.Equal(_dir, proc.PrepareConfig(_dir));
        Assert.Equal("{ torn", File.ReadAllText(Path.Combine(_dir, "OpenRGB.json")));
        Assert.False(proc.RamDetectorsStale);
    }

    [Fact]
    public void A_daemon_left_on_the_copy_is_recognized_as_ours()
    {
        _stuck = true;
        var run = Manager().PrepareConfig(_dir);

        Assert.True(OpenRgbOrphanCleanup.IsNexusOwnedOpenRgbProcess(
            "/moved/openrgb-headless", new[] { "openrgb-headless", "--config", run }, "/opt/nexus/openrgb-headless", _dir, ignoreCase: false));
    }

    [Fact]
    public void Detectors_worked_out_for_a_stuck_launch_are_not_current_after_a_relaunch()
    {
        _stuck = true;
        var proc = Manager();
        proc.PrepareConfig(_dir);
        var pushed = JsonNode.Parse(proc.RefreshDetectorOverrides(out var launch)!)!;
        Assert.All(OpenRgbProcessManager.SmbusDramDetectors, name => Assert.True(IsOff(pushed, name), name));
        Assert.True(proc.IsCurrentLaunch(launch));

        _stuck = false;
        Assert.Equal(_dir, proc.PrepareConfig(_dir));

        Assert.False(proc.IsCurrentLaunch(launch));
        AssertRealConfigClean();
    }

    [Fact]
    public void A_relaunch_while_the_detectors_are_worked_out_voids_them()
    {
        _stuck = true;
        var proc = Manager();
        proc.PrepareConfig(_dir);
        var relaunched = false;
        _bus.Connect(() =>
        {
            if (!relaunched)
            {
                relaunched = true;
                _stuck = false;
                _bus.ReportRecovered();
                proc.PrepareConfig(_dir);
                return true;
            }
            return _stuck;
        }, () => { });

        Assert.Null(proc.RefreshDetectorOverrides(out var launch));

        Assert.True(relaunched);
        Assert.False(proc.IsCurrentLaunch(launch));
        Assert.False(proc.RamDetectorsStale);
    }

    [Fact]
    public void A_bus_stuck_again_after_a_recovery_makes_the_detectors_of_a_daemon_on_the_copy_stale()
    {
        _stuck = true;
        var proc = Manager();
        proc.PrepareConfig(_dir);
        _stuck = false;
        _bus.ReportRecovered();
        proc.RefreshDetectorOverrides(out _);
        Assert.False(proc.RamDetectorsStale);

        _stuck = true;
        Assert.True(proc.RamDetectorsStale);
        Assert.False(proc.RamScanOwed);
        var pushed = JsonNode.Parse(proc.RefreshDetectorOverrides(out _)!)!;

        Assert.All(OpenRgbProcessManager.SmbusDramDetectors, name => Assert.True(IsOff(pushed, name), name));
        Assert.False(proc.RamDetectorsStale);
    }

    [Fact]
    public void A_bus_that_gets_stuck_under_a_daemon_on_the_real_config_leaves_its_detectors_current()
    {
        var proc = Manager();
        proc.PrepareConfig(_dir);
        _stuck = true;
        Assert.False(proc.RamDetectorsStale);
    }

    [Fact]
    public void A_copy_that_cannot_be_brought_back_is_kept_until_a_start_that_can()
    {
        _stuck = true;
        var run = Manager().PrepareConfig(_dir);
        var daemon = Read(run);
        daemon["Added"] = 5;
        Write(run, daemon.ToJsonString());
        File.WriteAllText(Path.Combine(run, "held-devices.json"), "held");
        var obstacle = Path.Combine(_dir, "held-devices.json");
        Directory.CreateDirectory(obstacle);

        // Still stuck, but the copy holds unsaved settings: this start runs on the real config.
        Assert.Equal(_dir, Manager().PrepareConfig(_dir));
        Assert.Equal("held", File.ReadAllText(Path.Combine(run, "held-devices.json")));
        AssertRealConfigClean();

        Directory.Delete(obstacle);
        _stuck = false;
        Assert.Equal(_dir, Manager().PrepareConfig(_dir));

        Assert.False(Directory.Exists(run));
        Assert.Equal("held", File.ReadAllText(Path.Combine(_dir, "held-devices.json")));
        Assert.Equal(5, Read(_dir)["Added"]!.GetValue<int>());
        AssertRealConfigClean();
    }

    [Fact]
    public void An_unreadable_real_config_keeps_the_copy()
    {
        _stuck = true;
        var run = Manager().PrepareConfig(_dir);
        Write(_dir, "{ torn");
        _stuck = false;

        Assert.False(OpenRgbStuckRunConfig.Retire(_dir));

        Assert.True(File.Exists(Path.Combine(run, "OpenRGB.json")));
        Assert.Equal("{ torn", File.ReadAllText(Path.Combine(_dir, "OpenRGB.json")));
        Write(_dir, "{}");
    }

    [Fact]
    public void A_real_config_that_is_gone_is_restored_from_the_copy()
    {
        Write(_dir, """{"Kept":{"a":1}}""");
        _stuck = true;
        var run = Manager().PrepareConfig(_dir);
        var daemon = Read(run);
        daemon["Added"] = 5;
        Write(run, daemon.ToJsonString());
        File.Delete(Path.Combine(_dir, "OpenRGB.json"));
        _stuck = false;

        Manager().PrepareConfig(_dir);

        var result = Read(_dir);
        Assert.Equal(1, result["Kept"]!["a"]!.GetValue<int>());
        Assert.Equal(5, result["Added"]!.GetValue<int>());
        Assert.Null(result["LogManager"]);
        Assert.False(Directory.Exists(run));
        AssertRealConfigClean();
    }

    [Fact]
    public void A_stuck_verdict_dropped_by_a_rebuild_counts_as_one_recovery()
    {
        _stuck = true;
        var before = _bus.Capture();
        _bus.ReportIfDropped(before);
        Assert.Equal(0, _bus.Recoveries);

        _stuck = false;
        _bus.ReportIfDropped(before);
        _bus.ReportIfDropped(before);
        Assert.Equal(1, _bus.Recoveries);

        _bus.ReportIfDropped(_bus.Capture());
        _bus.ReportIfDropped(default);
        Assert.Equal(1, _bus.Recoveries);
    }

    [Fact]
    public void A_recheck_is_asked_for_only_while_stuck()
    {
        var asked = 0;
        _bus.Connect(() => _stuck, () => asked++);

        _bus.RequestRecheck();
        Assert.Equal(0, asked);

        _stuck = true;
        _bus.RequestRecheck();
        Assert.Equal(1, asked);
    }
}

/// <summary>The active config directory is process-wide, so these classes run one at a time.</summary>
[CollectionDefinition(Name)]
public class StuckRamBusCollection
{
    public const string Name = "StuckRamBus";
}
