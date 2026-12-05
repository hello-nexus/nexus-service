using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Deck;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Panel;
using Nexus.Service.Peripherals.StreamDeck;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;
using Nexus.Service.Tests.StreamDeck;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Xunit;
using static Nexus.Service.Tests.StreamDeck.DeckTestHelpers;
using static Nexus.Service.Tests.Widgets.AppActions.AppActionTestSupport;

namespace Nexus.Service.Tests.Widgets.AppActions;

/// <summary>Display pages run the registry's own preset switch; deck pages run the worker's own SetNav over a simulated deck.</summary>
public sealed class PanelPageActionsTests : IDisposable
{
    private static readonly StreamDeckModel Mini = StreamDeckModels.ByProductId(0x0063)!;
    private const string Serial = "sim-0001";

    private readonly InMemoryConfigStore _store = new();
    private readonly MultiplexHub _hub = new();
    private readonly PanelDeviceRegistry _panels;
    private readonly StreamDeckConnectionWorker _worker;
    private readonly AppActionRegistry _registry = new();
    private readonly IServiceProvider _services;
    private readonly string _panelId;

    public PanelPageActionsTests()
    {
        _panels = new PanelDeviceRegistry(_store);
        _panelId = _panels.Allocate("Desk Panel", null).Id;
        _panels.CreatePreset(_panelId, "Work", out _);
        _panels.CreatePreset(_panelId, "Play", out _);

        var gate = new DeviceControlGate(_store);
        gate.SetEnabled("streamdeck", true);
        _store.Update(s =>
        {
            s.StreamDeck.Decks[Serial] = new PhysicalDeckSettings
            {
                Name = "Desk Deck",
                LegacyDeck = new DeckConfig { Pages = { new DeckPage(), new DeckPage(), new DeckPage() } },
            };
            ActivateLegacyDeck(s, Serial);
        });
        _worker = new StreamDeckConnectionWorker(
            new FakeWorkerHidEnumerator(), new HardwarePresence(new FixedUsbEnumerator()), gate, _store, new FakeDeckActionExecutor(),
            NewTestKeyRenderer(), _hub, new FakeSensorProvider(), new SimulatedStreamDeckSurface(Mini, Serial));
        _worker.Tick();

        PanelPageActions.RegisterAll(_registry);
        _services = new ServiceCollection()
            .AddSingleton(_panels).AddSingleton(_hub).AddSingleton<IConfigStore>(_store).AddSingleton(_worker)
            .AddSingleton(sp => new AppDeviceIds(sp.GetRequiredService<IConfigStore>()))
            .BuildServiceProvider();
    }

    public void Dispose() => _worker.Dispose();

    private static string WithLocal(string args, bool local) =>
        args.TrimEnd('}') + (args.Length > 2 ? "," : "") + $"\"__local\":{(local ? "true" : "false")}}}";

    private Task<System.Text.Json.JsonElement?> AsLocal(string action, string args) =>
        Call(_registry, _services, action, WithLocal(args, true));

    private async Task<string> DeckId()
    {
        var list = await AsLocal("streamdeck.pages", "{}");
        return Assert.Single(list!.Value.GetProperty("decks").EnumerateArray()).GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task Panel_pages_lists_each_panel_with_its_saved_presets_and_the_loaded_one()
    {
        var result = await Call(_registry, _services, "panel.pages");

        var panel = Assert.Single(result!.Value.GetProperty("panels").EnumerateArray());
        Assert.Equal(_panelId, panel.GetProperty("id").GetString());
        Assert.Equal("Desk Panel", panel.GetProperty("name").GetString());
        var pages = panel.GetProperty("pages").EnumerateArray().ToArray();
        Assert.Equal(new[] { "Work", "Play" }, pages.Select(p => p.GetProperty("name").GetString()));
        Assert.Equal(pages[1].GetProperty("id").GetString(), panel.GetProperty("activePageId").GetString());
    }

    [Fact]
    public async Task Activating_a_page_loads_that_preset_and_announces_the_panel_change()
    {
        var topics = new ConcurrentBag<string>();
        _hub.OnBroadcastForTest += (topic, _) => topics.Add(topic);
        using var sub = _hub.AddTestSubscription(PanelTopics.PanelDevice);
        var work = _panels.ListPresets(_panelId)!.Presets[0].Id;

        var result = await Call(_registry, _services, "panel.activatePage", $"{{\"panel\":\"{_panelId}\",\"page\":\"{work}\"}}");

        Assert.True(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal(work, _panels.ListPresets(_panelId)!.ActiveId);
        Assert.Contains(PanelTopics.PanelDevice, topics);
    }

    [Theory]
    [InlineData("{\"page\":\"x\"}", "missing panel")]
    [InlineData("{\"panel\":\"x\"}", "missing page")]
    [InlineData("{\"panel\":\"nope\",\"page\":\"x\"}", "unknown panel")]
    public async Task Activating_rejects_missing_and_unknown_ids(string args, string message)
    {
        var result = await Call(_registry, _services, "panel.activatePage", args);

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal(message, result.Value.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Activating_an_unknown_page_leaves_the_loaded_preset_alone()
    {
        var before = _panels.ListPresets(_panelId)!.ActiveId;

        var result = await Call(_registry, _services, "panel.activatePage", $"{{\"panel\":\"{_panelId}\",\"page\":\"nope\"}}");

        Assert.Equal("unknown page", result!.Value.GetProperty("message").GetString());
        Assert.Equal(before, _panels.ListPresets(_panelId)!.ActiveId);
    }

    [Fact]
    public async Task Deck_list_has_an_opaque_id_never_the_serial_and_the_page_position()
    {
        var result = await AsLocal("streamdeck.pages", "{}");

        var deck = Assert.Single(result!.Value.GetProperty("decks").EnumerateArray());
        Assert.DoesNotContain(Serial, result.Value.GetRawText());
        Assert.Matches("^[0-9a-f]{16}$", deck.GetProperty("id").GetString()!);
        Assert.Equal("Desk Deck", deck.GetProperty("name").GetString());
        Assert.True(deck.GetProperty("connected").GetBoolean());
        Assert.Equal(0, deck.GetProperty("page").GetInt32());
        Assert.Equal(3, deck.GetProperty("pageCount").GetInt32());
    }

    [Fact]
    public async Task SetPage_moves_the_deck_to_the_page_the_nav_route_would()
    {
        var id = await DeckId();

        var result = await AsLocal("streamdeck.setPage", $"{{\"deck\":\"{id}\",\"page\":2}}");

        Assert.True(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal("2", result.Value.GetProperty("applied").GetString());
        Assert.Equal(2, _worker.GetCurrentPage(Serial));
        Assert.Empty(_worker.GetFolderPath(Serial));
    }

    [Fact]
    public async Task SetPage_refuses_a_page_past_the_end_instead_of_clamping_it()
    {
        var id = await DeckId();

        var result = await AsLocal("streamdeck.setPage", $"{{\"deck\":\"{id}\",\"page\":3}}");

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal("page must be below the deck's page count (3)", result.Value.GetProperty("message").GetString());
        Assert.Equal(0, _worker.GetCurrentPage(Serial));
    }

    [Theory]
    [InlineData("{\"page\":1}", "missing deck")]
    [InlineData("{\"deck\":\"nope\",\"page\":1}", "unknown deck")]
    [InlineData("{\"deck\":\"x\"}", "page must be a whole number from 0")]
    [InlineData("{\"deck\":\"x\",\"page\":-1}", "page must be a whole number from 0")]
    [InlineData("{\"deck\":\"x\",\"page\":1.5}", "page must be a whole number from 0")]
    [InlineData("{\"deck\":\"x\",\"page\":\"1\"}", "page must be a whole number from 0")]
    [InlineData("{\"deck\":\"x\",\"page\":1e999}", "page must be a whole number from 0")]
    public async Task SetPage_rejects_bad_arguments(string args, string message)
    {
        var result = await AsLocal("streamdeck.setPage", args);

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal(message, result.Value.GetProperty("message").GetString());
        Assert.Equal(0, _worker.GetCurrentPage(Serial));
    }

    [Fact]
    public async Task The_serial_is_not_accepted_in_place_of_the_opaque_id()
    {
        var result = await AsLocal("streamdeck.setPage", $"{{\"deck\":\"{Serial}\",\"page\":1}}");

        Assert.Equal("unknown deck", result!.Value.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("streamdeck.pages", "{}")]
    [InlineData("streamdeck.setPage", "{\"deck\":\"x\",\"page\":1}")]
    public async Task Deck_actions_answer_only_a_caller_on_this_pc_like_the_routes_they_mirror(string action, string args)
    {
        var withoutFlag = await Call(_registry, _services, action, args);
        var notLocal = await Call(_registry, _services, action, WithLocal(args, false));

        foreach (var result in new[] { withoutFlag, notLocal })
        {
            Assert.False(result!.Value.GetProperty("ok").GetBoolean());
            Assert.Equal("Stream Deck pages can only be changed from this PC", result.Value.GetProperty("message").GetString());
        }
        Assert.Equal(0, _worker.GetCurrentPage(Serial));
    }
}
