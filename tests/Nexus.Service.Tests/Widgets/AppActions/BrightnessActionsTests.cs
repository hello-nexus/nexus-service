using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Lighting;
using Nexus.Service.Mcp.DeviceSettings;
using Nexus.Service.Models.Displays;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Platform.Displays;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Xunit;

namespace Nexus.Service.Tests.Widgets.AppActions;

/// <summary>Widget brightness actions: master lighting brightness and display/panel brightness.</summary>
public class BrightnessActionsTests
{
    private sealed class RecordingProvider : IDisplayBrightnessProvider
    {
        public List<(string Id, int Percent)> Writes { get; } = new();
        public string Hint => "";
        public IReadOnlyList<DisplayDto> Enumerate(IReadOnlyCollection<string>? excludedIds = null) => new[]
        {
            new DisplayDto
            {
                Id = "ddc-1",
                Name = "Monitor",
                Capabilities = new DisplayCapabilitiesDto { Brightness = true },
                BrightnessControl = new DisplayBrightnessControlDto { Supported = true, Current = 60 },
            },
        };
        public int? GetBrightness(string id) => 60;
        public DisplayBrightnessDto SetBrightness(string id, int percent)
        {
            Writes.Add((id, percent));
            return new DisplayBrightnessDto { Id = id, RequestedBrightness = percent, AppliedBrightness = percent, Brightness = percent, Status = DisplayBrightnessWriteStatuses.Applied };
        }
        public DisplayBrightnessWritePolicy GetBrightnessWritePolicy(string id) => new();
        public DisplayVcpDto? GetVcp(string id, byte code) => null;
        public bool SetVcp(string id, byte code, int value) => false;
        public string? FindDisplayIdByHardwareName(IReadOnlyList<string> nameFragments) => null;
    }

    private sealed class FakeStreams : IStreamedPanelBrightnessPort
    {
        public HashSet<string> Live { get; } = new();
        public List<int> Previews { get; } = new();
        public List<int> Commits { get; } = new();
        public bool PreviewTaken { get; set; } = true;
        public bool RecordKnown { get; set; } = true;
        public IReadOnlyCollection<string> AttachedPanelIds() => Live;
        public bool Preview(string panelId, int percent) { Previews.Add(percent); return PreviewTaken; }
        public bool Commit(string panelId, int percent) { Commits.Add(percent); return RecordKnown; }
    }

    private sealed class FakeTryx : ITryxSettingsPort
    {
        public bool Connected { get; set; } = true;
        public int Brightness { get; set; } = 30;
        public bool TakesWrites { get; set; } = true;
        public bool ScreenEnabled => true;
        public int Rotation => 0;
        public bool SleepWhenLocked => false;
        public bool SetBrightness(int value) { Brightness = value; return TakesWrites; }
        public bool SetEnabled(bool on) => true;
        public bool SetRotation(int degrees) => true;
        public void SetSleepWhenLocked(bool on) { }
    }

    private sealed class FakeQSeries : IQSeriesDisplayPort
    {
        public bool Online { get; set; } = true;
        public int Brightness { get; set; } = 80;
        public void SetBrightness(int percent) => Brightness = percent;
    }

    private sealed class Rig
    {
        public InMemoryConfigStore Store { get; } = new();
        public RecordingProvider Provider { get; } = new();
        public FakeStreams Streams { get; } = new();
        public FakeTryx Tryx { get; } = new();
        public FakeQSeries QSeries { get; } = new();
        public IServiceProvider Services { get; }
        public AppActionRegistry Registry { get; } = new();

        public Rig()
        {
            var panels = new PanelDeviceRegistry(Store);
            Store.Update(s => s.PanelDevices["cooler-1"] = new PanelDeviceRecord
            {
                Id = "cooler-1",
                DisplayName = "Cooler LCD",
                LcdBrightness = 40,
                Capabilities = new PanelDeviceCapabilities { SupportsBrightness = true },
            });
            Store.Update(s => s.PanelDevices["plain-1"] = new PanelDeviceRecord
            {
                Id = "plain-1",
                DisplayName = "No backlight",
                Capabilities = new PanelDeviceCapabilities(),
            });
            Streams.Live.Add("cooler-1");
            Streams.Live.Add("plain-1");
            Services = new ServiceCollection()
                .AddSingleton<IConfigStore>(Store)
                .AddSingleton(new DisplayBrightnessController(Provider, null, Store))
                .AddSingleton(new PanelBrightnessTargets(panels, Streams, Tryx, QSeries))
                .AddSingleton(new BrightnessWriteOrder())
                .BuildServiceProvider();
            LightingActions.RegisterAll(Registry);
            DisplayActions.RegisterAll(Registry);
        }

        public async Task<JsonElement> Call(string action, object? args = null)
        {
            Assert.True(Registry.TryGet(action, out var handler));
            var dict = args is null
                ? null
                : JsonSerializer.SerializeToElement(args).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
            var result = await handler(Services, dict, CancellationToken.None);
            Assert.NotNull(result);
            return result!.Value;
        }
    }

    [Fact]
    public async Task SetBrightness_writes_the_fraction_the_route_writes()
    {
        var rig = new Rig();

        var ack = await rig.Call("lighting.setBrightness", new { value = 40 });

        Assert.True(ack.GetProperty("ok").GetBoolean());
        Assert.Equal(0.4f, rig.Store.Load().Lighting.GlobalBrightness, precision: 3);
    }

    [Fact]
    public async Task SetBrightness_leaves_the_scales_devices_switch_alone()
    {
        var rig = new Rig();
        rig.Store.Update(s => s.MasterScalesDevices = true);

        await rig.Call("lighting.setBrightness", new { value = 25 });

        Assert.True(rig.Store.Load().MasterScalesDevices);
    }

    [Theory]
    [InlineData("\"abc\"")]
    [InlineData("\"50\"")]
    [InlineData("-1")]
    [InlineData("100.5")]
    [InlineData("1e400")]
    public async Task SetBrightness_rejects_a_bad_value_and_changes_nothing(string rawValue)
    {
        var rig = new Rig();
        var before = rig.Store.Load().Lighting.GlobalBrightness;
        var handlerArgs = new Dictionary<string, JsonElement>
        {
            ["value"] = JsonDocument.Parse(rawValue).RootElement.Clone(),
        };
        Assert.True(rig.Registry.TryGet("lighting.setBrightness", out var handler));

        var result = (await handler(rig.Services, handlerArgs, CancellationToken.None))!.Value;

        Assert.False(result.GetProperty("ok").GetBoolean());
        Assert.False(string.IsNullOrEmpty(result.GetProperty("message").GetString()));
        Assert.Equal(before, rig.Store.Load().Lighting.GlobalBrightness);
    }

    [Fact]
    public async Task SetBrightness_without_a_value_is_rejected()
    {
        var rig = new Rig();

        var result = await rig.Call("lighting.setBrightness", new { });

        Assert.False(result.GetProperty("ok").GetBoolean());
    }

    [Theory]
    [InlineData(0f, 0f)]
    [InlineData(2f, 1f)]
    [InlineData(-3f, 0f)]
    [InlineData(0.5f, 0.5f)]
    public void Apply_clamps_the_level(float given, float stored)
    {
        var store = new InMemoryConfigStore();

        MasterBrightnessSettings.Apply(store, null, given, null);

        Assert.Equal(stored, store.Load().Lighting.GlobalBrightness);
    }

    [Fact]
    public void Apply_ignores_a_non_finite_level()
    {
        var store = new InMemoryConfigStore();
        store.Update(s => s.Lighting.GlobalBrightness = 0.7f);

        MasterBrightnessSettings.Apply(store, null, float.NaN, null);

        Assert.Equal(0.7f, store.Load().Lighting.GlobalBrightness);
    }

    [Fact]
    public async Task Brightness_read_reports_the_slider_on_the_zero_to_hundred_scale()
    {
        var rig = new Rig();
        rig.Store.Update(s =>
        {
            s.Lighting.GlobalBrightness = 0.35f;
            s.MasterScalesDevices = true;
        });

        var read = await rig.Call("lighting.brightness");

        Assert.Equal(35, read.GetProperty("value").GetInt32());
        Assert.True(read.GetProperty("masterScalesDevices").GetBoolean());
    }

    [Fact]
    public async Task Display_list_appends_panels_with_a_backlight_and_skips_the_rest()
    {
        var rig = new Rig();

        var list = await rig.Call("displays.list");

        var ids = list.GetProperty("displays").EnumerateArray().Select(d => d.GetProperty("id").GetString()).ToArray();
        Assert.Equal(new[] { "ddc-1", "panel:cooler-1", "tryx", "qseries" }, ids);
    }

    [Fact]
    public async Task Display_list_leaves_out_a_disconnected_tryx_and_an_offline_qseries_panel()
    {
        var rig = new Rig();
        rig.Tryx.Connected = false;
        rig.QSeries.Online = false;

        var list = await rig.Call("displays.list");

        var ids = list.GetProperty("displays").EnumerateArray().Select(d => d.GetProperty("id").GetString()).ToArray();
        Assert.Equal(new[] { "ddc-1", "panel:cooler-1" }, ids);
    }

    [Fact]
    public async Task Display_set_on_a_monitor_goes_through_the_display_controller()
    {
        var rig = new Rig();

        var result = await rig.Call("displays.setBrightness", new { id = "ddc-1", value = 55 });

        Assert.Equal(DisplayBrightnessWriteStatuses.Applied, result.GetProperty("status").GetString());
        Assert.Equal(("ddc-1", 55), Assert.Single(rig.Provider.Writes));
        Assert.Empty(rig.Streams.Commits);
    }

    [Fact]
    public async Task Display_set_on_a_streamed_panel_commits_and_a_live_step_only_previews()
    {
        var rig = new Rig();

        await rig.Call("displays.setBrightness", new { id = "panel:cooler-1", value = 20, live = true });
        await rig.Call("displays.setBrightness", new { id = "panel:cooler-1", value = 22, live = true });
        var done = await rig.Call("displays.setBrightness", new { id = "panel:cooler-1", value = 25 });

        Assert.Equal(new[] { 20, 22 }, rig.Streams.Previews);
        Assert.Equal(new[] { 25 }, rig.Streams.Commits);
        Assert.Equal(DisplayBrightnessWriteStatuses.Applied, done.GetProperty("status").GetString());
        Assert.Empty(rig.Provider.Writes);
    }

    [Fact]
    public async Task Display_set_on_tryx_and_qseries_use_their_own_paths()
    {
        var rig = new Rig();

        await rig.Call("displays.setBrightness", new { id = "tryx", value = 10 });
        await rig.Call("displays.setBrightness", new { id = "qseries", value = 90 });

        Assert.Equal(10, rig.Tryx.Brightness);
        Assert.Equal(90, rig.QSeries.Brightness);
        Assert.Empty(rig.Provider.Writes);
    }

    [Fact]
    public async Task A_live_step_writes_only_to_a_streamed_panel()
    {
        var rig = new Rig();

        var tryx = await rig.Call("displays.setBrightness", new { id = "tryx", value = 10, live = true });
        var qseries = await rig.Call("displays.setBrightness", new { id = "qseries", value = 10, live = true });
        var monitor = await rig.Call("displays.setBrightness", new { id = "ddc-1", value = 10, live = true });

        Assert.All(new[] { tryx, qseries, monitor }, r => Assert.Equal(DisplayBrightnessWriteStatuses.Ignored, r.GetProperty("status").GetString()));
        Assert.Equal(30, rig.Tryx.Brightness);
        Assert.Equal(80, rig.QSeries.Brightness);
        Assert.Empty(rig.Provider.Writes);
    }

    [Fact]
    public async Task A_streamed_panel_that_cannot_take_a_preview_reports_failed()
    {
        var rig = new Rig();
        rig.Streams.PreviewTaken = false;

        var result = await rig.Call("displays.setBrightness", new { id = "panel:cooler-1", value = 20, live = true });

        Assert.Equal(DisplayBrightnessWriteStatuses.Failed, result.GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_commit_for_a_panel_record_that_is_gone_reports_failed()
    {
        var rig = new Rig();
        rig.Streams.RecordKnown = false;

        var result = await rig.Call("displays.setBrightness", new { id = "panel:cooler-1", value = 20 });

        Assert.Equal(DisplayBrightnessWriteStatuses.Failed, result.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Display_set_reports_a_hub_that_refused_the_write()
    {
        var rig = new Rig();
        rig.Tryx.TakesWrites = false;

        var result = await rig.Call("displays.setBrightness", new { id = "tryx", value = 10 });

        Assert.Equal(DisplayBrightnessWriteStatuses.Failed, result.GetProperty("status").GetString());
        Assert.False(string.IsNullOrEmpty(result.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task Display_set_on_a_panel_that_is_not_attached_fails_without_writing()
    {
        var rig = new Rig();
        rig.Streams.Live.Clear();

        var result = await rig.Call("displays.setBrightness", new { id = "panel:cooler-1", value = 50 });

        Assert.Equal(DisplayBrightnessWriteStatuses.Failed, result.GetProperty("status").GetString());
        Assert.Empty(rig.Streams.Commits);
    }

    [Fact]
    public async Task Display_set_on_a_panel_without_a_backlight_is_not_a_target()
    {
        var rig = new Rig();

        var result = await rig.Call("displays.setBrightness", new { id = "panel:plain-1", value = 50 });

        Assert.Equal(DisplayBrightnessWriteStatuses.Failed, result.GetProperty("status").GetString());
        Assert.Empty(rig.Streams.Commits);
        Assert.Empty(rig.Streams.Previews);
    }

    [Theory]
    [InlineData("33.5")]
    [InlineData("-1")]
    [InlineData("101")]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("\"abc\"")]
    [InlineData("\"5e1\"")]
    public async Task Display_set_rejects_a_bad_value_with_a_reason_and_no_write(string rawValue)
    {
        var rig = new Rig();
        var args = new Dictionary<string, JsonElement>
        {
            ["id"] = JsonSerializer.SerializeToElement("ddc-1"),
            ["value"] = JsonDocument.Parse(rawValue).RootElement.Clone(),
        };
        Assert.True(rig.Registry.TryGet("displays.setBrightness", out var handler));

        var result = (await handler(rig.Services, args, CancellationToken.None))!.Value;

        Assert.Equal(DisplayBrightnessWriteStatuses.Failed, result.GetProperty("status").GetString());
        Assert.False(string.IsNullOrEmpty(result.GetProperty("error").GetString()));
        Assert.Empty(rig.Provider.Writes);
    }

    [Fact]
    public async Task Display_set_without_an_id_is_rejected()
    {
        var rig = new Rig();

        var result = await rig.Call("displays.setBrightness", new { value = 50 });

        Assert.Equal(DisplayBrightnessWriteStatuses.Failed, result.GetProperty("status").GetString());
        Assert.Empty(rig.Provider.Writes);
    }

    [Fact]
    public async Task Display_set_accepts_a_numeric_string_as_before()
    {
        var rig = new Rig();

        var result = await rig.Call("displays.setBrightness", new { id = "ddc-1", value = "70" });

        Assert.Equal(DisplayBrightnessWriteStatuses.Applied, result.GetProperty("status").GetString());
    }

    private static object Stamped(string id, int value, bool live, long seq) =>
        new Dictionary<string, object> { ["id"] = id, ["value"] = value, ["live"] = live, ["__appId"] = "com.example.w", ["__epoch"] = "e1", ["__seq"] = seq };

    [Fact]
    public async Task A_live_step_numbered_before_a_commit_but_delivered_after_it_changes_nothing()
    {
        var rig = new Rig();

        await rig.Call("displays.setBrightness", Stamped("panel:cooler-1", 25, live: false, seq: 5));
        var late = await rig.Call("displays.setBrightness", Stamped("panel:cooler-1", 20, live: true, seq: 4));

        Assert.Equal(DisplayBrightnessWriteStatuses.Superseded, late.GetProperty("status").GetString());
        Assert.Equal(new[] { 25 }, rig.Streams.Commits);
        Assert.Empty(rig.Streams.Previews);
    }

    [Fact]
    public async Task A_stale_commit_is_dropped_and_a_newer_drag_after_a_commit_still_previews()
    {
        var rig = new Rig();

        await rig.Call("displays.setBrightness", Stamped("panel:cooler-1", 25, live: false, seq: 5));
        var stale = await rig.Call("displays.setBrightness", Stamped("panel:cooler-1", 99, live: false, seq: 3));
        var next = await rig.Call("displays.setBrightness", Stamped("panel:cooler-1", 40, live: true, seq: 6));

        Assert.Equal(DisplayBrightnessWriteStatuses.Superseded, stale.GetProperty("status").GetString());
        Assert.Equal(DisplayBrightnessWriteStatuses.Applied, next.GetProperty("status").GetString());
        Assert.Equal(new[] { 25 }, rig.Streams.Commits);
        Assert.Equal(new[] { 40 }, rig.Streams.Previews);
    }

    [Fact]
    public async Task Ordering_is_per_target_and_per_page_load()
    {
        var rig = new Rig();

        await rig.Call("displays.setBrightness", Stamped("panel:cooler-1", 25, live: false, seq: 5));
        var otherTarget = await rig.Call("displays.setBrightness", Stamped("tryx", 10, live: false, seq: 1));

        Assert.Equal(DisplayBrightnessWriteStatuses.Applied, otherTarget.GetProperty("status").GetString());
        Assert.Equal(10, rig.Tryx.Brightness);
    }
}
