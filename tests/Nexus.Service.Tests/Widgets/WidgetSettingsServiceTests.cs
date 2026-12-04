using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Models.Panel;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Persistence;
using Nexus.Service.Widgets;

namespace Nexus.Service.Tests.Widgets;

/// <summary>
/// Per-instance marketplace widget settings storage. Each placement carries
/// its own <see cref="PanelWidgetDto.Config"/> dictionary in the layout;
/// the service merges manifest defaults on read and writes overrides on
/// apply. Tests wire up a real <see cref="AppRegistry"/> against a
/// fixture manifest folder so registry behavior (schema gate, folder/id
/// match) is exercised end-to-end.
/// </summary>
public class WidgetSettingsServiceTests : IDisposable
{
    private const string AppId = "com.hellonexus.test";
    private const string InstanceId = "test-instance";
    private const string MarketplaceType = "app:" + AppId;

    private readonly string _tempDir;
    private readonly string _settingsPath;
    private readonly JsonConfigStore _store;
    private readonly AppRegistry _registry;

    public WidgetSettingsServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nexus-widget-settings-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_tempDir, "widgets-root"));
        _settingsPath = Path.Combine(_tempDir, "settings.json");
        _store = new JsonConfigStore(_settingsPath);
        var widgetsRoot = Path.Combine(_tempDir, "widgets-root");
        _registry = new AppRegistry(() => new[]
        {
            new AppInstallPaths.Root(widgetsRoot, AppInstallPaths.Source.User),
        });
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>
    /// Write a manifest fixture and seed a single placement in the dashboard
    /// layout. Returns a fresh <see cref="WidgetSettingsService"/> ready to use.
    /// </summary>
    private WidgetSettingsService SetupWidget(params (string Key, string DefaultJson)[] settings)
    {
        var widgetDir = Path.Combine(_tempDir, "widgets-root", AppId);
        Directory.CreateDirectory(widgetDir);
        File.WriteAllText(Path.Combine(widgetDir, "manifest.json"), BuildManifestJson(settings));
        File.WriteAllText(Path.Combine(widgetDir, "widget.mjs"), "export const mount = () => {};");

        _store.Update(s =>
        {
            s.Panel.DashboardLayout = new PanelLayoutDto
            {
                Pages =
                {
                    new PanelPageDto
                    {
                        Id = "page-1",
                        Widgets =
                        {
                            new PanelWidgetDto { Id = InstanceId, Type = MarketplaceType, Size = "2x2" },
                        },
                    },
                },
            };
        });

        _registry.Refresh();
        return new WidgetSettingsService(_store, _registry);
    }

    private static string BuildManifestJson((string Key, string DefaultJson)[] settings)
    {
        var settingsJson = new System.Text.StringBuilder();
        for (var i = 0; i < settings.Length; i++)
        {
            if (i > 0) settingsJson.Append(',');
            settingsJson.Append($"{{\"key\":\"{settings[i].Key}\",\"type\":\"string\",\"default\":{settings[i].DefaultJson}}}");
        }
        return $$"""
        {
          "schema": "nexus.app/1",
          "id": "{{AppId}}",
          "name": "Test Widget",
          "version": "1.0.0",
          "min_nexus_version": "0.0.0",
          "surfaces": ["dashboard"],
          "sizes": ["2x2"],
          "runtime": "sdk",
          "settings": [{{settingsJson}}]
        }
        """;
    }

    [Fact]
    public void An_instance_not_placed_yet_gets_the_named_apps_manifest_defaults()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""));
        Assert.Empty(svc.Get("not-placed-yet").Values);
        Assert.Equal("#ff8800", svc.Get("not-placed-yet", AppId).Values["color"].GetString());
        Assert.Empty(svc.Get("not-placed-yet", "com.unknown.app").Values);
    }

    [Fact]
    public void Editing_a_widget_in_one_orientation_leaves_the_other_orientations_copy_alone()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""));
        _store.Update(s =>
        {
            s.PanelDevices["strip"] = new PanelDeviceRecord
            {
                Id = "strip",
                Rotation = 90,
                Capabilities = new PanelDeviceCapabilities { Surface = PanelSurfaces.Monitor, CssWidth = 1920, CssHeight = 480, SupportsPortrait = true },
                Layout = new PanelLayoutDto { Pages = { new PanelPageDto { Id = "pg", Widgets = { new PanelWidgetDto { Id = "landscape-copy", Type = MarketplaceType, Size = "2x2" } } } } },
            };
            Nexus.Service.Panel.PanelLayoutSlotsMigration.Apply(s);
        });
        var strip = _store.Load().PanelDevices["strip"];
        var portraitId = strip.PortraitLayout!.Pages.Single().Widgets.Single().Id;
        var landscapeId = strip.Layout!.Pages.Single().Widgets.Single().Id;
        Assert.Equal("landscape-copy", portraitId);
        Assert.NotEqual(portraitId, landscapeId);

        Set(svc, portraitId, "#111111");
        Assert.Null(strip.Layout!.Pages.Single().Widgets.Single().Config);

        Set(svc, landscapeId, "#222222");
        Assert.Equal("#111111", strip.PortraitLayout!.Pages.Single().Widgets.Single().Config!["color"].GetString());
        Assert.Equal("#222222", strip.Layout.Pages.Single().Widgets.Single().Config!["color"].GetString());
    }

    [Fact]
    public void Patch_broadcasts_the_full_settings_on_the_instance_topic()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""), ("scale", "1"));
        var hub = new Nexus.Service.Sockets.MultiplexHub();
        WidgetSettingsServiceWiring.Wire(svc, hub);
        var captured = new List<(string Topic, byte[] Payload)>();
        hub.OnBroadcastForTest += (topic, payload) => captured.Add((topic, payload.ToArray()));
        using var sub = hub.AddTestSubscription("app-settings/" + InstanceId);

        Set(svc, InstanceId, "#111111");

        var frame = Assert.Single(captured);
        Assert.Equal("app-settings/" + InstanceId, frame.Topic);
        var json = System.Text.Encoding.UTF8.GetString(frame.Payload);
        Assert.Contains("\"values\":{", json);
        Assert.Contains("\"revision\":", json);
        Assert.Contains("\"color\":\"#111111\"", json);
        Assert.Contains("\"scale\":1", json);
    }

    [Fact]
    public void Patch_for_an_unknown_instance_does_not_broadcast()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""));
        _store.Update(_ => { });
        var raised = 0;
        svc.SettingsChanged += (_, _) => raised++;

        Set(svc, "no-such-instance", "#111111");

        Assert.Equal(0, raised);
    }

    [Fact]
    public void Revision_increases_per_write_and_get_never_reports_less()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""));
        var seen = new List<long>();
        svc.SettingsChanged += (_, d) => seen.Add(d.Revision);

        Set(svc, InstanceId, "#111111");
        Set(svc, InstanceId, "#222222");

        Assert.Equal(2, seen.Count);
        Assert.True(seen[1] > seen[0]);
        Assert.True(svc.Get(InstanceId).Revision >= seen[1]);
    }

    [Fact]
    public void Placement_removed_before_the_patch_applies_yields_no_frame()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""));
        var raised = 0;
        svc.SettingsChanged += (_, _) => raised++;
        _store.Update(s => s.Panel.DashboardLayout!.Pages.Single().Widgets.Clear());
        raised = 0;

        Set(svc, InstanceId, "#111111");

        Assert.Equal(0, raised);
    }

    [Fact]
    public void A_layout_write_that_changes_an_instances_config_broadcasts_it()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""));
        _store.Update(_ => { });
        var frames = new List<WidgetSettingsDocument>();
        svc.SettingsChanged += (_, d) => frames.Add(d);

        using var v = JsonDocument.Parse("\"#abcdef\"");
        _store.Update(s => s.Panel.DashboardLayout!.Pages.Single().Widgets.Single(w => w.Id == InstanceId).Config =
            new Dictionary<string, JsonElement> { ["color"] = v.RootElement.Clone() });

        var frame = Assert.Single(frames);
        Assert.Equal(InstanceId, frame.AppId);
        Assert.Equal("#abcdef", frame.Values["color"].GetString());
        Assert.True(frame.Revision > 0);
    }

    [Fact]
    public void After_priming_an_unrelated_store_write_broadcasts_nothing()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""));
        _store.Update(_ => { });
        var raised = 0;
        svc.SettingsChanged += (_, _) => raised++;

        _store.Update(s => s.Panel.DashboardLayout!.Pages.Single().Widgets.Single(w => w.Id == InstanceId).Size = "4x4");

        Assert.Equal(0, raised);
    }

    [Fact]
    public void Revision_stays_within_the_range_a_js_number_holds_exactly()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""));

        Set(svc, InstanceId, "#111111");

        Assert.InRange(svc.Get(InstanceId).Revision, 1L, 9007199254740991L);
    }

    [Fact]
    public void Writes_are_not_scanned_while_nobody_listens()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""));
        svc.HasListeners = () => false;
        var raised = 0;
        svc.SettingsChanged += (_, _) => raised++;

        using var v = JsonDocument.Parse("\"#abcdef\"");
        _store.Update(s => s.Panel.DashboardLayout!.Pages.Single().Widgets.Single(w => w.Id == InstanceId).Config =
            new Dictionary<string, JsonElement> { ["color"] = v.RootElement.Clone() });

        Assert.Equal(0, raised);
    }

    [Fact]
    public void A_write_to_a_playlist_stand_ins_remembered_config_broadcasts_it()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""));
        _store.Update(s =>
        {
            s.PanelDevices["q60dev"] = new PanelDeviceRecord
            {
                Id = "q60dev",
                Capabilities = new PanelDeviceCapabilities { Surface = PanelSurfaces.Monitor, CssWidth = 1920, CssHeight = 480 },
                Layout = new PanelLayoutDto { Pages = { new PanelPageDto { Id = "pg" } } },
            };
        });
        var standIn = "playlist:q60dev:" + MarketplaceType;
        using var first = JsonDocument.Parse("\"#123456\"");
        _store.Update(s => s.PanelDevices["q60dev"].Layout!.SingleWidgetConfigs =
            new Dictionary<string, Dictionary<string, JsonElement>> { [MarketplaceType] = new() { ["color"] = first.RootElement.Clone() } });
        var frames = new List<WidgetSettingsDocument>();
        svc.SettingsChanged += (_, d) => frames.Add(d);

        using var second = JsonDocument.Parse("\"#654321\"");
        _store.Update(s => s.PanelDevices["q60dev"].Layout!.SingleWidgetConfigs![MarketplaceType] =
            new Dictionary<string, JsonElement> { ["color"] = second.RootElement.Clone() });

        var frame = Assert.Single(frames);
        Assert.Equal(standIn, frame.AppId);
        Assert.Equal("#654321", frame.Values["color"].GetString());
    }

    [Fact]
    public void The_first_scan_after_a_listener_appears_emits_current_values()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""));
        var frames = new List<WidgetSettingsDocument>();
        svc.SettingsChanged += (_, d) => frames.Add(d);

        _store.Update(_ => { });

        var frame = Assert.Single(frames);
        Assert.Equal(InstanceId, frame.AppId);
        Assert.Equal("#ff8800", frame.Values["color"].GetString());
    }

    private void SeedStandInDevice(bool withConfig)
    {
        _store.Update(s =>
        {
            var device = new PanelDeviceRecord
            {
                Id = "q60dev",
                Capabilities = new PanelDeviceCapabilities { Surface = PanelSurfaces.Monitor, CssWidth = 1920, CssHeight = 480, SupportsPortrait = true },
                Layout = new PanelLayoutDto { Pages = { new PanelPageDto { Id = "pg" } } },
                PortraitLayout = new PanelLayoutDto { Pages = { new PanelPageDto { Id = "pg2" } } },
            };
            if (withConfig)
            {
                using var v = JsonDocument.Parse("\"#123456\"");
                device.Layout.SingleWidgetConfigs = new Dictionary<string, Dictionary<string, JsonElement>> { [MarketplaceType] = new() { ["color"] = v.RootElement.Clone() } };
            }
            s.PanelDevices["q60dev"] = device;
        });
    }

    [Fact]
    public void A_stand_in_that_gains_a_remembered_config_after_priming_broadcasts()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""));
        SeedStandInDevice(withConfig: false);
        _store.Update(_ => { });
        var frames = new List<WidgetSettingsDocument>();
        svc.SettingsChanged += (_, d) => frames.Add(d);

        using var v = JsonDocument.Parse("\"#abcdef\"");
        _store.Update(s => s.PanelDevices["q60dev"].Layout!.SingleWidgetConfigs =
            new Dictionary<string, Dictionary<string, JsonElement>> { [MarketplaceType] = new() { ["color"] = v.RootElement.Clone() } });

        var frame = Assert.Single(frames);
        Assert.Equal("playlist:q60dev:" + MarketplaceType, frame.AppId);
        Assert.Equal("#abcdef", frame.Values["color"].GetString());
    }

    [Fact]
    public void A_stand_in_whose_remembered_config_is_removed_broadcasts_its_defaults()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""));
        SeedStandInDevice(withConfig: true);
        _store.Update(_ => { });
        var frames = new List<WidgetSettingsDocument>();
        svc.SettingsChanged += (_, d) => frames.Add(d);

        _store.Update(s => s.PanelDevices["q60dev"].Layout!.SingleWidgetConfigs = null);

        var frame = Assert.Single(frames);
        Assert.Equal("playlist:q60dev:" + MarketplaceType, frame.AppId);
        Assert.Equal("#ff8800", frame.Values["color"].GetString());
    }

    [Fact]
    public void Switching_the_active_slot_broadcasts_the_stand_ins_new_effective_values()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""));
        SeedStandInDevice(withConfig: true);
        _store.Update(_ => { });
        var frames = new List<WidgetSettingsDocument>();
        svc.SettingsChanged += (_, d) => frames.Add(d);

        _store.Update(s => s.PanelDevices["q60dev"].Rotation = 90);

        var frame = Assert.Single(frames);
        Assert.Equal("playlist:q60dev:" + MarketplaceType, frame.AppId);
        Assert.Equal("#ff8800", frame.Values["color"].GetString());
    }

    [Fact]
    public void A_stand_in_is_pruned_without_a_frame_when_its_device_is_removed()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""));
        SeedStandInDevice(withConfig: true);
        _store.Update(_ => { });
        var frames = new List<WidgetSettingsDocument>();
        svc.SettingsChanged += (_, d) => frames.Add(d);

        _store.Update(s => s.PanelDevices.Remove("q60dev"));
        Assert.Empty(frames);

        SeedStandInDevice(withConfig: true);
        var frame = Assert.Single(frames);
        Assert.Equal("playlist:q60dev:" + MarketplaceType, frame.AppId);
    }

    private static void Set(WidgetSettingsService svc, string instanceId, string color)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(color));
        svc.Apply(instanceId, new WidgetSettingsPatch { Set = new Dictionary<string, JsonElement> { ["color"] = doc.RootElement.Clone() } });
    }

    [Fact]
    public void Playlist_stand_in_reads_and_writes_the_devices_remembered_config()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""), ("scale", "1"));
        using var remembered = JsonDocument.Parse("\"#123456\"");
        _store.Update(s =>
        {
            s.PanelDevices["q60dev"] = new PanelDeviceRecord
            {
                Id = "q60dev",
                Layout = new PanelLayoutDto
                {
                    Surface = "q60",
                    SingleWidgetConfigs = new Dictionary<string, Dictionary<string, JsonElement>>
                    {
                        [MarketplaceType] = new() { ["color"] = remembered.RootElement.Clone() },
                    },
                },
            };
        });
        var standIn = $"playlist:q60dev:{MarketplaceType}";

        var doc = svc.Get(standIn);
        Assert.Equal("#123456", doc.Values["color"].GetString());
        Assert.Equal(1, doc.Values["scale"].GetInt32());

        using var scale = JsonDocument.Parse("5");
        svc.Apply(standIn, new WidgetSettingsPatch
        {
            Set = new Dictionary<string, JsonElement> { ["scale"] = scale.RootElement.Clone() },
        });
        var stored = _store.Load().PanelDevices["q60dev"].Layout!.SingleWidgetConfigs![MarketplaceType];
        Assert.Equal("#123456", stored["color"].GetString());
        Assert.Equal(5, stored["scale"].GetInt32());

        Assert.Empty(svc.Get($"playlist:missing:{MarketplaceType}").Values);
    }

    [Fact]
    public void Get_returns_manifest_defaults_when_no_overrides()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""), ("scale", "1"));

        var doc = svc.Get(InstanceId);

        Assert.Equal(2, doc.Values.Count);
        Assert.Equal("#ff8800", doc.Values["color"].GetString());
        Assert.Equal(1, doc.Values["scale"].GetInt32());
    }

    [Fact]
    public void Apply_persists_overrides_and_round_trips_through_reload()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""), ("scale", "1"));

        using var colorDoc = JsonDocument.Parse("\"#00ffaa\"");
        svc.Apply(InstanceId, new WidgetSettingsPatch
        {
            Set = new Dictionary<string, JsonElement> { ["color"] = colorDoc.RootElement.Clone() },
        });
        _store.FlushNow();

        // Reload via a fresh store + registry pointing at the same fixtures
        // (simulates a nexus-service restart).
        using var reloaded = new JsonConfigStore(_settingsPath);
        var widgetsRoot = Path.Combine(_tempDir, "widgets-root");
        var registry2 = new AppRegistry(() => new[]
        {
            new AppInstallPaths.Root(widgetsRoot, AppInstallPaths.Source.User),
        });
        var reloadedSvc = new WidgetSettingsService(reloaded, registry2);

        var got = reloadedSvc.Get(InstanceId);
        Assert.Equal("#00ffaa", got.Values["color"].GetString());
        Assert.Equal(1, got.Values["scale"].GetInt32());
    }

    [Fact]
    public void Apply_reset_drops_back_to_manifest_default()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""));

        using var override1 = JsonDocument.Parse("\"#123456\"");
        svc.Apply(InstanceId, new WidgetSettingsPatch
        {
            Set = new Dictionary<string, JsonElement> { ["color"] = override1.RootElement.Clone() },
        });
        Assert.Equal("#123456", svc.Get(InstanceId).Values["color"].GetString());

        svc.Apply(InstanceId, new WidgetSettingsPatch { Reset = new List<string> { "color" } });
        Assert.Equal("#ff8800", svc.Get(InstanceId).Values["color"].GetString());
    }

    [Fact]
    public void Apply_set_then_reset_overlap_reset_wins()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""));

        using var doc = JsonDocument.Parse("\"#ABCDEF\"");
        svc.Apply(InstanceId, new WidgetSettingsPatch
        {
            Set = new Dictionary<string, JsonElement> { ["color"] = doc.RootElement.Clone() },
            Reset = new List<string> { "color" },
        });

        Assert.Equal("#ff8800", svc.Get(InstanceId).Values["color"].GetString());
    }

    [Fact]
    public void Apply_empty_patch_does_not_insert_a_hollow_config_block()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""));

        svc.Apply(InstanceId, new WidgetSettingsPatch());
        _store.FlushNow();

        var loaded = JsonDocument.Parse(File.ReadAllText(_settingsPath)).RootElement;
        var widget = FindWidgetJson(loaded, InstanceId);
        Assert.False(widget.TryGetProperty("config", out _));
    }

    [Fact]
    public void Reset_only_removes_the_config_block_when_no_overrides_remain()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""));

        using var doc = JsonDocument.Parse("\"#abcdef\"");
        svc.Apply(InstanceId, new WidgetSettingsPatch
        {
            Set = new Dictionary<string, JsonElement> { ["color"] = doc.RootElement.Clone() },
        });
        svc.Apply(InstanceId, new WidgetSettingsPatch { Reset = new List<string> { "color" } });
        _store.FlushNow();

        var loaded = JsonDocument.Parse(File.ReadAllText(_settingsPath)).RootElement;
        var widget = FindWidgetJson(loaded, InstanceId);
        Assert.False(widget.TryGetProperty("config", out _));
    }

    [Fact]
    public void Settings_round_trip_handles_quoted_strings_unicode_and_large_blobs()
    {
        var svc = SetupWidget(("blob", "\"\""));

        var weird = "He said \"hi\" - 🎉 " + new string('x', 4096);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(weird));
        svc.Apply(InstanceId, new WidgetSettingsPatch
        {
            Set = new Dictionary<string, JsonElement> { ["blob"] = doc.RootElement.Clone() },
        });
        _store.FlushNow();

        using var reloaded = new JsonConfigStore(_settingsPath);
        var widgetsRoot = Path.Combine(_tempDir, "widgets-root");
        var registry2 = new AppRegistry(() => new[]
        {
            new AppInstallPaths.Root(widgetsRoot, AppInstallPaths.Source.User),
        });
        var got = new WidgetSettingsService(reloaded, registry2).Get(InstanceId);
        Assert.Equal(weird, got.Values["blob"].GetString());
    }

    [Fact]
    public void Apply_silently_drops_keys_not_in_manifest()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""));

        using var stray = JsonDocument.Parse("\"hostile\"");
        using var color = JsonDocument.Parse("\"#abcdef\"");
        svc.Apply(InstanceId, new WidgetSettingsPatch
        {
            Set = new Dictionary<string, JsonElement>
            {
                ["color"] = color.RootElement.Clone(),
                ["unknown.key"] = stray.RootElement.Clone(),
            },
        });
        var doc = svc.Get(InstanceId);
        Assert.False(doc.Values.ContainsKey("unknown.key"));
        Assert.Equal("#abcdef", doc.Values["color"].GetString());
    }

    [Fact]
    public void Get_returns_empty_doc_for_unknown_instance_id()
    {
        var svc = SetupWidget(("color", "\"#ff8800\""));
        var doc = svc.Get("does-not-exist");
        Assert.Empty(doc.Values);
    }

    [Fact]
    public void Get_returns_empty_doc_for_non_marketplace_widget_type()
    {
        SetupWidget(("color", "\"#ff8800\""));
        _store.Update(s =>
        {
            s.Panel.DashboardLayout!.Pages[0].Widgets.Add(new PanelWidgetDto
            {
                Id = "native-clock",
                Type = "clock", // not the app: prefix
                Size = "1x1",
            });
        });

        var svc = new WidgetSettingsService(_store, _registry);
        var doc = svc.Get("native-clock");
        Assert.Empty(doc.Values);
    }

    // ── Helpers ──

    /// <summary>
    /// Walk the persisted settings JSON to the placement entry with this id.
    /// Mirrors the way the service's FindWidget locates placements at runtime.
    /// </summary>
    private static JsonElement FindWidgetJson(JsonElement root, string instanceId)
    {
        var pages = root.GetProperty("panel").GetProperty("dashboardLayout").GetProperty("pages");
        foreach (var page in pages.EnumerateArray())
        {
            foreach (var w in page.GetProperty("widgets").EnumerateArray())
            {
                if (w.GetProperty("id").GetString() == instanceId) return w;
            }
        }
        throw new InvalidOperationException($"Widget {instanceId} not found in persisted settings.");
    }
}
