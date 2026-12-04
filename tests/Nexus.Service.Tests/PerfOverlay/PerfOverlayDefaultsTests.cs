using Nexus.Service.PerfOverlay;
using Nexus.Service.Persistence;

namespace Nexus.Service.Tests.PerfOverlay;

/// <summary>Pins what a new install, an install that never touched the overlay, and one from the first version get.</summary>
public sealed class PerfOverlayDefaultsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-perf-overlay-defaults-" + Guid.NewGuid().ToString("N")[..8]);

    public PerfOverlayDefaultsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private PerfOverlaySettings LoadRaw(string perfOverlayJson)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N")[..6] + ".json");
        File.WriteAllText(path, "{\"schemaVersion\": " + NexusSettings.CurrentSchemaVersion + perfOverlayJson + "}");
        using var store = new JsonConfigStore(path);
        Assert.False(File.Exists(path + ".corrupt"));
        return store.Load().PerfOverlay;
    }

    // The first landed version wrote exactly these fields (its settings block, as the service saved it).
    private const string FirstVersionBlock = """
        , "perfOverlay": {
          "enabled": true,
          "corner": "bottom-right",
          "displayId": "MONITOR-1",
          "scalePercent": 130,
          "showGpu": true,
          "showCpu": false,
          "showRam": true,
          "showFps": false,
          "showFrametime": true,
          "showClock": false,
          "showPower": true,
          "plate": true,
          "hideFromCapture": true
        }
        """;

    // ---- 1. off by default

    [Fact]
    public void The_overlay_is_off_on_a_new_install()
    {
        Assert.False(new PerfOverlaySettings().Enabled);
        Assert.False(PerfOverlayRules.Normalized(new PerfOverlaySettings()).Enabled);
        Assert.False(new NexusSettings().PerfOverlay.Enabled);
    }

    [Fact]
    public void The_overlay_stays_off_on_an_install_whose_settings_never_had_the_block()
    {
        var raw = LoadRaw("");
        Assert.False(raw.Enabled);
        var s = PerfOverlayRules.Normalized(raw);
        Assert.False(s.Enabled);
        Assert.False(PerfOverlayRoutes_State(raw).Enabled);
    }

    [Fact]
    public void The_overlay_stays_off_on_a_first_version_install_that_left_it_off_and_no_migration_turns_it_on()
    {
        var raw = LoadRaw(", \"perfOverlay\": { \"enabled\": false, \"showGpu\": true, \"showCpu\": true, \"plate\": false }");
        Assert.False(raw.Enabled);
        Assert.False(PerfOverlayRules.Normalized(raw).Enabled);
        Assert.False(PerfOverlayRules.Normalized(PerfOverlayRules.Normalized(raw)).Enabled);
    }

    private static Nexus.Service.Models.PerfOverlay.PerfOverlayStateDto PerfOverlayRoutes_State(PerfOverlaySettings raw) =>
        Nexus.Service.Routes.PerfOverlayRoutes.State(raw);

    // ---- 3. the standard preset

    [Fact]
    public void A_new_install_gets_the_standard_preset_with_its_shipped_look_and_no_override()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings());
        Assert.Equal("standard", s.Preset);
        Assert.True(PerfOverlayRules.SameLook(PerfOverlayRules.LookOf(s), PerfOverlayPresets.BuiltIn("standard")!));
        Assert.Empty(s.PresetOverrides);
        Assert.Equal("stacked", s.Layout);
        Assert.Equal(0, s.PlateOpacity);
    }

    [Fact]
    public void An_install_that_never_had_the_block_gets_the_standard_preset()
    {
        var s = PerfOverlayRules.Normalized(LoadRaw(""));
        Assert.Equal("standard", s.Preset);
        Assert.True(PerfOverlayRules.SameLook(PerfOverlayRules.LookOf(s), PerfOverlayPresets.BuiltIn("standard")!));
    }

    [Fact]
    public void A_first_version_install_migrates_to_the_shipped_standard_look_ignoring_its_row_switches_and_plate_and_keeps_its_global_fields()
    {
        var raw = LoadRaw(FirstVersionBlock);
        Assert.Null(raw.Items);

        var s = PerfOverlayRules.Normalized(raw);
        Assert.Equal("standard", s.Preset);
        Assert.True(PerfOverlayRules.SameLook(PerfOverlayRules.LookOf(s), PerfOverlayPresets.BuiltIn("standard")!));
        Assert.Equal(PerfOverlayPresets.BuiltIn("standard")!.Items.Select(i => i.Metric), s.Items!.Select(i => i.Metric));
        Assert.Empty(s.PresetOverrides);
        Assert.Equal(0, s.PlateOpacity);

        Assert.True(s.Enabled);
        Assert.Equal("bottom-right", s.Corner);
        Assert.Equal("MONITOR-1", s.DisplayId);
        Assert.Equal(130, s.ScalePercent);
        Assert.True(s.HideFromCapture);
    }

    [Fact]
    public void Each_first_version_row_switch_still_gives_the_full_standard_item_list()
    {
        foreach (var flag in new[] { "showGpu", "showCpu", "showRam", "showFps", "showFrametime", "showClock", "showPower" })
        {
            var s = PerfOverlayRules.Normalized(LoadRaw(", \"perfOverlay\": { \"" + flag + "\": false }"));
            Assert.Equal(PerfOverlayPresets.BuiltIn("standard")!.Items.Count, s.Items!.Count);
            Assert.Equal("standard", s.Preset);
        }
    }

    [Fact]
    public void Migrating_a_first_version_install_is_stable_on_a_second_read()
    {
        var once = PerfOverlayRules.Normalized(LoadRaw(FirstVersionBlock));
        var twice = PerfOverlayRules.Normalized(once);
        Assert.Equal(once.Preset, twice.Preset);
        Assert.True(PerfOverlayRules.SameLook(PerfOverlayRules.LookOf(once), PerfOverlayRules.LookOf(twice)));
        Assert.Equal((once.Enabled, once.Corner, once.ScalePercent), (twice.Enabled, twice.Corner, twice.ScalePercent));
    }

    [Fact]
    public void Settings_already_in_the_new_shape_are_unchanged()
    {
        var edited = Nexus.Service.Routes.PerfOverlayRoutes.Apply(null, new Nexus.Service.Models.PerfOverlay.PerfOverlaySettingsPatch
        {
            Preset = "detailed", Enabled = true, Corner = "top-right", OffsetX = 12, ScalePercent = 120, ValueColor = "#00FF00",
        });
        var path = Path.Combine(_dir, "new-shape.json");
        using (var store = new JsonConfigStore(path))
        {
            store.Update(s => s.PerfOverlay = edited);
            store.FlushNow();
        }
        using var reread = new JsonConfigStore(path);
        var s = PerfOverlayRules.Normalized(reread.Load().PerfOverlay);
        Assert.Equal("detailed", s.Preset);
        Assert.True(s.Enabled);
        Assert.Equal(("top-right", 12, 120, "#00FF00"), (s.Corner, s.OffsetX, s.ScalePercent, s.ValueColor));
        Assert.Equal(PerfOverlayRules.LookOf(edited).Items.Select(i => i.Id), s.Items!.Select(i => i.Id));
        Assert.Equal(70, s.PlateOpacity);
        Assert.Equal("#00FF00", s.PresetOverrides["detailed"].ValueColor);
    }
}
