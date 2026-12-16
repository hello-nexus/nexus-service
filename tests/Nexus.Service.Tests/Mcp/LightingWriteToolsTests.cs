using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp.Tools;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;
using Xunit;

namespace Nexus.Service.Tests.Mcp;

/// <summary>Unit coverage for the lighting write tools against the shared StubLightingProvider.</summary>
public sealed class LightingWriteToolsTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "nexus-mcp-lighting-write-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private TestableConfigStore NewStore() => new(Path.Combine(_tempDir, "settings.json"));

    // ── apply_lighting_scenario ─────────────────────────────────────────────

    [Fact]
    public async Task ApplyLightingScenario_valid_effect_starts_it_and_persists()
    {
        var lighting = new McpTestHarness.StubLightingProvider();
        var tool = new ApplyLightingScenarioTool(lighting, NewStore(), new MultiplexHub());

        var args = JsonSerializer.SerializeToElement(new { scenario = "rainbow" });
        var result = await tool.ExecuteAsync(args, CancellationToken.None);

        Assert.False(result.IsError);
        var call = Assert.Single(lighting.StartAnimateCalls);
        Assert.Equal("rainbow", call.Effect);
        Assert.True(call.Persist);
    }

    [Fact]
    public async Task ApplyLightingScenario_with_saved_state_starts_with_tuned_values_and_keeps_state()
    {
        var lighting = new McpTestHarness.StubLightingProvider();
        var store = NewStore();
        store.Update(s => s.Lighting.Animate.States["synthwave"] = new AnimateEffectState
        {
            Speed = 72,
            Hue = 0.88f,
            Colorize = 0.3f,
            Saturation = 1.25f,
            Contrast = 2.53f,
            Params = new() { ["u_lines"] = 36f, ["u_amplitude"] = 0.18f },
        });
        var tool = new ApplyLightingScenarioTool(lighting, store, new MultiplexHub());

        var args = JsonSerializer.SerializeToElement(new { scenario = "synthwave" });
        var result = await tool.ExecuteAsync(args, CancellationToken.None);

        Assert.False(result.IsError);
        var call = Assert.Single(lighting.StartAnimateCalls);
        Assert.Equal(72, call.Speed);
        Assert.Equal(0.88f, call.Hue, 3);
        Assert.Equal(0.3f, call.Colorize, 3);
        Assert.Equal(1.25f, call.Saturation, 3);
        Assert.Equal(2.53f, call.Contrast, 3);
        Assert.Equal(36f, call.Params.Single(p => p.Name == "u_lines").Value, 3);
        Assert.Equal(0.18f, call.Params.Single(p => p.Name == "u_amplitude").Value, 3);
    }

    [Fact]
    public async Task ApplyLightingScenario_saved_state_without_the_fill_background_takes_the_preset_value()
    {
        var lighting = new McpTestHarness.StubLightingProvider();
        var store = NewStore();
        store.Update(s =>
        {
            s.Lighting.Animate.Templates["sensorbar"] = new AnimateEffectTemplates
            {
                Selected = 1,
                Slots = new() { null, Lighting.SensorFillBackgroundTests.StoredBeforeBackground("sensorbar", 1) },
            };
            s.Lighting.Animate.States["sensorbar"] = Lighting.SensorFillBackgroundTests.StoredBeforeBackground("sensorbar", 1, hue: 0.9f);
        });
        var tool = new ApplyLightingScenarioTool(lighting, store, new MultiplexHub());

        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { scenario = "sensorbar" }), CancellationToken.None);

        Assert.False(result.IsError);
        var call = Assert.Single(lighting.StartAnimateCalls);
        Assert.Equal(0.9f, call.Hue, 3);
        var preset = Nexus.Service.Lighting.AnimateTemplateDefaults.Slot("sensorbar", 1)!;
        foreach (var name in Lighting.SensorFillBackgroundTests.BgParams)
        {
            Assert.Equal(preset.Params[name], call.Params.Single(p => p.Name == name).Value, 3);
        }
    }

    [Fact]
    public async Task ApplyLightingScenario_without_saved_state_starts_with_template_defaults()
    {
        var lighting = new McpTestHarness.StubLightingProvider();
        var store = NewStore();
        var tool = new ApplyLightingScenarioTool(lighting, store, new MultiplexHub());

        var args = JsonSerializer.SerializeToElement(new { scenario = "fire" });
        var result = await tool.ExecuteAsync(args, CancellationToken.None);

        Assert.False(result.IsError);
        var call = Assert.Single(lighting.StartAnimateCalls);
        var slot = Nexus.Service.Lighting.AnimateTemplateDefaults.Slot("fire", 0)!;
        Assert.Equal(slot.Speed, call.Speed);
        Assert.Equal(slot.Hue, call.Hue, 3);
        Assert.Equal(slot.Params["u_turbulence"], call.Params.Single(p => p.Name == "u_turbulence").Value, 3);
    }

    [Fact]
    public async Task ApplyLightingScenario_static_pattern_resolves_from_static_states()
    {
        var lighting = new McpTestHarness.StubLightingProvider();
        var store = NewStore();
        store.Update(s => s.Lighting.Static.States["stripes"] = new AnimateEffectState
        {
            Hue = 0.4f,
            Contrast = 1.7f,
            Params = new() { ["u_count"] = 9f },
        });
        var tool = new ApplyLightingScenarioTool(lighting, store, new MultiplexHub());

        var args = JsonSerializer.SerializeToElement(new { scenario = "stripes" });
        var result = await tool.ExecuteAsync(args, CancellationToken.None);

        Assert.False(result.IsError);
        var call = Assert.Single(lighting.StartAnimateCalls);
        Assert.Equal(0.4f, call.Hue, 3);
        Assert.Equal(1.7f, call.Contrast, 3);
        Assert.Equal(9f, call.Params.Single(p => p.Name == "u_count").Value, 3);
    }

    [Fact]
    public async Task ApplyLightingScenario_unknown_scenario_is_error_and_does_not_start_anything()
    {
        var lighting = new McpTestHarness.StubLightingProvider();
        var tool = new ApplyLightingScenarioTool(lighting, NewStore(), new MultiplexHub());

        var args = JsonSerializer.SerializeToElement(new { scenario = "not-a-real-effect" });
        var result = await tool.ExecuteAsync(args, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Empty(lighting.StartAnimateCalls);
    }

    // ── set_static_color ────────────────────────────────────────────────────

    [Theory]
    [InlineData("#ff0000")]
    [InlineData("#336699")]
    [InlineData("#111111")]
    [InlineData("#00e639")]
    public async Task SetStaticColor_sets_the_exact_global_color(string color)
    {
        var lighting = new McpTestHarness.StubLightingProvider();
        var tool = new SetStaticColorTool(lighting, new MultiplexHub());

        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { color }), CancellationToken.None);

        Assert.False(result.IsError);
        var call = Assert.Single(lighting.StartStaticCalls);
        Assert.Equal(color, call.Color);
        Assert.True(call.Persist);
        Assert.Contains(color, result.Text ?? "");
    }

    [Theory]
    [InlineData("red")]
    [InlineData("#ff00")]
    [InlineData("#gggggg")]
    [InlineData("ff0000")]
    public async Task SetStaticColor_invalid_hex_is_error(string color)
    {
        var tool = new SetStaticColorTool(new McpTestHarness.StubLightingProvider(), new MultiplexHub());

        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { color }), CancellationToken.None);

        Assert.True(result.IsError);
    }

    // ── set_brightness ──────────────────────────────────────────────────────

    [Fact]
    public async Task SetBrightness_valid_percent_persists_the_clamped_fraction()
    {
        var store = NewStore();
        var tool = new SetBrightnessTool(store, new MultiplexHub());

        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { percent = 60 }), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal(0.6f, store.Load().Lighting.GlobalBrightness, precision: 3);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(150)]
    public async Task SetBrightness_out_of_range_percent_is_error(double percent)
    {
        var tool = new SetBrightnessTool(NewStore(), new MultiplexHub());

        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { percent }), CancellationToken.None);

        Assert.True(result.IsError);
    }

    [Fact]
    public async Task SetBrightness_folds_the_level_into_the_active_preset_like_the_route_does()
    {
        var store = NewStore();
        store.Update(s =>
        {
            s.Lighting.LayoutPresets.Add(new LayoutPreset { Id = "night", Name = "Night" });
            s.Lighting.ActiveLayoutPresetId = "night";
        });
        var tool = new SetBrightnessTool(store, new MultiplexHub());

        await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { percent = 30 }), CancellationToken.None);

        Assert.Equal(0.3f, store.Load().Lighting.LayoutPresets.Single().Look!.GlobalBrightness!.Value, precision: 3);
    }

    [Fact]
    public async Task SetBrightness_scales_devices_switch_alone_leaves_the_level_alone()
    {
        var store = NewStore();
        store.Update(s => s.Lighting.GlobalBrightness = 0.7f);
        var tool = new SetBrightnessTool(store, new MultiplexHub());

        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { masterScalesDevices = true }), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.True(store.Load().MasterScalesDevices);
        Assert.Equal(0.7f, store.Load().Lighting.GlobalBrightness, precision: 3);
        Assert.Contains("\"masterScalesDevices\":true", result.Text);
    }

    [Theory]
    [InlineData("{\"percent\":\"50\"}", "percent takes a JSON number, not the text \"50\"")]
    [InlineData("{\"masterScalesDevices\":\"true\"}", "masterScalesDevices takes a JSON boolean (true or false), not the text \"true\"")]
    [InlineData("{\"masterScalesDevices\":1}", "masterScalesDevices takes a JSON boolean (true or false), not the number 1")]
    [InlineData("{\"percent\":null}", "percent takes a JSON number, not null")]
    public async Task SetBrightness_wrong_kind_is_refused_naming_both_kinds_and_changes_nothing(string json, string message)
    {
        var store = NewStore();
        store.Update(s => s.Lighting.GlobalBrightness = 0.7f);
        var tool = new SetBrightnessTool(store, new MultiplexHub());

        var result = await tool.ExecuteAsync(JsonDocument.Parse(json).RootElement, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains(message, result.Text);
        Assert.Equal(0.7f, store.Load().Lighting.GlobalBrightness, precision: 3);
        Assert.False(store.Load().MasterScalesDevices);
    }

    [Fact]
    public void SetBrightness_schema_types_both_arguments()
    {
        using var schema = JsonDocument.Parse(new SetBrightnessTool(NewStore(), new MultiplexHub()).InputSchemaJson);
        var props = schema.RootElement.GetProperty("properties");
        Assert.Equal("number", props.GetProperty("percent").GetProperty("type").GetString());
        Assert.Equal("boolean", props.GetProperty("masterScalesDevices").GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"percent\":\"half\"}")]
    [InlineData("{\"masterScalesDevices\":\"yes\"}")]
    public async Task SetBrightness_needs_a_level_or_a_boolean_switch(string json)
    {
        var store = NewStore();
        var tool = new SetBrightnessTool(store, new MultiplexHub());

        var result = await tool.ExecuteAsync(JsonDocument.Parse(json).RootElement, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.False(store.Load().MasterScalesDevices);
    }

    [Theory]
    [InlineData("{\"percent\":10,\"masterScalesDevices\":\"yes\"}")]
    [InlineData("{\"percent\":10,\"masterScalesDevices\":1}")]
    [InlineData("{\"percent\":10,\"masterScalesDevices\":null}")]
    public async Task SetBrightness_refuses_a_non_boolean_switch_and_applies_nothing(string json)
    {
        var store = NewStore();
        var before = store.Load().Lighting.GlobalBrightness;
        var tool = new SetBrightnessTool(store, new MultiplexHub());

        var result = await tool.ExecuteAsync(JsonDocument.Parse(json).RootElement, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("true or false", result.Text);
        Assert.Equal(before, store.Load().Lighting.GlobalBrightness);
    }

    // ── stop_lighting ───────────────────────────────────────────────────────

    [Fact]
    public async Task StopLighting_calls_stop_all()
    {
        var lighting = new McpTestHarness.StubLightingProvider();
        var tool = new StopLightingTool(lighting, new MultiplexHub());

        var result = await tool.ExecuteAsync(null, CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal(1, lighting.StopAllCallCount);
    }
}
