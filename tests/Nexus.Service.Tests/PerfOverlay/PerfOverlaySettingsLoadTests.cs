using Nexus.Service.Persistence;

namespace Nexus.Service.Tests.PerfOverlay;

public sealed class PerfOverlaySettingsLoadTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-perf-overlay-load-" + Guid.NewGuid().ToString("N")[..8]);

    public PerfOverlaySettingsLoadTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void Settings_written_with_the_removed_fields_still_load()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, $$"""
            {
              "schemaVersion": {{NexusSettings.CurrentSchemaVersion}},
              "perfOverlay": {
                "enabled": true,
                "show": "games",
                "intervalMs": 250,
                "hidden": true,
                "corner": "bottom-right",
                "showRam": false
              }
            }
            """);

        using var store = new JsonConfigStore(path);
        var s = store.Load().PerfOverlay;

        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".corrupt*"));
        Assert.Equal(Nexus.Service.PerfOverlay.PerfOverlayRules.ModeAlways, s.Mode);
        Assert.Equal("bottom-right", s.Corner);
        var normalized = Nexus.Service.PerfOverlay.PerfOverlayRules.Normalized(s);
        Assert.Equal("standard", normalized.Preset);
        Assert.Empty(normalized.PresetOverrides);
    }

    [Theory]
    [InlineData("""{ "enabled": true }""", "always")]
    [InlineData("""{ "enabled": false }""", "off")]
    [InlineData("""{}""", "off")]
    [InlineData("""{ "mode": "games" }""", "games")]
    [InlineData("""{ "enabled": false, "mode": "games" }""", "games")]
    [InlineData("""{ "enabled": true, "mode": "games" }""", "always")]
    [InlineData("""{ "enabled": true, "mode": "off" }""", "always")]
    [InlineData("""{ "enabled": false, "mode": "always" }""", "off")]
    [InlineData("""{ "mode": "always", "enabled": false }""", "off")]
    public void A_stored_switch_that_disagrees_with_the_mode_wins(string perfOverlayJson, string expectedMode)
    {
        Assert.Equal(expectedMode, Load(perfOverlayJson).Mode);
    }

    /// <summary>The perfOverlay section as the released build reads and writes it: one switch, every other field carried along.</summary>
    private sealed class ReleasedSection
    {
        public bool Enabled { get; set; }
        [System.Text.Json.Serialization.JsonExtensionData]
        public Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }
    }

    private static readonly System.Text.Json.JsonSerializerOptions Released = new(System.Text.Json.JsonSerializerDefaults.Web);

    private PerfOverlaySettings Load(string perfOverlayJson, Action<PerfOverlaySettings>? change = null) =>
        LoadAndWrite(perfOverlayJson, change).Settings;

    private (PerfOverlaySettings Settings, string Json) LoadAndWrite(string perfOverlayJson, Action<PerfOverlaySettings>? change = null)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N")[..6] + ".json");
        File.WriteAllText(path, $$"""
            { "schemaVersion": {{NexusSettings.CurrentSchemaVersion}}, "perfOverlay": {{perfOverlayJson}} }
            """);
        using var store = new JsonConfigStore(path);
        store.Update(s =>
        {
            s.PerfOverlay.Corner = "top-right";
            change?.Invoke(s.PerfOverlay);
        });
        store.FlushNow();
        return (store.Load().PerfOverlay, System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!["perfOverlay"]!.ToJsonString());
    }

    // before: the released switch; mode: what the user picks in this build (null keeps it); then the rollback, a change there (null none), and the update again.
    [Theory]
    [InlineData(true, null, true, null, "always")]
    [InlineData(false, null, false, null, "off")]
    [InlineData(true, null, true, false, "off")]
    [InlineData(false, null, false, true, "always")]
    [InlineData(false, "always", true, null, "always")]
    [InlineData(true, "off", false, null, "off")]
    [InlineData(true, "off", false, true, "always")]
    [InlineData(true, "games", false, null, "games")]
    [InlineData(true, "games", false, true, "always")]
    public void The_overlay_switch_follows_the_user_through_an_update_a_rollback_and_the_next_update(
        bool before, string? mode, bool releasedShows, bool? changedTo, string expected)
    {
        var updated = LoadAndWrite(before ? """{ "enabled": true }""" : """{ "enabled": false }""", s => { if (mode is not null) s.Mode = mode; });
        var released = System.Text.Json.JsonSerializer.Deserialize<ReleasedSection>(updated.Json, Released)!;
        Assert.Equal(releasedShows, released.Enabled);
        if (changedTo is { } value) released.Enabled = value;

        var again = Load(System.Text.Json.JsonSerializer.Serialize(released, Released));

        Assert.Equal(expected, again.Mode);
        Assert.Equal("top-right", again.Corner);
    }

    [Fact]
    public void Games_only_is_what_the_toggle_returns_to_after_a_rollback_that_changed_nothing()
    {
        var off = LoadAndWrite("""{ "enabled": false, "mode": "games" }""", s => { s.LastOnMode = "games"; s.Mode = "off"; });

        Assert.Equal("games", Nexus.Service.PerfOverlay.PerfOverlayRules.Toggle(Load(off.Json)).Mode);
    }

    [Fact]
    public void Rows_bound_to_one_network_adapter_move_to_the_network_totals_on_load_keeping_label_mode_and_color()
    {
        const string eth = "/nic/{7C1A2B3D-4E5F-4A6B-8C9D-0E1F2A3B4C5D}";
        const string wfp = "/nic/{0F3E2D1C-5B4A-4987-A6B5-C4D3E2F1A0B9}";
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, $$"""
            {
              "schemaVersion": {{NexusSettings.CurrentSchemaVersion}},
              "perfOverlay": {
                "enabled": true,
                "preset": "u-1",
                "items": [
                  { "id": "a", "label": "DL", "metric": "cpu.load", "sensor": "{{eth}}/throughput/8", "show": "graph", "color": "#11AA22" },
                  { "id": "b", "label": "UL", "metric": "cpu.load", "sensor": "{{eth}}/throughput/7", "show": "number" },
                  { "id": "c", "label": "RX", "sensor": "{{wfp}}/data/3", "show": "number" },
                  { "id": "d", "label": "TX", "sensor": "{{wfp}}/data/2", "show": "number" },
                  { "id": "e", "label": "NET", "sensor": "{{eth}}/load/1", "show": "bar", "color": "#334455" },
                  { "id": "f", "label": "LNX", "sensor": "nic/enp5s0/rx", "show": "number" },
                  { "id": "g", "label": "CPU", "sensor": "/amdcpu/0/temperature/2", "show": "number" },
                  { "id": "h", "label": "FPS", "metric": "fps", "show": "number" }
                ],
                "savedPresets": [
                  { "id": "u-1", "name": "Mine", "config": { "items": [ { "id": "a", "label": "UP", "sensor": "nic/wlan0/tx", "show": "graph" } ] } }
                ],
                "presetOverrides": {
                  "standard": { "items": [ { "id": "a", "label": "NET", "sensor": "{{eth}}/throughput/8", "show": "number" } ] }
                }
              }
            }
            """);

        using (var store = new JsonConfigStore(path))
        {
            var s = store.Load().PerfOverlay;
            Assert.Equal(
                new[] { "network-in", "network-out", "network-in", "network-out", "network-total", "network-in", "/amdcpu/0/temperature/2", null },
                s.Items!.Select(i => i.Sensor));
            Assert.Equal(new[] { "DL", "UL", "RX", "TX", "NET", "LNX", "CPU", "FPS" }, s.Items!.Select(i => i.Label));
            Assert.Equal(new[] { "graph", "number", "number", "number", "bar", "number", "number", "number" }, s.Items!.Select(i => i.Show));
            Assert.Equal("#11AA22", s.Items![0].Color);
            Assert.Equal("#334455", s.Items![4].Color);
            Assert.Equal("cpu.load", s.Items![0].Metric);
            Assert.Equal("network-out", Assert.Single(s.SavedPresets).Config.Items.Single().Sensor);
            Assert.Equal("network-in", s.PresetOverrides["standard"].Items.Single().Sensor);
            store.FlushNow();
        }
        Assert.DoesNotContain("/nic/", File.ReadAllText(path));
        Assert.DoesNotContain("nic/enp5s0", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("""{ "savedPresets": null, "presetOverrides": null }""")]
    [InlineData("""{ "savedPresets": [ null, { "id": "u-1", "name": "A", "config": null }, { "id": "u-2", "name": "B", "config": { "items": null } } ], "presetOverrides": { "standard": null, "compact": { "items": null } } }""")]
    public void Null_preset_lists_and_entries_do_not_stop_the_network_move_or_lose_the_rest_of_the_settings(string presets)
    {
        var path = Path.Combine(_dir, "settings.json");
        var perfOverlay = System.Text.Json.Nodes.JsonNode.Parse(presets)!.AsObject();
        perfOverlay["corner"] = "bottom-right";
        perfOverlay["items"] = System.Text.Json.Nodes.JsonNode.Parse("""[ { "id": "a", "label": "DL", "sensor": "/nic/{7C1A2B3D-4E5F-4A6B-8C9D-0E1F2A3B4C5D}/throughput/8", "show": "graph" } ]""");
        File.WriteAllText(path, $$"""
            {
              "schemaVersion": {{NexusSettings.CurrentSchemaVersion}},
              "cooling": { "preferredGpuId": "NVIDIA GeForce RTX 4080" },
              "perfOverlay": {{perfOverlay.ToJsonString()}}
            }
            """);

        using var store = new JsonConfigStore(path);
        var settings = store.Load();

        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".corrupt*"));
        Assert.Equal("NVIDIA GeForce RTX 4080", settings.Cooling.PreferredGpuId);
        Assert.Equal("bottom-right", settings.PerfOverlay.Corner);
        Assert.Equal("network-in", Assert.Single(settings.PerfOverlay.Items!).Sensor);
    }

    [Fact]
    public void Two_adapters_moving_onto_the_same_total_under_the_same_label_keep_one_line()
    {
        var items = new List<PerfOverlayItem>
        {
            new() { Id = "a", Label = "DL", Sensor = "/nic/{7C1A2B3D-4E5F-4A6B-8C9D-0E1F2A3B4C5D}/throughput/8", Show = "graph" },
            new() { Id = "b", Label = "DL", Sensor = "/nic/{0F3E2D1C-5B4A-4987-A6B5-C4D3E2F1A0B9}/throughput/8", Show = "graph" },
            new() { Id = "c", Label = "WIFI", Sensor = "/nic/{0F3E2D1C-5B4A-4987-A6B5-C4D3E2F1A0B9}/throughput/8", Show = "number" },
            new() { Id = "d", Label = "TX", Sensor = "mobo/nic/enp5s0/tx", Show = "number" },
            new() { Id = "e", Label = "TX", Sensor = "nic/enp5s0/tx", Show = "number" },
            new() { Id = "f", Label = "RX", Sensor = "mobo/nic/enp5s0/rx", Show = "number" },
        };
        var settings = new PerfOverlaySettings { Items = items };

        Assert.True(Nexus.Service.PerfOverlay.PerfOverlayNetworkMigration.Apply(settings));

        Assert.Equal(new[] { "a", "c", "d", "f" }, settings.Items!.Select(i => i.Id));
        Assert.Equal(new[] { "network-in", "network-in", "network-out", "network-in" }, settings.Items!.Select(i => i.Sensor));
        Assert.False(Nexus.Service.PerfOverlay.PerfOverlayNetworkMigration.Apply(settings));
    }

    [Fact]
    public void A_config_with_an_item_list_and_saved_presets_round_trips()
    {
        var path = Path.Combine(_dir, "settings.json");
        using (var store = new JsonConfigStore(path))
        {
            store.Update(x =>
            {
                x.PerfOverlay.Items = new List<PerfOverlayItem> { new() { Id = "gpu.load", Show = "bar", Color = "#112233" } };
                x.PerfOverlay.SavedPresets.Add(new PerfOverlaySavedPreset { Id = "u-1", Name = "Mine", Config = new PerfOverlayLook { Layout = "strip" } });
                x.PerfOverlay.Preset = "u-1";
            });
            store.FlushNow();
        }
        using var reread = new JsonConfigStore(path);
        var s = reread.Load().PerfOverlay;
        Assert.Equal("bar", Assert.Single(s.Items!).Show);
        Assert.Equal("#112233", s.Items![0].Color);
        Assert.Equal("strip", Assert.Single(s.SavedPresets).Config.Layout);
        Assert.Equal("u-1", s.Preset);
    }

    [Theory]
    [InlineData("off", true, "always")]
    [InlineData("always", false, "off")]
    [InlineData("games", true, "always")]
    public void A_dashboard_from_the_released_build_still_switches_the_overlay(string before, bool enabled, string expected)
    {
        using var store = new JsonConfigStore(Path.Combine(_dir, "patch.json"));
        store.Update(s => s.PerfOverlay.Mode = before);
        var patch = System.Text.Json.JsonSerializer.Deserialize($$"""{"enabled":{{(enabled ? "true" : "false")}}}""",
            Nexus.Service.Serialization.AppJsonContext.Default.PerfOverlaySettingsPatch)!;

        Nexus.Service.Routes.PerfOverlayRoutes.ApplyPatch(store, patch);

        Assert.Equal(expected, store.Load().PerfOverlay.Mode);
    }

    [Theory]
    [InlineData("always", true)]
    [InlineData("games", false)]
    [InlineData("off", false)]
    public void Clients_of_the_released_build_still_read_the_switch(string mode, bool enabled)
    {
        var json = Nexus.Service.Serialization.AppJsonContext.Default;
        var settings = System.Text.Json.JsonSerializer.Serialize(new Nexus.Service.Models.PerfOverlay.PerfOverlaySettingsResponse { Mode = mode }, json.PerfOverlaySettingsResponse);
        var state = System.Text.Json.JsonSerializer.Serialize(new Nexus.Service.Models.PerfOverlay.PerfOverlayStateDto { Mode = mode }, json.PerfOverlayStateDto);

        Assert.Equal(enabled, System.Text.Json.Nodes.JsonNode.Parse(settings)!["enabled"]!.GetValue<bool>());
        Assert.Equal(enabled, System.Text.Json.Nodes.JsonNode.Parse(state)!["enabled"]!.GetValue<bool>());
    }
}
