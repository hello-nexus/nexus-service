using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Deck;
using Nexus.Service.Mcp;
using Nexus.Service.Mcp.DeviceSettings;
using Nexus.Service.Mcp.Tools;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Sockets;
using Xunit;

namespace Nexus.Service.Tests.Mcp;

public sealed class DeckDeviceSettingTests : IDisposable
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), "nexus-deck-devsetting-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    /// <summary>Keeps its values like a real device, so a second press sees the first one's write.</summary>
    private sealed class StatefulAdapter : IDeviceSettingsAdapter
    {
        public string Family => "fake";
        public bool Present { get; set; } = true;
        public bool SlowApply { get; set; }
        public Dictionary<string, string> Values { get; } = new()
        {
            ["brightness"] = "40", ["screen"] = "true", ["mode"] = "Static",
        };
        public List<(string Field, string Value)> Applied { get; } = new();

        public bool Owns(string deviceId) => deviceId == "dev-1";

        public IReadOnlyList<McpDeviceSettingsDevice> Describe() => !Present ? Array.Empty<McpDeviceSettingsDevice>() : new[]
        {
            new McpDeviceSettingsDevice
            {
                Id = "dev-1", Name = "Fake Device", Family = Family,
                Fields =
                {
                    new McpDeviceSettingField(McpCapability.Lighting) { Name = "brightness", Type = "int", Value = Values["brightness"], Min = 10, Max = 100 },
                    new McpDeviceSettingField(McpCapability.Devices) { Name = "screen", Type = "bool", Value = Values["screen"] },
                    new McpDeviceSettingField(McpCapability.Devices) { Name = "mode", Type = "enum", Value = Values["mode"], Options = new List<string> { "Static", "Wave", "Pulse" } },
                },
            },
        };

        public async Task<string?> ApplyAsync(string deviceId, string field, string value, CancellationToken ct)
        {
            if (SlowApply)
            {
                await Task.Delay(5, ct);
            }
            lock (Applied)
            {
                Applied.Add((field, value));
                Values[field] = value;
            }
            return null;
        }
    }

    private static DeckNexusAction Act(string? mode, string setting, double? value = null, bool? on = null, string? item = null) =>
        new() { Op = "deviceSetting", DeviceId = "dev-1", SettingId = setting, Mode = mode, Value = value, On = on, Item = item };

    private static Task<string?> Run(StatefulAdapter a, DeckNexusAction na) =>
        DeckDeviceSetting.RunAsync(new DeviceSettingsService(new[] { a }, new MultiplexHub()), na, CancellationToken.None);

    [Fact]
    public async Task Set_writes_an_int_a_bool_and_an_enum_option()
    {
        var a = new StatefulAdapter();
        Assert.Null(await Run(a, Act("set", "brightness", value: 70)));
        Assert.Null(await Run(a, Act(null, "screen", on: false)));
        Assert.Null(await Run(a, Act("set", "mode", item: "pulse")));
        Assert.Equal(new[] { ("brightness", "70"), ("screen", "false"), ("mode", "Pulse") }, a.Applied);
    }

    [Fact]
    public async Task Set_out_of_range_or_without_a_value_writes_nothing()
    {
        var a = new StatefulAdapter();
        Assert.NotNull(await Run(a, Act("set", "brightness", value: 5)));
        Assert.NotNull(await Run(a, Act("set", "brightness")));
        Assert.NotNull(await Run(a, Act("set", "mode", item: "disco")));
        Assert.Empty(a.Applied);
    }

    [Fact]
    public async Task Toggle_flips_a_bool_from_its_current_value_and_refuses_other_types()
    {
        var a = new StatefulAdapter();
        Assert.Null(await Run(a, Act("toggle", "screen")));
        Assert.Null(await Run(a, Act("toggle", "screen")));
        Assert.Equal(new[] { ("screen", "false"), ("screen", "true") }, a.Applied);
        Assert.NotNull(await Run(a, Act("toggle", "brightness")));
        Assert.Equal(2, a.Applied.Count);
    }

    [Theory]
    [InlineData(15.0, "55")]
    [InlineData(-15.0, "25")]
    [InlineData(200.0, "100")]
    [InlineData(-200.0, "10")]
    public async Task Step_moves_an_int_and_clamps_to_the_field_range(double step, string expected)
    {
        var a = new StatefulAdapter();
        Assert.Null(await Run(a, Act("step", "brightness", value: step)));
        Assert.Equal(("brightness", expected), Assert.Single(a.Applied));
    }

    [Fact]
    public async Task Concurrent_steps_on_one_field_all_land()
    {
        var a = new StatefulAdapter { SlowApply = true };
        a.Values["brightness"] = "10";
        var service = new DeviceSettingsService(new[] { a }, new MultiplexHub());
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            Task.Run(() => DeckDeviceSetting.RunAsync(service, Act("step", "brightness", value: 3), CancellationToken.None))));
        Assert.Equal("70", a.Values["brightness"]);
        Assert.Equal(20, a.Applied.Count);
    }

    [Fact]
    public async Task Concurrent_toggles_on_one_field_alternate_and_end_where_the_count_says()
    {
        var a = new StatefulAdapter { SlowApply = true };
        var service = new DeviceSettingsService(new[] { a }, new MultiplexHub());
        await Task.WhenAll(Enumerable.Range(0, 9).Select(_ =>
            Task.Run(() => DeckDeviceSetting.RunAsync(service, Act("toggle", "screen"), CancellationToken.None))));
        Assert.Equal("false", a.Values["screen"]);
    }

    [Fact]
    public async Task Step_cycles_an_enum_both_ways_and_wraps()
    {
        var a = new StatefulAdapter();
        await Run(a, Act("step", "mode", value: -1));
        Assert.Equal("Pulse", a.Values["mode"]);
        await Run(a, Act("step", "mode", value: 1));
        Assert.Equal("Static", a.Values["mode"]);
        await Run(a, Act("step", "mode", value: 1));
        Assert.Equal("Wave", a.Values["mode"]);
    }

    [Fact]
    public async Task Step_needs_a_non_zero_amount_and_a_steppable_field()
    {
        var a = new StatefulAdapter();
        Assert.NotNull(await Run(a, Act("step", "brightness")));
        Assert.NotNull(await Run(a, Act("step", "screen", value: 1)));
        Assert.Empty(a.Applied);
    }

    [Fact]
    public async Task Unknown_devices_and_fields_never_add_a_gate()
    {
        var a = new StatefulAdapter();
        for (var i = 0; i < 20; i++)
        {
            await Run(a, new DeckNexusAction { Op = "deviceSetting", DeviceId = $"ghost-{i}", SettingId = "screen", Mode = "toggle" });
            await Run(a, new DeckNexusAction { Op = "deviceSetting", DeviceId = "dev-1", SettingId = $"ghost-{i}", Mode = "toggle" });
        }
        for (var i = 0; i < 20; i++)
        {
            Assert.False(DeckDeviceSetting.HasGate($"ghost-{i}", "screen"));
            Assert.False(DeckDeviceSetting.HasGate("dev-1", $"ghost-{i}"));
        }
        Assert.Null(await Run(a, Act("toggle", "screen")));
        Assert.True(DeckDeviceSetting.HasGate("dev-1", "screen"));
    }

    [Fact]
    public async Task A_missing_device_or_field_is_a_returned_error_not_a_throw()
    {
        var a = new StatefulAdapter { Present = false };
        Assert.Contains("dev-1", await Run(a, Act("toggle", "screen")));
        a.Present = true;
        Assert.NotNull(await Run(a, Act("toggle", "nope")));
        Assert.NotNull(await Run(a, new DeckNexusAction { Op = "deviceSetting" }));
        Assert.Empty(a.Applied);
    }

    [Fact]
    public async Task Deck_skips_the_ai_consent_filter_the_mcp_tool_keeps()
    {
        var store = new TestableConfigStore(Path.Combine(_tempDir, "settings.json"));
        store.Update(s => { s.AiIntegration.AllowLighting = false; s.AiIntegration.AllowDevices = false; });
        var a = new StatefulAdapter();

        var viaMcp = await new SetDeviceSettingTool(new[] { a }, new MultiplexHub(), store).ExecuteAsync(
            JsonSerializer.SerializeToElement(new { device = "dev-1", field = "screen", value = false }), CancellationToken.None);
        Assert.True(viaMcp.IsError);
        Assert.Empty(a.Applied);

        Assert.Null(await Run(a, Act("set", "screen", on: false)));
        Assert.Equal(("screen", "false"), Assert.Single(a.Applied));
    }

    [Fact]
    public void Layout_policy_treats_the_op_as_privileged_but_not_other_nexus_ops()
    {
        var config = new DeckConfig
        {
            Pages = { new DeckPage { Slots = { new DeckSlot { Action = new DeckAction { Type = "nexus", NexusAction = Act("toggle", "screen") } } } } },
        };
        Assert.Single(DeckLayoutPolicy.PrivilegedActions(config));
        // The Tryx source key only selects media, so a panel session may author it; dispatch is execution, not authoring.
        config.Pages[0].Slots[0].Action!.NexusAction = new DeckNexusAction { Op = "tryxSource", Mode = "gallery" };
        Assert.Empty(DeckLayoutPolicy.PrivilegedActions(config));
        config.Pages[0].Slots[0].Action!.NexusAction = new DeckNexusAction { Op = "lightingPreset", PresetId = "p" };
        Assert.Empty(DeckLayoutPolicy.PrivilegedActions(config));
    }

    [Fact]
    public async Task Service_lists_every_present_device_without_consent()
    {
        var a = new StatefulAdapter();
        var service = new DeviceSettingsService(new[] { a }, null);
        var listed = await service.ListAsync(null, CancellationToken.None);
        Assert.Equal(3, Assert.Single(listed.Devices).Fields.Count);
        a.Present = false;
        Assert.Empty((await service.ListAsync(null, CancellationToken.None)).Devices);
    }
}
