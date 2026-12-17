using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Devices;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.CustomEffects;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Engine.Gpu;
using Nexus.Service.Mcp;
using Nexus.Service.Mcp.Tools;
using Nexus.Service.Media;
using Nexus.Service.Models.Devices;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;
using Nexus.Service.Tests.Lighting.Sensors;
using Nexus.Service.Widgets.AppActions;
using Nexus.Service.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Wingman;

/// <summary>create_lighting_effect: the model's shader goes through the Studio save route's own checks, and the guide it returns cannot drift from the validator.</summary>
public sealed class CreateLightingEffectToolTests : IDisposable
{
    private sealed class Devices : ILightingDeviceProvider
    {
        public bool IsConnected => true;
        public GetLightingDevicesResponse GetAll() => new() { Devices = new List<LightingDevice>() };
        public void SetDisabled(IReadOnlyList<string> ids) { }
        public void SetPower(string id, bool on) { }
        public void SetBrightness(string id, int brightness) { }
        public void SetHue(string id, float hue) { }
        public void SetSaturation(string id, float saturation) { }
        public void SetZoneLedCount(string id, int count) { }
        public void Identify(string id, int durationMs) { }
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-create-fx-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonConfigStore _config;
    private readonly GpuContext _gpu = new(160, 90);
    private readonly LightingProvider _provider;
    private readonly CustomEffectStore _store;
    private readonly CreateLightingEffectTool _tool;
    private readonly List<string> _ids = new();
    private int _compileCalls;
    private string? _forcedCompileError;

    public CreateLightingEffectToolTests()
    {
        Directory.CreateDirectory(_dir);
        _config = new JsonConfigStore(Path.Combine(_dir, "settings.json"));
        _config.Update(s => s.FeaturesOnboardingCompleted = true);
        _provider = new LightingProvider(_config, new LightingEngine(), new LightingOutputHub(), _gpu, new MediaLibrary(), new Nexus.Service.Platform.DefaultMonitorEnumerator());
        _store = new CustomEffectStore(_dir);
        var hub = new MultiplexHub();
        var registry = new AppActionRegistry();
        LightingEffectActions.RegisterAll(registry);
        LightingDeviceActions.RegisterAll(registry);
        var services = new ServiceCollection()
            .AddSingleton<ILightingProvider>(_provider)
            .AddSingleton<IConfigStore>(_config)
            .AddSingleton(hub)
            .AddSingleton(new FeatureGates(_config))
            .AddSingleton<ILightingDeviceProvider>(new Devices())
            .AddSingleton(_store)
            .AddSingleton(new DevicePinTracker(_config))
            .AddSingleton(sp => new AppDeviceIds(sp.GetRequiredService<IConfigStore>()))
            .BuildServiceProvider();
        // The real compile step: the dialect check always runs, the GL compile when this machine has a GPU context.
        CustomFragCompiler compile = frag =>
        {
            Interlocked.Increment(ref _compileCalls);
            return _forcedCompileError ?? ShaderEffect.ValidateFragment(_gpu, frag);
        };
        _tool = new CreateLightingEffectTool(_store, compile, _provider, hub, registry, services, new WingmanAuthoringGate());
    }

    public void Dispose()
    {
        foreach (var id in _ids)
        {
            ShaderLibrary.UnregisterCustom(id);
        }
        foreach (var e in _store.List())
        {
            ShaderLibrary.UnregisterCustom(e.Id);
        }
        _provider.Dispose();
        _gpu.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private Task<McpToolExecutionResult> Run(object args) =>
        _tool.ExecuteAsync(JsonSerializer.SerializeToElement(args), CancellationToken.None);

    private static string Wrapped(string body) => "void main() { " + body + " }\n";

    [Fact]
    public async Task No_source_returns_the_guide()
    {
        var result = await Run(new { });
        Assert.False(result.IsError);
        Assert.Contains("u_speed", result.Text);
        Assert.Contains("EXAMPLE 1", result.Text);
        Assert.Contains("hint_range", result.Text);
    }

    [Theory]
    [InlineData(nameof(LightingEffectGuide.Beacon))]
    [InlineData(nameof(LightingEffectGuide.Sweep))]
    [InlineData(nameof(LightingEffectGuide.Rings))]
    public async Task Every_guide_example_saves_and_applies(string example)
    {
        var source = example switch
        {
            nameof(LightingEffectGuide.Beacon) => LightingEffectGuide.Beacon,
            nameof(LightingEffectGuide.Sweep) => LightingEffectGuide.Sweep,
            _ => LightingEffectGuide.Rings,
        };
        var result = await Run(new { name = "Guide " + example, source, apply = true });
        Assert.False(result.IsError, result.Text);
        using var doc = JsonDocument.Parse(result.Text);
        Assert.True(doc.RootElement.GetProperty("applied").GetBoolean());
        var key = doc.RootElement.GetProperty("key").GetString()!;
        Assert.StartsWith("custom:" + CreateLightingEffectTool.IdPrefix, key);
        Assert.True(ShaderLibrary.IsKnownKey(key));
        Assert.Equal(CreateLightingEffectTool.Header + source, _store.Get(key["custom:".Length..])!.Frag);
    }

    [Fact]
    public void The_guide_names_only_uniforms_and_helpers_that_exist()
    {
        var known = new HashSet<string>();
        foreach (Match m in Regex.Matches(CreateLightingEffectTool.Header + LightingEffectGuide.Beacon + LightingEffectGuide.Sweep + LightingEffectGuide.Rings, @"uniform\s+\w+\s+(u_\w+)"))
        {
            known.Add(m.Groups[1].Value);
        }
        known.UnionWith(new[] { "u_cHue", "u_dHue" });
        foreach (var token in Regex.Matches(LightingEffectGuide.Text, @"\bu_\w+").Select(m => m.Value).Distinct())
        {
            Assert.True(known.Contains(token), $"the guide names {token}, which no header or example declares");
        }
        foreach (var helper in new[] { "uvCentered", "hsv2rgb", "PI", "fragColor" })
        {
            Assert.Contains(helper, CreateLightingEffectTool.Header);
        }
    }

    [Fact]
    public async Task Saving_again_under_the_same_name_replaces_the_effect()
    {
        var first = await Run(new { name = "Pulse", source = LightingEffectGuide.Sweep });
        var second = await Run(new { name = "pulse", source = LightingEffectGuide.Rings });
        Assert.Contains("\"created\"", first.Text);
        Assert.Contains("\"replaced\"", second.Text);
        Assert.Single(_store.List());
    }

    [Fact]
    public async Task A_compile_error_is_returned_with_lines_counted_from_the_models_source_and_nothing_is_saved()
    {
        _forcedCompileError = "ERROR: 0:" + (CreateLightingEffectTool.Header.Count(c => c == '\n') + 3) + ": 'foo' : undeclared identifier\nC:\\Users\\someone\\x.glsl /Users/someone/y";
        var result = await Run(new { name = "Broken", source = Wrapped("fragColor = foo;") });
        Assert.True(result.IsError);
        Assert.Contains("line 3", result.Text);
        Assert.Contains("undeclared identifier", result.Text);
        Assert.DoesNotContain("someone", result.Text);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task A_long_compiler_message_is_capped()
    {
        _forcedCompileError = new string('x', 5000);
        var result = await Run(new { name = "Long", source = Wrapped("fragColor = vec4(1.0);") });
        Assert.True(result.IsError);
        Assert.True(result.Text.Length < 1000);
    }

    [Fact]
    public async Task The_dialect_check_of_the_real_compile_step_refuses_an_es_incompatible_source()
    {
        var result = await Run(new { name = "Dbl", source = Wrapped("double d = 1.0; fragColor = vec4(1.0);") });
        Assert.True(result.IsError);
        Assert.Contains("OpenGL ES", result.Text);
        Assert.Contains(". Fix the source", result.Text);
        Assert.DoesNotContain("..", result.Text);
        Assert.Empty(_store.List());
    }

    public static IEnumerable<object[]> Refused() => new[]
    {
        new object[] { "while (true) { }", "'while' loops are not allowed" },
        new object[] { "do { } while (true);", "'do' loops are not allowed" },
        new object[] { "for (int i = -10; i < 60; i++) { fragColor = vec4(1.0); }", "at most 64 iterations" },
        new object[] { "for (int i = 0; i < 9; i++) { for (int j = 0; j < 9; j++) { fragColor = vec4(1.0); } }", "nested for loops" },
        new object[] { "for (int i = 0; i < 4; i++) { i = 2; }", "must not be changed" },
        new object[] { "for (int i = 0; i < 4; i++) fragColor = vec4(1.0);", "wrapped in braces" },
        new object[] { "for (int i = 0; i < int(u_time); i++) { }", "for loops must look like" },
        new object[] { "for (int i = 0; i < 99999; i++) { }", "integer literals" },
        new object[] { "#define X 1", "preprocessor directives" },
        new object[] { "#extension GL_EXT_foo : enable", "preprocessor directives" },
        new object[] { "fragColor = vec4(1.0); // \u00e9", "ASCII" },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task A_shader_the_route_would_refuse_is_refused_with_the_same_message(string body, string expected)
    {
        var source = body.StartsWith('#') ? body + "\n" + Wrapped("fragColor = vec4(1.0);") : Wrapped(body);
        var route = CustomEffectStore.Validate(CreateLightingEffectTool.IdFor("Evil"), "Evil", "", CreateLightingEffectTool.Header + source);
        Assert.NotNull(route);
        var result = await Run(new { name = "Evil", source });
        Assert.True(result.IsError);
        Assert.Contains(expected, result.Text);
        Assert.Contains(route!, result.Text);
        Assert.Equal(0, _compileCalls);
        Assert.Empty(_store.List());
    }

    [Theory]
    [InlineData("inout float x", "inout parameters are not allowed")]
    [InlineData("out float x", "out and inout parameters are not allowed")]
    public async Task Out_parameters_are_refused(string parameter, string expected)
    {
        var result = await Run(new { name = "Out", source = $"void f({parameter}) {{ x = 1.0; }}\nvoid main() {{ fragColor = vec4(1.0); }}\n" });
        Assert.True(result.IsError);
        Assert.Contains(expected, result.Text);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task A_prototype_and_a_loop_calling_a_looping_function_are_refused()
    {
        var proto = await Run(new { name = "Proto", source = "float f(float x);\nvoid main() { fragColor = vec4(1.0); }\n" });
        Assert.Contains("prototypes are not allowed", proto.Text);
        var nested = await Run(new
        {
            name = "Nest",
            source = "float f(float x) { float s = 0.0; for (int i = 0; i < 4; i++) { s += x; } return s; }\n"
                + "void main() { float s = 0.0; for (int j = 0; j < 4; j++) { s += f(1.0); } fragColor = vec4(s); }\n",
        });
        Assert.Contains("may not call 'f'", nested.Text);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task The_size_cap_holds()
    {
        var source = "void main() { fragColor = vec4(1.0); }\n// " + new string('a', CustomEffectStore.MaxFragBytes) + "\n";
        var result = await Run(new { name = "Big", source });
        Assert.True(result.IsError);
        Assert.Contains("exceeds " + CustomEffectStore.MaxFragBytes, result.Text);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task A_version_line_in_the_source_is_refused_before_it_can_replace_the_header()
    {
        var result = await Run(new { name = "Ver", source = "#version 300 es\nvoid main() { }\n" });
        Assert.True(result.IsError);
        Assert.Contains("#version", result.Text);
        Assert.Empty(_store.List());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad\u202Ename")]
    [InlineData("line\nbreak")]
    public async Task A_bad_name_is_refused(string name)
    {
        var result = await Run(new { name, source = LightingEffectGuide.Sweep });
        Assert.True(result.IsError);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task A_name_over_the_store_limit_is_refused_by_the_store_rule()
    {
        var result = await Run(new { name = new string('n', CustomEffectStore.MaxNameLength + 1), source = LightingEffectGuide.Sweep });
        Assert.True(result.IsError);
        Assert.Contains("name must be 1 to", result.Text);
    }

    [Fact]
    public async Task The_store_entry_cap_applies()
    {
        for (var i = 0; i < CustomEffectStore.MaxEntries; i++)
        {
            Assert.Null(_store.Put("fill" + i, "Fill " + i, "", "#version 330 core\nvoid main() { }\n").Error);
        }
        var result = await Run(new { name = "One too many", source = LightingEffectGuide.Sweep });
        Assert.True(result.IsError);
        Assert.Contains("at most " + CustomEffectStore.MaxEntries, result.Text);
        Assert.DoesNotContain("Shader refused", result.Text);
        Assert.Contains("ask the user to delete", result.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Wingman_keeps_at_most_its_own_cap_and_can_still_replace_one()
    {
        for (var i = 0; i < CreateLightingEffectTool.MaxEffects; i++)
        {
            Assert.Null(_store.Put(CreateLightingEffectTool.IdFor("Mine " + i), "Mine " + i, "", "#version 330 core\nvoid main() { }\n").Error);
        }
        var over = await Run(new { name = "One more", source = LightingEffectGuide.Sweep });
        Assert.True(over.IsError);
        Assert.DoesNotContain("Shader refused", over.Text);
        Assert.Contains("delete one", over.Text);
        var replace = await Run(new { name = "mine 3 ", source = LightingEffectGuide.Sweep });
        Assert.False(replace.IsError, replace.Text);
        Assert.Contains("\"replaced\"", replace.Text);
    }

    [Fact]
    public async Task A_user_effect_does_not_count_toward_the_wingman_cap()
    {
        _store.Put("fxuser1", "Mine", "", "#version 330 core\nvoid main() { }\n");
        for (var i = 0; i < CreateLightingEffectTool.MaxEffects - 1; i++)
        {
            _store.Put(CreateLightingEffectTool.IdFor("W" + i), "W" + i, "", "#version 330 core\nvoid main() { }\n");
        }
        Assert.False((await Run(new { name = "Last", source = LightingEffectGuide.Sweep })).IsError);
    }

    [Fact]
    public void Different_names_get_different_valid_ids_and_one_name_keeps_one_id()
    {
        var names = new[] { "Fire 2", "Fire-2", "fire2", "\u041E\u0433\u043E\u043D\u044C", "\u0412\u043E\u0434\u0430", "\u708E", "\u6C34",
            new string('a', 40), new string('a', 39) + "b", new string('a', 38) + "bb" };
        var ids = names.Select(CreateLightingEffectTool.IdFor).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.All(ids, id => Assert.True(CustomEffectStore.IsValidId(id), id));
        Assert.Equal(CreateLightingEffectTool.IdFor("Fire 2"), CreateLightingEffectTool.IdFor("  FIRE 2 "));
        Assert.Equal(CreateLightingEffectTool.IdFor("\u041E\u0433\u043E\u043D\u044C"), CreateLightingEffectTool.IdFor("\u043E\u0433\u043E\u043D\u044C"));
    }

    [Theory]
    [InlineData(3, "ERROR: 0:{0}: 'foo' : undeclared identifier", "line 3")]
    [InlineData(4, "0({0}) : error C1008: undefined variable", "line 4")]
    public void Compiler_line_numbers_count_from_the_models_source(int line, string format, string expected)
    {
        var raw = string.Format(format, CreateLightingEffectTool.Header.Count(c => c == '\n') + line);
        Assert.Contains(expected, CreateLightingEffectTool.Sanitize(raw));
    }

    [Fact]
    public void An_error_inside_the_header_is_named_as_the_header()
    {
        var text = CreateLightingEffectTool.Sanitize("ERROR: 0:5: 'u_x' : redefinition");
        Assert.Contains("standard header", text);
        Assert.DoesNotContain("0:5", text);
    }

    [Fact]
    public void The_guides_numbers_come_from_the_validators_constants()
    {
        Assert.Contains(CustomEffectStore.MaxFragBytes.ToString(), LightingEffectGuide.Text);
        Assert.Contains("at most " + CustomEffectStore.MaxNameLength + " characters", LightingEffectGuide.Text);
        Assert.Contains("from -" + CustomEffectStore.MaxLoopIterations + " to " + CustomEffectStore.MaxLoopIterations, LightingEffectGuide.Text);
        Assert.Contains("at most " + CreateLightingEffectTool.MaxEffects + " effects", LightingEffectGuide.Text);
    }

    [GlTheory]
    [InlineData(nameof(LightingEffectGuide.Beacon))]
    [InlineData(nameof(LightingEffectGuide.Sweep))]
    [InlineData(nameof(LightingEffectGuide.Rings))]
    public void The_guide_examples_compile_on_a_real_gl_context(string example)
    {
        var source = example switch
        {
            nameof(LightingEffectGuide.Beacon) => LightingEffectGuide.Beacon,
            nameof(LightingEffectGuide.Sweep) => LightingEffectGuide.Sweep,
            _ => LightingEffectGuide.Rings,
        };
        using var gpu = new GpuContext(160, 90);
        lock (gpu.Lock)
        {
            gpu.EnsureInitializedLocked();
        }
        Assert.True(gpu.WaitForInit(TimeSpan.FromSeconds(30)) && gpu.Available, "GL context did not start");
        Assert.Null(ShaderEffect.ValidateFragment(gpu, CreateLightingEffectTool.Header + source));
        var broken = ShaderEffect.ValidateFragment(gpu, CreateLightingEffectTool.Header + "void main() { fragColor = notDeclared; }\n");
        Assert.False(string.IsNullOrWhiteSpace(broken));
    }

    [Fact]
    public async Task The_saved_recipe_is_a_code_recipe_with_the_sliders_the_source_declares()
    {
        var result = await Run(new { name = "Sweeper", source = LightingEffectGuide.Sweep });
        Assert.False(result.IsError, result.Text);
        var entry = _store.List().Single();
        using var doc = JsonDocument.Parse(entry.Recipe);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.Equal("code", root.GetProperty("kind").GetString());
        Assert.False(root.TryGetProperty("blocks", out _));
        Assert.Equal(50, root.GetProperty("speed").GetInt32());
        Assert.Equal(1, root.GetProperty("saturation").GetInt32());
        Assert.Equal(1, root.GetProperty("contrast").GetInt32());
        var ps = root.GetProperty("params").EnumerateArray().ToList();
        Assert.Equal(new[] { "u_aHue", "u_width" }, ps.Select(p => p.GetProperty("name").GetString()));
        Assert.Equal(new[] { "A hue", "Width" }, ps.Select(p => p.GetProperty("label").GetString()));
        Assert.Equal(0.05, ps[1].GetProperty("min").GetDouble());
        Assert.Equal(1.0, ps[1].GetProperty("max").GetDouble());
        Assert.Equal(0.3, ps[1].GetProperty("def").GetDouble());
    }

    [Fact]
    public async Task A_shader_with_no_sliders_saves_an_empty_params_list()
    {
        var result = await Run(new { name = "Plain", source = Wrapped("fragColor = vec4(1.0);") });
        Assert.False(result.IsError, result.Text);
        using var doc = JsonDocument.Parse(_store.List().Single().Recipe);
        Assert.Equal(0, doc.RootElement.GetProperty("params").GetArrayLength());
    }

    [Theory]
    [InlineData("uniform float u_a; // hint_range(1.0, 1.0, 0.1) = 1.0\n", "min below max")]
    [InlineData("uniform float u_a; // hint_range(2.0, 1.0, 0.1) = 1.0\n", "min below max")]
    [InlineData("uniform float u_a; // hint_range(0.0, 99999.0, 0.1) = 1.0\n", "min below max")]
    [InlineData("uniform float u_a; // hint_range(1.2.3, 4.0, 0.1) = 1.0\n", "not valid")]
    [InlineData("uniform float u_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa; // hint_range(0.0, 1.0, 0.1) = 0.5\n", "at most 34")]
    public async Task A_slider_the_web_would_reject_is_refused_here_and_nothing_is_saved(string declaration, string expected)
    {
        var result = await Run(new { name = "Bad slider", source = declaration + Wrapped("fragColor = vec4(1.0);") });
        Assert.True(result.IsError);
        Assert.Contains(expected, result.Text);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task More_sliders_than_the_web_accepts_are_refused()
    {
        var many = string.Concat(Enumerable.Range(0, CodeEffectRecipe.MaxParams + 1).Select(i => $"uniform float u_p{i}; // hint_range(0.0, 1.0, 0.1) = 0.5\n"));
        var result = await Run(new { name = "Many", source = many + Wrapped("fragColor = vec4(1.0);") });
        Assert.True(result.IsError);
        Assert.Contains("at most " + CodeEffectRecipe.MaxParams + " sliders", result.Text);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task A_default_outside_its_range_is_clamped_in_the_recipe()
    {
        var source = "uniform float u_a; // hint_range(0.0, 1.0, 0.1) = 7.0\n" + Wrapped("fragColor = vec4(1.0);");
        Assert.False((await Run(new { name = "Clamp", source })).IsError);
        using var doc = JsonDocument.Parse(_store.List().Single().Recipe);
        Assert.Equal(1.0, doc.RootElement.GetProperty("params")[0].GetProperty("def").GetDouble());
    }

    [Theory]
    [InlineData("u_aHue", "A hue")]
    [InlineData("u_width", "Width")]
    [InlineData("u_ring_count", "Ring count")]
    [InlineData("u_x", "X")]
    public void Slider_labels_read_as_words(string name, string label) => Assert.Equal(label, CodeEffectRecipe.LabelFor(name));

    [Fact]
    public void The_header_carries_the_studios_wheel_finalize_and_its_neutral_constants()
    {
        Assert.Contains(CreateLightingEffectTool.WheelFinalize, CreateLightingEffectTool.Header);
        Assert.Contains("const float S_SAT = 1.0;\nconst float S_CON = 1.0;\n", CreateLightingEffectTool.Header);
        Assert.Contains("vec3 finalize(vec3 col, float hue)", CreateLightingEffectTool.Header);
        Assert.Contains("u_saturation * S_SAT", CreateLightingEffectTool.WheelFinalize);
        Assert.Contains("u_contrast * S_CON", CreateLightingEffectTool.WheelFinalize);
        // The wheel variant leaves the colorize tint out; the full finalize would wash the sliders' colors toward one hue.
        Assert.DoesNotContain("u_colorize", CreateLightingEffectTool.WheelFinalize);
    }

    [Fact]
    public void Every_guide_example_ends_with_finalize_and_the_guide_says_to()
    {
        foreach (var example in new[] { LightingEffectGuide.Beacon, LightingEffectGuide.Sweep, LightingEffectGuide.Rings })
        {
            Assert.Contains("finalize(", example);
        }
        Assert.Contains("end it with fragColor = vec4(finalize(col, 0.0), 1.0)", LightingEffectGuide.Text);
    }

    [Fact]
    public async Task The_name_of_an_effect_wingman_made_returns_the_guide_with_its_source_and_sliders()
    {
        await Run(new { name = "Sweeper", source = LightingEffectGuide.Sweep });
        var result = await Run(new { name = "  sweeper " });
        Assert.False(result.IsError);
        Assert.StartsWith("create_lighting_effect:", result.Text);
        Assert.Contains("EDITING \"Sweeper\"", result.Text);
        Assert.Contains("u_width 0.05 to 1, default 0.3", result.Text);
        Assert.EndsWith(LightingEffectGuide.Sweep, result.Text);
        Assert.DoesNotContain("#version 330", result.Text[result.Text.IndexOf("CURRENT SOURCE", StringComparison.Ordinal)..]);
        // Nothing was written by asking.
        Assert.Single(_store.List());
    }

    [Fact]
    public async Task A_renamed_effect_is_found_and_replaced_by_its_new_name_not_duplicated()
    {
        await Run(new { name = "Sweeper", source = LightingEffectGuide.Sweep });
        var original = _store.List().Single();
        // What the Lighting page's Rename does: the same id with a new name.
        Assert.Null(_store.Put(original.Id, "Lighthouse", original.Recipe, original.Frag).Error);
        var guide = await Run(new { name = "lighthouse" });
        Assert.Contains("EDITING \"Lighthouse\"", guide.Text);
        var saved = await Run(new { name = "Lighthouse", source = LightingEffectGuide.Rings });
        Assert.False(saved.IsError, saved.Text);
        Assert.Contains("\"replaced\"", saved.Text);
        var only = Assert.Single(_store.List());
        Assert.Equal(original.Id, only.Id);
        Assert.Equal("Lighthouse", only.Name);
        Assert.EndsWith(LightingEffectGuide.Rings, only.Frag);
    }

    [Fact]
    public async Task An_unknown_name_and_a_users_own_effect_get_the_plain_guide()
    {
        _store.Put("fxuser1", "Mine", "", "#version 330 core\nvoid main() { }\n");
        Assert.Equal(LightingEffectGuide.Text, (await Run(new { name = "Nothing here" })).Text);
        Assert.Equal(LightingEffectGuide.Text, (await Run(new { name = "Mine" })).Text);
    }

    [Fact]
    public void An_effect_saved_under_an_earlier_header_is_cut_after_its_helpers()
    {
        var legacy = "#version 330 core\nout vec4 fragColor;\nvec3 hsv2rgb(vec3 c) {\n  vec3 p = vec3(0.0);\n  return c.z * mix(K.xxx, clamp(p - K.xxx, 0.0, 1.0), c.y);\n}\nvoid main() { }\n";
        Assert.Equal("void main() { }\n", CreateLightingEffectTool.ModelSource(legacy));
        Assert.Equal("void main() { }\n", CreateLightingEffectTool.ModelSource(CreateLightingEffectTool.Header + "void main() { }\n"));
    }

    [Fact]
    public async Task Apply_false_saves_without_applying()
    {
        var result = await Run(new { name = "Quiet", source = LightingEffectGuide.Sweep });
        using var doc = JsonDocument.Parse(result.Text);
        Assert.False(doc.RootElement.GetProperty("applied").GetBoolean());
    }

    [Fact]
    public void Only_a_wingman_job_reaches_the_tool_and_the_source_is_not_audited_verbatim()
    {
        Assert.IsAssignableFrom<IWingmanOnlyTool>(_tool);
        Assert.False(_tool.AcceptsToken(null));
        Assert.False(_tool.AcceptsToken("guess"));
        var audit = _tool.AuditArgsJson(JsonSerializer.SerializeToElement(new { name = "x", source = "void main() { }" }));
        Assert.DoesNotContain("void main", audit);
        Assert.Contains("sha256", audit);
    }

    [Fact]
    public void Sanitize_hides_host_paths()
    {
        var text = CreateLightingEffectTool.Sanitize("failed at /Users/me/Library/x.glsl and C:\\Program Files\\Nexus\\y.dll ok");
        Assert.DoesNotContain("/Users/me", text);
        Assert.DoesNotContain("Program Files", text);
        Assert.Contains("<path>", text);
    }

    [Fact]
    public void The_scope_advertises_it_with_a_short_description()
    {
        Assert.True(WingmanToolScope.Contains("create_lighting_effect"));
        Assert.StartsWith("Saves a custom", WingmanToolScope.DescriptionFor(_tool));
    }
}
