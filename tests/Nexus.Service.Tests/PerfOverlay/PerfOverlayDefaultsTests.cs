using Nexus.Service.PerfOverlay;
using Nexus.Service.Persistence;

namespace Nexus.Service.Tests.PerfOverlay;

/// <summary>Pins what a new install, an install that never touched the overlay, and a file with unknown old fields get.</summary>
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
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".corrupt*"));
        return store.Load().PerfOverlay;
    }

    // ---- 1. off by default

    [Fact]
    public void The_overlay_is_off_on_a_new_install()
    {
        Assert.Equal(PerfOverlayRules.ModeOff, new PerfOverlaySettings().Mode);
        Assert.Equal(PerfOverlayRules.ModeOff, PerfOverlayRules.Normalized(new PerfOverlaySettings()).Mode);
        Assert.Equal(PerfOverlayRules.ModeOff, new NexusSettings().PerfOverlay.Mode);
    }

    [Fact]
    public void The_overlay_stays_off_on_an_install_whose_settings_never_had_the_block()
    {
        var raw = LoadRaw("");
        Assert.Equal(PerfOverlayRules.ModeOff, raw.Mode);
        var s = PerfOverlayRules.Normalized(raw);
        Assert.Equal(PerfOverlayRules.ModeOff, s.Mode);
        Assert.Equal(PerfOverlayRules.ModeOff, PerfOverlayRoutes_State(raw).Mode);
    }

    private static Nexus.Service.Models.PerfOverlay.PerfOverlayStateDto PerfOverlayRoutes_State(PerfOverlaySettings raw) =>
        Nexus.Service.Routes.PerfOverlayRoutes.State(raw);

    // ---- 2. the Ctrl+Alt+F10 hotkey (the upgrade seeding, once, is pinned in HotkeyServiceTests)

    [Fact]
    public void A_new_windows_install_gets_the_toggle_hotkey_on_ctrl_alt_f10_as_a_later_default_and_other_platforms_get_none()
    {
        var toggle = Nexus.Service.Hotkeys.HotkeyDefaults.Build(macos: false, windows: true).Single(b => b.Id == Nexus.Service.Hotkeys.HotkeyDefaults.PerfOverlayToggle);
        Assert.Equal(Nexus.Service.Hotkeys.HotkeyCombo.Canonicalize("Ctrl+Alt+F10"), toggle.Combo);
        Assert.True(toggle.Enabled);
        Assert.Contains(Nexus.Service.Hotkeys.HotkeyDefaults.PerfOverlayToggle, Nexus.Service.Hotkeys.HotkeyDefaults.AddedLater);
        Assert.DoesNotContain(Nexus.Service.Hotkeys.HotkeyDefaults.Build(macos: true, windows: false), b => b.Id == Nexus.Service.Hotkeys.HotkeyDefaults.PerfOverlayToggle);
    }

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
    public void A_settings_file_with_unknown_old_fields_loads_and_yields_the_standard_defaults()
    {
        var raw = LoadRaw(", \"perfOverlay\": {"
            + " \"show\": \"games\", \"intervalMs\": 250, \"hidden\": true,"
            + " \"showGpu\": false, \"showCpu\": true, \"showRam\": false, \"showFps\": true, \"showFrametime\": false, \"showClock\": false, \"showPower\": false,"
            + " \"plate\": true, \"plateColor\": \"#FF0000\", \"preset\": \"custom\","
            + " \"items\": [{ \"id\": \"gpu.temp\", \"on\": false }] }");
        // The file loaded (no .corrupt, no throw) and normalization gives a valid, off, standard config.
        var s = PerfOverlayRules.Normalized(raw);
        Assert.Equal(PerfOverlayRules.ModeOff, s.Mode);
        Assert.Equal("standard", s.Preset);
        Assert.True(PerfOverlayRules.SameLook(PerfOverlayRules.LookOf(s), PerfOverlayPresets.BuiltIn("standard")!));
        Assert.Empty(s.PresetOverrides);
        Assert.Equal(0, s.PlateOpacity);

        var short1 = PerfOverlayRules.Normalized(LoadRaw(", \"perfOverlay\": { \"show\": \"games\", \"showRam\": false, \"plate\": true }"));
        Assert.Equal("standard", short1.Preset);
        Assert.Equal(PerfOverlayPresets.BuiltIn("standard")!.Items.Count, short1.Items!.Count);
    }

    [Fact]
    public void Settings_already_in_the_new_shape_are_unchanged()
    {
        var edited = Nexus.Service.Routes.PerfOverlayRoutes.Apply(null, new Nexus.Service.Models.PerfOverlay.PerfOverlaySettingsPatch
        {
            Preset = "detailed", Mode = PerfOverlayRules.ModeAlways, Corner = "top-right", OffsetX = 12, ScalePercent = 120, ValueColor = "#00FF00",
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
        Assert.Equal(PerfOverlayRules.ModeAlways, s.Mode);
        Assert.Equal(("top-right", 12, 120, "#00FF00"), (s.Corner, s.OffsetX, s.ScalePercent, s.ValueColor));
        Assert.Equal(PerfOverlayRules.LookOf(edited).Items.Select(i => i.Id), s.Items!.Select(i => i.Id));
        Assert.Equal(70, s.PlateOpacity);
        Assert.Equal("#00FF00", s.PresetOverrides["detailed"].ValueColor);
    }
}
