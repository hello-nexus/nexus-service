using Nexus.Service.PerfOverlay;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;

namespace Nexus.Service.Tests.PerfOverlay;

public sealed class PerfOverlayPresetRoutesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-perf-overlay-presets-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonConfigStore _store;
    private int _changes;

    public PerfOverlayPresetRoutesTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new JsonConfigStore(Path.Combine(_dir, "settings.json"));
        _store.OnChanged += () => Interlocked.Increment(ref _changes);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void A_rejected_update_writes_nothing_and_raises_nothing()
    {
        Assert.False(_store.TryUpdate(_ => false));
        Assert.Equal(0, _changes);
        Assert.True(_store.TryUpdate(s => { s.PerfOverlay.Mode = PerfOverlayRules.ModeAlways; return true; }));
        Assert.Equal(1, _changes);
        Assert.Equal(PerfOverlayRules.ModeAlways, _store.Load().PerfOverlay.Mode);
    }

    [Fact]
    public void Unknown_and_built_in_ids_are_rejected_without_a_change_event()
    {
        Assert.False(PerfOverlayRoutes.RenameNamed(_store, "u-nope", "X"));
        Assert.False(PerfOverlayRoutes.DeleteNamed(_store, "fps"));
        Assert.Equal(0, _changes);
    }

    [Fact]
    public void Two_concurrent_deletes_of_one_preset_succeed_exactly_once()
    {
        Assert.True(PerfOverlayRoutes.SaveNamed(_store, "Mine"));
        var id = PerfOverlayRules.Normalized(_store.Load().PerfOverlay).SavedPresets[0].Id;
        _changes = 0;
        var results = new bool[8];
        Parallel.For(0, results.Length, i => results[i] = PerfOverlayRoutes.DeleteNamed(_store, id));
        Assert.Equal(1, results.Count(r => r));
        Assert.Equal(1, _changes);
        Assert.Empty(PerfOverlayRules.Normalized(_store.Load().PerfOverlay).SavedPresets);
    }

    [Fact]
    public void Concurrent_saves_at_the_cap_add_exactly_one_and_report_the_rest_as_rejected()
    {
        for (var i = 0; i < PerfOverlayRules.MaxSavedPresets - 1; i++)
            Assert.True(PerfOverlayRoutes.SaveNamed(_store, "p" + i));
        _changes = 0;
        var results = new bool[8];
        Parallel.For(0, results.Length, i => results[i] = PerfOverlayRoutes.SaveNamed(_store, "race" + i));
        Assert.Equal(1, results.Count(r => r));
        Assert.Equal(1, _changes);
        Assert.Equal(PerfOverlayRules.MaxSavedPresets, PerfOverlayRules.Normalized(_store.Load().PerfOverlay).SavedPresets.Count);
    }

    [Fact]
    public void A_rename_changes_only_the_name_through_the_store()
    {
        Assert.True(PerfOverlayRoutes.SaveNamed(_store, "Old"));
        var id = PerfOverlayRules.Normalized(_store.Load().PerfOverlay).SavedPresets[0].Id;
        Assert.True(PerfOverlayRoutes.RenameNamed(_store, id, "New"));
        Assert.Equal("New", PerfOverlayRules.Normalized(_store.Load().PerfOverlay).SavedPresets[0].Name);
    }

    private void Edit(Nexus.Service.Models.PerfOverlay.PerfOverlaySettingsPatch patch) =>
        Assert.True(_store.TryUpdate(s => { s.PerfOverlay = PerfOverlayRoutes.Apply(s.PerfOverlay, patch); return true; }));

    [Fact]
    public void Resetting_through_the_store_writes_once_and_a_no_op_reset_writes_nothing()
    {
        Assert.Equal(200, PerfOverlayRoutes.ResetPart(_store, "look"));
        Assert.Equal(0, _changes);
        Edit(new() { Preset = "frames", ValueColor = "#00FF00" });
        _changes = 0;
        var results = new int[8];
        Parallel.For(0, results.Length, i => results[i] = PerfOverlayRoutes.ResetPart(_store, "look"));
        Assert.All(results, r => Assert.Equal(200, r));
        Assert.Equal(1, _changes);
        var after = PerfOverlayRules.Normalized(_store.Load().PerfOverlay);
        Assert.Empty(after.PresetOverrides);
        Assert.Equal(PerfOverlayPresets.DefaultValueColor, after.ValueColor);
    }

    [Fact]
    public void A_conflicting_reset_writes_nothing()
    {
        Assert.True(PerfOverlayRoutes.SaveNamed(_store, "Mine"));
        _changes = 0;
        Assert.Equal(409, PerfOverlayRoutes.ResetPart(_store, "data"));
        Assert.Equal(0, _changes);
    }

    [Fact]
    public void Renaming_a_built_in_through_the_store_writes_once_and_an_unchanged_name_writes_nothing()
    {
        Assert.False(PerfOverlayRoutes.RenameBuiltIn(_store, "fps", ""));
        Assert.Equal(0, _changes);
        var results = new bool[8];
        Parallel.For(0, results.Length, i => results[i] = PerfOverlayRoutes.RenameBuiltIn(_store, "fps", "Mine"));
        Assert.Equal(1, results.Count(r => r));
        Assert.Equal(1, _changes);
        Assert.Equal("Mine", PerfOverlayRules.Normalized(_store.Load().PerfOverlay).PresetNames["fps"]);
        Assert.True(PerfOverlayRoutes.RenameBuiltIn(_store, "fps", ""));
        Assert.Empty(PerfOverlayRules.Normalized(_store.Load().PerfOverlay).PresetNames);
    }

    [Fact]
    public void An_edit_survives_a_restart_as_the_presets_override()
    {
        Assert.True(_store.TryUpdate(s => { s.PerfOverlay = PerfOverlayRoutes.Apply(s.PerfOverlay, new Nexus.Service.Models.PerfOverlay.PerfOverlaySettingsPatch { Preset = "detailed", ValueColor = "#00FF00" }); return true; }));
        _store.FlushNow();
        using var reread = new JsonConfigStore(_store.SettingsPath);
        var s = PerfOverlayRules.Normalized(reread.Load().PerfOverlay);
        Assert.Equal("detailed", s.Preset);
        Assert.Equal("#00FF00", s.PresetOverrides["detailed"].ValueColor);
        Assert.Equal("#00FF00", s.ValueColor);
    }

    private static Nexus.Service.Models.PerfOverlay.PerfOverlaySettingsPatch Patch(Action<Nexus.Service.Models.PerfOverlay.PerfOverlaySettingsPatch> set)
    {
        var patch = new Nexus.Service.Models.PerfOverlay.PerfOverlaySettingsPatch();
        set(patch);
        return patch;
    }

    [Fact]
    public void A_settings_patch_that_changes_nothing_writes_and_notifies_nothing()
    {
        Assert.True(PerfOverlayRoutes.ApplyPatch(_store, Patch(p => p.Corner = "top-right")));
        _changes = 0;
        Assert.True(PerfOverlayRoutes.ApplyPatch(_store, Patch(p => p.Corner = "top-right")));
        Assert.True(PerfOverlayRoutes.ApplyPatch(_store, Patch(_ => { })));
        Assert.True(PerfOverlayRoutes.ApplyPatch(_store, Patch(p => p.Preset = "standard")));
        Assert.Equal(0, _changes);
        Assert.True(PerfOverlayRoutes.ApplyPatch(_store, Patch(p => p.Corner = "bottom-left")));
        Assert.Equal(1, _changes);
    }

    [Fact]
    public void An_unknown_preset_is_rejected_inside_the_lock_and_writes_nothing()
    {
        Assert.False(PerfOverlayRoutes.ApplyPatch(_store, Patch(p => { p.Preset = "nope"; p.Corner = "bottom-right"; })));
        Assert.Equal(0, _changes);
        Assert.Equal("top-left", PerfOverlayRules.Normalized(_store.Load().PerfOverlay).Corner);
    }

    [Fact]
    public void Concurrent_identical_patches_change_the_store_once()
    {
        Parallel.For(0, 8, _ => PerfOverlayRoutes.ApplyPatch(_store, Patch(p => p.ScalePercent = 150)));
        Assert.Equal(1, _changes);
    }

    [Theory]
    [InlineData(null, "name required")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("Mine", null)]
    public void A_built_ins_name_must_be_given_and_only_an_explicit_empty_one_clears_it(string? name, string? error)
    {
        Assert.Equal(error, PerfOverlayRoutes.BuiltInNameError(name));
    }

    [Fact]
    public void An_over_long_built_in_name_is_an_error()
    {
        Assert.NotNull(PerfOverlayRoutes.BuiltInNameError(new string('x', PerfOverlayRules.MaxPresetNameLength + 1)));
    }
}
