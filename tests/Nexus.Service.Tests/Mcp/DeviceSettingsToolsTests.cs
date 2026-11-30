using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp;
using Nexus.Service.Mcp.DeviceSettings;
using Nexus.Service.Mcp.Tools;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Models.Peripherals.Keeb;
using Nexus.Service.Peripherals.Keeb;
using Nexus.Service.Sockets;
using Nexus.Service.Wingman;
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

        public IReadOnlyList<McpDeviceSettingsDevice> Describe() => new[]
        {
            new McpDeviceSettingsDevice
            {
                Id = "dev-1",
                Name = "Fake Device",
                Family = Family,
                Fields =
                {
                    new McpDeviceSettingField { Name = "brightness", Type = "int", Value = "40", Min = 0, Max = 100 },
                    new McpDeviceSettingField { Name = "mode", Type = "enum", Value = "Wave", Options = new List<string> { "Static", "Wave" } },
                    new McpDeviceSettingField { Name = "sleep", Type = "bool", Value = "false" },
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

    private static SetDeviceSettingTool NewSet(FakeAdapter a) => new(new[] { a }, new MultiplexHub());

    [Fact]
    public async Task List_returns_devices_with_ranges_and_current_values()
    {
        var result = await new ListDeviceSettingsTool(new[] { new FakeAdapter() }).ExecuteAsync(null, CancellationToken.None);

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
        var result = await new ListDeviceSettingsTool(new[] { new FakeAdapter() })
            .ExecuteAsync(Args(new { family = "display" }), CancellationToken.None);

        using var doc = JsonDocument.Parse(result.Text);
        Assert.Equal(0, doc.RootElement.GetProperty("devices").GetArrayLength());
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
        var list = new ListDeviceSettingsTool(new[] { adapter });
        var registry = new McpToolRegistry(new IMcpTool[] { set, list }, store, new NullAudit());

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
    public async Task Keeb_adapter_changes_only_the_requested_field()
    {
        var keeb = new FakeKeeb();
        var adapter = new KeebFirmwareLightingAdapter(keeb);

        var set = new SetDeviceSettingTool(new[] { adapter }, new MultiplexHub());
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

    [Fact]
    public void Wingman_advertises_the_device_setting_tools()
    {
        Assert.True(WingmanToolScope.Contains("list_device_settings"));
        Assert.True(WingmanToolScope.Contains("set_device_setting"));
        Assert.Contains("set_device_setting", WingmanService.RerunnableTools);
    }
}
