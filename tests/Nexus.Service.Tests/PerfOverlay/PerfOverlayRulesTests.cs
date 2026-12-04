using Nexus.Service.Models.PerfOverlay;
using Nexus.Service.PerfOverlay;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;

namespace Nexus.Service.Tests.PerfOverlay;

public class PerfOverlayRulesTests
{
    private static string[] Ids(IEnumerable<PerfOverlayItem> items) => items.Select(i => i.Id).ToArray();

    private static PerfOverlayItem M(string metric, string? show = null, string? label = null, string? color = null, string? id = null) =>
        new() { Id = id ?? metric, Label = label ?? PerfOverlayCatalog.Find(metric)?.DefaultLabel ?? "", Metric = metric, Show = show ?? PerfOverlayCatalog.Find(metric)?.DefaultMode ?? "number", Color = color };

    private static PerfOverlayItem S(string sensor, string id, string label = "PUMP", string show = "number") =>
        new() { Id = id, Label = label, Sensor = sensor, Show = show };

    // ---- defaults and clamps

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
        Assert.Empty(s.PresetNames);
        Assert.Equal(Ids(PerfOverlayPresets.BuiltIn("standard")!.Items), Ids(s.Items!));
        Assert.Equal("stacked", s.Layout);
        Assert.True(s.Outline && s.ThresholdColors);
        Assert.Equal(0, s.PlateOpacity);
        Assert.Null(s.Plate);
        Assert.False(s.HideFromCapture);
    }

    [Fact]
    public void Unknown_choices_fall_back_and_numbers_are_clamped()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings
        {
            Corner = "middle", ScalePercent = 900, OffsetX = 9999, OffsetY = -5, Layout = "grid", GraphSize = "huge",
            PlateOpacity = 400, ValueColor = "orange", LabelColor = "#abcdef",
            DisplayId = new string('x', PerfOverlayRules.MaxDisplayIdLength + 1),
            Items = new List<PerfOverlayItem>(),
        });
        Assert.Equal("top-left", s.Corner);
        Assert.Equal(PerfOverlayRules.MaxScalePercent, s.ScalePercent);
        Assert.Equal(PerfOverlayRules.MaxOffsetPercent, s.OffsetX);
        Assert.Equal(100, PerfOverlayRules.MaxOffsetPercent);
        Assert.Equal(0, s.OffsetY);
        Assert.Equal("stacked", s.Layout);
        Assert.Equal("medium", s.GraphSize);
        Assert.Equal(100, s.PlateOpacity);
        Assert.Equal(PerfOverlayPresets.DefaultValueColor, s.ValueColor);
        Assert.Equal("#ABCDEF", s.LabelColor);
        Assert.Equal("", s.DisplayId);
        Assert.Empty(s.Items!);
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

    // ---- items

    [Fact]
    public void Only_shown_items_exist_and_order_labels_and_colors_are_kept()
    {
        var items = PerfOverlayRules.NormalizedItems(new[] { M("cpu.temp", label: "CPU"), M("fps", label: "FPS", color: "#12ab34"), M("gpu.load", "bar", "GPU") });
        Assert.Equal(new[] { "cpu.temp", "fps", "gpu.load" }, Ids(items));
        Assert.Equal("#12AB34", items[1].Color);
        Assert.Equal("bar", items[2].Show);
        Assert.All(items, i => Assert.Null(i.On));
    }

    [Theory]
    [InlineData("  GPU  ", "GPU")]
    [InlineData("ABCDEFGHI", "ABCDEF")]
    [InlineData("ÄÖ☃→ΔΩ", "ÄÖ☃→ΔΩ")]
    [InlineData("", "")]
    [InlineData("  ", "")]
    [InlineData("A\tB\nC", "ABC")]
    public void Labels_are_trimmed_capped_and_stripped_of_control_characters(string input, string expected)
    {
        Assert.Equal(expected, PerfOverlayRules.CleanLabel(input));
        var item = PerfOverlayRules.NormalizedItems(new[] { M("fps", label: input) }).Single();
        Assert.Equal(expected, item.Label);
    }

    [Fact]
    public void A_missing_label_defaults_to_the_metrics_group_and_an_unlabeled_item_can_stay_empty()
    {
        var items = PerfOverlayRules.NormalizedItems(new[]
        {
            new PerfOverlayItem { Id = "a", Metric = "gpu.temp", Show = "number" },
            new PerfOverlayItem { Id = "b", Metric = "system.time", Label = "", Show = "number" },
            new PerfOverlayItem { Id = "c", Sensor = "x/1", Show = "number" },
        });
        Assert.Equal("GPU", items[0].Label);
        Assert.Equal("", items[1].Label);
        Assert.Equal("", items[2].Label);
    }

    [Fact]
    public void An_item_needs_at_least_one_source_and_keeps_both_when_both_are_valid()
    {
        var items = PerfOverlayRules.NormalizedItems(new[]
        {
            new PerfOverlayItem { Id = "both", Label = "X", Metric = "gpu.fan", Sensor = "s/1" },
            new PerfOverlayItem { Id = "none", Label = "X" },
            new PerfOverlayItem { Id = "unknown", Label = "X", Metric = "nonsense" },
            new PerfOverlayItem { Id = "sensor", Label = "X", Sensor = "s/1" },
            new PerfOverlayItem { Id = "metric", Label = "X", Metric = "fps" },
            new PerfOverlayItem { Id = "badmetric", Label = "X", Metric = "nonsense", Sensor = "s/2" },
        });
        Assert.Equal(new[] { "both", "sensor", "metric", "badmetric" }, Ids(items));
        Assert.Equal(("gpu.fan", "s/1"), (items[0].Metric, items[0].Sensor));
        Assert.Equal((null, "s/1"), (items[1].Metric, items[1].Sensor));
        Assert.Equal(("fps", null), (items[2].Metric, items[2].Sensor));
        Assert.Equal((null, "s/2"), (items[3].Metric, items[3].Sensor));
    }

    [Fact]
    public void Setting_a_sensor_on_a_metric_row_keeps_the_metric_and_clearing_it_returns_to_auto()
    {
        var applied = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "detailed" });
        var fan = applied.Items!.Single(i => i.Metric == "gpu.fan");

        var picked = PerfOverlayRoutes.Apply(applied, new PerfOverlaySettingsPatch
        {
            Items = applied.Items!.Select(i => i.Id == fan.Id ? new PerfOverlayItem { Id = i.Id, Label = i.Label, Metric = i.Metric, Sensor = "hub/fan2", Show = i.Show } : i).ToList(),
        });
        var row = picked.Items!.Single(i => i.Id == fan.Id);
        Assert.Equal(("gpu.fan", "hub/fan2"), (row.Metric, row.Sensor));
        Assert.Equal("GPU", row.Label);
        Assert.Equal("hub/fan2", picked.PresetOverrides["detailed"].Items.Single(i => i.Id == fan.Id).Sensor);

        var auto = PerfOverlayRoutes.Apply(picked, new PerfOverlaySettingsPatch
        {
            Items = picked.Items!.Select(i => i.Id == fan.Id ? new PerfOverlayItem { Id = i.Id, Label = i.Label, Metric = i.Metric, Sensor = null, Show = i.Show } : i).ToList(),
        });
        var back = auto.Items!.Single(i => i.Id == fan.Id);
        Assert.Equal(("gpu.fan", null), (back.Metric, back.Sensor));
        Assert.Empty(auto.PresetOverrides);
    }

    [Fact]
    public void An_invalid_sensor_id_on_a_metric_row_is_dropped_and_the_row_stays_on_auto()
    {
        var items = PerfOverlayRules.NormalizedItems(new[]
        {
            new PerfOverlayItem { Id = "a", Label = "GPU", Metric = "gpu.fan", Sensor = new string('s', PerfOverlayRules.MaxSensorIdLength + 1), Show = "number" },
            new PerfOverlayItem { Id = "b", Label = "GPU", Metric = "gpu.fan", Sensor = "", Show = "number" },
        });
        Assert.Equal(new[] { "a", "b" }, Ids(items));
        Assert.All(items, i => Assert.Equal(("gpu.fan", null), (i.Metric, i.Sensor)));
    }

    [Fact]
    public void The_modes_follow_the_effective_source_the_sensor_when_set_else_the_metric()
    {
        string? Type(string id) => id == "fan" ? "Fan" : id == "duty" ? "Control" : null;
        var items = PerfOverlayRules.NormalizedItems(new[]
        {
            new PerfOverlayItem { Id = "a", Label = "GPU", Metric = "gpu.load", Sensor = "fan", Show = "bar" },
            new PerfOverlayItem { Id = "b", Label = "GPU", Metric = "gpu.hotspot", Sensor = "duty", Show = "bar" },
            new PerfOverlayItem { Id = "c", Label = "GPU", Metric = "gpu.hotspot", Show = "graph" },
            new PerfOverlayItem { Id = "d", Label = "GPU", Metric = "gpu.hotspot", Sensor = "fan", Show = "graph" },
        }, Type);
        Assert.Equal(new[] { "number", "bar", "number", "graph" }, items.Select(i => i.Show));
    }

    [Fact]
    public void Row_ids_are_made_up_when_missing_and_repeats_are_dropped()
    {
        var items = PerfOverlayRules.NormalizedItems(new[]
        {
            new PerfOverlayItem { Id = "", Label = "A", Metric = "fps" },
            new PerfOverlayItem { Id = "r1", Label = "B", Metric = "fps.avg" },
            new PerfOverlayItem { Id = "r1", Label = "C", Metric = "fps.low1" },
            M("gpu.temp", id: new string('x', 40)),
        });
        Assert.Equal(3, items.Count);
        Assert.NotEmpty(items[0].Id);
        Assert.Equal("r1", items[1].Id);
        Assert.Equal(PerfOverlayRules.MaxRowIdLength, items[2].Id.Length);
        Assert.Equal(items.Count, Ids(items).Distinct().Count());
    }

    [Fact]
    public void The_same_metric_can_appear_twice_under_different_row_ids()
    {
        var items = PerfOverlayRules.NormalizedItems(new[] { M("gpu.temp", id: "a"), M("gpu.temp", id: "b", label: "HOT") });
        Assert.Equal(new[] { "a", "b" }, Ids(items));
    }

    [Fact]
    public void A_mode_the_metric_does_not_allow_falls_back_to_its_default_keeping_position_color_and_label()
    {
        var items = PerfOverlayRules.NormalizedItems(new[]
        {
            M("cpu.temp"),
            new PerfOverlayItem { Id = "h", Label = "GPU", Metric = "gpu.hotspot", Show = "graph", Color = "#112233" },
            new PerfOverlayItem { Id = "f", Label = "FPS", Metric = "frametime", Show = "bar" },
            new PerfOverlayItem { Id = "e", Label = "FPS", Metric = "fps", Show = "" },
        });
        Assert.Equal(new[] { "cpu.temp", "h", "f", "e" }, Ids(items));
        Assert.Equal("number", items[1].Show);
        Assert.Equal("#112233", items[1].Color);
        Assert.Equal("graph", items[2].Show);
        Assert.Equal("number", items[3].Show);
    }

    [Fact]
    public void A_sensor_may_be_a_number_or_a_graph_and_a_bar_only_for_percent_types()
    {
        string? Type(string id) => id switch { "fan" => "Fan", "duty" => "Control", "lvl" => "Level", "load" => "Load", _ => null };
        var items = PerfOverlayRules.NormalizedItems(new[]
        {
            S("fan", "a", show: "bar"), S("fan", "b", show: "graph"), S("duty", "c", show: "bar"),
            S("lvl", "d", show: "bar"), S("load", "e", show: "bar"), S("fan", "f", show: "weird"),
        }, Type);
        Assert.Equal(new[] { "number", "graph", "bar", "bar", "bar", "number" }, items.Select(i => i.Show));
    }

    [Fact]
    public void A_sensor_of_unknown_type_keeps_its_bar_until_the_type_is_known()
    {
        var items = PerfOverlayRules.NormalizedItems(new[] { S("gone", "a", show: "bar") }, _ => null);
        Assert.Equal("bar", items[0].Show);
        Assert.Equal("bar", PerfOverlayRules.NormalizedItems(new[] { S("gone", "a", show: "bar") }).Single().Show);
    }

    [Fact]
    public void At_most_thirty_two_items_are_kept()
    {
        var items = PerfOverlayRules.NormalizedItems(Enumerable.Range(0, 50).Select(i => S("s/" + i, "r" + i, "L")).ToList());
        Assert.Equal(PerfOverlayRules.MaxItems, items.Count);
        Assert.Equal("r0", items[0].Id);
        Assert.Equal("r31", items[^1].Id);
    }

    [Fact]
    public void An_over_long_sensor_id_is_dropped()
    {
        Assert.Empty(PerfOverlayRules.NormalizedItems(new[] { S(new string('s', PerfOverlayRules.MaxSensorIdLength + 1), "a") }));
    }

    [Fact]
    public void Entries_from_the_earlier_dev_lists_migrate_off_ones_dropped_and_bare_metric_ids_become_metric_items()
    {
        var items = PerfOverlayRules.NormalizedItems(new[]
        {
            new PerfOverlayItem { Id = "gpu.temp", Show = "number", On = true },
            new PerfOverlayItem { Id = "gpu.fan", Show = "number", On = false },
            new PerfOverlayItem { Id = "ram.used", Show = "bar" },
            new PerfOverlayItem { Id = "gpu.load", Show = "bar", Color = "#00FF00", On = true },
        });
        Assert.Equal(new[] { "gpu.temp", "ram.used", "gpu.load" }, Ids(items));
        Assert.Equal(new[] { "gpu.temp", "ram.used", "gpu.load" }, items.Select(i => i.Metric));
        Assert.Equal(new[] { "GPU", "RAM", "GPU" }, items.Select(i => i.Label));
        Assert.Equal("#00FF00", items[2].Color);
        Assert.All(items, i => Assert.Null(i.On));
    }

    [Fact]
    public void A_stored_list_without_a_flag_roundtrips_through_the_settings_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "perf-ovl-r5-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "settings.json");
            File.WriteAllText(file, "{\"schemaVersion\": " + NexusSettings.CurrentSchemaVersion
                + ", \"perfOverlay\": {\"preset\":\"fps\",\"items\":[{\"id\":\"fps\",\"show\":\"number\",\"on\":true},{\"id\":\"gpu.fan\",\"show\":\"number\",\"on\":false}]}}");
            using var store = new JsonConfigStore(file);
            var s = PerfOverlayRules.Normalized(store.Load().PerfOverlay);
            Assert.Equal(new[] { "fps" }, Ids(s.Items!));
            Assert.Equal("FPS", s.Items![0].Label);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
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
            Assert.Equal(look.Items.Count, look.Items.Select(i => i.Id).Distinct().Count());
            Assert.All(look.Items, i => Assert.NotNull(i.Metric));
        }
        Assert.Null(PerfOverlayPresets.BuiltIn("custom"));
        Assert.Null(PerfOverlayPresets.BuiltIn("nope"));
    }

    [Fact]
    public void The_built_in_presets_match_the_contract_with_their_group_labels()
    {
        string[] Metrics(PerfOverlayLook l) => l.Items.Select(i => i.Metric!).ToArray();
        var fps = PerfOverlayPresets.BuiltIn("fps")!;
        Assert.Equal(new[] { "fps" }, Metrics(fps));
        Assert.Equal(0, fps.PlateOpacity);

        var frames = PerfOverlayPresets.BuiltIn("frames")!;
        Assert.Equal(new[] { "fps", "fps.low1", "fps.avg", "frametime" }, Metrics(frames));
        Assert.Equal("graph", frames.Items[3].Show);
        Assert.All(frames.Items, i => Assert.Equal("FPS", i.Label));

        var strip = PerfOverlayPresets.BuiltIn("strip")!;
        Assert.Equal("strip", strip.Layout);
        Assert.Equal(60, strip.PlateOpacity);
        Assert.Equal(new[] { "fps", "fps.low1", "frametime", "gpu.load", "gpu.temp", "cpu.load", "cpu.temp", "ram.used", "gpu.vram" }, Metrics(strip));
        Assert.Equal("VRAM", strip.Items[^1].Label);
        Assert.Equal(new[] { "FPS", "FPS", "FPS", "GPU", "GPU", "CPU", "CPU", "RAM", "VRAM" }, strip.Items.Select(i => i.Label));

        var standard = PerfOverlayPresets.BuiltIn("standard")!;
        Assert.Equal("stacked", standard.Layout);
        Assert.Equal(0, standard.PlateOpacity);
        Assert.Equal(new[] { "gpu.temp", "gpu.load", "gpu.clock", "gpu.power", "cpu.temp", "cpu.load", "cpu.clock", "cpu.power", "ram.used", "fps", "fps.low1", "fps.avg", "frametime" }, Metrics(standard));
        Assert.Equal(new[] { "GPU", "GPU", "GPU", "GPU", "CPU", "CPU", "CPU", "CPU", "RAM", "FPS", "FPS", "FPS", "FPS" }, standard.Items.Select(i => i.Label));

        var detailed = PerfOverlayPresets.BuiltIn("detailed")!;
        Assert.Equal("large", detailed.GraphSize);
        Assert.Equal(70, detailed.PlateOpacity);
        Assert.Equal(new[] { "gpu.load", "gpu.temp", "gpu.hotspot", "gpu.memtemp", "gpu.clock", "gpu.power", "gpu.fan", "gpu.vram" }, Metrics(detailed).Take(8));
        Assert.Equal(new[] { "cpu.load", "cpu.temp", "cpu.clock", "cpu.power", "cpu.cores", "ram.used" }, Metrics(detailed).Skip(8).Take(6));
        Assert.Equal("bar", detailed.Items.Single(i => i.Metric == "gpu.vram").Show);
        Assert.Equal("system.time", detailed.Items[^1].Metric);
        Assert.Equal("", detailed.Items[^1].Label);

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
            OffsetX = 30, OffsetY = 40, ScalePercent = 150,
        };
        var next = PerfOverlayRoutes.Apply(current, new PerfOverlaySettingsPatch { Preset = "frames" });
        Assert.Equal("frames", next.Preset);
        Assert.Equal(new[] { "fps", "fps.low1", "fps.avg", "frametime" }, Ids(next.Items!));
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
        Assert.Equal("#00FF00", edited.PresetOverrides["detailed"].ValueColor);
        Assert.Single(edited.PresetOverrides);

        var other = PerfOverlayRoutes.Apply(edited, new PerfOverlaySettingsPatch { Preset = "frames" });
        Assert.Equal(PerfOverlayPresets.DefaultValueColor, other.ValueColor);
        var back = PerfOverlayRoutes.Apply(other, new PerfOverlaySettingsPatch { Preset = "detailed" });
        Assert.Equal("#00FF00", back.ValueColor);
    }

    [Fact]
    public void Item_edits_are_stored_with_the_preset_and_undoing_them_drops_the_override()
    {
        var applied = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "frames" });
        var extra = new List<PerfOverlayItem>(applied.Items!) { S("pump/rpm", "x1", "PUMP") };
        var edited = PerfOverlayRoutes.Apply(applied, new PerfOverlaySettingsPatch { Items = extra });
        Assert.Equal(5, edited.PresetOverrides["frames"].Items.Count);
        Assert.Equal("pump/rpm", edited.PresetOverrides["frames"].Items[4].Sensor);

        var undone = PerfOverlayRoutes.Apply(edited, new PerfOverlaySettingsPatch { Items = PerfOverlayPresets.BuiltIn("frames")!.Items });
        Assert.Empty(undone.PresetOverrides);
    }

    [Fact]
    public void Changing_only_a_row_id_stores_no_override_since_items_compare_by_content()
    {
        var applied = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "fps" });
        var renamed = applied.Items!.Select(i => new PerfOverlayItem { Id = "other", Label = i.Label, Metric = i.Metric, Show = i.Show, Color = i.Color }).ToList();
        Assert.Empty(PerfOverlayRoutes.Apply(applied, new PerfOverlaySettingsPatch { Items = renamed }).PresetOverrides);
    }

    [Fact]
    public void A_label_edit_is_an_edit()
    {
        var applied = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "fps" });
        var edited = PerfOverlayRoutes.Apply(applied, new PerfOverlaySettingsPatch { Items = new List<PerfOverlayItem> { M("fps", label: "FRAMES") } });
        Assert.Equal("FRAMES", edited.PresetOverrides["fps"].Items[0].Label);
    }

    [Fact]
    public void A_preset_patch_with_items_applies_the_items_after_the_preset()
    {
        var s = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "fps", Items = new List<PerfOverlayItem> { M("cpu.load", "bar") } });
        Assert.Equal("fps", s.Preset);
        Assert.Equal(new[] { "cpu.load" }, Ids(s.Items!));
        Assert.True(s.PresetOverrides.ContainsKey("fps"));
    }

    [Fact]
    public void Moving_the_overlay_stores_no_override()
    {
        var s = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Corner = "top-center", OffsetX = 5, ScalePercent = 120, DisplayId = "x", Enabled = true, HideFromCapture = true });
        Assert.Empty(s.PresetOverrides);
    }

    [Fact]
    public void A_patch_changes_only_the_fields_it_carries()
    {
        var current = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Enabled = true, Corner = "bottom-right", Items = new List<PerfOverlayItem> { M("fps") } });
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

    [Fact]
    public void An_unknown_stored_preset_falls_back_to_standard_and_its_effective_look()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings { Preset = "gone", Items = new List<PerfOverlayItem> { M("fps") } });
        Assert.Equal("standard", s.Preset);
        Assert.Equal(PerfOverlayPresets.BuiltIn("standard")!.Items.Count, s.Items!.Count);
        Assert.Empty(s.PresetOverrides);
    }

    [Fact]
    public void The_retired_custom_selection_becomes_standard_with_the_current_look_as_its_override()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings
        {
            Preset = "custom", ValueColor = "#00FF00", Layout = "strip",
            Items = new List<PerfOverlayItem> { M("fps"), M("gpu.load", "bar") },
        });
        Assert.Equal("standard", s.Preset);
        Assert.Equal("#00FF00", s.ValueColor);
        Assert.Equal("strip", s.Layout);
        Assert.Equal(new[] { "fps", "gpu.load" }, Ids(s.Items!));
        Assert.Equal("#00FF00", s.PresetOverrides["standard"].ValueColor);
        var again = PerfOverlayRules.Normalized(s);
        Assert.Equal("standard", again.Preset);
        Assert.Equal(Ids(s.Items!), Ids(again.Items!));
    }

    [Fact]
    public void A_stored_look_that_differs_from_its_selected_preset_is_adopted_as_that_presets_edit()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings { Preset = "frames", ValueColor = "#00FF00", Items = PerfOverlayPresets.BuiltIn("frames")!.Items });
        Assert.Equal("#00FF00", s.PresetOverrides["frames"].ValueColor);
    }

    [Fact]
    public void Only_built_in_ids_have_overrides_and_stored_ones_are_sanitized_on_read()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings
        {
            PresetOverrides = new Dictionary<string, PerfOverlayLook>
            {
                ["fps"] = new PerfOverlayLook { ValueColor = "bogus", Items = new List<PerfOverlayItem> { M("fps"), M("fps.avg") } },
                ["nope"] = new PerfOverlayLook(),
                ["frames"] = PerfOverlayPresets.BuiltIn("frames")!,
            },
        });
        Assert.Equal(new[] { "fps" }, s.PresetOverrides.Keys);
        Assert.Equal(PerfOverlayPresets.DefaultValueColor, s.PresetOverrides["fps"].ValueColor);
        Assert.Equal(2, s.PresetOverrides["fps"].Items.Count);
    }

    // ---- first-version migration

    [Fact]
    public void A_first_version_config_with_nothing_off_becomes_the_standard_preset_and_keeps_the_plate()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings { ShowGpu = true, ShowCpu = true, Plate = true, PlateOpacity = 45, Corner = "bottom-left" });
        Assert.Equal("standard", s.Preset);
        Assert.Equal(PerfOverlayPresets.BuiltIn("standard")!.Items.Count, s.Items!.Count);
        Assert.Equal(45, s.PlateOpacity);
        Assert.Null(s.Plate);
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
    public void The_plate_on_switch_migrates_off_to_zero_and_on_keeps_its_opacity_for_the_look_saved_presets_and_overrides()
    {
        var off = PerfOverlayRules.NormalizedLook(new PerfOverlayLook { Plate = false, PlateOpacity = 70, Items = PerfOverlayPresets.BuiltIn("fps")!.Items });
        var on = PerfOverlayRules.NormalizedLook(new PerfOverlayLook { Plate = true, PlateOpacity = 35, Items = PerfOverlayPresets.BuiltIn("fps")!.Items });
        var onWithoutOpacity = PerfOverlayRules.NormalizedLook(new PerfOverlayLook { Plate = true, PlateOpacity = 0, Items = PerfOverlayPresets.BuiltIn("fps")!.Items });
        Assert.Equal((0, 35, 60), (off.PlateOpacity, on.PlateOpacity, onWithoutOpacity.PlateOpacity));
        Assert.All(new[] { off, on, onWithoutOpacity }, l => Assert.Null(l.Plate));

        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings
        {
            Preset = "u-1",
            Items = PerfOverlayPresets.BuiltIn("fps")!.Items,
            Plate = true,
            PlateOpacity = 50,
            SavedPresets = new List<PerfOverlaySavedPreset> { new() { Id = "u-1", Name = "Mine", Config = new PerfOverlayLook { Plate = false, PlateOpacity = 80, Items = PerfOverlayPresets.BuiltIn("fps")!.Items } } },
            PresetOverrides = new Dictionary<string, PerfOverlayLook> { ["frames"] = new PerfOverlayLook { Plate = true, PlateOpacity = 40, Items = PerfOverlayPresets.BuiltIn("frames")!.Items } },
        });
        Assert.Equal(50, s.PlateOpacity);
        Assert.Equal(50, s.SavedPresets.Single().Config.PlateOpacity);
        Assert.Equal(40, s.PresetOverrides["frames"].PlateOpacity);
        Assert.Null(s.Plate);
    }

    [Fact]
    public void A_stored_plate_color_is_dropped_and_the_plate_fields_roundtrip_through_the_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "perf-ovl-plate-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "settings.json");
            File.WriteAllText(file, "{\"schemaVersion\": " + NexusSettings.CurrentSchemaVersion
                + ", \"perfOverlay\": {\"preset\":\"fps\",\"plate\":true,\"plateOpacity\":55,\"plateColor\":\"#FF0000\",\"items\":[{\"id\":\"fps\",\"metric\":\"fps\",\"label\":\"FPS\",\"show\":\"number\"}]}}");
            using var store = new JsonConfigStore(file);
            var s = PerfOverlayRules.Normalized(store.Load().PerfOverlay);
            Assert.Equal(55, s.PlateOpacity);
            var response = PerfOverlayRoutes.ToResponse(store.Load().PerfOverlay, new Dictionary<string, bool>());
            var json = System.Text.Json.JsonSerializer.Serialize(response, Nexus.Service.Serialization.AppJsonContext.Default.PerfOverlaySettingsResponse);
            Assert.DoesNotContain("plateColor", json);
            Assert.DoesNotContain("\"plate\":", json);
            Assert.Contains("\"plateOpacity\":55", json);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void Migration_runs_only_while_there_is_no_item_list()
    {
        var migrated = PerfOverlayRules.Normalized(new PerfOverlaySettings { ShowGpu = false });
        var again = PerfOverlayRules.Normalized(migrated);
        Assert.Equal(Ids(migrated.Items!), Ids(again.Items!));
        Assert.Null(again.ShowGpu);
        var withFlag = PerfOverlayRules.Normalized(new PerfOverlaySettings { ShowGpu = false, Items = new List<PerfOverlayItem> { M("gpu.load") } });
        Assert.Equal(new[] { "gpu.load" }, Ids(withFlag.Items!));
    }

    // ---- reset per tab

    [Fact]
    public void Resetting_data_restores_the_built_ins_items_and_leaves_the_look_and_position()
    {
        var applied = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "frames", Corner = "bottom-right", OffsetX = 9 });
        var edited = PerfOverlayRoutes.Apply(applied, new PerfOverlaySettingsPatch { ValueColor = "#00FF00", Items = new List<PerfOverlayItem> { M("fps", label: "X") } });
        var reset = PerfOverlayRoutes.ResetPart(edited, "data", out var status, out var changed);
        Assert.Equal(200, status);
        Assert.True(changed);
        Assert.Equal(new[] { "fps", "fps.low1", "fps.avg", "frametime" }, Ids(reset.Items!));
        Assert.Equal("#00FF00", reset.ValueColor);
        Assert.Equal("bottom-right", reset.Corner);
        Assert.Equal("#00FF00", reset.PresetOverrides["frames"].ValueColor);
    }

    [Fact]
    public void Resetting_look_restores_the_built_ins_look_and_leaves_the_items()
    {
        var applied = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "detailed" });
        var edited = PerfOverlayRoutes.Apply(applied, new PerfOverlaySettingsPatch { ValueColor = "#00FF00", GraphSize = "small", PlateOpacity = 0, Items = new List<PerfOverlayItem> { M("fps") } });
        var reset = PerfOverlayRoutes.ResetPart(edited, "look", out _, out var changed);
        Assert.True(changed);
        Assert.Equal(PerfOverlayPresets.DefaultValueColor, reset.ValueColor);
        Assert.Equal("large", reset.GraphSize);
        Assert.Equal(70, reset.PlateOpacity);
        Assert.Equal(new[] { "fps" }, Ids(reset.Items!));
        Assert.Equal(new[] { "fps" }, Ids(reset.PresetOverrides["detailed"].Items));
    }

    [Fact]
    public void Resetting_data_then_look_removes_the_override_entirely()
    {
        var edited = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "frames", ValueColor = "#00FF00", Items = new List<PerfOverlayItem> { M("fps") } });
        var a = PerfOverlayRoutes.ResetPart(edited, "data", out _, out _);
        var b = PerfOverlayRoutes.ResetPart(a, "look", out _, out _);
        Assert.Empty(b.PresetOverrides);
    }

    [Fact]
    public void Resetting_position_restores_the_global_defaults_only()
    {
        var s = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "frames", Corner = "bottom-right", OffsetX = 9, OffsetY = 3, ScalePercent = 150, DisplayId = "d", Enabled = true, HideFromCapture = true, ValueColor = "#00FF00" });
        var reset = PerfOverlayRoutes.ResetPart(s, "position", out var status, out var changed);
        Assert.Equal(200, status);
        Assert.True(changed);
        Assert.Equal(("", "top-left", 0, 0, 100), (reset.DisplayId, reset.Corner, reset.OffsetX, reset.OffsetY, reset.ScalePercent));
        Assert.True(reset.Enabled);
        Assert.True(reset.HideFromCapture);
        Assert.Equal("#00FF00", reset.ValueColor);
        PerfOverlayRoutes.ResetPart(reset, "position", out _, out var again);
        Assert.False(again);
    }

    [Fact]
    public void Resetting_data_or_look_on_a_saved_preset_is_a_conflict_and_position_still_works()
    {
        var saved = PerfOverlayRoutes.SavePreset(PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "frames", Corner = "top-right" }), "Mine", out _);
        PerfOverlayRoutes.ResetPart(saved, "data", out var dataStatus, out var dataChanged);
        PerfOverlayRoutes.ResetPart(saved, "look", out var lookStatus, out var lookChanged);
        Assert.Equal(409, dataStatus);
        Assert.Equal(409, lookStatus);
        Assert.False(dataChanged || lookChanged);
        PerfOverlayRoutes.ResetPart(saved, "position", out var positionStatus, out var positionChanged);
        Assert.Equal(200, positionStatus);
        Assert.True(positionChanged);
    }

    [Fact]
    public void Resettable_is_true_only_for_parts_that_differ()
    {
        var applied = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "detailed" });
        var none = PerfOverlayRoutes.Resettable(applied);
        Assert.False(none.Data || none.Look || none.Position);

        var edited = PerfOverlayRoutes.Apply(applied, new PerfOverlaySettingsPatch { ValueColor = "#00FF00", Corner = "top-right" });
        var some = PerfOverlayRoutes.Resettable(edited);
        Assert.False(some.Data);
        Assert.True(some.Look);
        Assert.True(some.Position);

        var items = PerfOverlayRoutes.Resettable(PerfOverlayRoutes.Apply(applied, new PerfOverlaySettingsPatch { Items = new List<PerfOverlayItem> { M("fps") } }));
        Assert.True(items.Data);
        Assert.False(items.Look);
    }

    [Fact]
    public void Resettable_data_and_look_are_false_for_a_saved_preset()
    {
        var saved = PerfOverlayRoutes.SavePreset(PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "frames", ValueColor = "#00FF00", Corner = "top-right" }), "Mine", out _);
        var r = PerfOverlayRoutes.Resettable(saved);
        Assert.False(r.Data || r.Look);
        Assert.True(r.Position);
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
        var edited = PerfOverlayRoutes.Apply(back, new PerfOverlaySettingsPatch { PlateOpacity = 25 });
        Assert.Equal(25, edited.SavedPresets.Single().Config.PlateOpacity);
        Assert.False(edited.PresetOverrides.ContainsKey("strip"));
        var reselected = PerfOverlayRoutes.Apply(PerfOverlayRoutes.Apply(edited, new PerfOverlaySettingsPatch { Preset = "fps" }), new PerfOverlaySettingsPatch { Preset = id });
        Assert.Equal(25, reselected.PlateOpacity);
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
    public void Renaming_a_saved_preset_changes_only_the_name_and_reports_an_unknown_id()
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
    public void A_built_in_can_be_renamed_and_an_empty_name_or_its_id_removes_the_name()
    {
        var named = PerfOverlayRoutes.RenameBuiltIn(null, "fps", "  Just FPS ", out var changed);
        Assert.True(changed);
        Assert.Equal("Just FPS", named.PresetNames["fps"]);
        Assert.Empty(named.PresetOverrides);

        var same = PerfOverlayRoutes.RenameBuiltIn(named, "fps", "Just FPS", out var unchanged);
        Assert.False(unchanged);
        Assert.Equal("Just FPS", same.PresetNames["fps"]);

        var cleared = PerfOverlayRoutes.RenameBuiltIn(named, "fps", "", out var clearedChanged);
        Assert.True(clearedChanged);
        Assert.Empty(cleared.PresetNames);

        var byId = PerfOverlayRoutes.RenameBuiltIn(named, "fps", "FPS", out var byIdChanged);
        Assert.True(byIdChanged);
        Assert.Empty(byId.PresetNames);

        PerfOverlayRoutes.RenameBuiltIn(null, "fps", "", out var noop);
        Assert.False(noop);
    }

    [Fact]
    public void Built_in_names_are_sanitized_on_read_and_only_exist_for_built_in_ids()
    {
        var s = PerfOverlayRules.Normalized(new PerfOverlaySettings
        {
            PresetNames = new Dictionary<string, string> { ["fps"] = " Mine ", ["frames"] = new string('x', 41), ["strip"] = "  ", ["standard"] = "standard", ["u-1"] = "Saved" },
        });
        Assert.Equal(new[] { "fps" }, s.PresetNames.Keys);
        Assert.Equal("Mine", s.PresetNames["fps"]);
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
                new() { Id = "u-1", Name = "ok", Config = new PerfOverlayLook { Items = new List<PerfOverlayItem> { M("fps"), M("nonsense") } } },
                new() { Id = "u-1", Name = "dup" },
                new() { Id = "fps", Name = "shadows a built-in" },
                new() { Id = "u-2", Name = "   " },
                new() { Id = "", Name = "no id" },
            },
        });
        var kept = Assert.Single(s.SavedPresets);
        Assert.Equal(new[] { "fps" }, Ids(kept.Config.Items));
    }

    // ---- response, state, sources

    [Fact]
    public void The_response_lists_every_preset_the_catalog_and_resettable()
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
        Assert.Equal(response.Presets[5].Id, response.Preset);
        Assert.False(response.Resettable.Data || response.Resettable.Look);
    }

    [Fact]
    public void A_built_ins_entry_carries_its_effective_look_and_its_custom_name_only_when_renamed()
    {
        var edited = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "frames", ValueColor = "#00FF00" });
        var named = PerfOverlayRoutes.RenameBuiltIn(edited, "frames", "Frame stats", out _);
        var response = PerfOverlayRoutes.ToResponse(named, new Dictionary<string, bool>());
        var frames = response.Presets.Single(p => p.Id == "frames");
        Assert.Equal("#00FF00", frames.Config.ValueColor);
        Assert.Equal("Frame stats", frames.Name);
        Assert.All(response.Presets.Where(p => p.Id != "frames"), p => Assert.Null(p.Name));
        Assert.Equal(PerfOverlayPresets.DefaultValueColor, response.Presets.Single(p => p.Id == "standard").Config.ValueColor);
        Assert.True(response.Resettable.Look);
    }

    [Fact]
    public void The_state_block_carries_the_shown_items_with_label_unit_tags_and_format_and_the_editing_flag()
    {
        var applied = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch { Preset = "detailed", Enabled = true });
        var state = PerfOverlayRoutes.State(applied, editing: true);
        Assert.True(state.Editing);
        var load = state.Items.Single(i => i.Id == "gpu.load");
        Assert.Equal(("GPU", "gpu.load", "bar", "%", "LOAD", "percent", "100"), (load.Label, load.Metric, load.Show, load.Unit, load.SubLabel, load.Format, load.Template));
        var hot = state.Items.Single(i => i.Id == "gpu.hotspot");
        Assert.Equal(("°C", "HOT"), (hot.Unit, hot.Prefix));
        var time = state.Items.Single(i => i.Id == "system.time");
        Assert.Equal(("", "time", "00:00"), (time.Label, time.Format, time.Template));
        Assert.False(PerfOverlayRoutes.State(applied).Editing);
    }

    [Fact]
    public void A_row_with_both_sources_describes_itself_by_the_sensor_and_back_on_auto_by_the_metric()
    {
        string? Type(string id) => id == "fan" ? "Fan" : null;
        var both = new List<PerfOverlayItem> { new() { Id = "a", Label = "GPU", Metric = "gpu.temp", Sensor = "fan", Show = "number" } };
        var withSensor = PerfOverlayRoutes.StateItems(both, Type).Single();
        Assert.Equal((null, "RPM", "FAN", "whole"), (withSensor.Metric, withSensor.Unit, withSensor.SubLabel, withSensor.Format));
        var auto = PerfOverlayRoutes.StateItems(new[] { new PerfOverlayItem { Id = "a", Label = "GPU", Metric = "gpu.temp", Show = "number" } }, Type).Single();
        Assert.Equal(("gpu.temp", "°C", "TEMP"), (auto.Metric, auto.Unit, auto.SubLabel));
    }

    [Fact]
    public void A_sensor_items_unit_tag_and_format_come_from_its_type()
    {
        string? Type(string id) => id switch { "v" => "Voltage", "f" => "Fan", "t" => "Throughput", "d" => "Data", _ => null };
        var s = PerfOverlayRoutes.Apply(null, new PerfOverlaySettingsPatch
        {
            Items = new List<PerfOverlayItem> { S("v", "a", "12V"), S("f", "b", "PUMP"), S("t", "c", "NET"), S("d", "d", "RAM"), S("?", "e", "X") },
        });
        var state = PerfOverlayRoutes.State(s, false, Type);
        Assert.Equal(new[] { ("V", "VOLT", "hundredths"), ("RPM", "FAN", "whole"), ("MB/s", "RATE", "tenths"), ("GB", "DATA", "tenths"), ("", "", "whole") },
            state.Items.Select(i => (i.Unit, i.SubLabel, i.Format)));
        Assert.All(state.Items, i => Assert.Null(i.Metric));
    }

    [Fact]
    public void The_catalogs_display_data_is_what_the_built_in_look_needs()
    {
        string Row(string id) { var m = PerfOverlayCatalog.Find(id)!; return $"{m.Unit}|{m.Template}|{m.Format}|{m.SubLabel}|{m.Prefix}"; }
        Assert.Equal("°C|100|whole||HOT", Row("gpu.hotspot"));
        Assert.Equal("W|99.9|tenths|PWR|", Row("gpu.power"));
        Assert.Equal("MB|99999|whole|VRAM|", Row("gpu.vram"));
        Assert.Equal("ms|99.9|tenths|FRAME|", Row("frametime"));
        Assert.Equal("1%|999|whole||", Row("fps.low1"));
        Assert.Equal("|00:00|time||", Row("system.time"));
        Assert.Equal("||percent|CORES|", Row("cpu.cores"));
    }

    [Theory]
    [InlineData("Temperature", "°C", false)]
    [InlineData("Load", "%", true)]
    [InlineData("Control", "%", true)]
    [InlineData("Level", "%", true)]
    [InlineData("Clock", "MHz", false)]
    [InlineData("Power", "W", false)]
    [InlineData("Fan", "RPM", false)]
    [InlineData("Voltage", "V", false)]
    [InlineData("Data", "GB", false)]
    [InlineData("SmallData", "MB", false)]
    [InlineData("Throughput", "MB/s", false)]
    [InlineData("Flow", "L/h", false)]
    [InlineData("Frequency", "Hz", false)]
    [InlineData("Factor", "", false)]
    public void Sensor_types_map_to_their_units_and_only_percent_types_allow_a_bar(string type, string unit, bool bar)
    {
        var kind = PerfOverlaySensorKind.Of(type);
        Assert.Equal(unit, kind.Unit);
        Assert.Equal(bar, kind.Modes.Contains("bar"));
        Assert.Contains("number", kind.Modes);
        Assert.Contains("graph", kind.Modes);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void Fps_capture_is_wanted_by_any_fps_metric_or_the_graph(bool fps, bool frametime, bool expected)
    {
        var items = new List<PerfOverlayItem> { M("cpu.load"), S("s/1", "a") };
        if (fps) items.Add(M("fps.low1"));
        if (frametime) items.Add(M("frametime", "graph"));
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
