using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Activity;
using Nexus.Service.Auth;
using Nexus.Service.Cooling;
using Nexus.Service.Lifecycle;
using Nexus.Service.Mcp;
using Nexus.Service.Mcp.Settings;
using Nexus.Service.Mcp.Tools;
using Nexus.Service.Models.Activity;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Persistence;
using Nexus.Service.Tests.Integration;
using Nexus.Service.Widgets;
using Nexus.Service.Wingman;

namespace Nexus.Service.Tests.Wingman;

/// <summary>A host whose volume, startup, audio device and fan providers are fakes, so a settings write never touches the machine running the tests.</summary>
public sealed class NexusSettingsHostFactory : NexusAppFactory
{
    public FakeVolume Volume { get; } = new();
    public FakeStartup Startup { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IVolumeProvider>();
            services.AddSingleton<IVolumeProvider>(Volume);
            services.RemoveAll<IStartupProvider>();
            services.AddSingleton<IStartupProvider>(Startup);
            services.RemoveAll<IAudioDeviceProvider>();
            services.AddSingleton<IAudioDeviceProvider>(new FakeAudioDevices());
            services.RemoveAll<IFanControlProvider>();
            services.AddSingleton<IFanControlProvider>(new FakeFans());
            if (!Nexus.Service.Lifecycle.BuildFlavor.Wingman)
            {
                // A public build does not register these; the suite still runs them against the real host.
                services.AddSingleton<Nexus.Service.Wingman.WingmanAuthoringGate>();
                services.AddSingleton<Nexus.Service.Wingman.WingmanConfirmGate>();
                services.AddSingleton<IMcpTool, NexusActionTool>();
                services.AddSingleton<IMcpTool, ListNexusSettingsTool>();
                services.AddSingleton<IMcpTool, SetNexusSettingTool>();
            }
        });
    }
}

public sealed class FakeVolume : IVolumeProvider
{
    public double Output { get; set; } = 0.5;
    public double Mic { get; set; } = 0.5;
    public VolumeState GetState() => new() { Supported = true, Volume = Output };
    public void SetVolume(double volume) => Output = Math.Clamp(volume, 0, 1);
    public void SetMuted(bool muted) { }
    public VolumeState GetCaptureState() => new() { Supported = true, Volume = Mic };
    public void SetCaptureVolume(double volume) => Mic = Math.Clamp(volume, 0, 1);
    public void SetCaptureMuted(bool muted) { }
}

public sealed class FakeStartup : IStartupProvider
{
    public bool Enabled { get; set; }
    public bool IsEnabled() => Enabled;
    public bool SetEnabled(bool enabled, string path, string arguments)
    {
        Enabled = enabled;
        return true;
    }
}

public sealed class FakeAudioDevices : IAudioDeviceProvider
{
    public AudioDeviceList ListDevices() => new()
    {
        Outputs = { new AudioDevice { Id = "spk", Name = "Speakers", Direction = "output", IsDefault = true } },
        Inputs = { new AudioDevice { Id = "mic", Name = "Microphone", Direction = "input" } },
    };
    public bool SetDefaultOutput(string deviceId) => true;
    public bool SetDefaultInput(string deviceId) => true;
    public bool SetSpatial(string deviceId, string formatId) => false;
}

public sealed class FakeFans : IFanControlProvider
{
    public IReadOnlyList<FanChannel> GetFanChannels() => new List<FanChannel> { new() { Id = "f1", Name = "Fan 1" } };
    public IReadOnlyList<TemperatureSource> GetTemperatureSources() => new List<TemperatureSource>();
    public float? ReadTemperature(string sensorId) => null;
    public int SetFanSpeed(string channelId, int dutyPercent) => dutyPercent;
    public void DriveFanSpeed(string channelId, int dutyPercent) { }
    public void ReleaseFan(string channelId) { }
    public void ReleaseAll() { }
    public bool ReleaseRestoresHardwareControl(string channelId) => true;
    public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
        IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FanCalibration>>(new List<FanCalibration>());
}

/// <summary>list_nexus_settings and set_nexus_setting against the real host: each key round trips, is refused with its toggle off or a bad value, and no key reaches Wingman's own permissions or the module switches.</summary>
[Collection("SunShift")]
public sealed class NexusSettingsToolsTests : IClassFixture<NexusSettingsHostFactory>
{
    private readonly NexusSettingsHostFactory _host;
    private readonly ListNexusSettingsTool _list;
    private readonly SetNexusSettingTool _set;
    private readonly NexusActionTool _action;
    private readonly HttpClient _client;

    public NexusSettingsToolsTests(NexusSettingsHostFactory host)
    {
        _host = host;
        host.ResetSettings();
        host.Volume.Output = 0.5;
        host.Volume.Mic = 0.5;
        host.Startup.Enabled = false;
        host.Services.GetRequiredService<Nexus.Service.Lighting.ILightingProvider>().SetPaused(false);
        var tools = host.Services.GetServices<IMcpTool>().ToList();
        _list = tools.OfType<ListNexusSettingsTool>().Single();
        _set = tools.OfType<SetNexusSettingTool>().Single();
        _action = tools.OfType<NexusActionTool>().Single();
        _client = host.CreateClient();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", host.Services.GetRequiredService<TokenService>().Token);
    }

    private IConfigStore Store => _host.Services.GetRequiredService<IConfigStore>();

    private static JsonElement Args(object o) => JsonSerializer.SerializeToElement(o);

    private async Task<JsonElement> ReadAsync(string key)
    {
        var entry = NexusSettingsCatalog.All.Single(e => e.Key == key);
        var result = await _list.ExecuteAsync(Args(new { group = entry.Group }), CancellationToken.None);
        Assert.False(result.IsError, result.Text);
        using var doc = JsonDocument.Parse(result.Text);
        return doc.RootElement.GetProperty("settings").EnumerateArray().Single(s => s.GetProperty("key").GetString() == key).GetProperty("value").Clone();
    }

    private WingmanConfirmGate Gate => _host.Services.GetRequiredService<WingmanConfirmGate>();

    /// <summary>The prompts the last SetAsync raised, each answered with <see cref="Approve"/>.</summary>
    private readonly List<WingmanConfirmRequest> _prompts = new();
    private bool Approve = true;

    private static string FieldFor(string key) => !NexusSettingsCatalog.TryGet(key, out var entry) ? "on" : entry.Type switch
    {
        SettingType.Bool => "on",
        SettingType.Int => "number",
        _ => "option",
    };

    /// <summary>Sends the value in the typed field the key takes (on, number or option).</summary>
    private Task<McpToolExecutionResult> SetAsync(string key, object? value, string? target = null) =>
        SendAsync(key, new Dictionary<string, object?> { [FieldFor(key)] = value }, target);

    /// <summary>Sends exactly the given fields, so a test can pick the wrong field, two fields or none.</summary>
    private async Task<McpToolExecutionResult> SendAsync(string key, Dictionary<string, object?> fields, string? target = null)
    {
        _prompts.Clear();
        var body = new Dictionary<string, object?>(fields) { ["key"] = key };
        if (target is not null)
        {
            body["target"] = target;
        }
        var call = _set.ExecuteAsync(Args(body), CancellationToken.None);
        for (var i = 0; i < 200 && !call.IsCompleted; i++)
        {
            if (Gate.Current is { } prompt)
            {
                _prompts.Add(prompt);
                Assert.True(Gate.Answer(prompt.Id, Approve));
                break;
            }
            await Task.Delay(10);
        }
        return await call;
    }

    private void Toggle(McpCapability capability, bool on) => Store.Update(s =>
    {
        switch (capability)
        {
            case McpCapability.Devices: s.AiIntegration.AllowDevices = on; break;
            case McpCapability.Lighting: s.AiIntegration.AllowLighting = on; break;
            case McpCapability.Cooling: s.AiIntegration.AllowCooling = on; break;
            case McpCapability.History: s.AiIntegration.AllowHistory = on; break;
            default: throw new InvalidOperationException(capability.ToString());
        }
    });

    private static readonly Dictionary<string, object> IntValues = new()
    {
        ["sound.volume"] = 37,
        ["sound.micVolume"] = 61,
        ["lighting.idleDim.timeoutSeconds"] = 300,
        ["lighting.idleDim.level"] = 25,
        ["app.startupDelaySeconds"] = 20,
        ["app.historyRetentionDays"] = 365,
        ["overlay.scalePercent"] = 120,
        ["overlay.offsetX"] = 10,
        ["overlay.offsetY"] = 20,
    };

    private static readonly Dictionary<string, string> TextValues = new()
    {
        ["lighting.audioSource"] = "mic",
        ["app.accent"] = "#FF8800",
    };

    /// <summary>A valid value that differs from the current one, and what a read returns after it.</summary>
    private async Task<(object Value, object Expected)> ValidChangeAsync(SettingEntry entry)
    {
        var current = await ReadAsync(entry.Key);
        switch (entry.Type)
        {
            case SettingType.Bool:
                var flipped = !(current.ValueKind == JsonValueKind.True);
                return (flipped, flipped);
            case SettingType.Int:
                var number = IntValues[entry.Key];
                return (number, number);
            case SettingType.Choice:
                var choice = entry.Choices!.First(c => c != current.GetString());
                return (choice, choice);
            default:
                var text = TextValues[entry.Key];
                return (text, entry.Key == "app.accent" ? text.ToLowerInvariant() : text);
        }
    }

    private async Task PrepareAsync(SettingEntry entry)
    {
        if (entry.Key == "lighting.paused")
        {
            var started = await _action.ExecuteAsync(Args(new { action = "lighting.setColor", args = new { hex = "#336699" } }), CancellationToken.None);
            Assert.False(started.IsError, started.Text);
        }
    }

    private static bool Same(JsonElement element, object expected) => expected switch
    {
        bool b => element.ValueKind == (b ? JsonValueKind.True : JsonValueKind.False),
        int i => element.ValueKind == JsonValueKind.Number && element.GetInt32() == i,
        string s => element.ValueKind == JsonValueKind.String && element.GetString() == s,
        _ => false,
    };

    public static IEnumerable<object[]> ValueKeys() =>
        NexusSettingsCatalog.All.Where(e => !e.NeedsTarget).Select(e => new object[] { e.Key });

    public static IEnumerable<object[]> AllKeys() => NexusSettingsCatalog.All.Select(e => new object[] { e.Key });

    [Theory]
    [MemberData(nameof(ValueKeys))]
    public async Task Every_setting_round_trips_through_the_tool(string key)
    {
        var entry = NexusSettingsCatalog.All.Single(e => e.Key == key);
        await PrepareAsync(entry);
        var (value, expected) = await ValidChangeAsync(entry);

        var result = await SetAsync(key, value);

        Assert.False(result.IsError, result.Text);
        Assert.True(Same(await ReadAsync(key), expected), $"{key} read back {await ReadAsync(key)} after {value}");
        using var reply = JsonDocument.Parse(result.Text);
        Assert.Equal(key, reply.RootElement.GetProperty("key").GetString());
        Assert.True(Same(reply.RootElement.GetProperty("value"), expected));
    }

    [Theory]
    [MemberData(nameof(ValueKeys))]
    public async Task Every_setting_is_refused_when_its_allow_toggle_is_off_and_nothing_changes(string key)
    {
        var entry = NexusSettingsCatalog.All.Single(e => e.Key == key);
        await PrepareAsync(entry);
        var (value, _) = await ValidChangeAsync(entry);
        var before = (await ReadAsync(key)).GetRawText();
        Toggle(entry.Capability, false);

        var result = await SetAsync(key, value);

        Assert.True(result.IsError);
        Assert.Contains(entry.Capability.ToggleLabel(), result.Text);
        Toggle(entry.Capability, true);
        Assert.Equal(before, (await ReadAsync(key)).GetRawText());
    }

    [Theory]
    [MemberData(nameof(AllKeys))]
    public async Task Every_setting_refuses_a_value_of_the_wrong_type_or_range_and_nothing_changes(string key)
    {
        var entry = NexusSettingsCatalog.All.Single(e => e.Key == key);
        var before = (await ReadAsync(key)).GetRawText();
        object[] bad = entry.Type switch
        {
            SettingType.Bool => new object[] { 5, "yes", new { } },
            SettingType.Int => new object[] { entry.Max + 1, entry.Min - 1, 1.5, "10", true },
            SettingType.Choice => new object[] { "definitely-not-an-option", 3, true },
            _ => new object[] { 5, true, new string('x', 500) },
        };

        foreach (var value in bad)
        {
            var result = await SetAsync(key, value, entry.NeedsTarget ? "f1" : null);
            Assert.True(result.IsError, $"{key} accepted {value}");
        }
        Assert.Equal(before, (await ReadAsync(key)).GetRawText());
    }

    [Fact]
    public void The_catalog_is_unique_and_every_entry_carries_a_group_the_list_tool_offers()
    {
        var keys = NexusSettingsCatalog.All.Select(e => e.Key).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.All(NexusSettingsCatalog.All, e => Assert.Contains(e.Group, NexusSettingsCatalog.Groups));
        Assert.All(NexusSettingsCatalog.All.Where(e => e.Type == SettingType.Int), e => Assert.True(e.Min < e.Max));
    }

    [Theory]
    [InlineData("ai.allowLighting")]
    [InlineData("ai.allowDevices")]
    [InlineData("ai.token")]
    [InlineData("aiIntegration.enabled")]
    [InlineData("features.lighting")]
    [InlineData("features.cooling")]
    [InlineData("features.monitoring")]
    [InlineData("features.diagnostics")]
    [InlineData("power.shutdown")]
    [InlineData("service.restart")]
    [InlineData("profiles.delete")]
    [InlineData("")]
    public async Task A_key_outside_the_allowlist_is_refused(string key)
    {
        var before = SerializeGuarded();

        var result = await SetAsync(key, true);

        Assert.True(result.IsError);
        Assert.Equal(before, SerializeGuarded());
    }

    [Fact]
    public async Task No_settable_key_changes_wingmans_own_permissions_token_or_the_module_switches()
    {
        var before = SerializeGuarded();
        foreach (var entry in NexusSettingsCatalog.All.Where(e => !e.NeedsTarget))
        {
            await PrepareAsync(entry);
            var (value, _) = await ValidChangeAsync(entry);
            var result = await SetAsync(entry.Key, value);
            Assert.False(result.IsError, $"{entry.Key}: {result.Text}");
        }
        var fan = await SetAsync("cooling.fanName", "Intake", "f1");
        Assert.False(fan.IsError, fan.Text);

        Assert.Equal(before, SerializeGuarded());
    }

    private string SerializeGuarded()
    {
        var s = Store.Load();
        return Json(s.AiIntegration) + Json(s.Features);
    }

    [Fact]
    public async Task The_scoped_tools_only_answer_to_the_running_wingman_job()
    {
        Assert.IsAssignableFrom<IWingmanOnlyTool>(_list);
        Assert.IsAssignableFrom<IWingmanOnlyTool>(_set);
        Assert.False(_list.AcceptsToken(null));
        Assert.False(_set.AcceptsToken("not-the-job-token"));
        Assert.True(_set.ReadOnly == false && _list.ReadOnly);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task List_narrows_to_a_group_names_the_toggles_that_hid_entries_and_refuses_an_unknown_group()
    {
        Toggle(McpCapability.Lighting, false);

        var result = await _list.ExecuteAsync(Args(new { group = "lighting" }), CancellationToken.None);

        using var doc = JsonDocument.Parse(result.Text);
        Assert.Empty(doc.RootElement.GetProperty("settings").EnumerateArray());
        Assert.Equal("Allow lighting control", doc.RootElement.GetProperty("hiddenUntilAllowed")[0].GetString());
        Assert.True((await _list.ExecuteAsync(Args(new { group = "everything" }), CancellationToken.None)).IsError);
    }

    [Fact]
    public async Task Volume_levels_are_percent_of_the_default_endpoint()
    {
        await SetAsync("sound.volume", 80);
        await SetAsync("sound.micVolume", 20);

        Assert.Equal(0.8, _host.Volume.Output, 3);
        Assert.Equal(0.2, _host.Volume.Mic, 3);
    }

    private void StopLighting() => _host.Services.GetRequiredService<Nexus.Service.Lighting.ILightingProvider>().StopAll();

    [Fact]
    public async Task Pausing_with_no_effect_running_is_refused_with_a_plain_message()
    {
        StopLighting();
        var result = await SetAsync("lighting.paused", true);

        Assert.True(result.IsError);
        Assert.Contains("nothing to pause", result.Text);
    }

    [Fact]
    public async Task The_music_audio_source_takes_default_or_a_listed_device_and_refuses_anything_else()
    {
        Assert.False((await SetAsync("lighting.audioSource", "spk")).IsError);
        Assert.Equal("output", Store.Load().Lighting.AudioOutputDeviceDirection);
        Assert.False((await SetAsync("lighting.audioSource", "mic")).IsError);
        Assert.Equal("input", Store.Load().Lighting.AudioOutputDeviceDirection);
        Assert.Equal("Microphone", Store.Load().Lighting.AudioOutputDeviceName);
        Assert.True((await SetAsync("lighting.audioSource", "C:\\evil")).IsError);
        Assert.Equal("mic", Store.Load().Lighting.AudioOutputDeviceId);
        Assert.False((await SetAsync("lighting.audioSource", "default")).IsError);
        Assert.Equal("", Store.Load().Lighting.AudioOutputDeviceId);
    }

    [Fact]
    public async Task Idle_dim_timeout_below_the_floor_is_refused_and_zero_follows_the_os()
    {
        Assert.True((await SetAsync("lighting.idleDim.timeoutSeconds", 30)).IsError);
        Assert.False((await SetAsync("lighting.idleDim.timeoutSeconds", 0)).IsError);
        Assert.False((await SetAsync("lighting.idleDim.timeoutSeconds", 120)).IsError);
        Assert.Equal(120, Store.Load().Lighting.IdleDim.TimeoutSeconds);
    }

    [Fact]
    public async Task History_retention_can_be_raised_but_never_lowered_from_here()
    {
        Assert.False((await SetAsync("app.historyRetentionDays", 365)).IsError);

        var lowered = await SetAsync("app.historyRetentionDays", 30);

        Assert.True(lowered.IsError);
        Assert.Contains("deletes", lowered.Text);
        Assert.Equal(365, Store.Load().Monitoring.HistoryRetentionDays);
        Assert.True((await SetAsync("app.historyRetentionDays", 45)).IsError);
    }

    [Fact]
    public async Task The_accent_takes_system_or_a_hex_color_and_nothing_else()
    {
        Assert.False((await SetAsync("app.accent", "#336699")).IsError);
        Assert.Equal("custom", Store.Load().Theme.AccentSource);
        Assert.Equal("#336699", Store.Load().Theme.AccentColor);
        Assert.False((await SetAsync("app.accent", "system")).IsError);
        Assert.Equal("system", Store.Load().Theme.AccentSource);
        Assert.True((await SetAsync("app.accent", "red")).IsError);
        Assert.True((await SetAsync("app.accent", "url(javascript:1)")).IsError);
    }

    [Fact]
    public async Task A_language_is_matched_to_the_shipped_locales_case_insensitively()
    {
        Assert.False((await SetAsync("app.language", "pt-br")).IsError);
        Assert.Equal("pt-BR", Store.Load().Theme.Language);
        Assert.True((await SetAsync("app.language", "xx")).IsError);
    }

    [Fact]
    public async Task A_fan_is_renamed_by_channel_id_and_an_empty_name_clears_it()
    {
        Assert.False((await SetAsync("cooling.fanName", "Front intake", "f1")).IsError);
        Assert.Equal("Front intake", Store.Load().Cooling.FanNames["f1"]);

        Assert.False((await SetAsync("cooling.fanName", "", "f1")).IsError);
        Assert.False(Store.Load().Cooling.FanNames.ContainsKey("f1"));
    }

    [Theory]
    [InlineData("unknown-fan", "Name")]
    [InlineData("", "Name")]
    [InlineData("f1", "line\nbreak")]
    public async Task A_fan_rename_refuses_an_unknown_target_or_a_control_character(string target, string name)
    {
        var result = target.Length == 0 ? await SetAsync("cooling.fanName", name) : await SetAsync("cooling.fanName", name, target);

        Assert.True(result.IsError);
        Assert.Empty(Store.Load().Cooling.FanNames);
    }

    [Fact]
    public async Task A_target_is_refused_for_a_key_that_takes_none()
    {
        Assert.True((await SetAsync("sound.volume", 10, "f1")).IsError);
    }

    [Fact]
    public async Task Start_at_startup_goes_through_the_startup_provider()
    {
        Assert.False((await SetAsync("app.startAtStartup", true)).IsError);

        Assert.True(_host.Startup.Enabled);
    }

    // ── same stored state as the app's own route ──────────────────────────

    private async Task<string> StateAfterAsync(Func<Task> act, Func<NexusSettings, string> pick)
    {
        _host.ResetSettings();
        await act();
        Store.FlushNow();
        return pick(Store.Load());
    }

    private static string Json(object value) => JsonSerializer.Serialize(value, value.GetType());

    private async Task AssertSameAsRouteAsync(string route, string body, string key, object value, Func<NexusSettings, string> pick)
    {
        _host.ResetSettings();
        var baseline = pick(Store.Load());
        var viaRoute = await StateAfterAsync(async () =>
        {
            var res = await _client.PostAsync(route, new StringContent(body, Encoding.UTF8, "application/json"));
            Assert.True(res.IsSuccessStatusCode, route);
        }, pick);
        var viaTool = await StateAfterAsync(async () =>
        {
            var res = await SetAsync(key, value);
            Assert.False(res.IsError, res.Text);
        }, pick);

        Assert.NotEqual(baseline, viaRoute);
        Assert.Equal(viaRoute, viaTool);
    }

    [Fact]
    public Task Theme_mode_matches_the_preferences_route() => AssertSameAsRouteAsync(
        "/preferences", "{\"theme\":{\"themeMode\":\"dark\"}}", "app.themeMode", "dark",
        s => Json(s.Theme));

    [Fact]
    public Task Units_match_the_preferences_route() => AssertSameAsRouteAsync(
        "/preferences", "{\"units\":{\"monitoringTempUnit\":\"f\"}}", "app.tempUnit", "f",
        s => Json(s.Units));

    [Fact]
    public Task Update_channel_matches_the_preferences_route() => AssertSameAsRouteAsync(
        "/preferences", "{\"update\":{\"updateChannel\":\"beta\"}}", "app.updateChannel", "beta",
        s => Json(s.Update));

    [Fact]
    public Task Health_notifications_match_the_preferences_route() => AssertSameAsRouteAsync(
        "/preferences", "{\"diagnostics\":{\"notifications\":{\"highTemp\":false}}}", "health.highTemp", false,
        s => Json(s.Diagnostics));

    [Fact]
    public Task Idle_dim_matches_its_route() => AssertSameAsRouteAsync(
        "/lighting/idle-dim", "{\"enabled\":true,\"timeoutSeconds\":0,\"level\":10}", "lighting.idleDim.enabled", true,
        s => Json(s.Lighting));

    [Fact]
    public Task Sleep_blackout_matches_its_route() => AssertSameAsRouteAsync(
        "/lighting/sleep-blackout", "{\"enabled\":false}", "lighting.sleepBlackout", false,
        s => Json(s.Lighting));

    [Fact]
    public Task Lock_blackout_matches_its_route() => AssertSameAsRouteAsync(
        "/lighting/lock-blackout", "{\"enabled\":false}", "lighting.lockBlackout", false,
        s => Json(s.Lighting));

    [Fact]
    public Task Music_reactive_matches_its_route() => AssertSameAsRouteAsync(
        "/lighting/music-reactive", "{\"enabled\":false}", "lighting.musicReactive", false,
        s => Json(s.Lighting));

    [Fact]
    public Task Audio_source_matches_its_route() => AssertSameAsRouteAsync(
        "/lighting/audio-output", "{\"deviceId\":\"mic\",\"deviceName\":\"Microphone\",\"direction\":\"input\"}", "lighting.audioSource", "mic",
        s => Json(s.Lighting));

    [Fact]
    public async Task The_brightness_schedule_switch_saves_what_the_schedule_route_saves()
    {
        _host.ResetSettings();
        var points = string.Join(",", Store.Load().Lighting.BrightnessSchedule?.Points.Select(p => $"{{\"hour\":{p.Hour},\"brightness\":{p.Brightness}}}")
            ?? new BrightnessSchedule().Points.Select(p => $"{{\"hour\":{p.Hour},\"brightness\":{p.Brightness}}}"));
        await AssertSameAsRouteAsync(
            "/lighting/brightness-schedule", "{\"enabled\":true,\"points\":[" + points + "]}", "lighting.brightnessSchedule", true,
            s => Json(s.Lighting.BrightnessSchedule!));
    }

    [Fact]
    public Task Fps_tracking_matches_its_route() => AssertSameAsRouteAsync(
        "/api/fps/tracking", "{\"enabled\":false}", "tracking.fps", false,
        s => Json(s.Fps ?? new FpsSettings()));

    [Fact]
    public Task Game_reports_match_their_route() => AssertSameAsRouteAsync(
        "/api/fps/reports/enabled", "{\"enabled\":false}", "tracking.gameReports", false,
        s => Json(s.Fps ?? new FpsSettings()));

    [Fact]
    public Task Screen_time_matches_its_route() => AssertSameAsRouteAsync(
        "/api/screentime/tracking", "{\"enabled\":false}", "tracking.screenTime", false,
        s => Json(s.ScreenTime ?? new ScreenTimeSettings()));

    [Fact]
    public Task The_overlay_matches_its_route() => AssertSameAsRouteAsync(
        "/perf-overlay", "{\"corner\":\"bottom-right\"}", "overlay.corner", "bottom-right",
        s => Json(s.PerfOverlay));

    [Fact]
    public async Task A_fan_name_matches_the_route()
    {
        _host.ResetSettings();
        var viaRoute = await StateAfterAsync(async () =>
            Assert.True((await _client.PostAsync("/cooling/fan/f1/name", new StringContent("{\"name\":\"Intake\"}", Encoding.UTF8, "application/json"))).IsSuccessStatusCode),
            s => string.Join("|", s.Cooling.FanNames.Select(p => p.Key + "=" + p.Value)));
        var viaTool = await StateAfterAsync(async () => Assert.False((await SetAsync("cooling.fanName", "Intake", "f1")).IsError),
            s => string.Join("|", s.Cooling.FanNames.Select(p => p.Key + "=" + p.Value)));

        Assert.Equal("f1=Intake", viaRoute);
        Assert.Equal(viaRoute, viaTool);
    }

    [Fact]
    public async Task Master_brightness_through_the_tool_matches_the_route_including_the_scales_switch()
    {
        var brightness = _host.Services.GetServices<IMcpTool>().OfType<SetBrightnessTool>().Single();
        static string Pick(NexusSettings s) => $"{s.Lighting.GlobalBrightness:0.###}|{s.MasterScalesDevices}";
        var viaRoute = await StateAfterAsync(async () =>
            Assert.True((await _client.PostAsync("/lighting/global-brightness", new StringContent("{\"value\":0.4,\"masterScalesDevices\":true}", Encoding.UTF8, "application/json"))).IsSuccessStatusCode),
            Pick);
        var viaTool = await StateAfterAsync(async () =>
            Assert.False((await brightness.ExecuteAsync(Args(new { percent = 40, masterScalesDevices = true }), CancellationToken.None)).IsError),
            Pick);

        Assert.Equal("0.4|True", viaRoute);
        Assert.Equal(viaRoute, viaTool);
    }

    // ── nexus_action against the real registry ────────────────────────────

    [Fact]
    public void Every_allowlisted_action_is_registered_and_not_confirm_gated()
    {
        var registry = _host.Services.GetRequiredService<AppActionRegistry>();

        foreach (var action in NexusActionTool.AllowedActions)
        {
            Assert.True(registry.TryGet(action, out _), action);
            Assert.False(registry.RequiresConfirmation(action), action);
        }
    }

    [Theory]
    [InlineData("health.notifications", "notifications")]
    [InlineData("health.highTemp", "highTemp")]
    [InlineData("health.cooling", "cooling")]
    [InlineData("health.storageHealth", "storageHealth")]
    [InlineData("health.memoryTest", "memoryTest")]
    [InlineData("health.systemDevices", "systemDevices")]
    [InlineData("health.gpuThrottle", "gpuThrottle")]
    public async Task Turning_a_health_alert_off_asks_and_turning_it_on_does_not(string key, string label)
    {
        await SetAsync(key, true);
        Assert.Empty(_prompts);

        var off = await SetAsync(key, false);
        Assert.False(off.IsError, off.Text);
        var prompt = Assert.Single(_prompts);
        Assert.Equal("wingman-action", prompt.Kind);
        Assert.Equal("health.alertsOff", prompt.Action);
        Assert.Equal(label, prompt.Target);
        Assert.False((await ReadAsync(key)).GetBoolean());

        await SetAsync(key, true);
        Assert.Empty(_prompts);
        Assert.True((await ReadAsync(key)).GetBoolean());

        Approve = false;
        var declined = await SetAsync(key, false);
        Assert.True(declined.IsError);
        Assert.Contains("declined", declined.Text);
        Assert.True((await ReadAsync(key)).GetBoolean());
    }

    [Fact]
    public void The_schema_has_three_typed_fields_and_only_key_is_required()
    {
        using var schema = JsonDocument.Parse(_set.InputSchemaJson);
        var props = schema.RootElement.GetProperty("properties");
        Assert.Equal("boolean", props.GetProperty("on").GetProperty("type").GetString());
        Assert.Equal("integer", props.GetProperty("number").GetProperty("type").GetString());
        Assert.Equal("string", props.GetProperty("option").GetProperty("type").GetString());
        Assert.False(props.TryGetProperty("value", out _));
        Assert.Equal(new[] { "key" }, schema.RootElement.GetProperty("required").EnumerateArray().Select(r => r.GetString()).ToArray());
    }

    [Fact]
    public async Task The_list_says_which_field_each_type_takes()
    {
        var result = await _list.ExecuteAsync(Args(new { group = "sound" }), CancellationToken.None);
        using var doc = JsonDocument.Parse(result.Text);
        var sendAs = doc.RootElement.GetProperty("sendAs");
        Assert.Equal("on", sendAs.GetProperty("bool").GetString());
        Assert.Equal("number", sendAs.GetProperty("int").GetString());
        Assert.Equal("option", sendAs.GetProperty("choice").GetString());
        Assert.Equal("option", sendAs.GetProperty("text").GetString());
    }

    public static IEnumerable<object[]> WrongShapes() => new[]
    {
        new object[] { "app.startAtStartup", "{\"number\":0}", "send it as on: true or false" },
        new object[] { "app.startAtStartup", "{\"option\":\"false\"}", "send it as on: true or false" },
        new object[] { "app.startAtStartup", "{\"value\":false}", "send it as on: true or false" },
        new object[] { "app.startAtStartup", "{\"on\":false,\"number\":1}", "Send only 'on'" },
        new object[] { "app.startAtStartup", "{}", "send it as on: true or false" },
        new object[] { "health.cooling", "{\"option\":\"off\"}", "send it as on: true or false" },
        new object[] { "health.cooling", "{\"on\":null}", "send it as on: true or false" },
        new object[] { "app.updateMode", "{\"on\":true}", "send it as option" },
        new object[] { "app.updateChannel", "{\"value\":\"beta\"}", "send it as option" },
        new object[] { "app.updateMode", "{\"option\":\"always\",\"on\":true}", "Send only 'option'" },
        new object[] { "app.startAtStartup", "{\"on\":false,\"value\":null}", "Send only 'on'" },
        new object[] { "app.startAtStartup", "{\"on\":false,\"option\":null}", "Send only 'on'" },
        new object[] { "sound.volume", "{\"on\":true}", "send it as number" },
        new object[] { "sound.volume", "{\"value\":10}", "send it as number" },
    };

    [Fact]
    public async Task An_unknown_key_is_echoed_capped_and_without_control_characters()
    {
        var result = await SetAsync("bad\nkey\u202E" + new string('k', 80), true);

        Assert.True(result.IsError);
        Assert.DoesNotContain('\n', result.Text);
        Assert.DoesNotContain('\u202E', result.Text);
        Assert.DoesNotContain(new string('k', 60), result.Text);
    }

    [Fact]
    public async Task A_refusal_echoes_a_received_value_capped_and_without_control_characters()
    {
        var longNumber = JsonDocument.Parse(new string('9', 60)).RootElement.Clone();
        var number = await SetAsync("app.startAtStartup", longNumber);
        Assert.True(number.IsError);
        Assert.DoesNotContain(new string('9', 40), number.Text);

        var text = await SetAsync("app.startAtStartup", "fa\nl\u202Ese\"" + new string('x', 80));
        Assert.True(text.IsError);
        Assert.DoesNotContain('\n', text.Text);
        Assert.DoesNotContain('\u202E', text.Text);
        Assert.DoesNotContain(new string('x', 40), text.Text);
    }

    [Theory]
    [MemberData(nameof(WrongShapes))]
    public async Task A_wrong_field_two_fields_or_none_is_refused_naming_the_field_with_no_prompt_and_no_change(string key, string json, string expected)
    {
        var before = (await ReadAsync(key)).GetRawText();
        Approve = true;
        var fields = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!
            .ToDictionary(p => p.Key, p => (object?)p.Value);

        var result = await SendAsync(key, fields);

        Assert.True(result.IsError);
        Assert.Contains(expected, result.Text);
        Assert.Empty(_prompts);
        Assert.Equal(before, (await ReadAsync(key)).GetRawText());
    }

    [Theory]
    [InlineData("app.startAtStartup", "false", "the text \"false\"")]
    [InlineData("app.startAtStartup", " TRUE ", "the text \"TRUE\"")]
    [InlineData("health.highTemp", "true", "the text \"true\"")]
    [InlineData("sound.volume", "10", "the text \"10\"")]
    public async Task Text_for_a_boolean_or_number_setting_is_refused_naming_both_kinds_and_changes_nothing(string key, string text, string received)
    {
        var entry = NexusSettingsCatalog.All.Single(e => e.Key == key);
        var before = (await ReadAsync(key)).GetRawText();

        var result = await SetAsync(key, text);

        Assert.True(result.IsError);
        Assert.Contains(entry.Type == SettingType.Bool ? "takes a JSON boolean (true or false)" : "takes a JSON number", result.Text);
        Assert.Contains(received, result.Text);
        Assert.Empty(_prompts);
        Assert.Equal(before, (await ReadAsync(key)).GetRawText());
    }

    [Theory]
    [InlineData("app.startAtStartup", 0)]
    [InlineData("health.cooling", 1)]
    public async Task A_number_for_a_boolean_setting_is_refused_and_changes_nothing(string key, int number)
    {
        var before = (await ReadAsync(key)).GetRawText();

        var result = await SetAsync(key, number);

        Assert.True(result.IsError);
        Assert.Contains("takes a JSON boolean (true or false)", result.Text);
        Assert.Contains($"the number {number}", result.Text);
        Assert.Empty(_prompts);
        Assert.Equal(before, (await ReadAsync(key)).GetRawText());
    }

    public static IEnumerable<object[]> ConfirmGatedKeys() =>
        NexusSettingsCatalog.All.Where(e => e.Confirm is not null).Select(e => new object[] { e.Key });

    [Theory]
    [MemberData(nameof(ConfirmGatedKeys))]
    public async Task A_confirm_gated_setting_is_never_applied_unasked_whatever_the_value_kind(string key)
    {
        var entry = NexusSettingsCatalog.All.Single(e => e.Key == key);
        if (entry.Type == SettingType.Bool)
        {
            await SetAsync(key, true);
        }
        var before = (await ReadAsync(key)).GetRawText();
        Approve = true;

        foreach (var wrong in new object?[] { "false", "off", " FALSE ", "0", 0, null, new object[] { false }, new { } })
        {
            var result = await SetAsync(key, wrong);
            Assert.True(result.IsError, $"{key} accepted {wrong}");
            Assert.Empty(_prompts);
            Assert.Equal(before, (await ReadAsync(key)).GetRawText());
        }

        // The right kind in the wrong field, alone or beside the right one.
        var right = FieldFor(key);
        foreach (var field in new[] { "on", "number", "option", "value" }.Where(f => f != right))
        {
            foreach (var disabling in new object?[] { false, 0, "off" })
            {
                var alone = await SendAsync(key, new Dictionary<string, object?> { [field] = disabling });
                Assert.True(alone.IsError, $"{key} accepted {field}={disabling}");
                Assert.Empty(_prompts);
                var both = await SendAsync(key, new Dictionary<string, object?> { [field] = disabling, [right] = entry.Type == SettingType.Bool ? false : entry.Choices!.First() });
                Assert.True(both.IsError, $"{key} accepted {field}={disabling} with {right}");
                Assert.Empty(_prompts);
                Assert.Equal(before, (await ReadAsync(key)).GetRawText());
            }
        }
    }

    [Fact]
    public async Task Start_at_startup_off_asks_and_a_decline_or_timeout_leaves_it_on()
    {
        await SetAsync("app.startAtStartup", true);
        Assert.Empty(_prompts);
        Assert.True((await ReadAsync("app.startAtStartup")).GetBoolean());

        Approve = false;
        var declined = await SetAsync("app.startAtStartup", false);
        Assert.True(declined.IsError);
        Assert.Equal("startup.off", Assert.Single(_prompts).Action);
        Assert.True((await ReadAsync("app.startAtStartup")).GetBoolean());

        Approve = true;
        Assert.False((await SetAsync("app.startAtStartup", false)).IsError);
        Assert.False((await ReadAsync("app.startAtStartup")).GetBoolean());
    }

    [Fact]
    public async Task A_confirm_that_times_out_applies_nothing_and_says_so()
    {
        await SetAsync("app.startAtStartup", true);
        var quick = new WingmanConfirmGate(null, TimeSpan.FromMilliseconds(60));
        var tool = new SetNexusSettingTool(_host.Services, Store, new WingmanAuthoringGate(), quick);

        var result = await tool.ExecuteAsync(Args(new { key = "app.startAtStartup", on = false }), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("did not answer in time", result.Text);
        Assert.True((await ReadAsync("app.startAtStartup")).GetBoolean());
    }

    [Theory]
    [InlineData("app.updateMode", "download")]
    [InlineData("app.updateChannel", "beta")]
    public async Task Changing_the_update_mode_or_channel_asks_with_the_new_value_and_the_same_value_does_not(string key, string value)
    {
        var current = (await ReadAsync(key)).GetString()!;

        await SetAsync(key, current);
        Assert.Empty(_prompts);

        var target = value == current ? NexusSettingsCatalog.All.Single(e => e.Key == key).Choices!.First(c => c != current) : value;
        Approve = false;
        var declined = await SetAsync(key, target);
        Assert.True(declined.IsError);
        var prompt = Assert.Single(_prompts);
        Assert.Equal("updates.change", prompt.Action);
        Assert.Equal(target, prompt.Target);
        Assert.Equal(current, (await ReadAsync(key)).GetString());

        Approve = true;
        Assert.False((await SetAsync(key, target)).IsError);
        Assert.Equal(target, (await ReadAsync(key)).GetString());
    }

    [Fact]
    public async Task Unprompted_settings_never_open_a_prompt()
    {
        foreach (var key in new[] { "sound.volume", "lighting.musicReactive", "tracking.fps", "app.themeMode", "overlay.mode" })
        {
            var entry = NexusSettingsCatalog.All.Single(e => e.Key == key);
            await PrepareAsync(entry);
            var (value, _) = await ValidChangeAsync(entry);
            Assert.False((await SetAsync(key, value)).IsError);
            Assert.Empty(_prompts);
        }
    }

    [Fact]
    public async Task The_accent_system_value_is_case_insensitive()
    {
        Assert.False((await SetAsync("app.accent", "#112233")).IsError);
        Assert.False((await SetAsync("app.accent", "SyStEm")).IsError);
        Assert.Equal("system", (await ReadAsync("app.accent")).GetString());
    }

    [Fact]
    public async Task A_fan_name_with_an_invisible_format_character_is_refused()
    {
        var result = await SetAsync("cooling.fanName", "Fan\u202E1", "f1");

        Assert.True(result.IsError);
        Assert.DoesNotContain("f1", Store.Load().Cooling.FanNames.Keys);
    }

    [Fact]
    public async Task Idle_dim_fields_merge_inside_the_store_update_so_a_second_field_keeps_the_first()
    {
        Assert.False((await SetAsync("lighting.idleDim.level", 33)).IsError);
        Assert.False((await SetAsync("lighting.idleDim.timeoutSeconds", 300)).IsError);
        Assert.False((await SetAsync("lighting.idleDim.enabled", true)).IsError);

        var dim = Store.Load().Lighting.IdleDim!;
        Assert.Equal(33, dim.Level);
        Assert.Equal(300, dim.TimeoutSeconds);
        Assert.True(dim.Enabled);
    }

    [Fact]
    public void Nothing_that_asks_the_user_can_be_rerun_from_the_actions_panel_without_a_fresh_confirm()
    {
        foreach (var tool in new[] { "set_nexus_setting", "nexus_action", "set_thermal_guard" })
        {
            Assert.DoesNotContain(tool, WingmanService.RerunnableTools);
        }
    }
}
