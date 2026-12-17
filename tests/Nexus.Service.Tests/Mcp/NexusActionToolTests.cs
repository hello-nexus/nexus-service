using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Service.Cooling;
using Nexus.Service.Devices;
using Nexus.Service.Integrations.HomeAssistant;
using Nexus.Service.Models.Obs;
using Nexus.Service.Obs;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Engine.Gpu;
using Nexus.Service.Mcp;
using Nexus.Service.Lighting.CustomEffects;
using Nexus.Service.Mcp.Tools;
using Nexus.Service.Media;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Models.Devices;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Nexus.Service.Wingman;
using Nexus.Service.Tests.Lighting.CustomEffects;
using Xunit;

namespace Nexus.Service.Tests.Mcp;

/// <summary>Wingman's nexus_action bridge: the SDK's own lighting and cooling handlers behind an explicit allowlist
/// that never reaches power, launching, key presses or any confirm-gated action.</summary>
public sealed class NexusActionToolTests : IDisposable
{
    private sealed class Devices : ILightingDeviceProvider
    {
        public bool IsConnected => true;
        public GetLightingDevicesResponse GetAll() => new()
        {
            Devices = new List<LightingDevice>
            {
                new() { Id = "keeb-1", Name = "Keyboard", Type = "keyboard", Controlled = true, LedsOn = true, Brightness = 80 },
                new() { Id = "openrgb-s-FAN", Name = "Fan", Type = "fan", Controlled = true },
            },
        };
        public void SetDisabled(IReadOnlyList<string> ids) { }
        public void SetPower(string id, bool on) { }
        public void SetBrightness(string id, int brightness) { }
        public void SetHue(string id, float hue) { }
        public void SetSaturation(string id, float saturation) { }
        public void SetZoneLedCount(string id, int count) { }
        public void Identify(string id, int durationMs) { }
    }

    private sealed class Fans : IFanControlProvider
    {
        public readonly List<FanChannel> Channels = new() { new FanChannel { Id = "f1", Name = "Fan 1" }, new FanChannel { Id = "f2", Name = "Fan 2" } };
        public float CpuTemp = 40f;
        public readonly List<(string Id, int Duty)> Driven = new();
        public readonly List<(string Id, int Duty)> Set = new();
        public IReadOnlyList<FanChannel> GetFanChannels() => Channels;
        public IReadOnlyList<TemperatureSource> GetTemperatureSources() =>
            new[] { new TemperatureSource { Id = "cpu", Name = "Core (Tctl/Tdie)", Category = "CPU", Value = CpuTemp } };
        public float? ReadTemperature(string sensorId) => CpuTemp;
        public int SetFanSpeed(string channelId, int dutyPercent)
        {
            Set.Add((channelId, dutyPercent));
            return dutyPercent;
        }
        public void DriveFanSpeed(string channelId, int dutyPercent) => Driven.Add((channelId, dutyPercent));
        public void ReleaseFan(string channelId) { }
        public void ReleaseAll() { }
        public bool ReleaseRestoresHardwareControl(string channelId) => true;
        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<FanCalibration>>(new List<FanCalibration>());
    }

    private sealed class StubObs : IObsProvider
    {
        public bool Connected = true;
        public bool Streaming;
        public bool Recording;
        public ObsConfigResponse GetConfig() => new();
        public void SetConfig(ObsConfigBody body) { }
        public Task<ObsStatusResponse> GetStatusAsync(CancellationToken ct) =>
            Task.FromResult(new ObsStatusResponse { Connected = Connected, Streaming = Streaming, Recording = Recording });
        public Task<ObsStatusResponse> ToggleRecordingAsync(CancellationToken ct) => GetStatusAsync(ct);
        public Task<ObsStatusResponse> ToggleStreamingAsync(CancellationToken ct) => GetStatusAsync(ct);
        public Task<ObsStatusResponse> SetSceneAsync(string sceneName, CancellationToken ct) => GetStatusAsync(ct);
        public Nexus.Service.Models.ApiResponse Launch() => new();
    }

    private sealed class NoHttp : System.Net.Http.IHttpClientFactory
    {
        public System.Net.Http.HttpClient CreateClient(string name) => new();
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-action-tool-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonConfigStore _store;
    private readonly LightingEngine _engine = new();
    private readonly GpuContext _gpu = new(160, 90);
    private readonly LightingProvider _provider;
    private readonly DevicePinTracker _pins;
    private readonly Fans _fans = new();
    private readonly long[] _clock = { 1_000_000 };
    private readonly CurveEngine _curves;
    private readonly ThermalGuardController _guard;
    private readonly AppActionRegistry _registry = new();
    private readonly List<Dictionary<string, JsonElement>> _stubCalls = new();
    private readonly NexusActionTool _tool;
    private readonly IServiceProvider _services;
    private readonly StubObs _obs = new();
    private readonly WingmanConfirmGate _confirm = new(null, TimeSpan.FromSeconds(5));
    private readonly HomeAssistantHub _ha;

    private static HaEntityDto Entity(string id, string name, bool codeRequired = false, bool dimmable = false, bool speed = false) =>
        new() { Id = id, Name = name, Domain = id[..id.IndexOf('.')], State = "off", Reachable = true, CodeRequired = codeRequired, SupportsBrightness = dimmable, SupportsSpeed = speed };

    public NexusActionToolTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new JsonConfigStore(Path.Combine(_dir, "settings.json"));
        _store.Update(s => s.FeaturesOnboardingCompleted = true);
        _provider = new LightingProvider(_store, _engine, new LightingOutputHub(), _gpu, new MediaLibrary(), new Nexus.Service.Platform.DefaultMonitorEnumerator());
        _pins = new DevicePinTracker(_store);
        var hub = new MultiplexHub();
        _guard = new ThermalGuardController(_fans, _store, hub) { MonotonicMs = () => _clock[0] };
        _curves = new CurveEngine(_fans, _store, hub, new FeatureGates(_store), _guard) { Clock = () => _clock[0], ExternalWriteWaitMs = 200 };
        LightingActions.RegisterAll(_registry);
        LightingEffectActions.RegisterAll(_registry);
        LightingDeviceActions.RegisterAll(_registry);
        CoolingActions.RegisterAll(_registry);
        // Stand-ins: a confirm-gated action, a power action, and a recorder for what a handler is handed.
        _registry.Register("system.power", (_, _, _) => Task.FromResult<JsonElement?>(null), AppActionTier.DesktopOnly, confirm: true);
        _registry.Register("media.transport", (_, args, _) =>
        {
            _stubCalls.Add(args!);
            return Task.FromResult<JsonElement?>(JsonDocument.Parse("{\"ok\":true}").RootElement.Clone());
        });
        _registry.Register("media.nowPlaying", (_, _, _) => Task.FromResult<JsonElement?>(JsonDocument.Parse(
            "{\"source\":\"Spotify\",\"title\":\"Song\",\"albumArt\":\"data:image/png;base64," + new string('A', 5000) + "\"," +
            "\"nested\":{\"thumbnail\":\"" + new string('Q', 3000) + "\",\"raw\":\"" + new string('Z', 4000) + "\"},\"keep\":\"hello\"}").RootElement.Clone()));
        _store.Update(c =>
        {
            c.HomeAssistant.Url = "http://ha.test:8123";
            c.HomeAssistant.Token = "token";
        });
        _ha = new HomeAssistantHub(_store, new HomeAssistantClient(new NoHttp()), hub, NullLogger<HomeAssistantHub>.Instance, TimeSpan.FromMilliseconds(300),
            new HomeAssistantHub.InitialState(true, "", new[]
            {
                Entity("light.desk", "Desk lamp", dimmable: true), Entity("fan.office", "Office fan", speed: true),
                Entity("light.heater", "Heater as a light"), Entity("fan.relay", "Relay as a fan"), Entity("input_boolean.guest", "Guest mode"),
                Entity("switch.heater", "Space heater"), Entity("script.garage", "Garage\u202E script"), Entity("scene.movie", "Movie"),
                Entity("button.doorbell", "Doorbell"), Entity("input_button.reset", "Reset"), Entity("automation.night", "Night"),
                Entity("cover.blind", "Blind"), Entity("lock.front_door", "Front door"), Entity("lock.coded", "Coded lock", codeRequired: true),
            }));
        _services = new ServiceCollection()
            .AddSingleton<IObsProvider>(_obs)
            .AddSingleton(_ha)
            .AddSingleton<ILightingProvider>(_provider)
            .AddSingleton<IConfigStore>(_store)
            .AddSingleton(hub)
            .AddSingleton(new FeatureGates(_store))
            .AddSingleton<ILightingDeviceProvider>(new Devices())
            .AddSingleton(_pins)
            .AddSingleton<IFanControlProvider>(_fans)
            .AddSingleton(_curves)
            .AddSingleton(sp => new AppDeviceIds(sp.GetRequiredService<IConfigStore>()))
            .BuildServiceProvider();
        _tool = new NexusActionTool(_registry, _services, _store, new WingmanAuthoringGate(), _confirm);
    }

    public void Dispose()
    {
        _ha.Dispose();
        _provider.Dispose();
        _gpu.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private Task<McpToolExecutionResult> Run(string action, object? args = null) =>
        _tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { action, args }), CancellationToken.None);

    private async Task<string> DeviceId(string name)
    {
        var state = new GetLightingStateTool(_provider, _engine, _store, new Devices(), _services.GetRequiredService<AppDeviceIds>());
        var result = await state.ExecuteAsync(null, CancellationToken.None);
        using var doc = JsonDocument.Parse(result.Text);
        return doc.RootElement.GetProperty("devices").EnumerateArray().First(d => d.GetProperty("name").GetString() == name).GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task Lighting_state_lists_custom_effects_the_preview_could_not_compile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nexus-preview-err-" + Guid.NewGuid().ToString("N"));
        try
        {
            var custom = new CustomEffectStore(dir);
            var id = CustomFrags.NewId();
            custom.Put(id, "Koi", "{}", CustomFrags.Frag());
            custom.Put(CustomFrags.NewId(), "Fine", "{}", CustomFrags.Frag());
            var mine = CreateLightingEffectTool.IdPrefix + CustomFrags.NewId();
            custom.Put(mine, "Wingman koi", "{}", CustomFrags.Frag());
            custom.SetPreviewError(id, CustomFrags.Frag(), "ERROR: 0:6: '*' : wrong operand types");
            custom.SetPreviewError(mine, CustomFrags.Frag(), "ERROR: 0:6: '*' : wrong operand types");

            var state = new GetLightingStateTool(_provider, _engine, _store, custom: custom);
            using var doc = JsonDocument.Parse((await state.ExecuteAsync(null, CancellationToken.None)).Text);

            var problems = doc.RootElement.GetProperty("previewProblems").EnumerateArray().ToList();
            Assert.Equal(2, problems.Count);
            var problem = problems.Single(p => p.GetProperty("effect").GetString() == "custom:" + id);
            Assert.Equal("Koi", problem.GetProperty("name").GetString());
            Assert.Contains("wrong operand types", problem.GetProperty("error").GetString());
            Assert.False(problem.GetProperty("byWingman").GetBoolean());
            Assert.True(problems.Single(p => p.GetProperty("effect").GetString() == "custom:" + mine).GetProperty("byWingman").GetBoolean());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Lighting_state_lists_devices_with_the_ids_the_bridge_takes_and_their_pins_and_the_presets()
    {
        _store.Update(s =>
        {
            s.Lighting.LayoutPresets.Add(new LayoutPreset { Id = "night", Name = "Night" });
            s.Lighting.ActiveLayoutPresetId = "night";
        });
        var keyboard = await DeviceId("Keyboard");
        await Run("lighting.setColor", new { hex = "#336699", devices = new[] { keyboard } });

        var state = new GetLightingStateTool(_provider, _engine, _store, new Devices(), _services.GetRequiredService<AppDeviceIds>());
        var result = await state.ExecuteAsync(null, CancellationToken.None);

        using var doc = JsonDocument.Parse(result.Text);
        var devices = doc.RootElement.GetProperty("devices").EnumerateArray().ToList();
        Assert.Equal("static:#336699", devices.First(d => d.GetProperty("id").GetString() == keyboard).GetProperty("pin").GetString());
        Assert.Equal("", devices.First(d => d.GetProperty("name").GetString() == "Fan").GetProperty("pin").GetString());
        Assert.Equal("night", doc.RootElement.GetProperty("activePreset").GetProperty("id").GetString());
        Assert.Equal("Night", doc.RootElement.GetProperty("presets")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task A_per_device_color_and_effect_pin_only_the_named_device_and_follow_global_releases_it()
    {
        var keyboard = await DeviceId("Keyboard");

        var color = await Run("lighting.setColor", new { hex = "#ff0000", devices = new[] { keyboard } });
        var effect = await Run("lighting.setEffect", new { key = "rainbow", devices = new[] { keyboard } });

        Assert.False(color.IsError);
        Assert.False(effect.IsError);
        Assert.Equal(new[] { "keeb-1" }, _pins.Snapshot().Keys.ToArray());
        Assert.Equal(DevicePinKinds.Animate, _pins.Snapshot()["keeb-1"].Kind);

        var released = await Run("lighting.setEffect", new { followGlobal = true, devices = new[] { keyboard } });

        Assert.False(released.IsError);
        Assert.Empty(_pins.Snapshot());
    }

    [Fact]
    public async Task A_refusal_from_the_sdk_handler_comes_back_as_a_tool_error_with_its_message()
    {
        var result = await Run("lighting.setColor", new { hex = "red", devices = new[] { "nope" } });

        Assert.True(result.IsError);
        Assert.Equal("hex must be #RRGGBB", result.Text);
        Assert.Empty(_pins.Snapshot());
    }

    [Fact]
    public async Task Speed_on_a_still_effect_is_a_tool_error_for_the_model()
    {
        var result = await Run("lighting.setEffect", new { key = "gradientconic", @params = new { speed = 2 } });

        Assert.True(result.IsError);
        Assert.Contains("never moves", result.Text);
    }

    [Fact]
    public async Task The_effect_list_omits_parameters_until_one_effect_is_asked_for_by_key()
    {
        var all = await Run("lighting.effects");
        var one = await Run("lighting.effects", new { key = "rainbow" });

        Assert.True(!all.IsError, all.Text);
        using var list = JsonDocument.Parse(all.Text);
        using var detail = JsonDocument.Parse(one.Text);
        Assert.All(list.RootElement.GetProperty("effects").EnumerateArray(), e => Assert.False(e.TryGetProperty("params", out _)));
        Assert.True(list.RootElement.GetProperty("effects").GetArrayLength() > 5);
        Assert.Equal("rainbow", detail.RootElement.GetProperty("effects")[0].GetProperty("key").GetString());
        Assert.True(detail.RootElement.GetProperty("effects")[0].GetProperty("params").GetArrayLength() > 0);
    }

    [Fact]
    public async Task Cooling_presets_list_and_apply_through_the_sdk_path()
    {
        _store.Update(s => s.Cooling.Presets.Add(new CoolingPreset { Id = "night", Name = "Night", Mode = "silent" }));

        var list = await Run("cooling.presets");
        var applied = await Run("cooling.applyPreset", new { id = "night" });
        var unknown = await Run("cooling.applyPreset", new { id = "ghost" });

        Assert.True(!list.IsError, list.Text);
        Assert.Contains("Night", list.Text);
        Assert.False(applied.IsError);
        Assert.Equal("night", _store.Load().Cooling.ActivePresetId);
        Assert.True(unknown.IsError);
    }

    [Fact]
    public async Task During_a_thermal_trip_a_per_fan_speed_from_wingman_never_reaches_the_fan_below_the_guards_duty()
    {
        await Run("cooling.setFanSpeed", new { channel = "f2", percent = 30 });
        _clock[0] += 1000;
        _curves.Tick();
        _fans.CpuTemp = 99f;
        _curves.Tick();
        for (var i = 0; i < 5; i++)
        {
            _clock[0] += 1000;
            _curves.Tick();
        }
        Assert.Equal(("f2", 100), _fans.Driven.Last(d => d.Id == "f2"));
        var setBefore = _fans.Set.Count;

        var asked = await Run("cooling.setFanSpeed", new { channel = "f2", percent = 0 });

        // The guard's duty stands, the result says so, and the user's own speed is what is stored for after the trip.
        Assert.Equal(setBefore, _fans.Set.Count);
        Assert.False(asked.IsError);
        Assert.Contains("thermal protection", asked.Text);
        Assert.Equal(0, _store.Load().Cooling.ManualSpeeds["f2"]);
    }

    [Fact]
    public async Task Release_fan_and_a_read_only_channel_go_through_the_same_checks_an_app_meets()
    {
        _fans.Channels.Add(new FanChannel { Id = "ro", Name = "Sensor only", ReadOnly = true });

        var released = await Run("cooling.releaseFan", new { channel = "f1" });
        var readOnly = await Run("cooling.setFanSpeed", new { channel = "ro", percent = 40 });

        Assert.False(released.IsError);
        Assert.True(readOnly.IsError);
        Assert.Equal("this channel is read-only", readOnly.Text);
    }

    [Theory]
    [InlineData("system.power")]
    [InlineData("system.launch")]
    [InlineData("system.sendKeys")]
    [InlineData("system.sendText")]
    [InlineData("system.launchShortcut")]
    [InlineData("system.openUrl")]
    [InlineData("app.install")]
    [InlineData("profiles.switch")]
    [InlineData("lighting.nope")]
    [InlineData("")]
    public async Task An_action_off_the_allowlist_is_refused_before_any_handler_runs(string action)
    {
        var result = await Run(action);

        Assert.True(result.IsError);
        Assert.Contains("must be one of", result.Text);
    }

    private void Record(string action) => _registry.Register(action, (_, args, _) =>
    {
        _stubCalls.Add(new Dictionary<string, JsonElement>(args!, StringComparer.Ordinal) { ["__action"] = JsonSerializer.SerializeToElement(action) });
        return Task.FromResult<JsonElement?>(JsonDocument.Parse("{\"ok\":true}").RootElement.Clone());
    });

    [Theory]
    [InlineData("rainbow")]
    [InlineData("none")]
    [InlineData("off")]
    [InlineData("gif")]
    [InlineData("custom:evil")]
    [InlineData("")]
    public async Task Sync_mode_takes_only_static_music_screen_or_media(string mode)
    {
        var result = await Run("lighting.setMode", new { mode });

        Assert.True(result.IsError);
        Assert.Contains("needs mode", result.Text);
    }

    [Fact]
    public async Task Sync_mode_cannot_be_reached_through_the_sync_alias_or_a_non_string()
    {
        Assert.Contains("needs mode", (await Run("lighting.setMode", new { sync = "rainbow" })).Text);
        Assert.Contains("needs mode", (await Run("lighting.setMode", new { mode = 5 })).Text);
        Assert.Contains("needs mode", (await Run("lighting.setMode", new { mode = "rainbow", sync = "static" })).Text);
    }

    [Theory]
    [InlineData("unlock")]
    [InlineData("open")]
    public async Task Home_assistant_unlock_and_open_are_refused_before_the_handler_runs(string command)
    {
        Record("homeAssistant.setEntity");

        var result = await Run("homeAssistant.setEntity", new { id = "lock.front_door", action = command });

        Assert.True(result.IsError);
        Assert.Contains("not available here", result.Text);
        Assert.Empty(_stubCalls);
    }

    // Starts the call, waits for the prompt the gate raises (null when none comes), answers it, and returns both.
    private async Task<(McpToolExecutionResult Result, WingmanConfirmRequest? Prompt)> RunAnswering(string action, object? args, bool approve, WingmanConfirmGate? gate = null)
    {
        var g = gate ?? _confirm;
        var tool = ReferenceEquals(g, _confirm) ? _tool : new NexusActionTool(_registry, _services, _store, new WingmanAuthoringGate(), g);
        var call = tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { action, args }), CancellationToken.None);
        WingmanConfirmRequest? prompt = null;
        for (var i = 0; i < 100 && prompt is null && !call.IsCompleted; i++)
        {
            prompt = g.Current;
            if (prompt is null)
            {
                await Task.Delay(10);
            }
        }
        if (prompt is not null)
        {
            Assert.True(g.Answer(prompt.Id, approve));
        }
        return (await call, prompt);
    }

    [Theory]
    [InlineData("light.desk")]
    [InlineData("fan.office")]
    public async Task Home_assistant_lights_and_fans_run_without_a_prompt(string id)
    {
        Record("homeAssistant.setEntity");

        var (result, prompt) = await RunAnswering("homeAssistant.setEntity", new { id, on = true }, approve: true);

        Assert.False(result.IsError);
        Assert.Null(prompt);
        Assert.Single(_stubCalls);
    }

    [Theory]
    [InlineData("light.heater", "on", true, "ha.turnOn")]
    [InlineData("light.heater", "on", false, "ha.turnOff")]
    [InlineData("fan.relay", "on", true, "ha.turnOn")]
    [InlineData("fan.relay", "on", false, "ha.turnOff")]
    [InlineData("switch.heater", "on", true, "ha.turnOn")]
    [InlineData("switch.heater", "on", false, "ha.turnOff")]
    [InlineData("input_boolean.guest", "on", true, "ha.turnOn")]
    [InlineData("input_boolean.guest", "on", false, "ha.turnOff")]
    [InlineData("automation.night", "on", true, "ha.turnOn")]
    [InlineData("script.garage", "action", "run", "ha.run")]
    [InlineData("scene.movie", "action", "run", "ha.run")]
    [InlineData("button.doorbell", "action", "run", "ha.press")]
    [InlineData("input_button.reset", "action", "run", "ha.press")]
    [InlineData("cover.blind", "action", "close", "ha.close")]
    [InlineData("cover.blind", "action", "stop", "ha.stop")]
    [InlineData("lock.front_door", "action", "lock", "ha.lock")]
    public async Task Home_assistant_every_other_domain_asks_with_the_command_code_and_runs_only_when_approved(string id, string field, object value, string code)
    {
        Record("homeAssistant.setEntity");
        var args = new Dictionary<string, object?> { ["id"] = id, [field] = value };

        var (approved, prompt) = await RunAnswering("homeAssistant.setEntity", args, approve: true);

        Assert.False(approved.IsError);
        Assert.Equal("wingman-action", prompt!.Kind);
        Assert.Equal(code, prompt.Action);
        Assert.NotNull(prompt.Target);
        Assert.DoesNotContain('\u202E', prompt.Target);
        Assert.Single(_stubCalls);

        _stubCalls.Clear();
        var (declined, again) = await RunAnswering("homeAssistant.setEntity", args, approve: false);

        Assert.True(declined.IsError);
        Assert.NotNull(again);
        Assert.Contains("declined", declined.Text);
        Assert.Empty(_stubCalls);
    }

    [Fact]
    public async Task Home_assistant_prompt_names_the_entity_and_a_timeout_applies_nothing()
    {
        Record("homeAssistant.setEntity");

        var (_, prompt) = await RunAnswering("homeAssistant.setEntity", new { id = "lock.front_door", action = "lock" }, approve: true);
        Assert.Equal("Front door", prompt!.Target);

        _stubCalls.Clear();
        var quick = new WingmanConfirmGate(null, TimeSpan.FromMilliseconds(60));
        var result = await new NexusActionTool(_registry, _services, _store, new WingmanAuthoringGate(), quick)
            .ExecuteAsync(JsonSerializer.SerializeToElement(new { action = "homeAssistant.setEntity", args = new { id = "switch.heater", on = true } }), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("did not answer in time", result.Text);
        Assert.Empty(_stubCalls);
    }

    [Theory]
    [InlineData("lock.front_door", "unlock")]
    [InlineData("cover.blind", "open")]
    [InlineData("LOCK.FRONT_DOOR", "unlock")]
    public async Task Home_assistant_unlock_and_open_stay_refused_by_the_resolved_service_and_never_prompt(string id, string command)
    {
        Record("homeAssistant.setEntity");

        var (result, prompt) = await RunAnswering("homeAssistant.setEntity", new { id, action = command }, approve: true);

        Assert.True(result.IsError);
        Assert.Null(prompt);
        Assert.Contains("not available here", result.Text);
        Assert.Empty(_stubCalls);
    }

    [Theory]
    [InlineData("script.garage")]
    [InlineData("scene.movie")]
    [InlineData("button.doorbell")]
    [InlineData("switch.heater")]
    public async Task Home_assistant_script_scene_button_and_switch_cannot_run_unprompted_with_any_argument_shape(string id)
    {
        Record("homeAssistant.setEntity");

        var shapes = id.StartsWith("switch.", StringComparison.Ordinal)
            ? new object[] { new { id, on = true }, new { id, on = false }, new { id, on = true, action = "run" } }
            : new object[] { new { id, action = "run" }, new { id, action = "run", on = true } };
        foreach (var args in shapes)
        {
            _stubCalls.Clear();
            var (result, prompt) = await RunAnswering("homeAssistant.setEntity", args, approve: false);

            Assert.NotNull(prompt);
            Assert.True(result.IsError);
            Assert.Empty(_stubCalls);
        }
    }

    [Fact]
    public async Task Home_assistant_a_call_the_hub_cannot_resolve_is_refused_at_the_gate_without_a_prompt()
    {
        Record("homeAssistant.setEntity");

        var (badAction, p2) = await RunAnswering("homeAssistant.setEntity", new { id = "cover.blind", action = 7 }, approve: true);

        Assert.Null(p2);
        Assert.True(badAction.IsError);
        Assert.Contains("action must be one of", badAction.Text);
        Assert.Empty(_stubCalls);
    }

    [Theory]
    [InlineData("switch.heater", "{\"on\":\"false\"}", "on takes a JSON boolean (true or false), not the text \"false\"")]
    [InlineData("switch.heater", "{\"on\":0}", "on takes a JSON boolean (true or false), not the number 0")]
    [InlineData("switch.heater", "{\"on\":null}", "on takes a JSON boolean (true or false), not null")]
    [InlineData("light.desk", "{\"brightnessPct\":\"50\"}", "brightnessPct takes a JSON number, not the text \"50\"")]
    [InlineData("light.desk", "{\"colorTempK\":\"3000\"}", "colorTempK takes a JSON number, not the text \"3000\"")]
    [InlineData("light.desk", "{\"rgb\":\"#ff0000\"}", "rgb must be three whole numbers")]
    [InlineData("light.desk", "{\"brightnessPct\":150}", "brightnessPct must be a number from 0 to 100")]
    public async Task Home_assistant_a_wrong_kind_is_refused_before_any_prompt_and_nothing_is_sent(string id, string extra, string message)
    {
        Record("homeAssistant.setEntity");
        var args = new Dictionary<string, JsonElement> { ["id"] = JsonSerializer.SerializeToElement(id) };
        foreach (var p in JsonDocument.Parse(extra).RootElement.EnumerateObject())
        {
            args[p.Name] = p.Value.Clone();
        }

        var (result, prompt) = await RunAnswering("homeAssistant.setEntity", args, approve: true);

        Assert.Null(prompt);
        Assert.True(result.IsError);
        Assert.Contains(message, result.Text);
        Assert.Empty(_stubCalls);
    }

    [Fact]
    public async Task Home_assistant_a_bad_rgb_beside_a_valid_on_stops_the_prompt_the_old_order_would_have_shown()
    {
        Record("homeAssistant.setEntity");

        var (result, prompt) = await RunAnswering("homeAssistant.setEntity", new { id = "switch.heater", on = true, rgb = "x" }, approve: true);

        Assert.Null(prompt);
        Assert.True(result.IsError);
        Assert.Contains("rgb must be three whole numbers", result.Text);
        Assert.Empty(_stubCalls);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"action\":\"dance\"}")]
    [InlineData("{\"id\":5,\"action\":\"dance\"}")]
    public async Task Home_assistant_without_an_id_is_refused_before_the_handler_and_never_lists_unlock_or_open(string json)
    {
        Record("homeAssistant.setEntity");
        var args = new Dictionary<string, JsonElement>();
        foreach (var p in JsonDocument.Parse(json).RootElement.EnumerateObject())
        {
            args[p.Name] = p.Value.Clone();
        }

        var (result, prompt) = await RunAnswering("homeAssistant.setEntity", args, approve: true);

        Assert.Null(prompt);
        Assert.True(result.IsError);
        Assert.Contains("missing id", result.Text);
        Assert.DoesNotContain("unlock", result.Text);
        Assert.DoesNotContain("open", result.Text);
        Assert.Empty(_stubCalls);
    }

    [Fact]
    public async Task Home_assistant_a_bad_action_lists_only_what_wingman_allows()
    {
        Record("homeAssistant.setEntity");

        var (result, prompt) = await RunAnswering("homeAssistant.setEntity", new { id = "cover.blind", action = "dance" }, approve: true);

        Assert.Null(prompt);
        Assert.Contains("run, close, stop, lock", result.Text);
        Assert.DoesNotContain("unlock", result.Text);
    }

    [Fact]
    public async Task Fan_speed_percent_as_text_is_refused_naming_both_kinds()
    {
        var result = await Run("cooling.setFanSpeed", new { channel = "f2", percent = "30" });

        Assert.True(result.IsError);
        Assert.Contains("percent takes a JSON number, not the text \"30\"", result.Text);
    }

    [Theory]
    [InlineData("light.desk", "unlock")]
    [InlineData("light.desk", "open")]
    [InlineData("switch.heater", "unlock")]
    [InlineData("light.not_cached_yet", "unlock")]
    [InlineData("lock.not_cached_yet", "unlock")]
    [InlineData("cover.not_cached_yet", "open")]
    public async Task Home_assistant_unlock_and_open_are_refused_by_name_for_any_entity_cached_or_not(string id, string command)
    {
        Record("homeAssistant.setEntity");

        var (result, prompt) = await RunAnswering("homeAssistant.setEntity", new { id, action = command }, approve: true);

        Assert.True(result.IsError);
        Assert.Contains("not available here", result.Text);
        Assert.Null(prompt);
        Assert.Empty(_stubCalls);
    }

    [Theory]
    [InlineData("lock.not_cached_yet")]
    [InlineData("light.nope")]
    public async Task Home_assistant_an_entity_the_hub_has_not_cached_is_refused_at_the_gate(string id)
    {
        Record("homeAssistant.setEntity");

        var (result, prompt) = await RunAnswering("homeAssistant.setEntity", new { id, on = true }, approve: true);

        Assert.True(result.IsError);
        Assert.Contains("homeAssistant.entities", result.Text);
        Assert.Null(prompt);
        Assert.Empty(_stubCalls);
    }

    [Fact]
    public async Task Obs_toggle_applies_nothing_when_the_state_changed_while_the_user_decided()
    {
        Record("obs.toggleStreaming");
        _obs.Streaming = false;
        var opened = new TaskCompletionSource<WingmanConfirmRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        WingmanConfirmGate? signalled = null;
        signalled = new WingmanConfirmGate(() =>
        {
            if (signalled!.Current is { } shown)
            {
                opened.TrySetResult(shown);
            }
        }, TimeSpan.FromSeconds(5));
        var tool = new NexusActionTool(_registry, _services, _store, new WingmanAuthoringGate(), signalled);
        var call = tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { action = "obs.toggleStreaming" }), CancellationToken.None);
        var prompt = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("start", prompt.Target);
        _obs.Streaming = true;
        Assert.True(signalled.Answer(prompt.Id, approve: true));

        var result = await call;

        Assert.True(result.IsError);
        Assert.Contains("state changed", result.Text);
        Assert.Empty(_stubCalls);
    }

    [Theory]
    [InlineData("obs.toggleStreaming", "obs.streaming", false, "start")]
    [InlineData("obs.toggleStreaming", "obs.streaming", true, "stop")]
    [InlineData("obs.toggleRecording", "obs.recording", false, "start")]
    [InlineData("obs.toggleRecording", "obs.recording", true, "stop")]
    public async Task Obs_toggles_ask_in_both_directions_and_say_whether_they_start_or_stop(string action, string code, bool running, string target)
    {
        Record(action);
        _obs.Streaming = running;
        _obs.Recording = running;

        var (approved, prompt) = await RunAnswering(action, null, approve: true);

        Assert.False(approved.IsError);
        Assert.Equal("wingman-action", prompt!.Kind);
        Assert.Equal(code, prompt.Action);
        Assert.Equal(target, prompt.Target);
        Assert.Single(_stubCalls);

        _stubCalls.Clear();
        var (declined, _) = await RunAnswering(action, null, approve: false);
        Assert.True(declined.IsError);
        Assert.Empty(_stubCalls);

        var quick = new WingmanConfirmGate(null, TimeSpan.FromMilliseconds(60));
        var timedOut = await new NexusActionTool(_registry, _services, _store, new WingmanAuthoringGate(), quick)
            .ExecuteAsync(JsonSerializer.SerializeToElement(new { action }), CancellationToken.None);
        Assert.Contains("did not answer in time", timedOut.Text);
        Assert.Empty(_stubCalls);
    }

    [Fact]
    public async Task Obs_toggle_with_obs_unreachable_is_refused_without_a_prompt()
    {
        Record("obs.toggleStreaming");
        _obs.Connected = false;

        var (result, prompt) = await RunAnswering("obs.toggleStreaming", null, approve: true);

        Assert.True(result.IsError);
        Assert.Contains("not reachable", result.Text);
        Assert.Null(prompt);
        Assert.Empty(_stubCalls);
    }

    [Fact]
    public void The_hub_marks_a_light_dimmable_and_a_fan_speed_capable_only_from_what_Home_assistant_reports()
    {
        static HaEntityDto Make(string json) => HomeAssistantHub.NormalizeEntity(JsonDocument.Parse(json).RootElement)!;

        Assert.False(Make("""{"entity_id":"light.a","state":"on","attributes":{"supported_color_modes":["onoff"]}}""").SupportsBrightness);
        Assert.False(Make("""{"entity_id":"light.a","state":"on","attributes":{}}""").SupportsBrightness);
        Assert.True(Make("""{"entity_id":"light.a","state":"on","attributes":{"supported_color_modes":["brightness"]}}""").SupportsBrightness);
        Assert.True(Make("""{"entity_id":"light.a","state":"on","attributes":{"supported_color_modes":["color_temp","xy"]}}""").SupportsBrightness);
        Assert.False(Make("""{"entity_id":"fan.a","state":"on","attributes":{"supported_features":0}}""").SupportsSpeed);
        Assert.False(Make("""{"entity_id":"fan.a","state":"on","attributes":{"supported_features":4}}""").SupportsSpeed);
        Assert.True(Make("""{"entity_id":"fan.a","state":"on","attributes":{"supported_features":1}}""").SupportsSpeed);
        Assert.True(Make("""{"entity_id":"fan.a","state":"on","attributes":{"percentage_step":33.3}}""").SupportsSpeed);
        Assert.False(Make("""{"entity_id":"switch.a","state":"on","attributes":{"supported_features":1}}""").SupportsSpeed);
        Assert.DoesNotContain("SupportsSpeed", JsonSerializer.Serialize(Make("""{"entity_id":"fan.a","state":"on","attributes":{"supported_features":1}}""")));
    }

    [Fact]
    public async Task Obs_scene_and_status_and_notify_do_not_prompt()
    {
        Record("obs.setScene");
        Record("obs.status");
        Record("notify.show");

        Assert.Null((await RunAnswering("obs.setScene", new { name = "Gaming" }, approve: true)).Prompt);
        Assert.Null((await RunAnswering("obs.status", null, approve: true)).Prompt);
        Assert.Null((await RunAnswering("notify.show", new { title = "x" }, approve: true)).Prompt);
    }

    [Fact]
    public void The_confirm_target_is_stripped_of_control_and_invisible_characters_and_capped()
    {
        var cleaned = WingmanActionCodes.SanitizeTarget("A\u202Eb\u200Bc\nd" + new string('x', 200) + "  ");

        Assert.DoesNotContain('\u202E', cleaned!);
        Assert.DoesNotContain('\u200B', cleaned!);
        Assert.DoesNotContain('\n', cleaned!);
        Assert.True(cleaned!.Length <= WingmanActionCodes.MaxTargetChars);
        Assert.Null(WingmanActionCodes.SanitizeTarget("\u200B \n"));
    }

    [Fact]
    public async Task Obs_and_notify_run_as_wingman_and_follow_their_allow_toggles()
    {
        foreach (var action in new[] { "obs.status", "obs.setScene", "obs.toggleRecording", "obs.toggleStreaming", "notify.show", "homeAssistant.entities" })
        {
            Record(action);
        }

        Assert.False((await Run("obs.status")).IsError);
        Assert.False((await Run("obs.setScene", new { name = "Gaming" })).IsError);
        Assert.False((await Run("notify.show", new { title = "Done", body = "Your render finished" })).IsError);
        Assert.Equal("wingman", _stubCalls.Last()["__appId"].GetString());

        _store.Update(s => s.AiIntegration.AllowDevices = false);
        Assert.Contains("Allow device settings", (await Run("obs.toggleStreaming")).Text);
        Assert.Contains("Allow device settings", (await Run("notify.show", new { title = "x" })).Text);
        Assert.False((await Run("obs.status")).IsError);
        _store.Update(s => s.AiIntegration.AllowTelemetry = false);
        Assert.Contains("Allow telemetry", (await Run("obs.status")).Text);
        Assert.Contains("Allow telemetry", (await Run("homeAssistant.entities")).Text);
    }

    [Fact]
    public async Task An_allowlisted_name_that_has_become_confirm_gated_is_still_refused()
    {
        _registry.Register("lighting.setColor", (_, _, _) => throw new InvalidOperationException("must not run"), AppActionTier.Phone, confirm: true);

        var result = await Run("lighting.setColor", new { hex = "#ffffff" });

        Assert.True(result.IsError);
        Assert.Contains("not available", result.Text);
    }

    [Fact]
    public void The_allowlist_names_no_power_launch_input_or_confirm_action_and_every_entry_is_a_real_confirm_free_action()
    {
        var all = new AppActionRegistry();
        foreach (var register in new Action<AppActionRegistry>[]
        {
            DisplayActions.RegisterAll, ScreentimeActions.RegisterAll, MediaActions.RegisterAll, CoolingActions.RegisterAll, LightingActions.RegisterAll,
            LightingEffectActions.RegisterAll, AudioActions.RegisterAll, ProfileActions.RegisterAll, FocusActions.RegisterAll, LightingDeviceActions.RegisterAll,
            FpsActions.RegisterAll, PanelPageActions.RegisterAll, HomeAssistantActions.RegisterAll, ObsActions.RegisterAll, AppInstallActions.RegisterAll,
            SystemSpecsActions.RegisterAll, DeviceListActions.RegisterAll, OpenUrlActions.RegisterAll, SystemControlActions.RegisterAll, NotifyActions.RegisterAll,
        })
        {
            register(all);
        }

        foreach (var action in NexusActionTool.AllowedActions)
        {
            Assert.True(all.TryGet(action, out _), $"{action} is not a registered action");
            Assert.False(all.RequiresConfirmation(action), $"{action} needs confirmation");
            Assert.DoesNotContain("power", action, StringComparison.OrdinalIgnoreCase);
            Assert.False(action.StartsWith("system.", StringComparison.Ordinal), action);
            Assert.False(action.StartsWith("app.", StringComparison.Ordinal), action);
        }
    }

    [Fact]
    public async Task The_caller_is_fixed_to_wingman_and_a_model_cannot_supply_double_underscore_keys()
    {
        await Run("media.transport", new Dictionary<string, object> { ["action"] = "pause", ["__appId"] = "evil.app", ["__seq"] = 5, ["source"] = "Music\" to quit" });

        var handed = Assert.Single(_stubCalls);
        Assert.Equal("wingman", handed["__appId"].GetString());
        Assert.False(handed.ContainsKey("__seq"));
        // A player name is never taken from the model.
        Assert.False(handed.ContainsKey("source"));
    }

    [Theory]
    [InlineData("quit")]
    [InlineData("")]
    public async Task Media_transport_takes_only_a_transport_verb(string verb)
    {
        var result = await Run("media.transport", new { action = verb });

        Assert.True(result.IsError);
        Assert.Empty(_stubCalls);
    }

    [Fact]
    public async Task Each_action_follows_its_own_ai_integration_toggle_live()
    {
        _store.Update(s => s.AiIntegration.AllowCooling = false);

        var cooling = await Run("cooling.releaseFan", new { channel = "f1" });
        var lighting = await Run("lighting.presets");
        Assert.True(!lighting.IsError, lighting.Text);

        Assert.True(cooling.IsError);
        Assert.Contains("Allow cooling control", cooling.Text);
        Assert.False(lighting.IsError);
    }

    [Fact]
    public void Reads_are_not_audited_as_changes_but_writes_and_refused_names_are()
    {
        static JsonElement A(string action) => JsonSerializer.SerializeToElement(new { action });

        Assert.False(_tool.IsAudited(A("lighting.devices")));
        Assert.False(_tool.IsAudited(A("cooling.presets")));
        Assert.True(_tool.IsAudited(A("cooling.setFanSpeed")));
        Assert.True(_tool.IsAudited(A("system.power")));
        Assert.True(_tool.IsAudited(null));
    }

    [Fact]
    public void The_tool_is_wingman_only_and_needs_the_running_jobs_token()
    {
        var gate = new WingmanAuthoringGate();
        var tool = new NexusActionTool(_registry, _services, _store, gate, _confirm);

        Assert.IsAssignableFrom<IWingmanOnlyTool>(tool);
        Assert.False(tool.AcceptsToken("anything"));
        var token = gate.Open();
        Assert.True(tool.AcceptsToken(token));
    }

    [Fact]
    public async Task A_result_never_carries_cover_art_a_data_url_or_a_large_base64_blob()
    {
        var result = await Run("media.nowPlaying");

        Assert.False(result.IsError);
        Assert.DoesNotContain("data:", result.Text);
        Assert.DoesNotContain("AAAA", result.Text);
        Assert.DoesNotContain("QQQQ", result.Text);
        Assert.DoesNotContain("ZZZZ", result.Text);
        Assert.True(result.Text.Length < 500, result.Text.Length.ToString());
        using var doc = JsonDocument.Parse(result.Text);
        Assert.Equal("Song", doc.RootElement.GetProperty("title").GetString());
        Assert.Equal("hello", doc.RootElement.GetProperty("keep").GetString());
        Assert.All(StringsIn(doc.RootElement), text => Assert.True(text.Length <= NexusActionTool.MaxStringChars));
    }

    private static IEnumerable<string> StringsIn(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => new[] { e.GetString()! },
        JsonValueKind.Object => e.EnumerateObject().SelectMany(p => StringsIn(p.Value)),
        JsonValueKind.Array => e.EnumerateArray().SelectMany(StringsIn),
        _ => Array.Empty<string>(),
    };
}
