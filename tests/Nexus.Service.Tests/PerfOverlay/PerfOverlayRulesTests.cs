using Nexus.Service.Models.PerfOverlay;
using Nexus.Service.PerfOverlay;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;

namespace Nexus.Service.Tests.PerfOverlay;

public class PerfOverlayRulesTests
{
    // The ids of the items that are on, in order; the full list is checked through AllIds.
    private static string[] Ids(IEnumerable<PerfOverlayItem> items) => items.Where(PerfOverlayRules.IsOn).Select(i => i.Id).ToArray();

    private static string[] AllIds(IEnumerable<PerfOverlayItem> items) => items.Select(i => i.Id).ToArray();

    private static PerfOverlayItem Item(string id, string show = "number", string? color = null) => new() { Id = id, Show = show, Color = color };

    [Fact]
    public void A_new_install_gets_the_standard_preset_with_no_override()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings());
        Assert.False(s.Enabled);
        Assert.Equal("top-left", s.Corner);
        Assert.Equal("", s.DisplayId);
        Assert.Equal(100, s.ScalePercent);
        Assert.Equal("standard", s.Preset);
        Assert.Empty(s.PresetOverrides);
        Assert.Equal(Ids(PerfOverlayPresets.BuiltIn("standard")!.Items), Ids(s.Items!));
        Assert.Equal("stacked", s.Layout);
        Assert.True(s.Outline && s.ThresholdColors);
        Assert.False(s.Plate);
        Assert.False(s.HideFromCapture);
    }

    [Fact]
    public void Unknown_choices_fall_back_and_numbers_are_clamped()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings
        {
            Corner = "middle",
            ScalePercent = 900,
            OffsetX = 9999,
            OffsetY = -5,
            Layout = "grid",
            GraphSize = "huge",
            PlateOpacity = 400,
            ValueColor = "orange",
            LabelColor = "#abcdef",
            DisplayId = new string('x', PerfOverlayRules.MaxDisplayIdLength + 1),
            Items = new List<PerfOverlayItem>(),
        });
        Assert.Equal("top-left", s.Corner);
        Assert.Equal(PerfOverlayRules.MaxScalePercent, s.ScalePercent);
        Assert.Equal(PerfOverlayRules.MaxOffsetPx, s.OffsetX);
        Assert.Equal(0, s.OffsetY);
        Assert.Equal("stacked", s.Layout);
        Assert.Equal("medium", s.GraphSize);
        Assert.Equal(100, s.PlateOpacity);
        Assert.Equal(PerfOverlayPresets.DefaultValueColor, s.ValueColor);
        Assert.Equal("#ABCDEF", s.LabelColor);
        Assert.Equal("", s.DisplayId);
        Assert.Empty(Ids(s.Items!));
        Assert.Equal(PerfOverlayCatalog.All.Length, s.Items!.Count);
        Assert.Equal(PerfOverlayRules.MinScalePercent, PerfOverlayRules.Normalized(new PerfOverlaySettings { ScalePercent = 1 }).ScalePercent);
    }

    [Theory]
    [InlineData("top-left")]
    [InlineData("top-center")]
    [InlineData("top-right")]
    [InlineData("bottom-left")]
    [InlineData("bottom-center")]
    [InlineData("bottom-right")]
    public void All_six_anchors_are_kept(string corner)
    {
        Assert.Equal(corner, PerfOverlayRules.Normalized(new PerfOverlaySettings { Corner = corner }).Corner);
    }

    [Fact]
    public void Null_settings_normalize_to_defaults()
    {
        Assert.Equal("top-left", PerfOverlayRules.Normalized(null).Corner);
    }

    [Fact]
    public void Items_drop_unknown_ids_and_duplicates_fix_modes_and_keep_the_order()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings
        {
            Items = new List<PerfOverlayItem>
            {
                Item("cpu.temp"),
                Item("nonsense"),
                Item("gpu.hotspot", "graph"),
                Item("fps", "bar"),
                Item("gpu.load", "bar"),
                Item("cpu.temp", "graph"),
                Item("cpu.cores", "bar"),
                Item("ram.used", ""),
                Item("gpu.temp", "number", "red"),
                Item("gpu.clock", "number", "#12ab34"),
            },
        });
        Assert.Equal(new[] { "cpu.temp", "gpu.hotspot", "fps", "gpu.load", "cpu.cores", "ram.used", "gpu.temp", "gpu.clock" }, Ids(s.Items!));
        Assert.Equal(PerfOverlayCatalog.All.Length, s.Items!.Count);
        Assert.Equal(AllIds(s.Items).Distinct().Count(), s.Items.Count);
        Assert.Equal("number", s.Items![0].Show);
        Assert.Equal("number", s.Items[1].Show);
        Assert.Equal("bar", s.Items[3].Show);
        Assert.Equal("number", s.Items[5].Show);
        Assert.Null(s.Items[6].Color);
        Assert.Equal("#12AB34", s.Items[7].Color);
    }

    [Fact]
    public void Frametime_defaults_to_the_graph_and_every_catalog_default_mode_is_allowed()
    {
        Assert.Equal("graph", PerfOverlayCatalog.Find("frametime")!.DefaultMode);
        foreach (var m in PerfOverlayCatalog.All)
            Assert.Contains(m.DefaultMode, m.Modes);
        Assert.Equal(PerfOverlayCatalog.All.Length, PerfOverlayCatalog.All.Select(m => m.Id).Distinct().Count());
    }

    [Fact]
    public void A_disallowed_mode_falls_back_to_the_default_and_keeps_position_color_and_on_flag()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings
        {
            Items = new List<PerfOverlayItem>
            {
                new() { Id = "cpu.temp", Show = "number", On = true },
                new() { Id = "gpu.hotspot", Show = "graph", Color = "#112233", On = true },
                new() { Id = "fps", Show = "bar", On = false },
                new() { Id = "frametime", Show = "bar", On = true },
            },
        });
        Assert.Equal(new[] { "cpu.temp", "gpu.hotspot", "fps", "frametime" }, AllIds(s.Items!).Take(4));
        Assert.Equal("number", s.Items![1].Show);
        Assert.Equal("#112233", s.Items[1].Color);
        Assert.True(s.Items[1].On);
        Assert.Equal("number", s.Items[2].Show);
        Assert.False(s.Items[2].On);
        Assert.Equal("graph", s.Items[3].Show);
        Assert.True(s.Items[3].On);
        Assert.Equal(PerfOverlayCatalog.All.Length, s.Items.Count);
    }

    [Fact]
    public void Missing_catalog_ids_are_appended_off_in_catalog_order_with_their_default_mode()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings
        {
            Items = new List<PerfOverlayItem> { Item("cpu.temp"), Item("fps") },
        });
        Assert.Equal(new[] { "cpu.temp", "fps" }, AllIds(s.Items!).Take(2));
        var rest = s.Items!.Skip(2).ToList();
        Assert.All(rest, i => Assert.False(i.On));
        Assert.Equal(PerfOverlayCatalog.All.Select(m => m.Id).Where(id => id is not ("cpu.temp" or "fps")), AllIds(rest));
        Assert.Equal("graph", rest.Single(i => i.Id == "frametime").Show);
    }

    [Fact]
    public void An_explicit_off_flag_is_kept_and_a_missing_flag_reads_as_on()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings
        {
            Items = new List<PerfOverlayItem> { new() { Id = "fps", Show = "number", On = false }, new() { Id = "fps.avg", Show = "number" } },
        });
        Assert.Equal(new[] { "fps.avg" }, Ids(s.Items!));
        Assert.False(s.Items![0].On);
        Assert.True(s.Items[1].On);
    }

    [Fact]
    public void A_list_stored_before_the_on_flag_existed_migrates_with_its_entries_on_and_the_rest_off()
    {
        var path = Path.Combine(Path.GetTempPath(), "perf-ovl-onflag-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        try
        {
            var file = Path.Combine(path, "settings.json");
            File.WriteAllText(file, "{\"schemaVersion\": " + NexusSettings.CurrentSchemaVersion
                + ", \"perfOverlay\": {\"preset\":\"fps\",\"items\":[{\"id\":\"fps\",\"show\":\"number\"},{\"id\":\"gpu.temp\",\"show\":\"graph\"}]}}");
            using var store = new JsonConfigStore(file);
            var s = PerfOverlayRules.Normalized(store.Load().PerfOverlay);
            Assert.Equal(new[] { "fps", "gpu.temp" }, Ids(s.Items!));
            Assert.Equal(PerfOverlayCatalog.All.Length, s.Items!.Count);
            Assert.Equal("graph", s.Items[1].Show);
        }
        finally
        {
            try { Directory.Delete(path, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void A_preset_applies_as_its_items_on_in_preset_order_then_every_other_item_off_in_catalog_order()
    {
        var s = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "frames" });
        Assert.Equal(PerfOverlayCatalog.All.Length, s.Items!.Count);
        Assert.Equal(new[] { "fps", "fps.low1", "fps.avg", "frametime" }, AllIds(s.Items.Take(4)));
        Assert.All(s.Items.Take(4), i => Assert.True(i.On));
        Assert.All(s.Items.Skip(4), i => Assert.False(i.On));
        Assert.Equal(PerfOverlayCatalog.All.Select(m => m.Id).Where(id => !id.StartsWith("fps") && id != "frametime"), AllIds(s.Items.Skip(4)));
    }

    [Fact]
    public void Reordering_or_recoloring_off_items_stores_no_override_but_changing_an_on_item_does()
    {
        var applied = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "fps" });
        var reordered = applied.Items!.AsEnumerable().Reverse().ToList();
        var offOnly = PerfOverlayRoutes.Apply(applied, new PerfOverlaySettingsPatch { Items = reordered });
        Assert.Equal("fps", Ids(offOnly.Items!).Single());
        Assert.Empty(offOnly.PresetOverrides);

        var offMode = applied.Items!.Select(i => new PerfOverlayItem { Id = i.Id, Show = i.Show, On = i.On, Color = i.Id == "gpu.fan" ? "#00FF00" : i.Color }).ToList();
        Assert.Empty(PerfOverlayRoutes.Apply(applied, new PerfOverlaySettingsPatch { Items = offMode }).PresetOverrides);

        var turnedOn = applied.Items!.Select(i => new PerfOverlayItem { Id = i.Id, Show = i.Show, On = i.Id == "gpu.fan" || i.On == true, Color = i.Color }).ToList();
        var edited = PerfOverlayRoutes.Apply(applied, new PerfOverlaySettingsPatch { Items = turnedOn });
        Assert.Equal(new[] { "fps" }, PerfOverlayRules.OnItems(PerfOverlayPresets.BuiltIn("fps")!.Items).Select(i => i.Id));
        Assert.Equal(new[] { "gpu.fan", "fps" }.OrderBy(x => x), Ids(edited.PresetOverrides["fps"].Items).OrderBy(x => x));
    }

    [Fact]
    public void The_state_block_carries_only_the_on_items_and_the_editing_flag()
    {
        var applied = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "frames", Enabled = true });
        var state = PerfOverlayRoutes.State(applied, editing: true);
        Assert.Equal(new[] { "fps", "fps.low1", "fps.avg", "frametime" }, Ids(state.Items));
        Assert.Equal(4, state.Items.Count);
        Assert.True(state.Editing);
        Assert.False(PerfOverlayRoutes.State(applied).Editing);
    }

    [Fact]
    public void Saved_presets_keep_only_their_on_items_and_apply_back_in_full()
    {
        var saved = PerfOverlayRoutes.SavePreset(PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "frames" }), "Mine", out _);
        Assert.Equal(4, saved.SavedPresets[0].Config.Items.Count);
        var again = PerfOverlayRoutes.Apply(PerfOverlayRoutes.Apply(saved, new PerfOverlaySettingsPatch { Preset = "fps" }), new PerfOverlaySettingsPatch { Preset = saved.Preset });
        Assert.Equal(PerfOverlayCatalog.All.Length, again.Items!.Count);
        Assert.Equal(new[] { "fps", "fps.low1", "fps.avg", "frametime" }, Ids(again.Items));
        Assert.Empty(again.PresetOverrides);
    }

    // ---- presets

    [Fact]
    public void Every_built_in_preset_survives_normalization_unchanged()
    {
        foreach (var id in PerfOverlayPresets.BuiltInIds)
        {
            var look = PerfOverlayPresets.BuiltIn(id)!;
            Assert.True(PerfOverlayRules.SameLook(look, PerfOverlayRules.NormalizedLook(look)), id);
            Assert.NotEmpty(look.Items);
        }
        Assert.Null(PerfOverlayPresets.BuiltIn("custom"));
        Assert.Null(PerfOverlayPresets.BuiltIn("nope"));
    }

    [Fact]
    public void The_built_in_presets_match_the_contract()
    {
        var fps = PerfOverlayPresets.BuiltIn("fps")!;
        Assert.Equal(new[] { "fps" }, Ids(fps.Items));
        Assert.False(fps.Plate);

        var frames = PerfOverlayPresets.BuiltIn("frames")!;
        Assert.Equal(new[] { "fps", "fps.low1", "fps.avg", "frametime" }, Ids(frames.Items));
        Assert.Equal("graph", frames.Items[3].Show);

        var strip = PerfOverlayPresets.BuiltIn("strip")!;
        Assert.Equal("strip", strip.Layout);
        Assert.True(strip.Plate);
        Assert.Equal(60, strip.PlateOpacity);
        Assert.Equal(new[] { "fps", "fps.low1", "frametime", "gpu.load", "gpu.temp", "cpu.load", "cpu.temp", "ram.used", "gpu.vram" }, Ids(strip.Items));

        var standard = PerfOverlayPresets.BuiltIn("standard")!;
        Assert.Equal("stacked", standard.Layout);
        Assert.False(standard.Plate);
        Assert.Equal(13, standard.Items.Count);
        Assert.Equal("frametime", standard.Items[^1].Id);

        var detailed = PerfOverlayPresets.BuiltIn("detailed")!;
        Assert.Equal("large", detailed.GraphSize);
        Assert.Equal(70, detailed.PlateOpacity);
        Assert.Equal("bar", detailed.Items.Single(i => i.Id == "gpu.vram").Show);
        Assert.Equal("bar", detailed.Items.Single(i => i.Id == "cpu.cores").Show);
        Assert.Equal("system.time", detailed.Items[^1].Id);
        Assert.Equal(new[] { "gpu.load", "gpu.temp", "gpu.hotspot", "gpu.memtemp", "gpu.clock", "gpu.power", "gpu.fan", "gpu.vram" }, Ids(detailed.Items.Take(8)));
        Assert.Equal(new[] { "cpu.load", "cpu.temp", "cpu.clock", "cpu.power", "cpu.cores", "ram.used" }, Ids(detailed.Items.Skip(8).Take(6)));

        foreach (var id in PerfOverlayPresets.BuiltInIds)
        {
            var look = PerfOverlayPresets.BuiltIn(id)!;
            Assert.Equal(PerfOverlayPresets.DefaultValueColor, look.ValueColor);
            Assert.Equal(PerfOverlayPresets.DefaultLabelColor, look.LabelColor);
            Assert.True(look.Outline && look.ThresholdColors);
        }
    }

    [Fact]
    public void Applying_a_preset_replaces_the_look_and_never_touches_the_user_fields()
    {
        var current = new PerfOverlaySettings
        {
            Enabled = true, DisplayId = "disp-1", HideFromCapture = true, Corner = "bottom-right",
            OffsetX = 30, OffsetY = 40, ScalePercent = 150, Plate = true, ValueColor = "#112233",
        };
        var next = PerfOverlayRoutes.Apply(current, new PerfOverlaySettingsPatch { Preset = "frames" });
        Assert.Equal("frames", next.Preset);
        Assert.Equal(new[] { "fps", "fps.low1", "fps.avg", "frametime" }, Ids(next.Items!));
        Assert.False(next.Plate);
        Assert.Equal(PerfOverlayPresets.DefaultValueColor, next.ValueColor);
        Assert.True(next.Enabled);
        Assert.Equal("disp-1", next.DisplayId);
        Assert.True(next.HideFromCapture);
        Assert.Equal("bottom-right", next.Corner);
        Assert.Equal(30, next.OffsetX);
        Assert.Equal(40, next.OffsetY);
        Assert.Equal(150, next.ScalePercent);
    }

    [Fact]
    public void Editing_stores_into_the_selected_built_in_as_its_override_and_each_preset_keeps_its_own_edits()
    {
        var applied = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "detailed" });
        Assert.Empty(applied.PresetOverrides);

        var edited = PerfOverlayRoutes.Apply(applied, new PerfOverlaySettingsPatch { ValueColor = "#00FF00" });
        Assert.Equal("detailed", edited.Preset);
        Assert.Equal("#00FF00", edited.PresetOverrides["detailed"].ValueColor);
        Assert.Single(edited.PresetOverrides);

        var other = PerfOverlayRoutes.Apply(edited, new PerfOverlaySettingsPatch { Preset = "frames" });
        Assert.Equal(PerfOverlayPresets.DefaultValueColor, other.ValueColor);

        var back = PerfOverlayRoutes.Apply(other, new PerfOverlaySettingsPatch { Preset = "detailed" });
        Assert.Equal("#00FF00", back.ValueColor);
        Assert.Equal("#00FF00", back.PresetOverrides["detailed"].ValueColor);
    }

    [Fact]
    public void Undoing_an_edit_back_to_the_built_in_look_drops_the_override()
    {
        var edited = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "frames", ValueColor = "#00FF00" });
        Assert.True(edited.PresetOverrides.ContainsKey("frames"));
        var undone = PerfOverlayRoutes.Apply(edited, new PerfOverlaySettingsPatch { ValueColor = PerfOverlayPresets.DefaultValueColor });
        Assert.Empty(undone.PresetOverrides);
    }

    [Fact]
    public void Resetting_a_built_in_removes_its_override_and_reapplies_it_only_when_selected()
    {
        var edited = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "detailed", ValueColor = "#00FF00" });
        var elsewhere = PerfOverlayRoutes.Apply(edited, new PerfOverlaySettingsPatch { Preset = "fps" });
        var resetOther = PerfOverlayRoutes.ResetBuiltIn(elsewhere, "detailed", out var changedOther);
        Assert.True(changedOther);
        Assert.Empty(resetOther.PresetOverrides);
        Assert.Equal("fps", resetOther.Preset);

        var resetSelected = PerfOverlayRoutes.ResetBuiltIn(edited, "detailed", out var changed);
        Assert.True(changed);
        Assert.Empty(resetSelected.PresetOverrides);
        Assert.Equal("detailed", resetSelected.Preset);
        Assert.Equal(PerfOverlayPresets.DefaultValueColor, resetSelected.ValueColor);
        Assert.Equal("large", resetSelected.GraphSize);

        PerfOverlayRoutes.ResetBuiltIn(resetSelected, "detailed", out var again);
        Assert.False(again);
    }

    [Fact]
    public void Resetting_keeps_the_global_fields_and_the_other_overrides()
    {
        var a = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "fps", Corner = "bottom-right", OffsetX = 12, Enabled = true, Plate = true });
        var b = PerfOverlayRoutes.Apply(a, new PerfOverlaySettingsPatch { Preset = "frames", ValueColor = "#00FF00" });
        var reset = PerfOverlayRoutes.ResetBuiltIn(b, "fps", out _);
        Assert.Equal("bottom-right", reset.Corner);
        Assert.Equal(12, reset.OffsetX);
        Assert.True(reset.Enabled);
        Assert.Equal(new[] { "frames" }, reset.PresetOverrides.Keys);
    }

    [Fact]
    public void Only_built_in_ids_have_overrides_and_stored_ones_are_sanitized_on_read()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings
        {
            PresetOverrides = new Dictionary<string, PerfOverlayLook>
            {
                ["fps"] = new PerfOverlayLook { ValueColor = "bogus", Items = new List<PerfOverlayItem> { Item("fps"), Item("fps.avg") } },
                ["nope"] = new PerfOverlayLook(),
                ["frames"] = PerfOverlayPresets.BuiltIn("frames")!,
            },
        });
        Assert.Equal(new[] { "fps" }, s.PresetOverrides.Keys);
        Assert.Equal(PerfOverlayPresets.DefaultValueColor, s.PresetOverrides["fps"].ValueColor);
        Assert.Equal(2, s.PresetOverrides["fps"].Items.Count);
    }

    [Fact]
    public void An_unknown_stored_preset_falls_back_to_standard_and_its_effective_look()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings { Preset = "gone", Items = new List<PerfOverlayItem> { Item("fps") } });
        Assert.Equal("standard", s.Preset);
        Assert.Equal(PerfOverlayPresets.BuiltIn("standard")!.Items.Count, Ids(s.Items!).Length);
        Assert.Empty(s.PresetOverrides);
    }

    [Fact]
    public void The_retired_custom_selection_becomes_standard_with_the_current_look_as_its_override()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings
        {
            Preset = "custom",
            ValueColor = "#00FF00",
            Layout = "strip",
            Items = new List<PerfOverlayItem> { Item("fps"), Item("gpu.load", "bar") },
        });
        Assert.Equal("standard", s.Preset);
        Assert.Equal("#00FF00", s.ValueColor);
        Assert.Equal("strip", s.Layout);
        Assert.Equal(new[] { "fps", "gpu.load" }, Ids(s.Items!));
        var stored = s.PresetOverrides["standard"];
        Assert.Equal("#00FF00", stored.ValueColor);
        Assert.Equal(new[] { "fps", "gpu.load" }, Ids(stored.Items));
        Assert.Equal("bar", stored.Items[1].Show);
        // Idempotent: the next read of what was written changes nothing.
        var again = PerfOverlayRules.Normalized(s);
        Assert.Equal("standard", again.Preset);
        Assert.Equal(Ids(s.Items!), Ids(again.Items!));
    }

    [Fact]
    public void A_stored_look_that_differs_from_its_selected_preset_is_adopted_as_that_presets_edit()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings
        {
            Preset = "frames",
            ValueColor = "#00FF00",
            Items = PerfOverlayPresets.BuiltIn("frames")!.Items,
        });
        Assert.Equal("frames", s.Preset);
        Assert.Equal("#00FF00", s.PresetOverrides["frames"].ValueColor);
    }

    [Fact]
    public void A_patch_changes_only_the_fields_it_carries()
    {
        var current = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Enabled = true, Corner = "bottom-right", Items = new List<PerfOverlayItem> { Item("fps") } });
        var next = PerfOverlayRoutes.Apply(current, new PerfOverlaySettingsPatch { ScalePercent = 150 });
        Assert.True(next.Enabled);
        Assert.Equal("bottom-right", next.Corner);
        Assert.Equal(new[] { "fps" }, Ids(next.Items!));
        Assert.Equal(150, next.ScalePercent);
    }

    [Fact]
    public void A_patch_is_normalized()
    {
        var next = PerfOverlayRoutes.Apply(new PerfOverlaySettings(), new PerfOverlaySettingsPatch { Corner = "nowhere", ScalePercent = 1, Layout = "x" });
        Assert.Equal("top-left", next.Corner);
        Assert.Equal(PerfOverlayRules.MinScalePercent, next.ScalePercent);
        Assert.Equal("stacked", next.Layout);
    }

    // ---- migration

    [Fact]
    public void A_first_version_config_with_nothing_off_becomes_the_standard_preset_and_keeps_the_plate()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings { ShowGpu = true, ShowCpu = true, Plate = true, Corner = "bottom-left" });
        Assert.Equal("standard", s.Preset);
        Assert.Equal(PerfOverlayPresets.BuiltIn("standard")!.Items.Count, Ids(s.Items!).Length);
        Assert.True(s.Plate);
        Assert.Equal("bottom-left", s.Corner);
    }

    [Theory]
    [InlineData("gpu", new[] { "cpu.temp", "cpu.load", "cpu.clock", "cpu.power", "ram.used", "fps", "fps.low1", "fps.avg", "frametime" })]
    [InlineData("cpu", new[] { "gpu.temp", "gpu.load", "gpu.clock", "gpu.power", "ram.used", "fps", "fps.low1", "fps.avg", "frametime" })]
    [InlineData("ram", new[] { "gpu.temp", "gpu.load", "gpu.clock", "gpu.power", "cpu.temp", "cpu.load", "cpu.clock", "cpu.power", "fps", "fps.low1", "fps.avg", "frametime" })]
    [InlineData("fps", new[] { "gpu.temp", "gpu.load", "gpu.clock", "gpu.power", "cpu.temp", "cpu.load", "cpu.clock", "cpu.power", "ram.used", "frametime" })]
    [InlineData("frametime", new[] { "gpu.temp", "gpu.load", "gpu.clock", "gpu.power", "cpu.temp", "cpu.load", "cpu.clock", "cpu.power", "ram.used", "fps", "fps.low1", "fps.avg" })]
    [InlineData("clock", new[] { "gpu.temp", "gpu.load", "gpu.power", "cpu.temp", "cpu.load", "cpu.power", "ram.used", "fps", "fps.low1", "fps.avg", "frametime" })]
    [InlineData("power", new[] { "gpu.temp", "gpu.load", "gpu.clock", "cpu.temp", "cpu.load", "cpu.clock", "ram.used", "fps", "fps.low1", "fps.avg", "frametime" })]
    public void A_first_version_flag_turned_off_drops_its_items_and_keeps_them_as_the_standard_override(string off, string[] expected)
    {
        var old = new PerfOverlaySettings();
        switch (off)
        {
            case "gpu": old.ShowGpu = false; break;
            case "cpu": old.ShowCpu = false; break;
            case "ram": old.ShowRam = false; break;
            case "fps": old.ShowFps = false; break;
            case "frametime": old.ShowFrametime = false; break;
            case "clock": old.ShowClock = false; break;
            case "power": old.ShowPower = false; break;
        }
        var s = PerfOverlayRules.Normalized(old);
        Assert.Equal(expected, Ids(s.Items!));
        Assert.Equal("standard", s.Preset);
        Assert.Equal(expected, Ids(s.PresetOverrides["standard"].Items));
    }

    [Fact]
    public void Migration_runs_only_while_there_is_no_item_list()
    {
        var migrated = PerfOverlayRules.Normalized(new PerfOverlaySettings { ShowGpu = false });
        // A later read of the written config: the legacy flags are gone from it and the list is what counts.
        var again = PerfOverlayRules.Normalized(migrated);
        Assert.Equal(AllIds(migrated.Items!), AllIds(again.Items!));
        Assert.Equal(Ids(migrated.Items!), Ids(again.Items!));
        Assert.Null(again.ShowGpu);
        var withFlag = PerfOverlayRules.Normalized(new PerfOverlaySettings { ShowGpu = false, Items = new List<PerfOverlayItem> { Item("gpu.load") } });
        Assert.Equal(new[] { "gpu.load" }, Ids(withFlag.Items!));
    }

    // ---- saved presets

    [Fact]
    public void Saving_a_preset_stores_the_current_look_and_selects_it()
    {
        var edited = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "fps", ValueColor = "#00FF00", Corner = "top-right" });
        var saved = PerfOverlayRoutes.SavePreset(edited, "My look", out var ok);
        Assert.True(ok);
        var preset = Assert.Single(saved.SavedPresets);
        Assert.StartsWith("u-", preset.Id);
        Assert.Equal("My look", preset.Name);
        Assert.Equal("#00FF00", preset.Config.ValueColor);
        Assert.Equal(preset.Id, saved.Preset);
        Assert.Equal("top-right", saved.Corner);
    }

    [Fact]
    public void A_saved_preset_applies_like_a_built_in_and_edits_update_it_in_place()
    {
        var a = PerfOverlayRoutes.SavePreset(PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "strip" }), "S", out _);
        var id = a.Preset;
        var other = PerfOverlayRoutes.Apply(a, new PerfOverlaySettingsPatch { Preset = "fps" });
        Assert.Equal("stacked", other.Layout);
        var back = PerfOverlayRoutes.Apply(other, new PerfOverlaySettingsPatch { Preset = id });
        Assert.Equal("strip", back.Layout);
        Assert.Equal(id, back.Preset);
        var edited = PerfOverlayRoutes.Apply(back, new PerfOverlaySettingsPatch { Plate = false });
        Assert.False(edited.SavedPresets.Single().Config.Plate);
        Assert.Equal(id, edited.Preset);
        Assert.False(edited.PresetOverrides.ContainsKey("strip"));
        var reselected = PerfOverlayRoutes.Apply(PerfOverlayRoutes.Apply(edited, new PerfOverlaySettingsPatch { Preset = "fps" }), new PerfOverlaySettingsPatch { Preset = id });
        Assert.False(reselected.Plate);
    }

    [Fact]
    public void At_most_twenty_presets_can_be_saved()
    {
        var s = new PerfOverlaySettings();
        for (var i = 0; i < PerfOverlayRules.MaxSavedPresets; i++)
        {
            s = PerfOverlayRoutes.SavePreset(s, "p" + i, out var ok);
            Assert.True(ok);
        }
        var over = PerfOverlayRoutes.SavePreset(s, "extra", out var accepted);
        Assert.False(accepted);
        Assert.Equal(PerfOverlayRules.MaxSavedPresets, over.SavedPresets.Count);
    }

    [Theory]
    [InlineData("  My look  ", "My look")]
    [InlineData("x", "x")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void Names_are_trimmed_and_must_not_be_empty(string? input, string? expected)
    {
        Assert.Equal(expected, PerfOverlayRules.CleanName(input));
    }

    [Fact]
    public void Names_are_limited_to_forty_characters()
    {
        Assert.NotNull(PerfOverlayRules.CleanName(new string('a', 40)));
        Assert.Null(PerfOverlayRules.CleanName(new string('a', 41)));
    }

    [Fact]
    public void Renaming_changes_only_the_name_and_reports_an_unknown_id()
    {
        var s = PerfOverlayRoutes.SavePreset(null, "Old", out _);
        var id = s.SavedPresets[0].Id;
        var renamed = PerfOverlayRoutes.RenamePreset(s, id, "New", out var found);
        Assert.True(found);
        Assert.Equal("New", renamed.SavedPresets[0].Name);
        Assert.Equal(id, renamed.Preset);
        PerfOverlayRoutes.RenamePreset(s, "u-nope", "X", out var missing);
        Assert.False(missing);
        PerfOverlayRoutes.RenamePreset(s, "fps", "X", out var builtIn);
        Assert.False(builtIn);
    }

    [Fact]
    public void Deleting_the_selected_preset_selects_standard_with_its_effective_look()
    {
        var s = PerfOverlayRoutes.SavePreset(PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "strip" }), "S", out _);
        var deleted = PerfOverlayRoutes.DeletePreset(s, s.Preset, out var found);
        Assert.True(found);
        Assert.Empty(deleted.SavedPresets);
        Assert.Equal("standard", deleted.Preset);
        Assert.Equal("stacked", deleted.Layout);
        Assert.Empty(deleted.PresetOverrides);
    }

    [Fact]
    public void Deleting_another_preset_keeps_the_selection()
    {
        var a = PerfOverlayRoutes.SavePreset(null, "A", out _);
        var b = PerfOverlayRoutes.SavePreset(a, "B", out _);
        var deleted = PerfOverlayRoutes.DeletePreset(b, a.SavedPresets[0].Id, out var found);
        Assert.True(found);
        Assert.Equal(b.Preset, deleted.Preset);
        PerfOverlayRoutes.DeletePreset(deleted, "u-nope", out var missing);
        Assert.False(missing);
    }

    [Fact]
    public void Stored_saved_presets_are_sanitized_on_read()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings
        {
            Items = new List<PerfOverlayItem>(),
            SavedPresets = new List<PerfOverlaySavedPreset>
            {
                new() { Id = "u-1", Name = "ok", Config = new PerfOverlayLook { Items = new List<PerfOverlayItem> { Item("fps"), Item("bogus") } } },
                new() { Id = "u-1", Name = "dup" },
                new() { Id = "fps", Name = "shadows a built-in" },
                new() { Id = "u-2", Name = "   " },
                new() { Id = "", Name = "no id" },
            },
        });
        var kept = Assert.Single(s.SavedPresets);
        Assert.Equal(new[] { "fps" }, Ids(kept.Config.Items));
    }

    // ---- response and state

    [Fact]
    public void The_response_lists_every_preset_and_the_catalog_with_availability()
    {
        var saved = PerfOverlayRoutes.SavePreset(null, "Mine", out _);
        var response = PerfOverlayRoutes.ToResponse(saved, new Dictionary<string, bool> { ["gpu.fan"] = false });
        Assert.Equal(new[] { "fps", "frames", "strip", "standard", "detailed" }, response.Presets.Take(5).Select(p => p.Id));
        Assert.All(response.Presets.Take(5), p => { Assert.True(p.BuiltIn); Assert.Null(p.Name); });
        Assert.False(response.Presets[5].BuiltIn);
        Assert.Equal("Mine", response.Presets[5].Name);
        Assert.Equal(PerfOverlayCatalog.All.Length, response.Catalog.Count);
        Assert.False(response.Catalog.Single(c => c.Id == "gpu.fan").Available);
        Assert.True(response.Catalog.Single(c => c.Id == "gpu.load").Available);
        Assert.Equal(new[] { "number", "bar", "graph" }, response.Catalog.Single(c => c.Id == "gpu.load").Modes);
        Assert.Equal(response.Presets[5].Id, response.Preset);
        Assert.All(response.Presets, p => Assert.False(p.Customized));
    }

    [Fact]
    public void A_built_ins_entry_is_customized_with_its_effective_look_only_while_an_override_exists()
    {
        var edited = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "frames", ValueColor = "#00FF00" });
        var response = PerfOverlayRoutes.ToResponse(edited, new Dictionary<string, bool>());
        var frames = response.Presets.Single(p => p.Id == "frames");
        Assert.True(frames.Customized);
        Assert.Equal("#00FF00", frames.Config.ValueColor);
        Assert.All(response.Presets.Where(p => p.Id != "frames"), p => Assert.False(p.Customized));
        Assert.Equal(PerfOverlayPresets.DefaultValueColor, response.Presets.Single(p => p.Id == "standard").Config.ValueColor);

        var reset = PerfOverlayRoutes.ToResponse(PerfOverlayRoutes.ResetBuiltIn(edited, "frames", out _), new Dictionary<string, bool>());
        Assert.False(reset.Presets.Single(p => p.Id == "frames").Customized);
        Assert.Equal(PerfOverlayPresets.DefaultValueColor, reset.Presets.Single(p => p.Id == "frames").Config.ValueColor);
    }

    [Fact]
    public void The_state_block_mirrors_the_normalized_settings()
    {
        var state = PerfOverlayRoutes.State(new PerfOverlaySettings { Corner = "bottom-center", ScalePercent = 10, OffsetY = 12, Layout = "strip", Items = new List<PerfOverlayItem> { Item("fps") } });
        Assert.Equal("bottom-center", state.Corner);
        Assert.Equal(PerfOverlayRules.MinScalePercent, state.ScalePercent);
        Assert.Equal(12, state.OffsetY);
        Assert.Equal("strip", state.Layout);
        Assert.Equal(new[] { "fps" }, Ids(state.Items));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void Fps_capture_is_wanted_by_any_fps_metric_or_the_graph(bool fps, bool frametime, bool expected)
    {
        var items = new List<PerfOverlayItem> { Item("cpu.load") };
        if (fps) items.Add(Item("fps.low1"));
        if (frametime) items.Add(Item("frametime", "graph"));
        Assert.Equal(expected, PerfOverlayRules.WantsFps(new PerfOverlaySettings { Items = items }));
    }

    [Theory]
    [InlineData(18363, false)]
    [InlineData(19041, true)]
    [InlineData(26100, true)]
    public void Capture_exclusion_needs_windows_10_2004(int build, bool expected)
    {
        Assert.Equal(expected, PerfOverlayRules.CaptureExclusionSupported(new OperatingSystem(PlatformID.Win32NT, new Version(10, 0, build))));
    }

    [Fact]
    public void Capture_exclusion_is_unsupported_off_windows()
    {
        Assert.False(PerfOverlayRules.CaptureExclusionSupported(new OperatingSystem(PlatformID.Unix, new Version(10, 0, 19041))));
    }
}
