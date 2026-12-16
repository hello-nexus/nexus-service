using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using Nexus.Service.Mcp;
using Nexus.Service.Mcp.DeviceSettings;
using Nexus.Service.Mcp.Tools;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Models.Peripherals.Keeb;
using Nexus.Service.Peripherals.Keeb;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;
using Xunit;

namespace Nexus.Service.Tests.Mcp;

public sealed class DeviceSettingsToolsTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "nexus-mcp-devsettings-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private sealed class FakeAdapter : IDeviceSettingsAdapter
    {
        public string Family => "fake";
        public List<(string Device, string Field, string Value)> Applied { get; } = new();
        public string? Failure { get; set; }
        public bool DescribeThrows { get; set; }

        public bool Owns(string deviceId) => deviceId == "dev-1";

        public IReadOnlyList<McpDeviceSettingsDevice> Describe() => DescribeThrows ? throw new InvalidOperationException("helper down") : new[]
        {
            new McpDeviceSettingsDevice
            {
                Id = "dev-1",
                Name = "Fake Device",
                Family = Family,
                Fields =
                {
                    new McpDeviceSettingField(McpCapability.Lighting) { Name = "brightness", Type = "int", Value = "40", Min = 0, Max = 100 },
                    new McpDeviceSettingField(McpCapability.Lighting) { Name = "mode", Type = "enum", Value = "Wave", Options = new List<string> { "Static", "Wave" } },
                    new McpDeviceSettingField(McpCapability.Devices) { Name = "sleep", Type = "bool", Value = "false", },
                },
            },
        };

        public Task<string?> ApplyAsync(string deviceId, string field, string value, CancellationToken ct)
        {
            Applied.Add((deviceId, field, value));
            return Task.FromResult(Failure);
        }
    }

    private sealed class FakeKeeb : IKeebProvider
    {
        public bool Connected { get; set; } = true;
        public SetFirmwareLightingBody? Last { get; private set; }
        public KeyboardState GetState(int layer) => new() { IsConnected = Connected };
        public GetKeebSettingsResponse GetSettings() =>
            new() { AnimationMode = "Rainbow", Speed = "Slow", Direction = "RightToLeft", Brightness = 4 };
        public void SetFirmwareLighting(SetFirmwareLightingBody body) => Last = body;
        public string[] GetRotaryFunctions() => throw new NotSupportedException();
        public void SetRotary(SetRotaryWheelsBody body) => throw new NotSupportedException();
        public void SetGameMode(SetGameModeBody body) => throw new NotSupportedException();
        public KeebMacro GetMacro(int index) => throw new NotSupportedException();
        public SetMacroResponse SetMacro(int index, SetMacroBody body) => throw new NotSupportedException();
        public SetLayerKeyResponse SetLayerKey(int layer, SetLayerKeyBody body) => throw new NotSupportedException();
        public SetLayerKeyResponse ResetLayer(int layer) => throw new NotSupportedException();
        public void ApplyPersistedAssignments() { }
    }

    private static JsonElement Args(object o) => JsonSerializer.SerializeToElement(o);

    private TestableConfigStore NewStore() => new(Path.Combine(_tempDir, "settings.json"));

    private SetDeviceSettingTool NewSet(FakeAdapter a) => new(new[] { a }, new MultiplexHub(), NewStore());

    private ListDeviceSettingsTool NewList(params IDeviceSettingsAdapter[] a) => new(a, NewStore());

    [Fact]
    public async Task List_returns_devices_with_ranges_and_current_values()
    {
        var result = await NewList(new FakeAdapter()).ExecuteAsync(null, CancellationToken.None);

        Assert.False(result.IsError);
        using var doc = JsonDocument.Parse(result.Text);
        var field = doc.RootElement.GetProperty("devices")[0].GetProperty("fields")[0];
        Assert.Equal("brightness", field.GetProperty("name").GetString());
        Assert.Equal("40", field.GetProperty("value").GetString());
        Assert.Equal(100, field.GetProperty("max").GetInt32());
    }

    [Fact]
    public async Task List_family_filter_excludes_other_families()
    {
        var result = await NewList(new FakeAdapter())
            .ExecuteAsync(Args(new { family = "display" }), CancellationToken.None);

        using var doc = JsonDocument.Parse(result.Text);
        Assert.Equal(0, doc.RootElement.GetProperty("devices").GetArrayLength());
    }

    private const string ExternalSetSchema =
        "{\"type\":\"object\",\"properties\":{" +
        "\"device\":{\"type\":\"string\",\"description\":\"Device id from list_device_settings.\"}," +
        "\"field\":{\"type\":\"string\",\"description\":\"Field name from list_device_settings, e.g. brightness.\"}," +
        "\"value\":{\"type\":[\"number\",\"string\",\"boolean\"]}" +
        "},\"required\":[\"device\",\"field\",\"value\"],\"additionalProperties\":false}";

    [Fact]
    public void The_external_schema_and_description_are_pinned_and_wingman_gets_its_own_schema()
    {
        var tool = NewSet(new FakeAdapter());

        Assert.Equal(ExternalSetSchema, tool.InputSchemaJson);
        Assert.Contains("Value is a number, true/false, or one of the listed options.", tool.Description);
        // A tool without a Wingman shape advertises its own schema; this one advertises a different one.
        var list = NewList(new FakeAdapter());
        Assert.Equal(list.InputSchemaJson, Nexus.Service.Wingman.WingmanToolScope.SchemaFor(list));
        Assert.NotEqual(ExternalSetSchema, Nexus.Service.Wingman.WingmanToolScope.SchemaFor(tool));

        using var schema = JsonDocument.Parse(Nexus.Service.Wingman.WingmanToolScope.SchemaFor(tool));
        var props = schema.RootElement.GetProperty("properties");
        Assert.Equal("boolean", props.GetProperty("on").GetProperty("type").GetString());
        Assert.Equal("integer", props.GetProperty("number").GetProperty("type").GetString());
        Assert.Equal("string", props.GetProperty("option").GetProperty("type").GetString());
        Assert.False(props.TryGetProperty("value", out _));
        Assert.Equal(new[] { "device", "field" }, schema.RootElement.GetProperty("required").EnumerateArray().Select(r => r.GetString()).ToArray());
    }

    [Fact]
    public async Task The_registry_runs_the_value_shape_for_an_external_caller_and_the_typed_shape_for_wingman()
    {
        var adapter = new FakeAdapter();
        var tool = NewSet(adapter);
        var registry = new McpToolRegistry(new IMcpTool[] { tool }, NewStore(), new LoggingMcpAuditSink());

        var external = await registry.CallAsync(tool, Args(new { device = "dev-1", field = "brightness", value = 25 }), CancellationToken.None);
        var externalTyped = await registry.CallAsync(tool, Args(new { device = "dev-1", field = "brightness", number = 26 }), CancellationToken.None);
        var wingman = await registry.CallAsync(tool, Args(new { device = "dev-1", field = "brightness", number = 27 }), CancellationToken.None, wingman: true);
        var wingmanValue = await registry.CallAsync(tool, Args(new { device = "dev-1", field = "brightness", value = 28 }), CancellationToken.None, wingman: true);

        Assert.False(external.IsError, external.Text);
        Assert.True(externalTyped.IsError);
        Assert.False(wingman.IsError, wingman.Text);
        Assert.True(wingmanValue.IsError);
        Assert.Equal(new[] { "25", "27" }, adapter.Applied.Select(a => a.Value).ToArray());
    }

    [Theory]
    [InlineData("brightness", "{\"number\":25}", "25")]
    [InlineData("sleep", "{\"on\":true}", "true")]
    [InlineData("mode", "{\"option\":\"wave\"}", "Wave")]
    public async Task Wingman_shape_writes_the_matching_field(string field, string json, string written)
    {
        var adapter = new FakeAdapter();

        var result = await NewSet(adapter).ExecuteForWingmanAsync(Merge(field, json), CancellationToken.None);

        Assert.False(result.IsError, result.Text);
        Assert.Equal(("dev-1", field, written), Assert.Single(adapter.Applied));
    }

    private static JsonElement Merge(string field, string json)
    {
        var d = new Dictionary<string, JsonElement> { ["device"] = Args("dev-1"), ["field"] = Args(field) };
        foreach (var p in JsonDocument.Parse(json).RootElement.EnumerateObject())
        {
            d[p.Name] = p.Value.Clone();
        }
        return Args(d);
    }

    [Theory]
    [InlineData("brightness", "{\"value\":25}", "send it as number")]
    [InlineData("brightness", "{\"on\":true}", "send it as number")]
    [InlineData("brightness", "{\"number\":25,\"option\":\"x\"}", "Send only 'number'")]
    [InlineData("brightness", "{\"number\":null}", "send it as number")]
    [InlineData("brightness", "{}", "send it as number")]
    [InlineData("brightness", "{\"number\":\"25\"}", "brightness takes a JSON number, not the text \"25\"")]
    [InlineData("sleep", "{\"on\":\"false\"}", "sleep takes a JSON boolean (true or false), not the text \"false\"")]
    [InlineData("sleep", "{\"number\":0}", "send it as on: true or false")]
    [InlineData("sleep", "{\"on\":0}", "sleep takes a JSON boolean (true or false), not the number 0")]
    [InlineData("mode", "{\"option\":5}", "mode takes an option string, not the number 5")]
    [InlineData("mode", "{\"on\":true}", "send it as option")]
    public async Task Wingman_shape_refuses_a_wrong_field_kind_null_or_old_value_with_no_write(string field, string json, string message)
    {
        var adapter = new FakeAdapter();

        var result = await NewSet(adapter).ExecuteForWingmanAsync(Merge(field, json), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains(message, result.Text);
        Assert.Empty(adapter.Applied);
    }

    [Theory]
    [InlineData("brightness", "{\"value\":25}", false, "25")]
    [InlineData("sleep", "{\"value\":true}", false, "true")]
    [InlineData("mode", "{\"value\":\"Wave\"}", false, "Wave")]
    [InlineData("brightness", "{\"value\":true}", true, "brightness is a number setting")]
    [InlineData("sleep", "{\"value\":1}", true, "sleep is an on/off setting")]
    [InlineData("brightness", "{\"value\":\"25\"}", true, "brightness is a number setting")]
    [InlineData("mode", "{\"value\":5}", true, "mode is a choice setting")]
    [InlineData("brightness", "{\"value\":null}", true, "brightness is a number setting")]
    [InlineData("brightness", "{\"value\":[25]}", true, "brightness is a number setting")]
    public async Task A_stored_action_with_the_legacy_value_is_translated_by_its_json_kind_on_rerun_only(string field, string json, bool refused, string expected)
    {
        var adapter = new FakeAdapter();
        var tool = NewSet(adapter);
        var stored = Merge(field, json);

        var rerun = await tool.ExecuteForWingmanAsync(Nexus.Service.Wingman.WingmanService.TranslateLegacyArgs("set_device_setting", stored), CancellationToken.None);
        var live = await tool.ExecuteForWingmanAsync(stored, CancellationToken.None);

        Assert.True(live.IsError);
        Assert.Equal(refused, rerun.IsError);
        if (refused)
        {
            Assert.Contains(expected, rerun.Text);
            Assert.Empty(adapter.Applied);
        }
        else
        {
            Assert.Equal(("dev-1", field, expected), Assert.Single(adapter.Applied));
        }
    }

    [Fact]
    public void Only_set_device_setting_args_that_hold_a_value_and_no_typed_field_are_translated()
    {
        var other = Args(new { percent = 40, value = 1 });
        Assert.Equal(other.GetRawText(), Nexus.Service.Wingman.WingmanService.TranslateLegacyArgs("set_brightness", other)!.Value.GetRawText());
        var typed = Merge("brightness", "{\"number\":25,\"value\":30}");
        Assert.Equal(typed.GetRawText(), Nexus.Service.Wingman.WingmanService.TranslateLegacyArgs("set_device_setting", typed)!.Value.GetRawText());
        Assert.Null(Nexus.Service.Wingman.WingmanService.TranslateLegacyArgs("set_device_setting", null));
        Assert.DoesNotContain("set_nexus_setting", Nexus.Service.Wingman.WingmanService.RerunnableTools);
    }

    [Fact]
    public async Task Wingman_unknown_field_echo_is_capped_and_clean()
    {
        var result = await NewSet(new FakeAdapter()).ExecuteForWingmanAsync(
            Merge("bad\nfield\u202E" + new string('f', 80), "{\"number\":1}"), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.DoesNotContain('\n', result.Text);
        Assert.DoesNotContain('\u202E', result.Text);
        Assert.DoesNotContain(new string('f', 60), result.Text);
    }

    [Fact]
    public async Task Set_valid_int_reaches_the_adapter()
    {
        var adapter = new FakeAdapter();
        var result = await NewSet(adapter).ExecuteAsync(
            Args(new { device = "dev-1", field = "brightness", value = 25 }), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal(("dev-1", "brightness", "25"), Assert.Single(adapter.Applied));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    [InlineData(55.5)]
    public async Task Set_out_of_range_or_fractional_int_is_rejected_without_writing(double value)
    {
        var adapter = new FakeAdapter();
        var result = await NewSet(adapter).ExecuteAsync(
            Args(new { device = "dev-1", field = "brightness", value }), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Empty(adapter.Applied);
    }

    [Fact]
    public async Task Set_enum_is_case_insensitive_and_canonicalized()
    {
        var adapter = new FakeAdapter();
        var result = await NewSet(adapter).ExecuteAsync(
            Args(new { device = "dev-1", field = "mode", value = "static" }), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal("Static", Assert.Single(adapter.Applied).Value);
    }

    [Theory]
    [InlineData("mode", "disco")]
    [InlineData("mode", 3)]
    [InlineData("sleep", "yes")]
    [InlineData("nope", 1)]
    public async Task Set_bad_value_or_field_is_rejected(string field, object value)
    {
        var adapter = new FakeAdapter();
        var result = await NewSet(adapter).ExecuteAsync(
            Args(new { device = "dev-1", field, value }), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Empty(adapter.Applied);
    }

    [Fact]
    public async Task Set_unknown_device_points_at_list_device_settings()
    {
        var result = await NewSet(new FakeAdapter()).ExecuteAsync(
            Args(new { device = "missing", field = "brightness", value = 1 }), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("list_device_settings", result.Text);
    }

    [Fact]
    public async Task Set_adapter_failure_is_reported_as_error()
    {
        var adapter = new FakeAdapter { Failure = "device busy" };
        var result = await NewSet(adapter).ExecuteAsync(
            Args(new { device = "dev-1", field = "sleep", value = true }), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("device busy", result.Text);
    }

    [Fact]
    public async Task Set_missing_value_is_rejected()
    {
        var result = await NewSet(new FakeAdapter()).ExecuteAsync(
            Args(new { device = "dev-1", field = "brightness" }), CancellationToken.None);

        Assert.True(result.IsError);
    }

    [Fact]
    public async Task Both_tools_are_refused_when_lighting_consent_is_off()
    {
        var store = new TestableConfigStore(Path.Combine(_tempDir, "settings.json"));
        store.Update(s => s.AiIntegration.AllowLighting = false);
        var adapter = new FakeAdapter();
        var set = NewSet(adapter);
        var list = NewList(adapter);
        var registry = new McpToolRegistry(new IMcpTool[] { set, list }, store, new NullAudit());
        store.Update(s => s.AiIntegration.AllowDevices = false);

        var setResult = await registry.CallAsync(set, Args(new { device = "dev-1", field = "brightness", value = 5 }), CancellationToken.None);
        var listResult = await registry.CallAsync(list, null, CancellationToken.None);

        Assert.True(setResult.IsError);
        Assert.True(listResult.IsError);
        Assert.Empty(adapter.Applied);
        Assert.Equal(McpCapability.Lighting, set.Capability);
        Assert.Equal(McpCapability.Lighting, list.Capability);
    }

    private sealed class NullAudit : IMcpAuditSink
    {
        public void Record(McpAuditEntry entry) { }
    }

    [Fact]
    public async Task Devices_fields_need_the_devices_toggle_and_lighting_fields_need_the_lighting_toggle()
    {
        var store = NewStore();
        var adapter = new FakeAdapter();
        var set = new SetDeviceSettingTool(new[] { adapter }, new MultiplexHub(), store);
        var list = new ListDeviceSettingsTool(new[] { adapter }, store);
        var registry = new McpToolRegistry(new IMcpTool[] { set, list }, store, new NullAudit());

        // Devices off, lighting on: brightness works, sleep is refused and hidden.
        store.Update(s => s.AiIntegration.AllowDevices = false);
        var ok = await registry.CallAsync(set, Args(new { device = "dev-1", field = "brightness", value = 5 }), CancellationToken.None);
        var refused = await registry.CallAsync(set, Args(new { device = "dev-1", field = "sleep", value = true }), CancellationToken.None);
        var listed = await registry.CallAsync(list, null, CancellationToken.None);
        Assert.False(ok.IsError);
        Assert.True(refused.IsError);
        Assert.Contains("Allow device settings", refused.Text);
        Assert.DoesNotContain("\"sleep\"", listed.Text);

        // Lighting off, devices on: sleep works, brightness is refused and hidden.
        store.Update(s => { s.AiIntegration.AllowDevices = true; s.AiIntegration.AllowLighting = false; });
        var sleepOk = await registry.CallAsync(set, Args(new { device = "dev-1", field = "sleep", value = true }), CancellationToken.None);
        var brightnessRefused = await registry.CallAsync(set, Args(new { device = "dev-1", field = "brightness", value = 5 }), CancellationToken.None);
        var listed2 = await registry.CallAsync(list, null, CancellationToken.None);
        Assert.False(sleepOk.IsError);
        Assert.True(brightnessRefused.IsError);
        Assert.DoesNotContain("\"brightness\"", listed2.Text);
    }

    [Fact]
    public void AllowDevices_defaults_on_and_an_older_settings_file_without_it_loads_on()
    {
        Assert.True(new AiIntegrationSettings().AllowDevices);
        var old = JsonSerializer.Deserialize("{\"enabled\":true,\"allowLighting\":false}", Nexus.Service.Serialization.PersistenceJsonContext.Default.AiIntegrationSettings);
        Assert.NotNull(old);
        Assert.True(old!.AllowDevices);
        Assert.False(old.AllowLighting);
        Assert.True(McpCapability.Devices.IsAllowed(old));
    }

    [Fact]
    public void Keeb_brightness_description_says_it_is_the_one_shared_brightness()
    {
        var field = new KeebFirmwareLightingAdapter(new FakeKeeb()).Describe()[0].Fields.Single(f => f.Name == "brightness");

        Assert.Contains("one brightness", field.Description);
        Assert.Contains("lighting-device", field.Description);
    }

    private sealed class FakeLightingDevices : Nexus.Service.Devices.ILightingDeviceProvider
    {
        public bool IsConnected => true;
        public List<(string Id, string What, string Value)> Calls { get; } = new();
        public Nexus.Service.Models.Devices.GetLightingDevicesResponse GetAll() => new()
        {
            Devices =
            {
                new() { Id = "openrgb-s-1", Name = "Mouse", Controlled = true, Brightness = 70, LedsOn = true },
                new() { Id = "x", Name = "Not controlled", Controlled = false },
            },
        };
        public void SetDisabled(IReadOnlyList<string> ids) { }
        public void SetPower(string id, bool on) => Calls.Add((id, "power", on.ToString()));
        public void SetBrightness(string id, int brightness) => Calls.Add((id, "brightness", brightness.ToString()));
        public void SetHue(string id, float hue) { }
        public void SetSaturation(string id, float saturation) { }
        public void SetZoneLedCount(string id, int count) { }
        public void Identify(string id, int durationMs) { }
    }

    [Fact]
    public async Task Lighting_device_adapter_lists_controlled_cards_and_writes_brightness_and_power()
    {
        var devices = new FakeLightingDevices();
        var adapter = new LightingDeviceBrightnessAdapter(devices, Nexus.Service.Lifecycle.FeatureGates.AllEnabled, NewStore());

        var listed = Assert.Single(adapter.Describe());
        Assert.Equal("openrgb-s-1", listed.Id);
        Assert.Equal(McpCapability.Lighting, listed.Fields.Single(f => f.Name == "brightness").Capability);
        Assert.Equal(McpCapability.Lighting, listed.Fields.Single(f => f.Name == "power").Capability);

        var set = new SetDeviceSettingTool(new[] { adapter }, new MultiplexHub(), NewStore());
        Assert.False((await set.ExecuteAsync(Args(new { device = "openrgb-s-1", field = "brightness", value = 15 }), CancellationToken.None)).IsError);
        Assert.False((await set.ExecuteAsync(Args(new { device = "openrgb-s-1", field = "power", value = false }), CancellationToken.None)).IsError);
        Assert.Equal(new[] { ("openrgb-s-1", "brightness", "15"), ("openrgb-s-1", "power", "False") }, devices.Calls);
    }

    private sealed class FakeTryx : ITryxSettingsPort
    {
        public bool Connected { get; set; } = true;
        public int Brightness { get; set; } = 60;
        public bool ScreenEnabled { get; set; } = true;
        public int Rotation { get; set; } = 90;
        public bool SleepWhenLocked { get; set; }
        public bool Accept { get; set; } = true;
        public List<string> Calls { get; } = new();
        public bool SetBrightness(int value) { Calls.Add($"brightness={value}"); return Accept; }
        public bool SetEnabled(bool on) { Calls.Add($"screen={on}"); return Accept; }
        public bool SetRotation(int degrees) { Calls.Add($"rotation={degrees}"); return Accept; }
        public void SetSleepWhenLocked(bool on) { Calls.Add($"sleep={on}"); }
    }

    [Fact]
    public async Task Tryx_adapter_maps_each_field_to_its_panel_call_and_reports_a_refused_write()
    {
        var port = new FakeTryx();
        var adapter = new TryxPanoramaSettingsAdapter(port);
        var set = new SetDeviceSettingTool(new[] { adapter }, new MultiplexHub(), NewStore());

        await set.ExecuteAsync(Args(new { device = "tryx", field = "brightness", value = 30 }), CancellationToken.None);
        await set.ExecuteAsync(Args(new { device = "tryx", field = "rotation", value = "180" }), CancellationToken.None);
        await set.ExecuteAsync(Args(new { device = "tryx", field = "screen", value = false }), CancellationToken.None);
        await set.ExecuteAsync(Args(new { device = "tryx", field = "sleep_when_locked", value = true }), CancellationToken.None);
        Assert.Equal(new[] { "brightness=30", "rotation=180", "screen=False", "sleep=True" }, port.Calls);

        var badRotation = await set.ExecuteAsync(Args(new { device = "tryx", field = "rotation", value = "45" }), CancellationToken.None);
        Assert.True(badRotation.IsError);
        port.Accept = false;
        var refused = await set.ExecuteAsync(Args(new { device = "tryx", field = "brightness", value = 10 }), CancellationToken.None);
        Assert.True(refused.IsError);

        port.Connected = false;
        Assert.Empty(adapter.Describe());
    }

    private sealed class FakeQSeries : IQSeriesSettingsPort
    {
        public bool Connected => true;
        public string DeviceId => "qseries:TEST";
        public string ProductName => "HYTE Q60";
        public int ControlMode { get; set; } = 2;
        public bool TurboOn { get; set; }
        public byte? Mode { get; private set; }
        public bool SetControlMode(byte mode) { Mode = mode; return true; }
        public bool SetTurbo(bool on) { TurboOn = on; return true; }
    }

    [Fact]
    public async Task QSeries_adapter_shows_the_current_mode_and_maps_names_to_the_route_byte_values()
    {
        var port = new FakeQSeries();
        var adapter = new QSeriesCoolerSettingsAdapter(port);

        Assert.Equal("Motherboard", adapter.Describe()[0].Fields.Single(f => f.Name == "control_mode").Value);

        var set = new SetDeviceSettingTool(new[] { adapter }, new MultiplexHub(), NewStore());
        Assert.False((await set.ExecuteAsync(Args(new { device = "qseries:TEST", field = "control_mode", value = "firmware" }), CancellationToken.None)).IsError);
        Assert.Equal((byte)3, port.Mode);
        Assert.False((await set.ExecuteAsync(Args(new { device = "qseries:TEST", field = "turbo", value = true }), CancellationToken.None)).IsError);
        Assert.True(port.TurboOn);
    }

    [Fact]
    public async Task QSeries_pump_fields_also_need_cooling_consent()
    {
        var port = new FakeQSeries();
        var adapter = new QSeriesCoolerSettingsAdapter(port);
        var store = NewStore();
        store.Update(s => s.AiIntegration.AllowCooling = false);

        var set = new SetDeviceSettingTool(new[] { adapter }, new MultiplexHub(), store);
        var result = await set.ExecuteAsync(Args(new { device = "qseries:TEST", field = "turbo", value = true }), CancellationToken.None);
        Assert.True(result.IsError);
        Assert.Contains("Allow cooling control", result.Text);
        Assert.False(port.TurboOn);

        var list = await new ListDeviceSettingsTool(new[] { adapter }, store).ExecuteAsync(null, CancellationToken.None);
        Assert.DoesNotContain("turbo", list.Text);
    }

    private sealed class HungAdapter : IDeviceSettingsAdapter
    {
        private readonly ManualResetEventSlim _release = new(false);
        private int _calls;
        public string Family => "hung";
        public int Calls => Volatile.Read(ref _calls);
        public void Release() => _release.Set();
        public bool Owns(string deviceId) { Interlocked.Increment(ref _calls); _release.Wait(); return false; }
        public IReadOnlyList<McpDeviceSettingsDevice> Describe() { Interlocked.Increment(ref _calls); _release.Wait(); return Array.Empty<McpDeviceSettingsDevice>(); }
        public Task<string?> ApplyAsync(string deviceId, string field, string value, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    [Fact]
    public async Task A_timed_out_adapter_is_skipped_until_its_call_ends_and_set_says_it_could_not_check()
    {
        var hung = new HungAdapter();
        var previous = DeviceSettingsAdapterCalls.Budget;
        DeviceSettingsAdapterCalls.Budget = TimeSpan.FromMilliseconds(50);
        try
        {
            var list = NewList(hung);

            var first = await list.ExecuteAsync(null, CancellationToken.None);
            Assert.False(first.IsError);
            Assert.Contains("did not answer in time", first.Text);

            var second = await list.ExecuteAsync(null, CancellationToken.None);
            Assert.Contains("an earlier request is still running", second.Text);
            Assert.Equal(1, hung.Calls);

            var set = new SetDeviceSettingTool(new IDeviceSettingsAdapter[] { hung }, new MultiplexHub(), NewStore());
            var result = await set.ExecuteAsync(Args(new { device = "dev-1", field = "brightness", value = 5 }), CancellationToken.None);
            Assert.True(result.IsError);
            Assert.Contains("could not be checked", result.Text);
            Assert.Contains("list_device_settings", result.Text);
            Assert.DoesNotContain("No settable device", result.Text);
            Assert.Equal(1, hung.Calls);
        }
        finally
        {
            hung.Release();
            DeviceSettingsAdapterCalls.Budget = previous;
        }
    }

    [Fact]
    public async Task Unknown_field_error_names_only_fields_the_consent_allows()
    {
        var store = NewStore();
        store.Update(s => s.AiIntegration.AllowDevices = false);
        var set = new SetDeviceSettingTool(new IDeviceSettingsAdapter[] { new FakeAdapter() }, new MultiplexHub(), store);

        var result = await set.ExecuteAsync(Args(new { device = "dev-1", field = "nope", value = 1 }), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("brightness", result.Text);
        Assert.DoesNotContain("sleep", result.Text);
    }

    [Fact]
    public async Task A_failing_adapter_is_skipped_in_the_list_and_does_not_block_a_set_on_another_family()
    {
        var broken = new FakeAdapter { DescribeThrows = true };
        var healthy = new FakeKeeb();
        var keeb = new KeebFirmwareLightingAdapter(healthy);

        var list = await new ListDeviceSettingsTool(new IDeviceSettingsAdapter[] { broken, keeb }, NewStore()).ExecuteAsync(null, CancellationToken.None);
        Assert.False(list.IsError);
        using var doc = JsonDocument.Parse(list.Text);
        Assert.Equal("keeb", doc.RootElement.GetProperty("devices")[0].GetProperty("family").GetString());
        Assert.Contains("helper down", doc.RootElement.GetProperty("skipped")[0].GetString());

        var set = new SetDeviceSettingTool(new IDeviceSettingsAdapter[] { broken, keeb }, new MultiplexHub(), NewStore());
        var result = await set.ExecuteAsync(Args(new { device = "keeb", field = "brightness", value = 30 }), CancellationToken.None);
        Assert.False(result.IsError);
        Assert.Equal(30, healthy.Last!.Brightness);
    }

    private sealed class FakeCnvsProvider : Nexus.Service.Devices.IDeviceProvider
    {
        public bool Supported { get; set; } = true;
        public Nexus.Service.Models.Devices.SetCnvsSettingsBody? Written { get; private set; }
        public bool IsTypeConnected(string type) => false;
        public string GetFirmwareVersion(string type) => "";
        public bool CheckForUpdate(string id) => throw new NotSupportedException();
        public (bool ok, string message) Update(string id) => throw new NotSupportedException();
        public (bool ok, string message) UpdateProgress(string id) => throw new NotSupportedException();
        public IReadOnlyList<Nexus.Service.Models.Devices.MoboChannel> GetMotherboardLeds() => throw new NotSupportedException();
        public IReadOnlyList<Nexus.Service.Models.Devices.MoboChannel> SetMotherboardLeds(IReadOnlyList<Nexus.Service.Models.Devices.SetChannel> channels) => throw new NotSupportedException();
        public bool CheckFirmwareFunction(Nexus.Service.Models.Devices.CheckFirmwareFunctionBody body) => throw new NotSupportedException();
        public Nexus.Service.Models.Devices.GetCnvsSettingsResponse GetCnvs() =>
            new() { PlayAnimation = true, PlayWhenPCOff = false, SettingsSupported = Supported };
        public Nexus.Service.Models.Devices.GetCnvsSettingsResponse SetCnvs(Nexus.Service.Models.Devices.SetCnvsSettingsBody body)
        {
            Written = body;
            return new() { PlayAnimation = body.PlayAnimation, PlayWhenPCOff = body.PlayWhenPCOff };
        }
    }

    [Fact]
    public async Task Cnvs_adapter_needs_a_connected_supported_device_and_carries_the_untouched_toggle()
    {
        var provider = new FakeCnvsProvider();
        var connected = true;
        var adapter = new CnvsSettingsAdapter(provider, () => connected);

        var set = new SetDeviceSettingTool(new[] { adapter }, new MultiplexHub(), NewStore());
        await set.ExecuteAsync(Args(new { device = "cnvs", field = "play_when_pc_off", value = true }), CancellationToken.None);
        Assert.True(provider.Written!.PlayAnimation);
        Assert.True(provider.Written.PlayWhenPCOff);

        // The provider's PlayAnimation is the firmware's suppress flag: true means the connection animation is OFF.
        var listed = adapter.Describe()[0].Fields.Single(f => f.Name == "disable_connection_animation");
        Assert.Equal("true", listed.Value);
        await set.ExecuteAsync(Args(new { device = "cnvs", field = "disable_connection_animation", value = false }), CancellationToken.None);
        Assert.False(provider.Written.PlayAnimation);
        Assert.False(provider.Written.PlayWhenPCOff);

        provider.Supported = false;
        Assert.Empty(adapter.Describe());
        provider.Supported = true;
        connected = false;
        Assert.Empty(adapter.Describe());
    }

    [Fact]
    public void Logitech_speaker_adapter_lists_nothing_where_the_service_is_absent()
    {
        Assert.Empty(new LogitechSpeakerSettingsAdapter(() => null).Describe());
    }

    [Fact]
    public async Task Keeb_adapter_changes_only_the_requested_field()
    {
        var keeb = new FakeKeeb();
        var adapter = new KeebFirmwareLightingAdapter(keeb);

        var set = new SetDeviceSettingTool(new[] { adapter }, new MultiplexHub(), NewStore());
        var result = await set.ExecuteAsync(
            Args(new { device = "keeb", field = "brightness", value = 20 }), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.NotNull(keeb.Last);
        Assert.Equal(20, keeb.Last!.Brightness);
        Assert.Equal("Rainbow", keeb.Last.AnimationMode);
        Assert.Equal("Slow", keeb.Last.Speed);
        Assert.Equal("RightToLeft", keeb.Last.Direction);
    }

    [Fact]
    public void Keeb_adapter_lists_nothing_when_the_keyboard_is_absent()
    {
        var adapter = new KeebFirmwareLightingAdapter(new FakeKeeb { Connected = false });

        Assert.Empty(adapter.Describe());
    }
}
