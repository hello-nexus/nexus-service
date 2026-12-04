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
        Assert.False(s.ShowRam);
        var normalized = Nexus.Service.PerfOverlay.PerfOverlayRules.Normalized(s);
        Assert.DoesNotContain(normalized.Items!, i => i.Id == "ram.used" && i.On == true);
        Assert.Equal("standard", normalized.Preset);
        Assert.DoesNotContain(normalized.PresetOverrides["standard"].Items, i => i.Id == "ram.used");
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
