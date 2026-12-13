using System.Collections.Generic;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Activity;
using Nexus.Service.Devices;
using Nexus.Service.Lighting;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;

namespace Nexus.Service.Tests.Integration;

/// <summary>Create-and-bind for an app preset against the real host's config store, checking that the live
/// look and the active preset are left alone.</summary>
public sealed class AppLightingPresetServiceTests : IDisposable
{
    private static readonly AppTarget Game = new("hades", "Hades", "steam:1145360", null);

    private static readonly JsonElement Looks = JsonSerializer.SerializeToElement(
        new Dictionary<string, double> { ["aHue"] = 0.08, ["aSat"] = 1, ["aVal"] = 1, ["bHue"] = 0.62, ["bSat"] = 0.9, ["bVal"] = 0.8 });

    private readonly StubDeviceHostFactory _factory = new();

    public AppLightingPresetServiceTests()
    {
        _ = _factory.CreateClient();
    }

    public void Dispose() => _factory.Dispose();

    private IConfigStore Store => _factory.Services.GetRequiredService<IConfigStore>();

    private AppLightingPresetService Service() =>
        new(Store, _factory.Services.GetRequiredService<IShortcutsProvider>());

    private void SeedLook(string effect)
    {
        Store.Update(s =>
        {
            s.Lighting.LayoutPresets.Clear();
            s.Lighting.ActiveLayoutPresetId = null;
            s.Lighting.Sync = effect;
            s.Lighting.Animate.Effect = effect;
        });
    }

    [Fact]
    public void With_no_active_preset_the_current_look_is_saved_as_Default_and_the_live_look_is_untouched()
    {
        SeedLook("aurora");

        var outcome = Service().Create(Game, "gradientlinear", Looks, null);

        Assert.Null(outcome.Problem);
        Assert.True(outcome.SavedDefault);
        Assert.Equal("Default", outcome.PreviousPresetName);
        var lighting = Store.Load().Lighting;
        Assert.Equal(2, lighting.LayoutPresets.Count);
        var fallback = lighting.LayoutPresets.Find(p => p.Name == "Default")!;
        Assert.Equal(fallback.Id, lighting.ActiveLayoutPresetId);
        Assert.Equal("aurora", fallback.Look!.AnimateEffect);
        Assert.Equal("aurora", lighting.Animate.Effect);
        Assert.Equal("aurora", lighting.Sync);
        // The gradient was never started, so the saved state for it is untouched.
        Assert.False(lighting.Static.States.ContainsKey("gradientlinear"));
        var created = lighting.LayoutPresets.Find(p => p.Name == "Hades")!;
        // The gradients live in the static catalog, so the look is the Static one.
        Assert.Equal("static", created.Look!.Sync);
        Assert.Equal("gradientlinear", created.Look.StaticEffect);
        Assert.Equal(0.08f, created.Look.StaticState!.Params["u_aHue"], 3);
        Assert.Equal("proc:hades", Assert.Single(created.Apps!).Id);
        Assert.Equal("hades", created.Apps![0].ProcessName);
    }

    [Fact]
    public void An_active_preset_stays_active_with_its_look_unchanged()
    {
        SeedLook("aurora");
        var mine = Guid.NewGuid().ToString("n");
        Store.Update(s =>
        {
            s.Lighting.LayoutPresets.Add(new LayoutPreset
            {
                Id = mine,
                Name = "Desk",
                Look = LightingPresetLooks.Capture(s.Lighting),
            });
            s.Lighting.ActiveLayoutPresetId = mine;
        });

        var outcome = Service().Create(Game, "gradientlinear", Looks, "Hades glow");

        Assert.Null(outcome.Problem);
        Assert.False(outcome.SavedDefault);
        Assert.Equal("Desk", outcome.PreviousPresetName);
        var lighting = Store.Load().Lighting;
        Assert.Equal(mine, lighting.ActiveLayoutPresetId);
        Assert.Equal(2, lighting.LayoutPresets.Count);
        Assert.Equal("aurora", lighting.LayoutPresets.Find(p => p.Id == mine)!.Look!.AnimateEffect);
        Assert.Equal("aurora", lighting.Animate.Effect);
        Assert.Equal("Hades glow", outcome.Preset!.Name);
    }

    [Fact]
    public void Activating_the_created_preset_shows_the_gradient_and_activating_the_Default_brings_the_look_back()
    {
        SeedLook("aurora");
        var outcome = Service().Create(Game, "gradientlinear", Looks, null);
        var fallbackId = Store.Load().Lighting.ActiveLayoutPresetId!;
        var sp = _factory.Services;

        bool Activate(string id) => DevicesRoutes.ActivateLayoutPreset(
            id,
            Store,
            sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>(),
            sp.GetRequiredService<ILightingDeviceProvider>(),
            sp.GetRequiredService<ILightingProvider>(),
            sp.GetService<Nexus.Service.Lighting.Rgb.RgbBridge>(),
            sp.GetRequiredService<Nexus.Service.Lighting.Smart.SmartLightProvider>(),
            sp.GetRequiredService<Nexus.Service.Lighting.Engine.LightingEngine>());

        Assert.True(Activate(outcome.Preset!.Id));
        var shown = Store.Load().Lighting;
        Assert.Equal("static", shown.Sync);
        Assert.Equal("gradientlinear", shown.Static.Effect);
        Assert.Equal(0.08f, shown.Static.States["gradientlinear"].Params["u_aHue"], 3);

        Assert.True(Activate(fallbackId));
        Assert.Equal("aurora", Store.Load().Lighting.Sync);
    }

    [Fact]
    public void An_animate_effect_is_stored_as_an_animate_look_with_the_given_values()
    {
        SeedLook("plasma");
        using var doc = JsonDocument.Parse("{\"hue\":0.5}");

        var outcome = Service().Create(Game, "Aurora", doc.RootElement.Clone(), null);

        Assert.Null(outcome.Problem);
        var look = outcome.Preset!.Look!;
        Assert.Equal("aurora", look.Sync);
        Assert.Equal("aurora", look.AnimateEffect);
        Assert.Equal(0.5f, look.AnimateState!.Hue, 3);
        Assert.Equal("plasma", Store.Load().Lighting.Animate.Effect);
    }

    [Fact]
    public void A_Default_name_already_taken_gets_a_numbered_one()
    {
        SeedLook("aurora");
        Store.Update(s => s.Lighting.LayoutPresets.Add(new LayoutPreset { Id = "taken", Name = "Default" }));

        var outcome = Service().Create(Game, "gradientlinear", Looks, null);

        Assert.Equal("Default 2", outcome.PreviousPresetName);
    }

    [Fact]
    public void An_app_that_already_has_a_preset_is_refused_without_touching_anything()
    {
        SeedLook("aurora");
        Store.Update(s => s.Lighting.LayoutPresets.Add(new LayoutPreset
        {
            Id = "owner",
            Name = "Mine",
            Apps = new List<PresetAppBinding> { new() { Id = "proc:hades", Name = "Hades", ProcessName = "hades" } },
        }));

        var outcome = Service().Create(Game, "gradientlinear", Looks, null);

        Assert.Contains("'Mine'", outcome.Problem);
        Assert.Single(Store.Load().Lighting.LayoutPresets);
        Assert.Equal("aurora", Store.Load().Lighting.Animate.Effect);
    }

    [Fact]
    public void A_full_preset_list_is_refused()
    {
        SeedLook("aurora");
        Store.Update(s =>
        {
            for (var i = 0; i < DevicesRoutes.MaxLayoutPresets; i++)
            {
                s.Lighting.LayoutPresets.Add(new LayoutPreset { Id = "p" + i, Name = "P" + i });
            }
            s.Lighting.ActiveLayoutPresetId = "p0";
        });

        var outcome = Service().Create(Game, "gradientlinear", Looks, null);

        Assert.Contains("full", outcome.Problem);
        Assert.Equal(DevicesRoutes.MaxLayoutPresets, Store.Load().Lighting.LayoutPresets.Count);
        Assert.Equal("p0", Store.Load().Lighting.ActiveLayoutPresetId);
    }

    [Fact]
    public void Nine_presets_and_none_active_leave_no_room_for_the_Default_and_are_refused()
    {
        SeedLook("aurora");
        Store.Update(s =>
        {
            for (var i = 0; i < DevicesRoutes.MaxLayoutPresets - 1; i++)
            {
                s.Lighting.LayoutPresets.Add(new LayoutPreset { Id = "p" + i, Name = "P" + i });
            }
        });

        var outcome = Service().Create(Game, "gradientlinear", Looks, null);

        Assert.Contains("Default", outcome.Problem);
        Assert.Equal(DevicesRoutes.MaxLayoutPresets - 1, Store.Load().Lighting.LayoutPresets.Count);
        Assert.Null(Store.Load().Lighting.ActiveLayoutPresetId);
    }

    [Theory]
    [InlineData("nosucheffect", "{}")]
    [InlineData("gradientlinear", "{\"bogus\":1}")]
    public void A_bad_effect_or_param_is_refused_before_any_change(string effect, string json)
    {
        SeedLook("aurora");
        using var doc = JsonDocument.Parse(json);

        var outcome = Service().Create(Game, effect, doc.RootElement.Clone(), null);

        Assert.NotNull(outcome.Problem);
        Assert.Empty(Store.Load().Lighting.LayoutPresets);
    }
}
