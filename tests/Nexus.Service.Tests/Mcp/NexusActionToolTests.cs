using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Cooling;
using Nexus.Service.Devices;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Engine.Gpu;
using Nexus.Service.Mcp;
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
        _services = new ServiceCollection()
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
        _tool = new NexusActionTool(_registry, _services, _store, new WingmanAuthoringGate());
    }

    public void Dispose()
    {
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

    [Fact]
    public async Task Home_assistant_lights_switches_and_closing_reach_the_handler_and_a_non_string_command_does_not()
    {
        Record("homeAssistant.setEntity");

        Assert.False((await Run("homeAssistant.setEntity", new { id = "light.desk", on = true, brightnessPct = 40 })).IsError);
        Assert.False((await Run("homeAssistant.setEntity", new { id = "cover.blind", action = "close" })).IsError);
        Assert.True((await Run("homeAssistant.setEntity", new { id = "cover.blind", action = 7 })).IsError);

        Assert.Equal(2, _stubCalls.Count);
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
        var tool = new NexusActionTool(_registry, _services, _store, gate);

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
