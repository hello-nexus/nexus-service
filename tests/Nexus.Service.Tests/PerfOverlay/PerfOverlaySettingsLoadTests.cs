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

        Assert.False(File.Exists(path + ".corrupt"));
        Assert.True(s.Enabled);
        Assert.Equal("bottom-right", s.Corner);
        var normalized = Nexus.Service.PerfOverlay.PerfOverlayRules.Normalized(s);
        Assert.Equal("standard", normalized.Preset);
        Assert.Empty(normalized.PresetOverrides);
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
}
