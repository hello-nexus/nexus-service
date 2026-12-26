using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Nexus.Service.Devices;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.Devices;

/// <summary>v34: every user keeps the Lian Li state of the build they upgrade from. Loads real captured settings files through <see cref="JsonConfigStore"/>.</summary>
[Collection("ExperimentalUnlock")]
public sealed class LianLiStableMigrationTests : IDisposable
{
    private const string StableCapture = "v27-3.1.7";
    private const string BetaCapture = "v29-dev";
    private const string EdgeHub = "lianli-edge-hub-adv";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-lianli-v34-" + Guid.NewGuid().ToString("N"));

    public LianLiStableMigrationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        DeviceControlPolicy.ExperimentalUnlocked = true;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    public static IEnumerable<object[]> States() => new[]
    {
        new object[] { "never-set", Array.Empty<string>(), Array.Empty<string>() },
        new object[] { "on", new[] { "lianli" }, Array.Empty<string>() },
        new object[] { "off", Array.Empty<string>(), new[] { "lianli" } },
        new object[] { "several", new[] { "lianli", "lianli2", "lianli-wireless", "lianli-screen88", EdgeHub }, new[] { "lianli-tl" } },
        new object[] { "edge-hub-off", Array.Empty<string>(), new[] { EdgeHub } },
        new object[] { "no-lian-li", new[] { "nzxt-kraken" }, new[] { "cnvs" } },
    };

    [Theory]
    [MemberData(nameof(States))]
    public void Upgrading_from_a_stable_build_keeps_every_lian_li_device_off_and_flags_the_notice(string label, string[] enabled, string[] disabled)
    {
        var path = Seed(StableCapture, enabled, disabled);

        var loaded = Load(path);

        Assert.True(loaded.Devices.LianLiAvailableNotice, label);
        Assert.DoesNotContain(loaded.Devices.NexusControlEnabled, h => h.StartsWith("lianli", StringComparison.Ordinal));
        Assert.Equal(enabled.Where(h => !h.StartsWith("lianli", StringComparison.Ordinal)), loaded.Devices.NexusControlEnabled);
        foreach (var unlocked in new[] { false, true })
        {
            var gate = Gate(path, unlocked);
            Assert.All(AllLianLi(), h => Assert.False(gate.IsEnabled(h), $"{label}: {h} on (unlocked={unlocked})"));
            Assert.Equal(enabled.Contains("nzxt-kraken"), gate.IsEnabled("nzxt-kraken"));
        }
    }

    [Theory]
    [MemberData(nameof(States))]
    public void Upgrading_from_a_beta_build_keeps_what_it_ran(string label, string[] enabled, string[] disabled)
    {
        var path = Seed(BetaCapture, enabled, disabled);
        var before = Gate(path, unlocked: true, load: false);
        var expected = AllLianLi().ToDictionary(h => h, before.IsEnabled);

        var loaded = Load(path);

        Assert.False(loaded.Devices.LianLiAvailableNotice, label);
        Assert.Equal(enabled, loaded.Devices.NexusControlEnabled);
        Assert.Equal(disabled, loaded.Devices.NexusControlDisabled);
        foreach (var unlocked in new[] { false, true })
        {
            var gate = Gate(path, unlocked);
            Assert.All(AllLianLi(), h => Assert.Equal(expected[h], gate.IsEnabled(h)));
        }
        // The EDGE Hub ran by default on the beta build, so it keeps running unless the user turned it off.
        Assert.Equal(!disabled.Contains(EdgeHub), expected[EdgeHub]);
    }

    [Theory]
    [InlineData("v3.1.12", "production", true)]
    [InlineData("3.1.0", "production", true)]
    [InlineData("v3.0.24", "production", false)]
    [InlineData("3.1.12", "beta", true)]
    [InlineData("v3.1.13-beta.1", "production", false)]
    [InlineData("3.1.14-alpha.2.zivery", "beta", false)]
    [InlineData("99.0.0-dev", "production", false)]
    [InlineData("v99.0.0", "production", false)]
    [InlineData("", "production", true)]
    [InlineData("", "beta", false)]
    [InlineData("garbage", "beta", false)]
    public void The_source_build_comes_from_the_stored_last_run_version_then_the_channel(string lastRun, string channel, bool stable)
    {
        Assert.Equal(stable, LianLiStableMigration.UpgradesFromStableBuild(new UpdateSettings { LastRunVersion = lastRun, UpdateChannel = channel }));
    }

    [Theory]
    [InlineData("lianli,lianli-wireless", false)]
    [InlineData("strimer,lianli", true)]
    [InlineData("strimer", true)]
    public void A_stable_install_that_whitelisted_l_connect_under_the_lock_keeps_it_running(string enabled, bool strimerChosen)
    {
        var path = Seed(StableCapture, enabled.Split(','), Array.Empty<string>(), json =>
        {
            json["ui"]!["conflictAutoKillExclusions"] = new JsonArray("lian-li-l-connect");
            json["devices"]!["betaLockWhitelisted"] = new JsonArray("lian-li-l-connect");
        });
        DeviceControlPolicy.ExperimentalUnlocked = false;

        var loaded = Load(path);

        Assert.Contains("lian-li-l-connect", loaded.Ui.ConflictAutoKillExclusions);
        Assert.DoesNotContain(loaded.Devices.NexusControlEnabled, h => h.StartsWith("lianli", StringComparison.Ordinal));
        // A still-locked Strimer choice keeps the lock's marker, so a later beta build takes L-Connect as it always did.
        Assert.Equal(strimerChosen, loaded.Devices.BetaLockWhitelisted.Contains("lian-li-l-connect"));

        DeviceControlPolicy.ExperimentalUnlocked = true;
        var onBeta = Load(path);

        Assert.Equal(!strimerChosen, onBeta.Ui.ConflictAutoKillExclusions.Contains("lian-li-l-connect"));
        Assert.Empty(onBeta.Devices.BetaLockWhitelisted);
    }

    [Fact]
    public void An_unreadable_update_section_leaves_the_source_build_undetermined_and_changes_nothing()
    {
        var path = Seed(BetaCapture, new[] { "lianli-wireless" }, Array.Empty<string>(), json => json["update"] = 5);

        var loaded = Load(path);

        Assert.False(loaded.Devices.LianLiAvailableNotice);
        Assert.Equal(new[] { "lianli-wireless" }, loaded.Devices.NexusControlEnabled);
        Assert.DoesNotContain(EdgeHub, loaded.Devices.NexusControlDisabled);
    }

    [Fact]
    public void Turning_a_lian_li_device_on_retires_the_notice()
    {
        var path = Seed(StableCapture, Array.Empty<string>(), Array.Empty<string>());
        using var store = new JsonConfigStore(path);
        var gate = new DeviceControlGate(store);
        Assert.True(store.Load().Devices.LianLiAvailableNotice);

        gate.SetEnabled("nzxt-kraken", true);
        Assert.True(store.Load().Devices.LianLiAvailableNotice);
        gate.SetEnabled("lianli-wireless", true);
        gate.SetEnabled("lianli-wireless", false);

        Assert.False(store.Load().Devices.LianLiAvailableNotice);
    }

    [Theory]
    [InlineData(StableCapture, null)]
    [InlineData(BetaCapture, true)]
    public void A_lian_li_screen_held_as_a_secondary_monitor_follows_the_source_build(string capture, bool? expected)
    {
        var path = Seed(capture, Array.Empty<string>(), Array.Empty<string>(), json => json["panelDevices"] = new JsonObject
        {
            ["screen88"] = new JsonObject { ["secondaryMonitor"] = true, ["capabilities"] = new JsonObject { ["family"] = "lianli-screen88" } },
            ["zmatrices"] = new JsonObject { ["secondaryMonitor"] = true, ["capabilities"] = new JsonObject { ["family"] = "zmatrices-lcd" } },
        });

        var loaded = Load(path);

        Assert.Equal(expected, loaded.PanelDevices["screen88"].SecondaryMonitor);
        Assert.True(loaded.PanelDevices["zmatrices"].SecondaryMonitor);
    }

    [Fact]
    public void An_unreadable_file_resets_to_the_new_install_defaults_without_the_notice()
    {
        var dir = Path.Combine(_dir, "corrupt");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        File.WriteAllText(path, "{ not json");

        var loaded = Load(path);

        Assert.False(loaded.Devices.LianLiAvailableNotice);
        Assert.DoesNotContain(EdgeHub, loaded.Devices.NexusControlDisabled);
    }

    [Fact]
    public void One_unreadable_update_field_still_reads_the_build_the_install_last_ran()
    {
        var path = Seed(StableCapture, new[] { "lianli-wireless" }, Array.Empty<string>(), json =>
        {
            json["update"]!["lastRunVersion"] = "3.1.12";
            json["update"]!["autoUpdateEnabled"] = "broken";
            json["update"]!["updateChannel"] = new JsonArray(1);
        });

        var loaded = Load(path);

        Assert.True(loaded.Devices.LianLiAvailableNotice);
        Assert.Empty(loaded.Devices.NexusControlEnabled);
        Assert.Contains(EdgeHub, loaded.Devices.NexusControlDisabled);
    }

    [Fact]
    public void It_runs_once_and_a_second_load_changes_nothing()
    {
        var path = Seed(StableCapture, new[] { "lianli" }, Array.Empty<string>());
        Load(path);
        var afterFirst = File.ReadAllText(path);

        var loaded = Load(path);

        Assert.Equal(afterFirst, File.ReadAllText(path));
        Assert.Equal(NexusSettings.CurrentSchemaVersion, loaded.SchemaVersion);
        Assert.True(loaded.Devices.LianLiAvailableNotice);
    }

    [Fact]
    public void A_settings_file_already_at_v34_is_left_alone()
    {
        var path = Seed(StableCapture, new[] { "lianli" }, Array.Empty<string>(), json => json["schemaVersion"] = LianLiStableMigration.SchemaVersion);

        var loaded = Load(path);

        Assert.Contains("lianli", loaded.Devices.NexusControlEnabled);
        Assert.False(loaded.Devices.LianLiAvailableNotice);
    }

    [Fact]
    public void A_fresh_install_gets_no_notice_and_the_new_install_defaults()
    {
        var store = new JsonConfigStore(Path.Combine(_dir, "settings.json"));
        var gate = new DeviceControlGate(store);

        Assert.False(store.Load().Devices.LianLiAvailableNotice);
        Assert.All(AllLianLi().Where(h => h != EdgeHub), h => Assert.False(gate.IsEnabled(h)));
        Assert.True(gate.IsEnabled(EdgeHub));
        store.Dispose();
    }

    private static IEnumerable<string> AllLianLi() => LianLiStableMigration.Handlers.Concat(new[] { "lianli2", "lianli3" });

    private string Seed(string capture, string[] enabled, string[] disabled, Action<JsonObject>? edit = null)
    {
        var source = Path.Combine(AppContext.BaseDirectory, "Fixtures", "upgrade", capture, "settings.json");
        var json = JsonNode.Parse(File.ReadAllText(source))!.AsObject();
        var devices = json["devices"]!.AsObject();
        devices["nexusControlEnabled"] = new JsonArray(enabled.Select(h => (JsonNode)JsonValue.Create(h)!).ToArray());
        devices["nexusControlDisabled"] = new JsonArray(disabled.Select(h => (JsonNode)JsonValue.Create(h)!).ToArray());
        edit?.Invoke(json);
        var dir = Path.Combine(_dir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        File.WriteAllText(path, json.ToJsonString());
        return path;
    }

    private static NexusSettings Load(string path)
    {
        using var store = new JsonConfigStore(path);
        var loaded = store.Load();
        store.FlushNow();
        return loaded;
    }

    // load: false reads the stored lists as the source build saw them, without the v34 pass.
    private static DeviceControlGate Gate(string path, bool unlocked, bool load = true)
    {
        DeviceControlPolicy.ExperimentalUnlocked = unlocked;
        var settings = load ? Load(path) : System.Text.Json.JsonSerializer.Deserialize(File.ReadAllText(path), Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings)!;
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Devices.NexusControlEnabled = settings.Devices.NexusControlEnabled.ToList();
            s.Devices.NexusControlDisabled = settings.Devices.NexusControlDisabled.ToList();
        });
        return new DeviceControlGate(store);
    }
}
