using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Devices;
using Nexus.Service.Lifecycle;
using Nexus.Service.Models.Devices;
using Nexus.Service.Persistence;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppActions.AppActionTestSupport;

namespace Nexus.Service.Tests.Widgets.AppActions;

public sealed class LightingDeviceActionsTests
{
    private sealed class Devices : ILightingDeviceProvider
    {
        public List<LightingDevice> List { get; } = new()
        {
            new LightingDevice { Id = "openrgb-s-SERIAL-1234", Name = "Strip", Type = "strip", LedsOn = true, Brightness = 80, Controlled = true },
            new LightingDevice { Id = "openrgb-l-5", Name = "Vendor Fan", Type = "fan", LedsOn = false, Brightness = 40, Controlled = false },
        };
        public List<(string Id, bool On)> Power { get; } = new();
        public List<(string Id, int Brightness)> Brightness { get; } = new();
        public bool IsConnected => true;
        public GetLightingDevicesResponse GetAll() => new() { Devices = List.Select(d => new LightingDevice { Id = d.Id, Name = d.Name, Type = d.Type, LedsOn = d.LedsOn, Brightness = d.Brightness, Controlled = d.Controlled }).ToList() };
        public void SetDisabled(IReadOnlyList<string> ids) { }
        public void SetPower(string id, bool on) => Power.Add((id, on));
        public void SetBrightness(string id, int brightness) => Brightness.Add((id, brightness));
        public void SetHue(string id, float hue) { }
        public void SetSaturation(string id, float saturation) { }
        public void SetZoneLedCount(string id, int count) { }
        public void Identify(string id, int durationMs) { }
    }

    // Lighting reads as off until the features screen has been answered.
    private static InMemoryConfigStore NewStore()
    {
        var store = new InMemoryConfigStore();
        store.Update(s => s.FeaturesOnboardingCompleted = true);
        return store;
    }

    private readonly InMemoryConfigStore _store = NewStore();
    private readonly Devices _devices = new();
    private readonly AppActionRegistry _registry = new();

    private IServiceProvider Services(InMemoryConfigStore? store = null) => new ServiceCollection()
        .AddSingleton<ILightingDeviceProvider>(_devices)
        .AddSingleton<IConfigStore>(store ?? _store)
        .AddSingleton(new FeatureGates(store ?? _store))
        .AddSingleton(sp => new AppDeviceIds(sp.GetRequiredService<IConfigStore>()))
        .BuildServiceProvider();

    public LightingDeviceActionsTests()
    {
        LightingDeviceActions.RegisterAll(_registry);
    }

    private async Task<string> IdOf(IServiceProvider services, string name)
    {
        var list = await Call(_registry, services, "lighting.devices");
        return list!.Value.GetProperty("devices").EnumerateArray().First(d => d.GetProperty("name").GetString() == name).GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task List_gives_opaque_ids_never_the_hardware_id_or_serial()
    {
        var services = Services();

        var result = await Call(_registry, services, "lighting.devices");

        var text = result!.Value.GetRawText();
        Assert.DoesNotContain("SERIAL", text);
        Assert.DoesNotContain("openrgb", text);
        var strip = result.Value.GetProperty("devices").EnumerateArray().First(d => d.GetProperty("name").GetString() == "Strip");
        Assert.Matches("^[0-9a-f]{16}$", strip.GetProperty("id").GetString()!);
        Assert.True(strip.GetProperty("on").GetBoolean());
        Assert.Equal(80, strip.GetProperty("brightness").GetInt32());
        Assert.True(strip.GetProperty("controlled").GetBoolean());
    }

    [Fact]
    public async Task Ids_are_stable_across_calls_and_restarts_but_differ_between_installs()
    {
        var first = await IdOf(Services(), "Strip");

        Assert.Equal(first, await IdOf(Services(), "Strip"));
        // A restart rebuilds the service from the same saved settings.
        var reloaded = NewStore();
        reloaded.Update(s => s.AppDeviceIdKey = _store.Load().AppDeviceIdKey);
        Assert.Equal(first, await IdOf(Services(reloaded), "Strip"));
        Assert.NotEqual(first, await IdOf(Services(NewStore()), "Strip"));
        Assert.NotEqual(await IdOf(Services(), "Vendor Fan"), first);
    }

    [Fact]
    public async Task Power_and_brightness_reach_the_card_the_opaque_id_names()
    {
        var services = Services();
        var id = await IdOf(services, "Strip");

        var power = await Call(_registry, services, "lighting.setDevicePower", $"{{\"id\":\"{id}\",\"on\":false}}");
        var level = await Call(_registry, services, "lighting.setDeviceBrightness", $"{{\"id\":\"{id}\",\"brightness\":42.4}}");

        Assert.True(power!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal("off", power.Value.GetProperty("applied").GetString());
        Assert.True(level!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal("42", level.Value.GetProperty("applied").GetString());
        Assert.Equal(("openrgb-s-SERIAL-1234", false), Assert.Single(_devices.Power));
        Assert.Equal(("openrgb-s-SERIAL-1234", 42), Assert.Single(_devices.Brightness));
    }

    [Fact]
    public async Task A_hardware_id_is_not_accepted_in_place_of_the_opaque_one()
    {
        var services = Services();

        var result = await Call(_registry, services, "lighting.setDevicePower", "{\"id\":\"openrgb-s-SERIAL-1234\",\"on\":true}");

        Assert.Equal("unknown device", result!.Value.GetProperty("message").GetString());
        Assert.Empty(_devices.Power);
    }

    [Fact]
    public async Task A_card_the_user_took_out_of_nexus_control_is_refused()
    {
        var services = Services();
        var id = await IdOf(services, "Vendor Fan");

        var result = await Call(_registry, services, "lighting.setDeviceBrightness", $"{{\"id\":\"{id}\",\"brightness\":10}}");

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal("this device is not under Nexus control", result.Value.GetProperty("message").GetString());
        Assert.Empty(_devices.Brightness);
    }

    [Theory]
    [InlineData("lighting.setDevicePower", "{\"on\":true}", "missing id")]
    [InlineData("lighting.setDevicePower", "{\"id\":\"x\",\"on\":\"true\"}", "on must be true or false")]
    [InlineData("lighting.setDevicePower", "{\"id\":\"x\"}", "on must be true or false")]
    [InlineData("lighting.setDevicePower", "{\"id\":\"nope\",\"on\":true}", "unknown device")]
    [InlineData("lighting.setDeviceBrightness", "{\"id\":\"x\"}", "brightness must be a number from 0 to 100")]
    [InlineData("lighting.setDeviceBrightness", "{\"id\":\"x\",\"brightness\":\"50\"}", "brightness must be a number from 0 to 100")]
    [InlineData("lighting.setDeviceBrightness", "{\"id\":\"x\",\"brightness\":-1}", "brightness must be between 0 and 100")]
    [InlineData("lighting.setDeviceBrightness", "{\"id\":\"x\",\"brightness\":101}", "brightness must be between 0 and 100")]
    [InlineData("lighting.setDeviceBrightness", "{\"brightness\":50}", "missing id")]
    [InlineData("lighting.setDeviceBrightness", "{\"id\":\"nope\",\"brightness\":50}", "unknown device")]
    public async Task Writes_reject_bad_arguments_and_unknown_ids(string action, string args, string message)
    {
        var result = await Call(_registry, Services(), action, args);

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal(message, result.Value.GetProperty("message").GetString());
        Assert.Empty(_devices.Power);
        Assert.Empty(_devices.Brightness);
    }

    [Fact]
    public async Task Brightness_refuses_a_non_finite_number()
    {
        // JSON has no literal for NaN or infinity, so the nearest a caller gets is a number past a double.
        var result = await Call(_registry, Services(), "lighting.setDeviceBrightness", "{\"id\":\"x\",\"brightness\":1e999}");

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Empty(_devices.Brightness);
    }

    [Fact]
    public async Task With_lighting_turned_off_the_list_is_empty_and_writes_are_refused()
    {
        var services = Services();
        var id = await IdOf(services, "Strip");
        _store.Update(s => s.Features.Lighting = false);

        var list = await Call(_registry, services, "lighting.devices");
        var write = await Call(_registry, services, "lighting.setDevicePower", $"{{\"id\":\"{id}\",\"on\":true}}");

        Assert.Empty(list!.Value.GetProperty("devices").EnumerateArray());
        Assert.Equal("lighting disabled", write!.Value.GetProperty("message").GetString());
        Assert.Empty(_devices.Power);
    }
}
