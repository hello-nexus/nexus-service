using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Engine.Effects;
using Nexus.Service.Lighting.Engine.Gpu;
using Nexus.Service.Media;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppActions.AppActionTestSupport;

namespace Nexus.Service.Tests.Widgets.AppActions;

public class LightingEffectActionsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly JsonConfigStore _store;
    private readonly LightingEngine _engine = new();
    private readonly GpuContext _gpu = new(160, 90);
    private readonly LightingProvider _provider;
    private readonly MultiplexHub _hub = new();
    private readonly AppActionRegistry _registry = new();
    private readonly IServiceProvider _services;

    public LightingEffectActionsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nexus-fx-actions-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _store = new JsonConfigStore(Path.Combine(_tempDir, "settings.json"));
        _provider = new LightingProvider(_store, _engine, new LightingOutputHub(), _gpu, new MediaLibrary(), new Nexus.Service.Platform.DefaultMonitorEnumerator());
        LightingActions.RegisterAll(_registry);
        LightingEffectActions.RegisterAll(_registry);
        _services = new ServiceCollection()
            .AddSingleton<ILightingProvider>(_provider)
            .AddSingleton<IConfigStore>(_store)
            .AddSingleton(_hub)
            .BuildServiceProvider();
    }

    public void Dispose()
    {
        _provider.Dispose();
        _gpu.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static bool Ok(JsonElement? r) => r!.Value.GetProperty("ok").GetBoolean();

    [Fact]
    public async Task Set_color_starts_the_exact_flat_color_and_persists_it()
    {
        var result = await Call(_registry, _services, "lighting.setColor", "{\"hex\":\"#336699\"}");

        Assert.True(Ok(result));
        Assert.Equal("#336699", result!.Value.GetProperty("applied").GetString());
        Assert.IsType<FlatColorEffect>(_engine.CurrentEffect);
        Assert.Equal("#336699", _store.Load().Lighting.Static.Color);
        Assert.Equal("static", _store.Load().Lighting.Sync);
    }

    [Fact]
    public async Task Set_color_accepts_the_color_alias_and_a_missing_hash()
    {
        var result = await Call(_registry, _services, "lighting.setColor", "{\"color\":\"FF8800\"}");

        Assert.True(Ok(result));
        Assert.Equal("#ff8800", _store.Load().Lighting.Static.Color);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"hex\":\"red\"}")]
    [InlineData("{\"hex\":\"#12345\"}")]
    [InlineData("{\"hex\":\"#GG0000\"}")]
    [InlineData("{\"hex\":12}")]
    public async Task Set_color_rejects_a_value_that_is_not_a_hex_color_and_leaves_the_lights_alone(string args)
    {
        var result = await Call(_registry, _services, "lighting.setColor", args);

        Assert.False(Ok(result));
        Assert.Null(_engine.CurrentEffect);
    }

    [Fact]
    public async Task Effects_lists_every_built_in_key_with_a_display_name_and_its_parameters()
    {
        var result = await Call(_registry, _services, "lighting.effects");

        var effects = result!.Value.GetProperty("effects").EnumerateArray().ToList();
        Assert.Equal(ShaderLibrary.AllEffectKeys.Count, effects.Count);
        var rainbow = effects.Single(e => e.GetProperty("key").GetString() == "rainbow");
        Assert.Equal("Rainbow", rainbow.GetProperty("name").GetString());
        Assert.Equal("animate", rainbow.GetProperty("kind").GetString());
        var speed = rainbow.GetProperty("params").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "speed");
        Assert.Equal(-2, speed.GetProperty("min").GetDouble());
        Assert.Equal(2, speed.GetProperty("max").GetDouble());
        Assert.Contains(rainbow.GetProperty("params").EnumerateArray(), p => p.GetProperty("name").GetString() == "density");
        Assert.Equal("static", effects.Single(e => e.GetProperty("key").GetString() == "gradientlinear").GetProperty("kind").GetString());
        Assert.True(effects.Single(e => e.GetProperty("key").GetString() == "spectrumbars").GetProperty("audio").GetBoolean());
    }

    [Fact]
    public void Every_built_in_effect_key_has_a_display_name()
    {
        Assert.All(ShaderLibrary.AllEffectKeys, key => Assert.False(string.IsNullOrEmpty(LightingEffectNames.Get(key)), key));
    }

    [Fact]
    public async Task Effects_with_a_key_returns_only_that_effect_and_an_unknown_key_is_an_error()
    {
        var one = await Call(_registry, _services, "lighting.effects", "{\"key\":\"Aurora\"}");
        var unknown = await Call(_registry, _services, "lighting.effects", "{\"key\":\"nope\"}");

        Assert.Equal("aurora", one!.Value.GetProperty("effects")[0].GetProperty("key").GetString());
        Assert.Equal(1, one.Value.GetProperty("effects").GetArrayLength());
        Assert.False(Ok(unknown));
    }

    [Theory]
    [InlineData("gradientconic")]
    [InlineData("simplered")]
    [InlineData("stripes")]
    public async Task Set_effect_refuses_speed_on_a_still_effect_for_wingman_and_leaves_the_lights_alone(string key)
    {
        var result = await Call(_registry, _services, "lighting.setEffect", "{\"__appId\":\"wingman\",\"key\":\"" + key + "\",\"params\":{\"speed\":2}}");

        Assert.False(Ok(result));
        var message = result!.Value.GetProperty("message").GetString()!;
        Assert.Contains("never moves", message);
        Assert.Contains("kind is animate", message);
        Assert.Null(_engine.CurrentEffect);
    }

    [Fact]
    public async Task Set_effect_from_an_app_drops_speed_on_a_still_effect_and_applies_it()
    {
        var result = await Call(_registry, _services, "lighting.setEffect", "{\"__appId\":\"com.example.app\",\"key\":\"gradientconic\",\"params\":{\"speed\":2,\"aHue\":0.1}}");

        Assert.True(Ok(result));
        Assert.Equal("gradientconic", _engine.CurrentEffectName);
    }

    [Fact]
    public async Task Effect_detail_for_a_still_effect_does_not_list_speed()
    {
        var still = await Call(_registry, _services, "lighting.effects", "{\"key\":\"gradientconic\"}");
        var moving = await Call(_registry, _services, "lighting.effects", "{\"key\":\"clockfill\"}");

        static bool HasSpeed(JsonElement? r) => r!.Value.GetProperty("effects")[0].GetProperty("params").EnumerateArray().Any(p => p.GetProperty("name").GetString() == "speed");
        Assert.False(HasSpeed(still));
        Assert.True(HasSpeed(moving));
    }

    [Fact]
    public async Task Set_effect_still_takes_speed_on_an_animated_two_color_effect()
    {
        var result = await Call(_registry, _services, "lighting.setEffect", "{\"key\":\"clockfill\",\"params\":{\"speed\":1,\"aHue\":0,\"bHue\":0.66}}");

        Assert.True(Ok(result));
        Assert.Equal("clockfill", _engine.CurrentEffectName);
        Assert.Equal(50, _store.Load().Lighting.Animate.States["clockfill"].Speed);
    }

    [Fact]
    public async Task Set_effect_still_takes_non_motion_params_on_a_still_effect()
    {
        var result = await Call(_registry, _services, "lighting.setEffect", "{\"key\":\"gradientconic\",\"params\":{\"aHue\":0,\"bHue\":0.66}}");

        Assert.True(Ok(result));
    }

    [Fact]
    public async Task Effects_tell_the_model_what_moves_and_how_many_colors_it_takes()
    {
        var result = await Call(_registry, _services, "lighting.effects");

        var effects = result!.Value.GetProperty("effects").EnumerateArray().ToDictionary(e => e.GetProperty("key").GetString()!);
        var clock = effects["clockfill"];
        Assert.Equal("animate", clock.GetProperty("kind").GetString());
        Assert.Equal(2, clock.GetProperty("colors").GetInt32());
        Assert.Contains("rotates", clock.GetProperty("look").GetString());
        var conic = effects["gradientconic"];
        Assert.Equal("static", conic.GetProperty("kind").GetString());
        Assert.Equal(2, conic.GetProperty("colors").GetInt32());
        Assert.Equal(4, effects["corners"].GetProperty("colors").GetInt32());
        Assert.False(effects["radar"].TryGetProperty("colors", out _));
    }

    [Fact]
    public async Task Set_effect_starts_the_effect_with_the_given_values_and_saves_them()
    {
        var result = await Call(_registry, _services, "lighting.setEffect", "{\"key\":\"Rainbow\",\"params\":{\"speed\":1.5,\"hue\":0.25,\"density\":2}}");

        Assert.True(Ok(result));
        Assert.Equal("rainbow", result!.Value.GetProperty("applied").GetString());
        Assert.Equal("rainbow", _engine.CurrentEffectName);
        var saved = _store.Load().Lighting.Animate.States["rainbow"];
        Assert.Equal(75, saved.Speed);
        Assert.Equal(0.25f, saved.Hue);
        Assert.Equal(2f, saved.Params["u_density"]);
    }

    [Fact]
    public async Task Set_effect_clamps_a_value_into_the_declared_range()
    {
        await Call(_registry, _services, "lighting.setEffect", "{\"key\":\"rainbow\",\"params\":{\"hue\":9}}");

        Assert.Equal(1f, _store.Load().Lighting.Animate.States["rainbow"].Hue);
    }

    [Fact]
    public async Task Set_effect_clamps_a_value_beyond_the_float_range_to_the_maximum_not_the_default()
    {
        var result = await Call(_registry, _services, "lighting.setEffect", "{\"key\":\"rainbow\",\"params\":{\"hue\":1e300}}");

        Assert.True(Ok(result));
        Assert.Equal(1f, _store.Load().Lighting.Animate.States["rainbow"].Hue);
    }

    [Fact]
    public async Task Set_effect_without_params_keeps_the_saved_look()
    {
        await Call(_registry, _services, "lighting.setEffect", "{\"key\":\"rainbow\",\"params\":{\"saturation\":2}}");

        var result = await Call(_registry, _services, "lighting.setEffect", "{\"key\":\"rainbow\"}");

        Assert.True(Ok(result));
        Assert.Equal(2f, _store.Load().Lighting.Animate.States["rainbow"].Saturation);
    }

    [Theory]
    [InlineData("{}", "missing key")]
    [InlineData("{\"key\":\"nope\"}", "unknown effect")]
    [InlineData("{\"key\":\"custom:missing\"}", "unknown effect")]
    [InlineData("{\"key\":\"gif\"}", "unknown effect")]
    [InlineData("{\"key\":\"rainbow\",\"params\":{\"bogus\":1}}", "effect 'rainbow' has no parameter 'bogus'")]
    [InlineData("{\"key\":\"rainbow\",\"params\":{\"hue\":\"red\"}}", "'hue' must be a number")]
    [InlineData("{\"key\":\"rainbow\",\"params\":[1]}", "params must be an object of numbers")]
    public async Task Set_effect_reports_an_unknown_key_or_parameter_instead_of_acking(string args, string message)
    {
        var result = await Call(_registry, _services, "lighting.setEffect", args);

        Assert.False(Ok(result));
        Assert.Equal(message, result!.Value.GetProperty("message").GetString());
        Assert.Null(_engine.CurrentEffect);
    }

    [Fact]
    public async Task Set_effect_starts_a_static_pattern_through_the_static_path()
    {
        var result = await Call(_registry, _services, "lighting.setEffect", "{\"key\":\"gradientlinear\",\"params\":{\"angle\":90}}");

        Assert.True(Ok(result));
        Assert.Equal("gradientlinear", _engine.CurrentEffectName);
        Assert.True(_engine.Frozen);
    }

    [Fact]
    public async Task Presets_lists_the_saved_presets_and_the_active_one()
    {
        _store.Update(s =>
        {
            s.Lighting.LayoutPresets.Add(new LayoutPreset { Id = "a", Name = "Gaming" });
            s.Lighting.LayoutPresets.Add(new LayoutPreset { Id = "b", Name = "Desk" });
            s.Lighting.ActiveLayoutPresetId = "b";
        });

        var result = await Call(_registry, _services, "lighting.presets");

        Assert.Equal(new[] { "Gaming", "Desk" }, result!.Value.GetProperty("presets").EnumerateArray().Select(p => p.GetProperty("name").GetString()));
        Assert.Equal("b", result.Value.GetProperty("activeId").GetString());
    }

    [Fact]
    public async Task Apply_preset_with_an_unknown_or_missing_id_is_an_error_and_resolves_no_devices()
    {
        var unknown = await Call(_registry, _services, "lighting.applyPreset", "{\"id\":\"zzz\"}");
        var missing = await Call(_registry, _services, "lighting.applyPreset", "{}");

        Assert.Equal("unknown preset", unknown!.Value.GetProperty("message").GetString());
        Assert.Equal("missing id", missing!.Value.GetProperty("message").GetString());
    }
}
