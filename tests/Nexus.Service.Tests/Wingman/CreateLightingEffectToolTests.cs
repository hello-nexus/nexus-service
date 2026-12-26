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
    private readonly WingmanAuthoringGate _jobs = new();
    private Action? _duringCompile;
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
            _duringCompile?.Invoke();
            return _forcedCompileError ?? ShaderEffect.ValidateFragment(_gpu, frag);
        };
        _tool = new CreateLightingEffectTool(_store, compile, _provider, hub, registry, services, _jobs);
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

    private Task<McpToolExecutionResult> Edit(CustomEffectEntry entry, string source) =>
        Run(new { id = entry.Id, expected_revision = entry.EditRevision, source });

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
        Assert.Equal(CreateLightingEffectTool.ColorHeader + source, _store.Get(key["custom:".Length..])!.Frag);
    }

    [Fact]
    public void The_guide_names_only_uniforms_and_helpers_that_exist()
    {
        var known = new HashSet<string>();
        foreach (Match m in Regex.Matches(CreateLightingEffectTool.Header + LightingEffectGuide.Beacon + LightingEffectGuide.Sweep + LightingEffectGuide.Rings, @"uniform\s+\w+\s+(u_\w+)"))
        {
            known.Add(m.Groups[1].Value);
        }
        // The name the three parts share, and the hue slider an earlier effect may still have.
        known.UnionWith(new[] { "u_band", "u_aHue", "u_aSat", "u_aVal" });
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
    public async Task Saving_again_under_the_same_name_without_an_id_never_replaces_the_effect()
    {
        var first = await Run(new { name = "Pulse", source = LightingEffectGuide.Sweep });
        var second = await Run(new { name = "pulse", source = LightingEffectGuide.Rings });
        Assert.Contains("\"created\"", first.Text);
        Assert.True(second.IsError);
        Assert.Contains("name is taken", second.Text);
        Assert.EndsWith(LightingEffectGuide.Sweep, Assert.Single(_store.List()).Frag);
    }

    [Fact]
    public async Task A_studio_name_collision_on_create_or_rename_does_not_ask_to_refetch_an_uneditable_id()
    {
        Assert.Null(_store.Put("fxuser1", "Mine", "", "#version 330 core\nvoid main() { }\n").Error);
        var create = await Run(new { name = "MINE", source = LightingEffectGuide.Sweep });
        Assert.True(create.IsError);
        Assert.Contains("name is taken", create.Text);
        Assert.DoesNotContain("Refetch", create.Text);
        await Run(new { name = "Pulse", source = LightingEffectGuide.Sweep });
        var pulse = _store.List().Single(e => e.Name == "Pulse");
        var rename = await Run(new { id = pulse.Id, expected_revision = pulse.EditRevision, name = "Mine", source = LightingEffectGuide.Rings });
        Assert.True(rename.IsError);
        Assert.Contains("name is taken", rename.Text);
        Assert.Equal(pulse.EditRevision, _store.Get(pulse.Id)!.EditRevision);
    }

    [Fact]
    public async Task A_change_during_compile_and_a_same_slug_recreation_both_conflict()
    {
        await Run(new { name = "Pulse", source = LightingEffectGuide.Sweep });
        var original = _store.List().Single();
        _duringCompile = () => _store.Rename(original.Id, "Other");
        var racing = await Edit(original, LightingEffectGuide.Rings);
        Assert.True(racing.IsError);
        Assert.Contains("Refetch", racing.Text);
        Assert.Equal("Other", _store.Get(original.Id)!.Name);
        Assert.EndsWith(LightingEffectGuide.Sweep, _store.Get(original.Id)!.Frag);
        _duringCompile = null;
        Assert.True(_store.Delete(original.Id));
        await Run(new { name = "Pulse", source = LightingEffectGuide.Sweep });
        Assert.True((await Edit(original, LightingEffectGuide.Rings)).IsError);
        Assert.NotEqual(original.EditRevision, _store.Get(original.Id)!.EditRevision);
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

    [Fact]
    public async Task A_name_the_preview_reserves_is_refused_before_saving_with_a_rename_hint()
    {
        var result = await Run(new { name = "Koi", source = Wrapped("vec3 patch = vec3(1.0); fragColor = vec4(patch, 1.0);") });
        Assert.True(result.IsError);
        Assert.Contains("'patch' is a reserved word in OpenGL ES 3.00", result.Text);
        Assert.Contains("Rename it", result.Text);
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
        var replace = await Edit(_store.Get(CreateLightingEffectTool.IdFor("Mine 3"))!, LightingEffectGuide.Sweep);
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
        Assert.Null(ShaderEffect.ValidateFragment(gpu, CreateLightingEffectTool.ColorHeader + source));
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
        var width = Assert.Single(ps);
        Assert.Equal("u_width", width.GetProperty("name").GetString());
        Assert.Equal("Width", width.GetProperty("label").GetString());
        Assert.Equal(0.05, width.GetProperty("min").GetDouble());
        Assert.Equal(1.0, width.GetProperty("max").GetDouble());
        Assert.Equal(0.3, width.GetProperty("def").GetDouble());
        var band = Assert.Single(root.GetProperty("colors").EnumerateArray().ToList());
        Assert.Equal("u_band", band.GetProperty("name").GetString());
        Assert.Equal("Band", band.GetProperty("label").GetString());
        Assert.Equal((0.0, 1.0, 1.0), (band.GetProperty("hue").GetDouble(), band.GetProperty("sat").GetDouble(), band.GetProperty("val").GetDouble()));
    }

    private static string ColorOf(string name, string hue = "0.33") =>
        string.Concat(new[] { ("Hue", hue), ("Sat", "1.0"), ("Val", "1.0") }.Select(p => $"uniform float u_{name}{p.Item1}; // hint_range(0.0, 1.0, 0.01) = {p.Item2}\n"));

    [Fact]
    public async Task Hue_sliders_alone_stay_sliders_with_the_earlier_header()
    {
        var source = "uniform float u_aHue; // hint_range(0.0, 1.0, 0.01) = 0.3\n" + Wrapped("fragColor = vec4(finalize(hsv2rgb(vec3(u_aHue, 1.0, 1.0)), 0.0), 1.0);");
        Assert.False((await Run(new { name = "Old", source })).IsError);
        var entry = _store.List().Single();
        Assert.Equal(CreateLightingEffectTool.Header + source, entry.Frag);
        using var doc = JsonDocument.Parse(entry.Recipe);
        Assert.False(doc.RootElement.TryGetProperty("colors", out _));
        Assert.Equal("u_aHue", doc.RootElement.GetProperty("params")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task An_edit_turns_a_hue_slider_into_a_color_picker_and_keeps_the_hue_the_user_picked()
    {
        var old = "uniform float u_aHue; // hint_range(0.0, 1.0, 0.01) = 0.3\n" + Wrapped("fragColor = vec4(hsv2rgb(vec3(u_aHue, 1.0, 1.0)), 1.0);");
        Assert.False((await Run(new { name = "Acid Goop Drip", source = old })).IsError);
        var key = "custom:" + _store.List().Single().Id;
        _config.Update(s => s.Lighting.Animate.States[key] = new AnimateEffectState { Params = new Dictionary<string, float> { ["u_aHue"] = 0.8f } });
        var edited = await Edit(_store.List().Single(), ColorOf("a") + Wrapped("fragColor = vec4(hsv2rgb(vec3(u_aHue, u_aSat, u_aVal)), 1.0);"));
        Assert.False(edited.IsError, edited.Text);
        var entry = _store.List().Single();
        using var doc = JsonDocument.Parse(entry.Recipe);
        Assert.Equal("Color A", doc.RootElement.GetProperty("colors")[0].GetProperty("label").GetString());
        Assert.Empty(doc.RootElement.GetProperty("params").EnumerateArray());
        Assert.Equal(0.8f, _config.Load().Lighting.Animate.States[key].Params!["u_aHue"]);
        var guide = (await Run(new { name = "Acid Goop Drip" })).Text;
        Assert.Contains("Color pickers now: u_a (shown as Color A)", guide);
        Assert.Contains("CURRENT SOURCE:\nuniform float u_aHue", guide);
    }

    [Fact]
    public async Task A_color_counts_as_one_control_and_colors_have_their_own_cap()
    {
        var sliders = string.Concat(Enumerable.Range(0, CodeEffectRecipe.MaxParams - 1).Select(i => $"uniform float u_p{i}; // hint_range(0.0, 1.0, 0.1) = 0.5\n"));
        Assert.False((await Run(new { name = "Fits", source = ColorOf("glow") + sliders + Wrapped("fragColor = vec4(1.0);") })).IsError);
        var over = await Run(new { name = "Over", source = ColorOf("glow") + ColorOf("fog") + sliders + Wrapped("fragColor = vec4(1.0);") });
        Assert.Contains("a color counting as one", over.Text);
        var many = await Run(new { name = "Many colors", source = string.Concat(Enumerable.Range(0, CodeEffectRecipe.MaxColors + 1).Select(i => ColorOf("c" + i))) + Wrapped("fragColor = vec4(1.0);") });
        Assert.Contains("at most " + CodeEffectRecipe.MaxColors + " colors", many.Text);
        Assert.Single(_store.List());
    }

    [Fact]
    public async Task A_color_part_outside_zero_to_one_is_refused()
    {
        var source = ColorOf("glow").Replace("u_glowHue; // hint_range(0.0, 1.0", "u_glowHue; // hint_range(0.0, 360.0") + Wrapped("fragColor = vec4(1.0);");
        var result = await Run(new { name = "Degrees", source });
        Assert.True(result.IsError);
        Assert.Contains("u_glowHue is part of color u_glow", result.Text);
        Assert.Empty(_store.List());
    }

    [Fact]
    public void The_color_header_only_drops_the_separate_saturation()
    {
        Assert.DoesNotContain("u_saturation * S_SAT", CreateLightingEffectTool.ColorHeader);
        Assert.Contains("u_contrast * S_CON", CreateLightingEffectTool.ColorHeader);
        Assert.Equal(CreateLightingEffectTool.Header.Count(c => c == '\n'), CreateLightingEffectTool.ColorHeader.Count(c => c == '\n'));
    }

    [Fact]
    public void The_guide_offers_the_color_wheel_and_the_way_from_a_hue_slider()
    {
        Assert.Contains("a color picker or a color wheel always means this picker", LightingEffectGuide.Text);
        Assert.Contains("TURNING A HUE SLIDER INTO A COLOR PICKER", LightingEffectGuide.Text);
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
    public async Task A_rename_conflicts_until_the_same_id_is_refetched()
    {
        await Run(new { name = "Sweeper", source = LightingEffectGuide.Sweep });
        var original = _store.List().Single();
        // What the Lighting page's Rename does: the same id with a new name.
        Assert.Null(_store.Put(original.Id, "Lighthouse", original.Recipe, original.Frag).Error);
        var stale = await Edit(original, LightingEffectGuide.Rings);
        Assert.True(stale.IsError);
        Assert.Contains("Refetch", stale.Text);
        var current = _store.Get(original.Id)!;
        var guide = await Run(new { id = original.Id });
        Assert.Contains(current.EditRevision, guide.Text);
        Assert.Contains("EDITING \"Lighthouse\"", guide.Text);
        var saved = await Edit(current, LightingEffectGuide.Rings);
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
        Assert.Equal(LightingEffectGuide.Text, (await Run(new { })).Text);
        foreach (var name in new[] { "Nothing here", "Mine" })
        {
            var text = (await Run(new { name })).Text;
            Assert.StartsWith($"There is no Wingman effect named \"{name}\"", text);
            Assert.EndsWith(LightingEffectGuide.Text, text);
        }
    }

    [Fact]
    public void The_model_source_is_the_stored_fragment_less_the_header()
    {
        Assert.Equal("void main() { }\n", CreateLightingEffectTool.ModelSource(CreateLightingEffectTool.Header + "void main() { }\n"));
        Assert.Equal("void main() { }\n", CreateLightingEffectTool.ModelSource("void main() { }\n"));
    }

    [Fact]
    public async Task A_renamed_effect_does_not_answer_to_its_old_name_and_a_new_effect_of_that_name_gets_its_own_id()
    {
        await Run(new { name = "Fire", source = LightingEffectGuide.Sweep });
        var fire = _store.List().Single();
        Assert.Null(_store.Put(fire.Id, "Ice", fire.Recipe, fire.Frag).Error);
        Assert.StartsWith("There is no Wingman effect named \"Fire\"", (await Run(new { name = "Fire" })).Text);
        var made = await Run(new { name = "Fire", source = LightingEffectGuide.Rings });
        Assert.Contains("\"created\"", made.Text);
        var all = _store.List().OrderBy(e => e.Name).ToList();
        Assert.Equal(new[] { "Fire", "Ice" }, all.Select(e => e.Name));
        Assert.NotEqual(all[0].Id, all[1].Id);
        Assert.True(CustomEffectStore.IsValidId(all[0].Id) && CustomEffectStore.IsValidId(all[1].Id));
        Assert.EndsWith(LightingEffectGuide.Sweep, all[1].Frag);
        Assert.EndsWith(LightingEffectGuide.Rings, all[0].Frag);
    }

    [Fact]
    public async Task A_chain_of_renames_cannot_retarget_the_selected_id()
    {
        await Run(new { name = "Ocean", source = LightingEffectGuide.Sweep });
        var first = _store.List().Single();
        Assert.Null(_store.Put(first.Id, "Sea", first.Recipe, first.Frag).Error);
        await Run(new { name = "Ocean", source = LightingEffectGuide.Rings });
        var second = _store.List().Single(e => e.Name == "Ocean");
        Assert.NotEqual(first.Id, second.Id);
        _jobs.TargetKey = WingmanSessionStore.EffectKey(first.Id);
        Assert.True((await Edit(second, LightingEffectGuide.Sweep)).IsError);
        Assert.True((await Run(new { name = "Ocean", source = LightingEffectGuide.Sweep })).IsError);
        Assert.True((await Run(new { id = first.Id, source = LightingEffectGuide.Sweep })).IsError);
        Assert.Contains("\"replaced\"", (await Edit(_store.Get(first.Id)!, LightingEffectGuide.Beacon)).Text);
        Assert.EndsWith(LightingEffectGuide.Rings, _store.Get(second.Id)!.Frag);
        _jobs.TargetKey = WingmanSessionStore.EffectKey(second.Id);
        Assert.Contains("\"replaced\"", (await Edit(second, LightingEffectGuide.Sweep)).Text);
        Assert.Equal(2, _store.List().Count);
        Assert.EndsWith(LightingEffectGuide.Beacon, _store.Get(first.Id)!.Frag);
        Assert.EndsWith(LightingEffectGuide.Sweep, _store.Get(second.Id)!.Frag);
    }

    [Fact]
    public async Task Replacing_the_running_effect_applies_it_again_and_says_so_while_another_is_left_alone()
    {
        var key = "custom:" + CreateLightingEffectTool.IdFor("Runner");
        Assert.False((await Run(new { name = "Runner", source = LightingEffectGuide.Sweep, apply = true })).IsError);
        Assert.Equal(key, _provider.GetSync());
        var edit = await Edit(_store.List().Single(), LightingEffectGuide.Rings);
        using var doc = JsonDocument.Parse(edit.Text);
        Assert.True(doc.RootElement.GetProperty("applied").GetBoolean());
        Assert.Contains("running effect", doc.RootElement.GetProperty("note").GetString());
        // Not the running one: saved only.
        var other = await Run(new { name = "Bystander", source = LightingEffectGuide.Sweep });
        Assert.False(JsonDocument.Parse(other.Text).RootElement.GetProperty("applied").GetBoolean());
        var again = await Edit(_store.Get(CreateLightingEffectTool.IdFor("Bystander"))!, LightingEffectGuide.Rings);
        using var againDoc = JsonDocument.Parse(again.Text);
        Assert.False(againDoc.RootElement.GetProperty("applied").GetBoolean());
        Assert.False(againDoc.RootElement.TryGetProperty("note", out _));
        Assert.Equal(key, _provider.GetSync());
    }

    [Fact]
    public async Task A_hint_range_on_anything_but_a_float_is_refused_with_the_type_named()
    {
        var result = await Run(new { name = "Vec", source = "uniform vec3 u_tint; // hint_range(0.0, 1.0, 0.1) = 0.5\n" + Wrapped("fragColor = vec4(u_tint, 1.0);") });
        Assert.True(result.IsError);
        Assert.Contains("u_tint is a vec3", result.Text);
        Assert.Contains("only a float uniform", result.Text);
        Assert.Empty(_store.List());
        Assert.Contains("Only a single float uniform", LightingEffectGuide.Text);
    }

    [Fact]
    public async Task An_array_uniform_cannot_be_a_slider()
    {
        var result = await Run(new { name = "Arr", source = "uniform float u_w[4]; // hint_range(0.0, 1.0, 0.1) = 0.5\n" + Wrapped("fragColor = vec4(u_w[0]);") });
        Assert.True(result.IsError);
        Assert.Contains("u_w is an array", result.Text);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task An_edit_with_lighting_off_only_saves_even_when_the_stored_sync_names_the_effect()
    {
        await Run(new { name = "Dormant", source = LightingEffectGuide.Sweep });
        var key = "custom:" + _store.List().Single().Id;
        _provider.SetSync(key);
        Assert.Equal(key, _provider.GetSync());
        Assert.False(_provider.IsRunningEffect(key));
        var edit = await Edit(_store.List().Single(), LightingEffectGuide.Rings);
        using var doc = JsonDocument.Parse(edit.Text);
        Assert.False(doc.RootElement.GetProperty("applied").GetBoolean());
        Assert.False(doc.RootElement.TryGetProperty("note", out _));
    }

    [Fact]
    public async Task Names_compare_the_way_ids_are_made_so_case_and_edge_spaces_are_one_effect()
    {
        Assert.Equal(CustomEffectStore.NameKey("  Fire "), CustomEffectStore.NameKey("FIRE"));
        Assert.Equal(CreateLightingEffectTool.IdFor("  Fire "), CreateLightingEffectTool.IdFor("fIRE"));
        await Run(new { name = "Fire", source = LightingEffectGuide.Sweep });
        var again = await Run(new { name = "  FIRE ", source = LightingEffectGuide.Rings });
        Assert.True(again.IsError);
        Assert.Contains("name is taken", again.Text);
        Assert.Single(_store.List());
    }

    [Fact]
    public void The_guide_keeps_flash_sliders_slow_and_does_not_ask_for_a_second_speed_slider()
    {
        Assert.Contains("maximum is also at most 3 per second", LightingEffectGuide.Text);
        Assert.Contains("u_speed already is the speed slider", LightingEffectGuide.Text);
        Assert.DoesNotContain("spin speed", LightingEffectGuide.Text);
        Assert.Contains("at most " + CodeEffectRecipe.MaxParams + " in all", LightingEffectGuide.Text);
    }

    [Fact]
    public async Task Slider_order_follows_the_declarations_even_when_one_name_starts_another()
    {
        var source = "// u_a is the second slider\nuniform float u_aa; // hint_range(0.0, 1.0, 0.1) = 0.1\nuniform float u_a; // hint_range(0.0, 1.0, 0.1) = 0.2\n"
            + Wrapped("fragColor = vec4(u_a, u_aa, 0.0, 1.0);");
        Assert.False((await Run(new { name = "Order", source })).IsError);
        using var doc = JsonDocument.Parse(_store.List().Single().Recipe);
        Assert.Equal(new[] { "u_aa", "u_a" }, doc.RootElement.GetProperty("params").EnumerateArray().Select(p => p.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task Edit_mode_reports_sliders_it_cannot_read_instead_of_none()
    {
        var id = CreateLightingEffectTool.IdFor("Odd");
        Assert.Null(_store.Put(id, "Odd", "", CreateLightingEffectTool.Header + "uniform vec3 u_c; // hint_range(0.0, 1.0, 0.1) = 0.5\nvoid main() { fragColor = vec4(u_c, 1.0); }\n").Error);
        var text = (await Run(new { name = "Odd" })).Text;
        Assert.Contains("Sliders now: could not be read", text);
        Assert.DoesNotContain("Sliders now: none", text);
    }

    [Fact]
    public void The_guide_asks_for_slider_rates_and_a_safe_strobe()
    {
        Assert.Contains("strobe rate", LightingEffectGuide.Text);
        Assert.Contains("3 times a second", LightingEffectGuide.Text);
    }

    [Fact]
    public void The_finalize_text_is_pinned_so_a_change_here_must_be_made_on_the_web_side_too()
    {
        Assert.Equal(
            "vec3 finalize(vec3 col, float hue) {\n" +
            "  float bl = dot(max(col, 0.0), vec3(0.2126, 0.7152, 0.0722));\n" +
            "  vec3 blended = mix(vec3(bl), col, clamp(u_saturation * S_SAT, 0.0, 4.0));\n" +
            "  blended = (blended - 0.5) * clamp(u_contrast * S_CON, 0.0, 4.0) + 0.5;\n" +
            "  return max(blended, 0.0);\n" +
            "}\n",
            CreateLightingEffectTool.WheelFinalize);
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
        Assert.Contains("expected_revision", WingmanToolScope.DescriptionFor(_tool));
    }

    [Fact]
    public async Task Creating_a_new_effect_resets_any_stale_or_removed_session_while_replacing_keeps_it()
    {
        var sessions = new WingmanSessionStore(Path.Combine(_dir, "sessions"), new WingmanStreamStore(Path.Combine(_dir, "main.json")));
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
        var tool = new CreateLightingEffectTool(_store, frag => ShaderEffect.ValidateFragment(_gpu, frag), _provider, hub, registry, services, new WingmanAuthoringGate(), sessions);

        var id = CreateLightingEffectTool.IdFor("Aurora");
        var sessionKey = WingmanSessionStore.EffectKey(id);
        sessions.Get(sessionKey).Append(new WingmanExchange { Id = "stale", Ts = DateTimeOffset.UnixEpoch, Question = "old", Answer = "old", Provider = "p", Model = "m", Effort = "medium" });
        sessions.Remove(sessionKey);

        // Creating a brand-new effect resets the removed/stale session so a fresh draft can attach to it.
        var created = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { name = "Aurora", source = LightingEffectGuide.Sweep }), CancellationToken.None);
        Assert.False(created.IsError, created.Text);
        Assert.Empty(sessions.Get(sessionKey).Recent(10));
        sessions.Get(sessionKey).Append(new WingmanExchange { Id = "live", Ts = DateTimeOffset.UtcNow, Question = "keep", Answer = "ok", Provider = "p", Model = "m", Effort = "medium" });
        Assert.Single(sessions.Get(sessionKey).Recent(10));

        // Replacing the existing effect preserves its live chat history.
        var replaced = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { id, expected_revision = _store.Get(id)!.EditRevision, source = LightingEffectGuide.Sweep }), CancellationToken.None);
        Assert.False(replaced.IsError, replaced.Text);
        Assert.Equal(new[] { "live" }, sessions.Get(sessionKey).Recent(10).Select(e => e.Id));
    }
}
