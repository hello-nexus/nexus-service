using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Devices;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Engine.Effects;
using Nexus.Service.Lighting.Engine.Gpu;
using Nexus.Service.Media;
using Nexus.Service.Models.Devices;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppActions.AppActionTestSupport;

namespace Nexus.Service.Tests.Widgets.AppActions;

/// <summary>A device target on lighting.setEffect and lighting.setColor pins just those devices, as the Lighting page's per-device assignment does.</summary>
public sealed class LightingTargetedActionsTests : IDisposable
{
    private sealed class Devices : ILightingDeviceProvider
    {
        public List<LightingDevice> List { get; } = new()
        {
            new LightingDevice { Id = "keeb-1", Name = "Keyboard", Type = "keyboard", Controlled = true },
            new LightingDevice { Id = "openrgb-s-FAN", Name = "Fan", Type = "fan", Controlled = true },
            new LightingDevice { Id = "openrgb-l-5", Name = "Vendor Fan", Type = "fan", Controlled = false },
        };
        public bool IsConnected => true;
        public GetLightingDevicesResponse GetAll() => new() { Devices = List.Select(d => new LightingDevice { Id = d.Id, Name = d.Name, Type = d.Type, Controlled = d.Controlled }).ToList() };
        public void SetDisabled(IReadOnlyList<string> ids) { }
        public void SetPower(string id, bool on) { }
        public void SetBrightness(string id, int brightness) { }
        public void SetHue(string id, float hue) { }
        public void SetSaturation(string id, float saturation) { }
        public void SetZoneLedCount(string id, int count) { }
        public void Identify(string id, int durationMs) { }
    }

    private readonly string _tempDir;
    private readonly JsonConfigStore _store;
    private readonly LightingEngine _engine = new();
    private readonly GpuContext _gpu = new(160, 90);
    private readonly LightingProvider _provider;
    private readonly AppActionRegistry _registry = new();
    private readonly IServiceProvider _services;
    private readonly DevicePinTracker _pins;

    public LightingTargetedActionsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nexus-fx-target-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _store = new JsonConfigStore(Path.Combine(_tempDir, "settings.json"));
        _store.Update(s => s.FeaturesOnboardingCompleted = true);
        _provider = new LightingProvider(_store, _engine, new LightingOutputHub(), _gpu, new MediaLibrary(), new Nexus.Service.Platform.DefaultMonitorEnumerator());
        _pins = new DevicePinTracker(_store);
        LightingActions.RegisterAll(_registry);
        LightingEffectActions.RegisterAll(_registry);
        LightingDeviceActions.RegisterAll(_registry);
        _services = new ServiceCollection()
            .AddSingleton<ILightingProvider>(_provider)
            .AddSingleton<IConfigStore>(_store)
            .AddSingleton(new MultiplexHub())
            .AddSingleton(new FeatureGates(_store))
            .AddSingleton<ILightingDeviceProvider>(new Devices())
            .AddSingleton(_pins)
            .AddSingleton(sp => new AppDeviceIds(sp.GetRequiredService<IConfigStore>()))
            .BuildServiceProvider();
    }

    public void Dispose()
    {
        _provider.Dispose();
        _gpu.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static bool Ok(JsonElement? r) => r!.Value.GetProperty("ok").GetBoolean();

    private static string Message(JsonElement? r) => r!.Value.GetProperty("message").GetString()!;

    private async Task<string> IdOf(string name)
    {
        var list = await Call(_registry, _services, "lighting.devices");
        return list!.Value.GetProperty("devices").EnumerateArray().First(d => d.GetProperty("name").GetString() == name).GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task A_single_id_pins_a_static_color_on_that_device_only()
    {
        var keyboard = await IdOf("Keyboard");

        var result = await Call(_registry, _services, "lighting.setColor", $"{{\"hex\":\"#336699\",\"devices\":\"{keyboard}\"}}");

        Assert.True(Ok(result));
        Assert.Equal("#336699", result!.Value.GetProperty("applied").GetString());
        var pin = Assert.Single(_pins.Snapshot());
        Assert.Equal("keeb-1", pin.Key);
        Assert.Equal(DevicePinKinds.Static, pin.Value.Kind);
        Assert.Equal("#336699", pin.Value.Color);
        // Persisted through the same store write the page makes.
        Assert.True(_store.Load().Lighting.DevicePins.ContainsKey("keeb-1"));
    }

    [Fact]
    public async Task The_id_alias_names_one_device()
    {
        var keyboard = await IdOf("Keyboard");

        var result = await Call(_registry, _services, "lighting.setColor", $"{{\"hex\":\"#336699\",\"id\":\"{keyboard}\"}}");

        Assert.True(Ok(result));
        Assert.True(_pins.IsPinned("keeb-1"));
    }

    [Fact]
    public async Task Several_ids_are_all_pinned_and_a_repeated_id_counts_once()
    {
        var keyboard = await IdOf("Keyboard");
        var fan = await IdOf("Fan");

        var result = await Call(_registry, _services, "lighting.setColor", $"{{\"hex\":\"#ff0000\",\"devices\":[\"{keyboard}\",\"{fan}\",\"{keyboard}\"]}}");

        Assert.True(Ok(result));
        Assert.Equal(new[] { "keeb-1", "openrgb-s-FAN" }, _pins.Snapshot().Keys.OrderBy(k => k).ToArray());
        Assert.False(_pins.IsPinned("openrgb-l-5"));
    }

    [Fact]
    public async Task A_targeted_color_leaves_the_global_mode_and_every_other_device_alone()
    {
        await Call(_registry, _services, "lighting.setColor", "{\"hex\":\"#112233\"}");
        var before = _store.Load().Lighting;
        var effectBefore = _engine.CurrentEffect;
        var keyboard = await IdOf("Keyboard");

        await Call(_registry, _services, "lighting.setColor", $"{{\"hex\":\"#336699\",\"devices\":[\"{keyboard}\"]}}");

        var after = _store.Load().Lighting;
        Assert.Equal("#112233", after.Static.Color);
        Assert.Equal(before.Sync, after.Sync);
        Assert.Same(effectBefore, _engine.CurrentEffect);
        Assert.IsType<FlatColorEffect>(_engine.CurrentEffect);
        Assert.Equal(new[] { "keeb-1" }, after.DevicePins.Keys.ToArray());
    }

    [Fact]
    public async Task A_targeted_animate_effect_pins_the_effect_and_does_not_start_it_globally()
    {
        var keyboard = await IdOf("Keyboard");
        var syncBefore = _store.Load().Lighting.Sync;

        var result = await Call(_registry, _services, "lighting.setEffect", $"{{\"key\":\"Rainbow\",\"devices\":[\"{keyboard}\"]}}");

        Assert.True(Ok(result));
        Assert.Equal("rainbow", result!.Value.GetProperty("applied").GetString());
        var pin = _pins.Snapshot()["keeb-1"];
        Assert.Equal(DevicePinKinds.Animate, pin.Kind);
        Assert.Equal("rainbow", pin.Effect);
        Assert.Null(_engine.CurrentEffect);
        Assert.Equal(syncBefore, _store.Load().Lighting.Sync);
    }

    [Fact]
    public async Task A_targeted_static_pattern_pins_with_its_values()
    {
        var keyboard = await IdOf("Keyboard");

        var result = await Call(_registry, _services, "lighting.setEffect", $"{{\"key\":\"gradientlinear\",\"devices\":\"{keyboard}\",\"params\":{{\"saturation\":0.5}}}}");

        Assert.True(Ok(result), result!.Value.GetRawText());
        var pin = _pins.Snapshot()["keeb-1"];
        Assert.Equal(DevicePinKinds.Static, pin.Kind);
        Assert.Equal("gradientlinear", pin.Effect);
        Assert.Equal(0.5f, pin.Saturation);
    }

    [Fact]
    public async Task Params_on_a_targeted_animate_effect_are_refused_and_pin_nothing()
    {
        var keyboard = await IdOf("Keyboard");

        var result = await Call(_registry, _services, "lighting.setEffect", $"{{\"key\":\"rainbow\",\"devices\":\"{keyboard}\",\"params\":{{\"speed\":1}}}}");

        Assert.False(Ok(result));
        Assert.Equal("params are not supported for a device target on this effect", Message(result));
        Assert.Empty(_pins.Snapshot());
    }

    [Theory]
    [InlineData("\"nope\"", "unknown device")]
    [InlineData("[\"nope\"]", "unknown device")]
    [InlineData("[]", "devices must name at least one device")]
    [InlineData("\"\"", "devices must name at least one device")]
    [InlineData("[1]", "devices must be device ids")]
    [InlineData("5", "devices must be a device id or an array of device ids")]
    [InlineData("{}", "devices must be a device id or an array of device ids")]
    public async Task A_bad_target_is_refused_for_both_actions_and_changes_nothing(string devices, string message)
    {
        var color = await Call(_registry, _services, "lighting.setColor", $"{{\"hex\":\"#336699\",\"devices\":{devices}}}");
        var effect = await Call(_registry, _services, "lighting.setEffect", $"{{\"key\":\"rainbow\",\"devices\":{devices}}}");

        Assert.False(Ok(color));
        Assert.Equal(message, Message(color));
        Assert.False(Ok(effect));
        Assert.Equal(message, Message(effect));
        Assert.Empty(_pins.Snapshot());
        Assert.Null(_engine.CurrentEffect);
    }

    [Fact]
    public async Task One_unknown_id_among_valid_ones_applies_nothing()
    {
        var keyboard = await IdOf("Keyboard");

        var result = await Call(_registry, _services, "lighting.setColor", $"{{\"hex\":\"#336699\",\"devices\":[\"{keyboard}\",\"nope\"]}}");

        Assert.False(Ok(result));
        Assert.Equal("unknown device", Message(result));
        Assert.Empty(_pins.Snapshot());
    }

    [Fact]
    public async Task A_hardware_id_and_a_device_handed_to_vendor_software_are_refused()
    {
        var vendor = await IdOf("Vendor Fan");

        var raw = await Call(_registry, _services, "lighting.setColor", "{\"hex\":\"#336699\",\"devices\":[\"keeb-1\"]}");
        var uncontrolled = await Call(_registry, _services, "lighting.setColor", $"{{\"hex\":\"#336699\",\"devices\":[\"{vendor}\"]}}");

        Assert.Equal("unknown device", Message(raw));
        Assert.Equal("this device is not under Nexus control", Message(uncontrolled));
        Assert.Empty(_pins.Snapshot());
    }

    [Fact]
    public async Task Follow_global_returns_only_the_named_devices_to_the_global_mode()
    {
        var keyboard = await IdOf("Keyboard");
        var fan = await IdOf("Fan");
        await Call(_registry, _services, "lighting.setColor", $"{{\"hex\":\"#336699\",\"devices\":[\"{keyboard}\",\"{fan}\"]}}");

        var result = await Call(_registry, _services, "lighting.setEffect", $"{{\"followGlobal\":true,\"devices\":\"{keyboard}\"}}");

        Assert.True(Ok(result));
        Assert.Equal("global", result!.Value.GetProperty("applied").GetString());
        Assert.Equal(new[] { "openrgb-s-FAN" }, _pins.Snapshot().Keys.ToArray());
        Assert.Equal(new[] { "openrgb-s-FAN" }, _store.Load().Lighting.DevicePins.Keys.ToArray());
    }

    [Fact]
    public async Task Follow_global_without_devices_clears_nothing()
    {
        var keyboard = await IdOf("Keyboard");
        await Call(_registry, _services, "lighting.setColor", $"{{\"hex\":\"#336699\",\"devices\":\"{keyboard}\"}}");

        var result = await Call(_registry, _services, "lighting.setEffect", "{\"followGlobal\":true}");

        Assert.False(Ok(result));
        Assert.Equal("followGlobal needs devices", Message(result));
        Assert.True(_pins.IsPinned("keeb-1"));
    }

    [Fact]
    public async Task Without_a_target_set_effect_still_starts_globally_and_pins_nothing()
    {
        var result = await Call(_registry, _services, "lighting.setEffect", "{\"key\":\"rainbow\"}");

        Assert.True(Ok(result));
        Assert.Equal("rainbow", _engine.CurrentEffectName);
        Assert.Empty(_pins.Snapshot());
    }

    [Fact]
    public async Task A_targeted_color_pins_the_flat_fill_with_the_hue_and_saturation_of_the_color()
    {
        var keyboard = await IdOf("Keyboard");

        await Call(_registry, _services, "lighting.setColor", $"{{\"hex\":\"#00ff80\",\"devices\":\"{keyboard}\"}}");

        var pin = _pins.Snapshot()["keeb-1"];
        Assert.Equal("flat", pin.Effect);
        Assert.Equal(DevicePinKinds.Static, pin.Kind);
        Assert.Equal(150f / 360f, pin.Hue!.Value, 3);
        Assert.Equal(1f, pin.Saturation);
        Assert.Equal(1f, pin.Intensity);
        Assert.Equal(1f, pin.Contrast);
        Assert.Equal(0f, pin.Colorize);
        Assert.Equal(0, pin.Slot);
    }

    [Fact]
    public async Task A_targeted_static_effect_starts_from_the_saved_slot_look_with_the_caller_values_over_it()
    {
        _store.Update(s =>
        {
            s.Lighting.Static.States["gradientlinear"] = new AnimateEffectState { Hue = 0.25f, Saturation = 0.75f, Contrast = 1.5f, Intensity = 0.8f };
        });
        var keyboard = await IdOf("Keyboard");

        var result = await Call(_registry, _services, "lighting.setEffect", $"{{\"key\":\"gradientlinear\",\"devices\":\"{keyboard}\",\"params\":{{\"saturation\":0.5}}}}");

        Assert.True(Ok(result), result!.Value.GetRawText());
        var pin = _pins.Snapshot()["keeb-1"];
        Assert.Equal(0.25f, pin.Hue);
        Assert.Equal(0.5f, pin.Saturation);
        Assert.Equal(1.5f, pin.Contrast);
        Assert.Equal(0.8f, pin.Intensity);
        Assert.NotNull(pin.Params);
        Assert.NotNull(pin.Slot);
    }

    [Fact]
    public async Task Speed_is_refused_for_a_static_target_and_pins_nothing()
    {
        var keyboard = await IdOf("Keyboard");

        var result = await Call(_registry, _services, "lighting.setEffect", $"{{\"key\":\"gradientlinear\",\"devices\":\"{keyboard}\",\"params\":{{\"speed\":1}}}}");

        Assert.False(Ok(result));
        Assert.Equal("speed is not supported for a device target on a static effect", Message(result));
        Assert.Empty(_pins.Snapshot());
    }

    [Theory]
    [InlineData(",\"key\":\"rainbow\"")]
    [InlineData(",\"params\":{}")]
    public async Task Follow_global_refuses_a_key_or_params_and_clears_nothing(string extra)
    {
        var keyboard = await IdOf("Keyboard");
        await Call(_registry, _services, "lighting.setColor", $"{{\"hex\":\"#336699\",\"devices\":\"{keyboard}\"}}");

        var result = await Call(_registry, _services, "lighting.setEffect", $"{{\"followGlobal\":true,\"devices\":\"{keyboard}\"{extra}}}");

        Assert.False(Ok(result));
        Assert.Equal("followGlobal takes no key or params", Message(result));
        Assert.True(_pins.IsPinned("keeb-1"));
    }
}
