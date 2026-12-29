using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.Deck;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;
using Nexus.Service.Serialization;
using Nexus.Service.Tests.Integration;
using Xunit;

namespace Nexus.Service.Tests.Panel;

public sealed class PanelDockAndPagesTests
{
    [Fact]
    public void LegacyLayoutWithoutDockedOrPageIcon_LoadsAndSerializesWithoutEmittingNewFields()
    {
        const string legacyJson = """
            {"layoutSchemaVersion":2,"surface":"y70","pages":[{"id":"p1","widgets":[{"id":"w1","type":"clock","size":"2x2","col":0,"row":0,"position":0,"positionHorizontal":0,"isImmersive":false}]}]}
            """;

        var parsed = JsonSerializer.Deserialize(legacyJson, AppJsonContext.Default.PanelLayoutDto)!;
        Assert.Null(parsed.Docked);
        Assert.Single(parsed.Pages);
        Assert.Null(parsed.Pages[0].Icon);

        var serialized = JsonSerializer.Serialize(parsed, AppJsonContext.Default.PanelLayoutDto);
        Assert.DoesNotContain("\"docked\"", serialized);
        Assert.DoesNotContain("\"icon\"", serialized);
    }

    [Fact]
    public void LayoutWithDockedAndPageIcons_RoundTripsThroughAppAndPersistenceContexts()
    {
        var layout = new PanelLayoutDto
        {
            LayoutSchemaVersion = 2,
            Surface = "lcd-wide",
            ActivePageId = "page-b",
            Pages =
            {
                new PanelPageDto { Id = "page-a", Label = "Stats", Icon = new DeckIcon { Kind = "lucide", Value = "Gauge" } },
                new PanelPageDto { Id = "page-b", Label = "Home", Icon = new DeckIcon { Kind = "lucide", Value = "Home" } },
            },
            Docked = new PanelWidgetDto { Id = "dock-1", Type = "deck", Size = "4x1", Col = 2, Row = 2 },
        };

        var appBytes = JsonSerializer.SerializeToUtf8Bytes(layout, AppJsonContext.Default.PanelLayoutDto);
        var fromApp = JsonSerializer.Deserialize(appBytes, AppJsonContext.Default.PanelLayoutDto)!;
        Assert.Equal("dock-1", fromApp.Docked!.Id);
        Assert.Equal("Gauge", fromApp.Pages[0].Icon?.Value);
        Assert.Equal("Home", fromApp.Pages[1].Icon?.Value);

        var cloned = PanelPresets.CloneLayout(layout)!;
        Assert.Equal("dock-1", cloned.Docked!.Id);
        Assert.Equal("Gauge", cloned.Pages[0].Icon?.Value);
    }

    [Fact]
    public void SavingALayout_PutsADockedWidgetThatIsNoDeckBackOnThePage()
    {
        var record = new PanelDeviceRecord();
        PanelLayoutSlots.SetActiveLayout(record, new PanelLayoutDto
        {
            Pages = { new PanelPageDto { Id = "p1" } },
            Docked = new PanelWidgetDto { Id = "clk", Type = "clock", Size = "2x2" },
        });
        Assert.Null(record.Layout!.Docked);
        Assert.Equal("clk", Assert.Single(record.Layout.Pages[0].Widgets).Id);
    }

    [Fact]
    public void SeveralDockedWidgets_AreRejected()
    {
        const string json = """{"pages":[],"docked":[{"id":"a","type":"deck","size":"4x1"},{"id":"b","type":"clock","size":"2x2"}]}""";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, AppJsonContext.Default.PanelLayoutDto));
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(14, 0)]
    public void Y70Placement_KeepsTheDocksFullRowsFree(int dockRow, int firstFreeRow)
    {
        var docked = new PanelWidgetDto { Id = "d1", Type = "deck", Size = "2x2", Col = 0, Row = dockRow };
        var pages = new List<PanelPageDto>();
        for (var i = 0; i < 16; i++)
        {
            Assert.True(Y70LayoutPlacement.Append(pages, new PanelWidgetDto { Id = $"w{i}", Type = "clock", Size = "2x2" }, "2x2", docked));
        }
        // Seven free bands of two tiles per page.
        Assert.Equal(new[] { 14, 2 }, pages.ConvertAll(p => p.Widgets.Count));
        Assert.Equal((0, firstFreeRow), (pages[0].Widgets[0].Col, pages[0].Widgets[0].Row));
        Assert.Equal((0, firstFreeRow), (pages[1].Widgets[0].Col, pages[1].Widgets[0].Row));
        Assert.All(pages, p => Assert.All(p.Widgets, w => Assert.NotEqual(dockRow, w.Row)));
    }

    [Fact]
    public void Y70Placement_RefusesWhenTheDockLeavesTooFewRows()
    {
        var docked = new PanelWidgetDto { Id = "d1", Type = "deck", Size = "4x15", Col = 0, Row = 0 };
        Assert.False(Y70LayoutPlacement.Append(new List<PanelPageDto>(), new PanelWidgetDto { Id = "x", Type = "clock", Size = "2x2" }, "2x2", docked));
    }

    [Fact]
    public void LoadingAPreset_PutsADockedWidgetThatIsNoDeckBackOnThePage()
    {
        var store = new InMemoryConfigStore();
        var registry = new PanelDeviceRegistry(store);
        var id = registry.Allocate("Y70", new PanelDeviceCapabilities { Surface = "y70", Touch = true }).Id;
        static PanelLayoutDto Docking(string type) => new()
        {
            LayoutSchemaVersion = 2,
            Surface = "y70",
            Pages = { new PanelPageDto { Id = "p1", Widgets = { new PanelWidgetDto { Id = "w1", Type = "weather", Size = "2x2" } } } },
            Docked = new PanelWidgetDto { Id = "dock", Type = type, Size = "4x1" },
        };
        store.Update(s => s.PanelDevices[id].Presets = new List<PanelPreset>
        {
            new() { Id = "clock", Name = "Clock", Layout = Docking("clock") },
            new() { Id = "deck", Name = "Deck", Layout = Docking("deck") },
        });

        Assert.NotNull(registry.ActivatePreset(id, "clock"));
        var loaded = registry.Get(id)!.Layout!;
        Assert.Null(loaded.Docked);
        Assert.Equal(new[] { "w1", "dock" }, loaded.Pages[0].Widgets.ConvertAll(w => w.Id));

        Assert.NotNull(registry.ActivatePreset(id, "deck"));
        Assert.Equal("dock", registry.Get(id)!.Layout!.Docked?.Id);
    }

    [Theory]
    [InlineData("blank-page", "prev", "p3")]
    [InlineData("blank-page", "next", "p3")]
    [InlineData("p2", "prev", "p1")]
    [InlineData("p3", "next", "p3")]
    [InlineData(null, "next", "p2")]
    [InlineData("gone", "next", "p2")]
    public void SetActivePage_StepsFromTheShownPage(string? active, string op, string expected)
    {
        var registry = new PanelDeviceRegistry(new InMemoryConfigStore());
        var id = registry.Allocate("Y70", new PanelDeviceCapabilities { Surface = "y70", Touch = true }).Id;
        registry.Patch(id, new PanelDevicePatch
        {
            Layout = new PanelLayoutDto
            {
                LayoutSchemaVersion = 2,
                Surface = "y70",
                ActivePageId = active,
                Pages = { new PanelPageDto { Id = "p1" }, new PanelPageDto { Id = "p2" }, new PanelPageDto { Id = "p3" } },
            },
        });

        registry.SetActivePage(id, op, null);

        Assert.Equal(expected, registry.Get(id)!.Layout!.ActivePageId);
    }

    [Fact]
    public void DeckActionConverter_RoundTripsPanelPageAction()
    {
        var action = new DeckAction
        {
            Type = "panelPage",
            Op = "goto",
            PageId = "page-uuid-3",
            DeviceId = "panel-abc",
        };
        var json = JsonSerializer.Serialize(action, AppJsonContext.Default.DeckAction);
        Assert.Contains("\"type\":\"panelPage\"", json);
        Assert.Contains("\"op\":\"goto\"", json);
        Assert.Contains("\"pageId\":\"page-uuid-3\"", json);
        Assert.Contains("\"deviceId\":\"panel-abc\"", json);

        var parsed = JsonSerializer.Deserialize(json, AppJsonContext.Default.DeckAction)!;
        Assert.Equal("panelPage", parsed.Type);
        Assert.Equal("goto", parsed.Op);
        Assert.Equal("page-uuid-3", parsed.PageId);
        Assert.Equal("panel-abc", parsed.DeviceId);
        Assert.Equal(DeckCategory.PanelPage, DeckIconDefaults.Category(parsed));
        Assert.Equal("Layers", DeckIconDefaults.AutoIconName(parsed));
        Assert.Equal("ChevronRight", DeckIconDefaults.AutoIconName(new DeckAction { Type = "panelPage", Op = "next" }));
        Assert.Equal("ChevronLeft", DeckIconDefaults.AutoIconName(new DeckAction { Type = "panelPage", Op = "prev" }));
    }

    [Fact]
    public void PanelDeckRoutes_ResolvesDockedDeckWidgetAndBlocksPageSwitcherDispatch()
    {
        var layout = new PanelLayoutDto
        {
            Pages = { new PanelPageDto { Id = "p1" } },
            Docked = new PanelWidgetDto { Id = "dock-deck", Type = "deck", Size = "4x1", Col = 2, Row = 2 },
        };
        var presetDeck = new DeckConfig
        {
            Pages =
            {
                new DeckPage
                {
                    Slots =
                    {
                        new DeckSlot { Action = new DeckAction { Type = "openUrl", Url = "https://hyte.com" } },
                    },
                },
            },
        };
        var settings = new StreamDeckSettings();
        settings.Presets.Add(new DeckPreset { Id = "p-custom", Name = "Custom", Cols = 4, Rows = 1, Deck = presetDeck });
        settings.Instances[DeckInstanceResolver.WidgetInstanceId("dock-deck")] = new DeckInstance
        {
            Mode = "custom",
            ActivePresetId = "p-custom",
        };

        var customAction = PanelDeckRoutes.ResolveAction(layout, settings, new PanelDeckDispatchBody
        {
            DeviceId = "dev1",
            WidgetId = "dock-deck",
            Page = 0,
            Slot = 0,
        });
        Assert.Equal("https://hyte.com", customAction?.Url);

        settings.Instances[DeckInstanceResolver.WidgetInstanceId("dock-deck")] = new DeckInstance
        {
            Mode = "pageSwitcher",
            ActivePresetId = "p-custom",
        };
        var switcherAction = PanelDeckRoutes.ResolveAction(layout, settings, new PanelDeckDispatchBody
        {
            DeviceId = "dev1",
            WidgetId = "dock-deck",
            Page = 0,
            Slot = 0,
        });
        Assert.Null(switcherAction);
    }

    [Fact]
    public void DeckPolicies_ScanDockedWidgets()
    {
        var privilegedDeck = new DeckConfig
        {
            Pages =
            {
                new DeckPage
                {
                    Slots = { new DeckSlot { Action = new DeckAction { Type = "hotkey", Keys = "ctrl+k" } } },
                },
            },
        };
        var dockedWidget = new PanelWidgetDto
        {
            Id = "d1",
            Type = "deck",
            Size = "2x2",
            Config = new Dictionary<string, JsonElement>
            {
                ["deck"] = JsonSerializer.SerializeToElement(privilegedDeck, AppJsonContext.Default.DeckConfig),
            },
        };
        var layout = new PanelLayoutDto { Pages = { new PanelPageDto { Id = "p1" } }, Docked = dockedWidget };

        Assert.Single(DeckLayoutPolicy.PrivilegedActions(layout));
        Assert.Single(DeckActionPolicy.OsTouchingActions(layout));
    }

    [Fact]
    public async Task SetActivePage_Executor_And_Routes_RespectStablePageIdsAndModePolicy()
    {
        using var factory = new StubDeviceHostFactory();
        var client = factory.CreateClient();
        var tokens = factory.Services.GetRequiredService<TokenService>();
        var store = factory.Services.GetRequiredService<IConfigStore>();
        var registry = factory.Services.GetRequiredService<PanelDeviceRegistry>();
        var executor = factory.Services.GetRequiredService<IDeckActionExecutor>();

        var panelClient = TestPhoneSession.CreateClient(factory);
        var desktop = factory.CreateClient();
        desktop.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.Token);

        var panelRec = registry.Allocate("LMK100", new PanelDeviceCapabilities { Surface = "lcd-wide", Touch = true });
        var initialLayout = new PanelLayoutDto
        {
            LayoutSchemaVersion = 2,
            Surface = "lcd-wide",
            ActivePageId = "page-1",
            Pages =
            {
                new PanelPageDto { Id = "page-1", Label = "Stats" },
                new PanelPageDto { Id = "page-2", Label = "Media" },
                new PanelPageDto { Id = "page-3", Label = "Calc" },
            },
        };
        registry.Patch(panelRec.Id, new PanelDevicePatch { Layout = initialLayout });

        // Jump straight to page-3 via DeckActionExecutor (panel:<id> serial, no explicit deviceId).
        await executor.ExecuteAsync(
            new DeckAction { Type = "panelPage", Op = "goto", PageId = "page-3" },
            $"panel:{panelRec.Id}",
            keyIndex: 2,
            latchKey: "k",
            CancellationToken.None);
        Assert.Equal("page-3", registry.Get(panelRec.Id)?.Layout?.ActivePageId);

        // Reorder pages: move page-3 to index 0, page-1 to index 2.
        var reordered = registry.Get(panelRec.Id)!.Layout!;
        reordered.Pages = new List<PanelPageDto> { reordered.Pages[2], reordered.Pages[1], reordered.Pages[0] };
        registry.Patch(panelRec.Id, new PanelDevicePatch { Layout = reordered });

        // Physical Stream Deck targeting explicit deviceId jumps to stable page-1 (now at index 2).
        await executor.ExecuteAsync(
            new DeckAction { Type = "panelPage", Op = "goto", PageId = "page-1", DeviceId = panelRec.Id },
            "PHYSICAL-SERIAL",
            keyIndex: 0,
            latchKey: "p",
            CancellationToken.None);
        Assert.Equal("page-1", registry.Get(panelRec.Id)?.Layout?.ActivePageId);

        // Prev clamps down to page-2; deleted pageId is a no-op.
        await executor.ExecuteAsync(
            new DeckAction { Type = "panelPage", Op = "prev", DeviceId = panelRec.Id },
            "PHYSICAL-SERIAL",
            keyIndex: 0,
            latchKey: "p",
            CancellationToken.None);
        Assert.Equal("page-2", registry.Get(panelRec.Id)?.Layout?.ActivePageId);

        await executor.ExecuteAsync(
            new DeckAction { Type = "panelPage", Op = "goto", PageId = "deleted-page-id", DeviceId = panelRec.Id },
            "PHYSICAL-SERIAL",
            keyIndex: 0,
            latchKey: "p",
            CancellationToken.None);
        Assert.Equal("page-2", registry.Get(panelRec.Id)?.Layout?.ActivePageId);

        // POST /panel/devices/{id}/page switches page atomically.
        var pageRes = await desktop.PostAsJsonAsync($"/panel/devices/{panelRec.Id}/page", new { op = "goto", pageId = "page-3" });
        Assert.Equal(HttpStatusCode.OK, pageRes.StatusCode);
        Assert.Equal("page-3", registry.Get(panelRec.Id)?.Layout?.ActivePageId);

        // PUT /deck/instances/{id}: widget accepts pageSwitcher + showPageNumbers; physical streamdeck rejects both.
        var putWidget = await desktop.PutAsync(
            "/deck/instances/widget:dock-1",
            new StringContent(
                """{"mode":"pageSwitcher","showPageNumbers":false}""",
                Encoding.UTF8,
                "application/json"));
        Assert.Equal(HttpStatusCode.OK, putWidget.StatusCode);
        var savedInstance = store.Load().StreamDeck.Instances["widget:dock-1"];
        Assert.Equal("pageSwitcher", savedInstance.Mode);
        Assert.False(savedInstance.ShowPageNumbers);

        var putPanelToggle = await panelClient.PutAsync(
            "/deck/instances/widget:dock-1",
            new StringContent("""{"showPageNumbers":true}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, putPanelToggle.StatusCode);
        Assert.True(store.Load().StreamDeck.Instances["widget:dock-1"].ShowPageNumbers);

        var putPhysical = await desktop.PutAsync(
            "/deck/instances/streamdeck:SERIAL-1",
            new StringContent("""{"mode":"pageSwitcher"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, putPhysical.StatusCode);

        var putPhysicalNumbers = await desktop.PutAsync(
            "/deck/instances/streamdeck:SERIAL-1",
            new StringContent("""{"showPageNumbers":false}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, putPhysicalNumbers.StatusCode);
    }

    private sealed class FixedFocusScreenTime(string focused) : Nexus.Service.Activity.IScreenTimeProvider
    {
        public event Action? FocusChanged;
        public Nexus.Service.Models.Activity.FocusSession? GetCurrentSession() =>
            string.IsNullOrEmpty(focused) ? null : new Nexus.Service.Models.Activity.FocusSession { Id = "1", Name = focused };
        public IReadOnlyList<Nexus.Service.Models.Activity.AppUsage> GetTodayUsage() => Array.Empty<Nexus.Service.Models.Activity.AppUsage>();
        public void Raise() => FocusChanged?.Invoke();
    }

    private sealed class SteppableTimeProvider : TimeProvider
    {
        private long _ticks = TimeSpan.FromSeconds(10).Ticks;
        public override long GetTimestamp() => _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
    }

    [Fact]
    public void DeckAppPresetSwitcher_SkipsPageSwitcherInstances()
    {
        using var factory = new StubDeviceHostFactory();
        _ = factory.CreateClient();
        var store = factory.Services.GetRequiredService<IConfigStore>();
        var hub = factory.Services.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>();
        var activator = factory.Services.GetRequiredService<DeckPresetActivator>();
        var presetId = "p-bound";
        var otherId = "p-other";
        store.Update(s =>
        {
            s.StreamDeck.Presets.Clear();
            s.StreamDeck.Presets.Add(new DeckPreset
            {
                Id = presetId,
                Name = "Bound",
                Cols = 2,
                Rows = 2,
                Apps = new List<PresetAppBinding> { new() { Id = "proc:chrome", Name = "chrome", ProcessName = "chrome" } },
            });
            s.StreamDeck.Presets.Add(new DeckPreset { Id = otherId, Name = "Other", Cols = 2, Rows = 2 });
            s.StreamDeck.Instances["widget:switcher"] = new DeckInstance { Mode = "pageSwitcher", ActivePresetId = otherId };
            s.StreamDeck.Instances["widget:normal"] = new DeckInstance { Mode = "custom", ActivePresetId = otherId };
        });

        var clock = new SteppableTimeProvider();
        using var switcher = new DeckAppPresetSwitcher(store, new FixedFocusScreenTime("chrome"), hub, activator, clock);
        switcher.Tick();
        clock.Advance(Nexus.Service.Lighting.AppPresetFocusTracker.Dwell + TimeSpan.FromSeconds(1));
        switcher.Tick();

        Assert.Equal(otherId, store.Load().StreamDeck.Instances["widget:switcher"].ActivePresetId);
        Assert.Equal(presetId, store.Load().StreamDeck.Instances["widget:normal"].ActivePresetId);
    }

    [Fact]
    public void PanelDeviceRegistry_EnsureY70Widget_And_RemoveWidgetType_HandleDockedWidgets()
    {
        using var factory = new StubDeviceHostFactory();
        _ = factory.CreateClient();
        var registry = factory.Services.GetRequiredService<PanelDeviceRegistry>();
        var y70 = registry.Allocate("Y70", new PanelDeviceCapabilities { Surface = PanelSurfaces.Y70 });
        registry.Patch(y70.Id, new PanelDevicePatch
        {
            Layout = new PanelLayoutDto
            {
                LayoutSchemaVersion = 2,
                Surface = PanelSurfaces.Y70,
                Pages = { new PanelPageDto { Id = "p1" } },
                Docked = new PanelWidgetDto { Id = "dock-app", Type = "deck", Size = "2x2", Col = 0, Row = 0 },
                ImmersiveOnLoadWidgetId = "dock-app",
            },
        });

        Assert.Equal(Y70WidgetPlacement.AlreadyPresent, registry.EnsureY70Widget("deck", "2x2", out _));
        Assert.Equal(Y70WidgetPlacement.Placed, registry.EnsureY70Widget("app:com.example.other", "2x2", out _));
        var placed = Assert.Single(registry.Get(y70.Id)!.Layout!.Pages[0].Widgets);
        Assert.Equal((0, 2), (placed.Col, placed.Row));

        var changed = registry.RemoveWidgetType("deck");
        Assert.Contains(y70.Id, changed);
        var after = registry.Get(y70.Id)!.Layout!;
        Assert.Null(after.Docked);
        Assert.Null(after.ImmersiveOnLoadWidgetId);
    }

    [Fact]
    public void PresetPackage_RoundTrips_DockedWidgets_PageIcons_And_LegacyPresets()
    {
        var withDock = new PanelPreset
        {
            Id = "preset-dock",
            Name = "Docked Preset",
            Layout = new PanelLayoutDto
            {
                LayoutSchemaVersion = 2,
                Surface = PanelSurfaces.Monitor,
                ActivePageId = "p1",
                Pages =
                {
                    new PanelPageDto { Id = "p1", Icon = new DeckIcon { Kind = "lucide", Value = "Gauge" } },
                    new PanelPageDto { Id = "p2", Icon = new DeckIcon { Kind = "lucide", Value = "Home" } },
                },
                Docked = new PanelWidgetDto { Id = "d1", Type = "deck", Size = "4x1", Col = 2, Row = 2 },
            },
        };
        var bytes = Nexus.Service.Profiles.PresetPackage.WritePanel(withDock, "panel-1", PanelSurfaces.Monitor, null);
        using var ms = new System.IO.MemoryStream(bytes);
        var read = Nexus.Service.Profiles.PresetPackage.Read(ms, Nexus.Service.Profiles.PresetPackageKind.Panel, PanelSurfaces.Monitor);
        Assert.True(read.Ok);
        var roundTripped = read.Manifest!.Panel!.Layout!;
        Assert.Equal("Gauge", roundTripped.Pages[0].Icon?.Value);
        Assert.Equal("Home", roundTripped.Pages[1].Icon?.Value);
        var dock = roundTripped.Docked!;
        Assert.Equal(("d1", "4x1", 2, 2), (dock.Id, dock.Size, dock.Col, dock.Row));

        var legacy = new PanelPreset
        {
            Id = "preset-legacy",
            Name = "Legacy Preset",
            Layout = new PanelLayoutDto
            {
                LayoutSchemaVersion = 2,
                Surface = PanelSurfaces.Monitor,
                Pages = { new PanelPageDto { Id = "p1", Widgets = { new PanelWidgetDto { Id = "w1", Type = "clock", Size = "2x2", Col = 0, Row = 0 } } } },
            },
        };
        var legacyBytes = Nexus.Service.Profiles.PresetPackage.WritePanel(legacy, "panel-1", PanelSurfaces.Monitor, null);
        using var legacyMs = new System.IO.MemoryStream(legacyBytes);
        var legacyRead = Nexus.Service.Profiles.PresetPackage.Read(legacyMs, Nexus.Service.Profiles.PresetPackageKind.Panel, PanelSurfaces.Monitor);
        Assert.True(legacyRead.Ok);
        Assert.Null(legacyRead.Manifest!.Panel!.Layout!.Docked);
        Assert.Null(legacyRead.Manifest.Panel.Layout.Pages[0].Icon);
    }
}
