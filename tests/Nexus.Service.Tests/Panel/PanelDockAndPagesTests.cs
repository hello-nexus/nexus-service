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
            Docked = new()
            {
                new PanelWidgetDto { Id = "dock-1", Type = "deck", Size = "4x1", Col = 2, Row = 2 },
            },
        };

        var appBytes = JsonSerializer.SerializeToUtf8Bytes(layout, AppJsonContext.Default.PanelLayoutDto);
        var fromApp = JsonSerializer.Deserialize(appBytes, AppJsonContext.Default.PanelLayoutDto)!;
        Assert.Single(fromApp.Docked!);
        Assert.Equal("dock-1", fromApp.Docked![0].Id);
        Assert.Equal("Gauge", fromApp.Pages[0].Icon?.Value);
        Assert.Equal("Home", fromApp.Pages[1].Icon?.Value);

        var cloned = PanelPresets.CloneLayout(layout)!;
        Assert.Single(cloned.Docked!);
        Assert.Equal("dock-1", cloned.Docked![0].Id);
        Assert.Equal("Gauge", cloned.Pages[0].Icon?.Value);
    }

    [Fact]
    public void Y70Placement_RespectsDockedCellsOnExistingAndNewPages()
    {
        var docked = new List<PanelWidgetDto>
        {
            new() { Id = "d1", Type = "deck", Size = "4x2", Col = 0, Row = 0 },
        };
        var pages = new List<PanelPageDto>();
        var first = new PanelWidgetDto { Id = "w1", Type = "clock", Size = "2x2" };

        Assert.True(Y70LayoutPlacement.Append(pages, first, "2x2", docked));
        Assert.Single(pages);
        Assert.Equal((0, 2), (first.Col, first.Row));

        // TryPlaceAt refuses a slot overlapping a docked widget.
        var clash = new PanelWidgetDto { Id = "w2", Type = "media", Size = "2x2" };
        Assert.False(Y70LayoutPlacement.TryPlaceAt(pages, clash, "2x2", 0, 0, docked));
        Assert.True(Y70LayoutPlacement.TryPlaceAt(pages, clash, "2x2", 2, 2, docked));

        // When docked widgets cover the whole grid, Append returns false rather than overlapping.
        var fullDock = new List<PanelWidgetDto>
        {
            new() { Id = "full", Type = "clock", Size = "4x16", Col = 0, Row = 0 },
        };
        Assert.False(Y70LayoutPlacement.Append(new List<PanelPageDto>(), new PanelWidgetDto { Id = "x", Type = "clock", Size = "2x2" }, "2x2", fullDock));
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
    public void PanelDeckRoutes_ResolvesDockedDeckWidgetAndPageSwitcherExtraSlots()
    {
        var layout = new PanelLayoutDto
        {
            Pages = { new PanelPageDto { Id = "p1" } },
            Docked = new()
            {
                new PanelWidgetDto { Id = "dock-deck", Type = "deck", Size = "4x1", Col = 2, Row = 2 },
            },
        };
        var extraDeck = new DeckConfig
        {
            Pages =
            {
                new DeckPage
                {
                    Slots =
                    {
                        new DeckSlot { Action = new DeckAction { Type = "openUrl", Url = "https://hyte.com" } },
                        new DeckSlot
                        {
                            Folder = new DeckFolder
                            {
                                Slots = { new DeckSlot { Action = new DeckAction { Type = "text", Text = "hi" } } },
                            },
                        },
                    },
                },
            },
        };
        var settings = new StreamDeckSettings();
        settings.Instances[DeckInstanceResolver.WidgetInstanceId("dock-deck")] = new DeckInstance
        {
            Mode = "pageSwitcher",
            PageSwitcherDeck = extraDeck,
        };

        var rootAction = PanelDeckRoutes.ResolveAction(layout, settings, new PanelDeckDispatchBody
        {
            DeviceId = "dev1",
            WidgetId = "dock-deck",
            Page = 0,
            Slot = 0,
        });
        Assert.Equal("https://hyte.com", rootAction?.Url);

        var nestedAction = PanelDeckRoutes.ResolveAction(layout, settings, new PanelDeckDispatchBody
        {
            DeviceId = "dev1",
            WidgetId = "dock-deck",
            Page = 0,
            FolderPath = new List<int> { 1 },
            Slot = 0,
        });
        Assert.Equal("hi", nestedAction?.Text);
    }

    [Fact]
    public void DeckPolicies_ScanDockedWidgetsAndPageSwitcherDeck()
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
        var layout = new PanelLayoutDto { Pages = { new PanelPageDto { Id = "p1" } }, Docked = new() { dockedWidget } };

        Assert.Single(DeckLayoutPolicy.PrivilegedActions(layout));
        Assert.Single(DeckActionPolicy.OsTouchingActions(layout));

        var settings = new NexusSettings();
        settings.StreamDeck.Instances["widget:d1"] = new DeckInstance
        {
            Mode = "pageSwitcher",
            PageSwitcherDeck = privilegedDeck,
        };
        Assert.Single(DeckActionPolicy.OsTouchingActions(settings));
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

        // PUT /deck/instances/{id}: widget accepts pageSwitcher + pageSwitcherDeck; physical streamdeck rejects it.
        var putWidget = await desktop.PutAsync(
            "/deck/instances/widget:dock-1",
            new StringContent(
                """{"mode":"pageSwitcher","pageSwitcherDeck":{"pages":[{"slots":[{"action":{"type":"hotkey","keys":"ctrl+alt+h"}}]}]}}""",
                Encoding.UTF8,
                "application/json"));
        Assert.Equal(HttpStatusCode.OK, putWidget.StatusCode);
        var savedInstance = store.Load().StreamDeck.Instances["widget:dock-1"];
        Assert.Equal("pageSwitcher", savedInstance.Mode);
        Assert.Equal("ctrl+alt+h", savedInstance.PageSwitcherDeck?.Pages[0].Slots[0].Action?.Keys);

        var putPhysical = await desktop.PutAsync(
            "/deck/instances/streamdeck:SERIAL-1",
            new StringContent("""{"mode":"pageSwitcher"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, putPhysical.StatusCode);

        // Panel caller (no desktop service token) cannot write privileged actions into pageSwitcherDeck.
        var putPanelPrivileged = await panelClient.PutAsync(
            "/deck/instances/widget:dock-2",
            new StringContent(
                """{"mode":"pageSwitcher","pageSwitcherDeck":{"pages":[{"slots":[{"action":{"type":"hotkey","keys":"ctrl+shift+p"}}]}]}}""",
                Encoding.UTF8,
                "application/json"));
        Assert.Equal(HttpStatusCode.Forbidden, putPanelPrivileged.StatusCode);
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
                Docked = new() { new PanelWidgetDto { Id = "dock-app", Type = "app:com.example.demo", Size = "4x2", Col = 0, Row = 0 } },
                ImmersiveOnLoadWidgetId = "dock-app",
            },
        });

        Assert.Equal(Y70WidgetPlacement.AlreadyPresent, registry.EnsureY70Widget("app:com.example.demo", "2x2", out _));
        Assert.Equal(Y70WidgetPlacement.Placed, registry.EnsureY70Widget("app:com.example.other", "2x2", out _));
        var placed = Assert.Single(registry.Get(y70.Id)!.Layout!.Pages[0].Widgets);
        Assert.Equal((0, 2), (placed.Col, placed.Row));

        var changed = registry.RemoveWidgetType("app:com.example.demo");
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
                Docked = new() { new PanelWidgetDto { Id = "d1", Type = "deck", Size = "4x1", Col = 2, Row = 2 } },
            },
        };
        var bytes = Nexus.Service.Profiles.PresetPackage.WritePanel(withDock, "panel-1", PanelSurfaces.Monitor, null);
        using var ms = new System.IO.MemoryStream(bytes);
        var read = Nexus.Service.Profiles.PresetPackage.Read(ms, Nexus.Service.Profiles.PresetPackageKind.Panel, PanelSurfaces.Monitor);
        Assert.True(read.Ok);
        var roundTripped = read.Manifest!.Panel!.Layout!;
        Assert.Equal("Gauge", roundTripped.Pages[0].Icon?.Value);
        Assert.Equal("Home", roundTripped.Pages[1].Icon?.Value);
        var dock = Assert.Single(roundTripped.Docked!);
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
