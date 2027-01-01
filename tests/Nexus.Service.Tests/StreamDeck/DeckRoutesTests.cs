using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.Deck;
using Nexus.Service.Peripherals.StreamDeck;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;
using Nexus.Service.Tests.Integration;
using Xunit;

namespace Nexus.Service.Tests.StreamDeck;

/// <summary>
/// Host-wide deck presets/instances contract (src/Routes/DeckRoutes.cs, plan
/// deck-modes.md CONTRACT ADDENDUM). Every route here is LocalhostOnly.
/// </summary>
public sealed class DeckRoutesTests : IClassFixture<DeckRoutesHostFactory>
{
    private readonly DeckRoutesHostFactory _host;

    public DeckRoutesTests(DeckRoutesHostFactory host)
    {
        _host = host;
        _host.ResetSettings();
    }

    private (SharedHost factory, HttpClient client) Boot()
    {
        var client = _host.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _host.Services.GetRequiredService<TokenService>().Token);
        return (new SharedHost(_host.Services), client);
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    // ───────────────────────── presets ─────────────────────────

    [Fact]
    public async Task GetPresets_Empty_ReturnsAnEmptyList()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.GetAsync("/deck/presets");
            Assert.True(res.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal(0, doc.RootElement.GetProperty("presets").GetArrayLength());
        }
    }

    [Fact]
    public async Task CreatePreset_WithDeck_PersistsAndReturnsTheFullShape()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PostAsync("/deck/presets", Json(
                """{"name":"Discord","cols":5,"rows":3,"deck":{"pages":[{"slots":[{"label":"Mute"}]}]}}"""));
            Assert.True(res.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var preset = doc.RootElement.GetProperty("preset");
            Assert.Equal("Discord", preset.GetProperty("name").GetString());
            Assert.Equal(5, preset.GetProperty("cols").GetInt32());
            Assert.Equal(3, preset.GetProperty("rows").GetInt32());
            Assert.Equal(1, preset.GetProperty("pageCount").GetInt32());
            Assert.Equal("Mute", preset.GetProperty("deck").GetProperty("pages")[0].GetProperty("slots")[0].GetProperty("label").GetString());

            var id = preset.GetProperty("id").GetString();
            var store = factory.Services.GetRequiredService<IConfigStore>();
            Assert.Contains(store.Load().StreamDeck.Presets, p => p.Id == id);
        }
    }

    [Fact]
    public async Task CreatePreset_WithNoOptions_CreatesAnEmptyPresetWithOnePage()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PostAsync("/deck/presets", Json("""{"name":"Empty","cols":2,"rows":2}"""));
            Assert.True(res.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var preset = doc.RootElement.GetProperty("preset");
            Assert.Equal(1, preset.GetProperty("pageCount").GetInt32());
            var pages = preset.GetProperty("deck").GetProperty("pages");
            Assert.Equal(1, pages.GetArrayLength());
            Assert.Equal(0, pages[0].GetProperty("slots").GetArrayLength());
        }
    }

    [Fact]
    public async Task CreatePreset_Fresh_CreatesTheStockEssentialsDeckUnderTheGivenName()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PostAsync("/deck/presets", Json("""{"name":"Stock","cols":3,"rows":2,"fresh":true}"""));

            Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
            var created = factory.Services.GetRequiredService<IConfigStore>().Load().StreamDeck.Presets.Single();
            var (cols, rows, expected) = DeckDefaultPresets.EssentialsFor(3, 2);
            Assert.Equal("Stock", created.Name);
            Assert.Equal((cols, rows), (created.Cols, created.Rows));
            var ops = created.Deck.Pages[0].Slots.Select(s => s.Action?.SystemAction?.Op).ToList();
            Assert.Equal(expected.Pages[0].Slots.Select(s => s.Action?.SystemAction?.Op), ops);
            Assert.Contains("volumeDown", ops);
            Assert.Equal(6, created.Deck.Pages[0].Slots.Count);
            Assert.Null(created.TemplateId);
        }
    }

    [Fact]
    public async Task CreatePreset_Fresh_OnATooSmallGridFallsBackToTheSeedGrid()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PostAsync("/deck/presets", Json("""{"name":"Tiny","cols":1,"rows":1,"fresh":true}"""));

            Assert.True(res.IsSuccessStatusCode);
            var created = factory.Services.GetRequiredService<IConfigStore>().Load().StreamDeck.Presets.Single();
            Assert.Equal((2, 2), (created.Cols, created.Rows));
            Assert.Equal(4, created.Deck.Pages[0].Slots.Count(s => s.Action is not null));
        }
    }

    [Fact]
    public async Task CreatePreset_FreshWithAnotherSource_Returns400()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PostAsync("/deck/presets", Json("""{"name":"X","cols":2,"rows":2,"fresh":true,"deck":{"pages":[]}}"""));

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Empty(factory.Services.GetRequiredService<IConfigStore>().Load().StreamDeck.Presets);
        }
    }

    [Fact]
    public async Task CreatePreset_FreshFalse_StillCreatesTheBlankPreset()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PostAsync("/deck/presets", Json("""{"name":"Blank","cols":2,"rows":2,"fresh":false}"""));

            Assert.True(res.IsSuccessStatusCode);
            var created = factory.Services.GetRequiredService<IConfigStore>().Load().StreamDeck.Presets.Single();
            Assert.Empty(created.Deck.Pages[0].Slots);
        }
    }

    [Fact]
    public async Task CreatePreset_ColsAndRowsOutOfRange_AreClampedTo1And8()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PostAsync("/deck/presets", Json("""{"name":"Oversized","cols":99,"rows":0}"""));
            Assert.True(res.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var preset = doc.RootElement.GetProperty("preset");
            Assert.Equal(8, preset.GetProperty("cols").GetInt32());
            Assert.Equal(1, preset.GetProperty("rows").GetInt32());
        }
    }

    [Fact]
    public async Task CreatePreset_WithAZeroPageDeck_NormalizesToOnePage()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PostAsync("/deck/presets", Json("""{"name":"Empty","cols":3,"rows":2,"deck":{"pages":[]}}"""));
            Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal(1, doc.RootElement.GetProperty("preset").GetProperty("deck").GetProperty("pages").GetArrayLength());
        }
    }

    [Fact]
    public async Task CreatePreset_WithTemplateId_CreatesFromTheBundledTemplate()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PostAsync("/deck/presets", Json("""{"name":"","cols":0,"rows":0,"templateId":"discord"}"""));
            Assert.True(res.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var preset = doc.RootElement.GetProperty("preset");
            Assert.Equal("Discord", preset.GetProperty("name").GetString());
            Assert.Equal("discord", preset.GetProperty("templateId").GetString());
            Assert.Equal(5, preset.GetProperty("cols").GetInt32());
            Assert.Equal(3, preset.GetProperty("rows").GetInt32());
            Assert.True(preset.GetProperty("pageCount").GetInt32() > 0);
        }
    }

    [Fact]
    public async Task CreatePreset_WithUnknownTemplateId_Returns404()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PostAsync("/deck/presets", Json("""{"name":"","cols":0,"rows":0,"templateId":"no-such-template"}"""));
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }
    }

    [Fact]
    public async Task CreatePreset_WithTemplateId_NameCollision_SuffixesInstead()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var first = await client.PostAsync("/deck/presets", Json("""{"name":"","cols":0,"rows":0,"templateId":"discord"}"""));
            Assert.True(first.IsSuccessStatusCode);
            var second = await client.PostAsync("/deck/presets", Json("""{"name":"","cols":0,"rows":0,"templateId":"discord"}"""));
            Assert.True(second.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
            Assert.Equal("Discord 2", doc.RootElement.GetProperty("preset").GetProperty("name").GetString());
        }
    }

    [Fact]
    public async Task CreatePreset_WithMoreThanOneOption_Returns400()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PostAsync("/deck/presets", Json(
                """{"name":"Bad","cols":2,"rows":2,"deck":{"pages":[{"slots":[]}]},"templateId":"discord"}"""));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }
    }

    [Fact]
    public async Task CreatePreset_CopyOfPresetId_DeepCopiesTheSourceDeck()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var created = await client.PostAsync("/deck/presets", Json(
                """{"name":"Source","cols":2,"rows":2,"deck":{"pages":[{"slots":[{"label":"A"}]}]}}"""));
            using var createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
            var sourceId = createdDoc.RootElement.GetProperty("preset").GetProperty("id").GetString();

            var copied = await client.PostAsync("/deck/presets", Json($$"""{"name":"Copy","cols":2,"rows":2,"copyOfPresetId":"{{sourceId}}"}"""));
            Assert.True(copied.IsSuccessStatusCode);
            using var copyDoc = JsonDocument.Parse(await copied.Content.ReadAsStringAsync());
            Assert.Equal("A", copyDoc.RootElement.GetProperty("preset").GetProperty("deck").GetProperty("pages")[0].GetProperty("slots")[0].GetProperty("label").GetString());

            // Independent copy: editing the source afterward must not affect it.
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s => s.StreamDeck.Presets.Find(p => p.Id == sourceId)!.Deck.Pages[0].Slots[0].Label = "Changed");
            var copyId = copyDoc.RootElement.GetProperty("preset").GetProperty("id").GetString();
            var copyPreset = store.Load().StreamDeck.Presets.Find(p => p.Id == copyId)!;
            Assert.Equal("A", copyPreset.Deck.Pages[0].Slots[0].Label);
        }
    }

    [Fact]
    public async Task CreatePreset_CopyOfUnknownPresetId_Returns404()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PostAsync("/deck/presets", Json("""{"name":"Copy","cols":2,"rows":2,"copyOfPresetId":"missing"}"""));
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }
    }

    [Theory]
    [InlineData("Gaming")]
    [InlineData("gaming")]
    [InlineData("  GAMING  ")]
    public async Task CreatePreset_NameCollidesCaseInsensitively_Returns409(string collidingName)
    {
        var (factory, client) = Boot();
        using (factory)
        {
            await client.PostAsync("/deck/presets", Json("""{"name":"Gaming","cols":2,"rows":2}"""));
            var res = await client.PostAsync("/deck/presets", Json($$"""{"name":"{{collidingName}}","cols":2,"rows":2}"""));
            Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        }
    }

    [Fact]
    public async Task CreatePreset_EmptyName_Returns400()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PostAsync("/deck/presets", Json("""{"name":"   ","cols":2,"rows":2}"""));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }
    }

    [Fact]
    public async Task CreatePreset_AtCap_Returns400()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s =>
            {
                for (var i = 0; i < 50; i++)
                {
                    s.StreamDeck.Presets.Add(new DeckPreset { Id = $"p-{i}", Name = $"Preset {i}", Cols = 2, Rows = 2 });
                }
            });

            var res = await client.PostAsync("/deck/presets", Json("""{"name":"OneMore","cols":2,"rows":2}"""));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }
    }

    [Fact]
    public async Task GetPreset_UnknownId_Returns404()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.GetAsync("/deck/presets/missing");
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }
    }

    [Fact]
    public async Task UpdatePreset_Name_RenamesOnly()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s => s.StreamDeck.Presets.Add(new DeckPreset { Id = "p1", Name = "Old", Cols = 2, Rows = 2 }));

            var res = await client.PutAsync("/deck/presets/p1", Json("""{"name":"New"}"""));
            Assert.True(res.IsSuccessStatusCode);
            Assert.Equal("New", store.Load().StreamDeck.Presets.Find(p => p.Id == "p1")!.Name);
        }
    }

    [Fact]
    public async Task UpdatePreset_Deck_ReplacesTheConfigTree()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s => s.StreamDeck.Presets.Add(new DeckPreset { Id = "p1", Name = "P", Cols = 2, Rows = 2 }));

            var res = await client.PutAsync("/deck/presets/p1", Json("""{"deck":{"pages":[{"slots":[{"label":"Edited"}]}]}}"""));
            Assert.True(res.IsSuccessStatusCode);
            Assert.Equal("Edited", store.Load().StreamDeck.Presets.Find(p => p.Id == "p1")!.Deck.Pages[0].Slots[0].Label);
        }
    }

    [Fact]
    public async Task UpdatePreset_TwoKeysOnOnePanelPage_SavesTheLaterOneWithoutAPage()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s => s.StreamDeck.Presets.Add(new DeckPreset { Id = "p1", Name = "P", Cols = 2, Rows = 2 }));

            var res = await client.PutAsync("/deck/presets/p1", Json(
                """{"deck":{"pages":[{"slots":[{"action":{"type":"panelPage","op":"goto","pageId":"a"}},{"action":{"type":"panelPage","op":"goto","pageId":"a"}}]}]}}"""));
            Assert.True(res.IsSuccessStatusCode);
            var slots = store.Load().StreamDeck.Presets.Find(p => p.Id == "p1")!.Deck.Pages[0].Slots;
            Assert.Equal("a", slots[0].Action!.PageId);
            Assert.Equal("", slots[1].Action!.PageId);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal("", doc.RootElement.GetProperty("preset").GetProperty("deck").GetProperty("pages")[0]
                .GetProperty("slots")[1].GetProperty("action").GetProperty("pageId").GetString());
        }
    }

    [Fact]
    public async Task CreatePreset_TwoKeysOnOnePanelPage_SavesTheLaterOneWithoutAPage()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PostAsync("/deck/presets", Json(
                """{"name":"Pages","cols":2,"rows":1,"deck":{"pages":[{"slots":[{"action":{"type":"panelPage","op":"goto","pageId":"a"}},{"action":{"type":"panelPage","op":"goto","pageId":"a"}}]}]}}"""));
            Assert.True(res.IsSuccessStatusCode);
            var slots = factory.Services.GetRequiredService<IConfigStore>().Load().StreamDeck.Presets.Find(p => p.Name == "Pages")!.Deck.Pages[0].Slots;
            Assert.Equal("a", slots[0].Action!.PageId);
            Assert.Equal("", slots[1].Action!.PageId);
        }
    }

    [Fact]
    public async Task UpdatePreset_ZeroPageDeck_NormalizesToOneEmptyPage()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s => s.StreamDeck.Presets.Add(new DeckPreset { Id = "p1", Name = "Old", Cols = 2, Rows = 2 }));
            Assert.Empty(store.Load().StreamDeck.Presets.Find(p => p.Id == "p1")!.Deck.Pages);

            var res = await client.PutAsync("/deck/presets/p1", Json("""{"name":"New"}"""));

            Assert.True(res.IsSuccessStatusCode);
            Assert.Single(store.Load().StreamDeck.Presets.Find(p => p.Id == "p1")!.Deck.Pages);
        }
    }

    [Fact]
    public async Task UpdatePreset_UnknownId_Returns404()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PutAsync("/deck/presets/missing", Json("""{"name":"X"}"""));
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }
    }

    [Fact]
    public async Task UpdatePreset_NameCollidesWithASibling_Returns409()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s =>
            {
                s.StreamDeck.Presets.Add(new DeckPreset { Id = "p1", Name = "One", Cols = 2, Rows = 2 });
                s.StreamDeck.Presets.Add(new DeckPreset { Id = "p2", Name = "Two", Cols = 2, Rows = 2 });
            });

            var res = await client.PutAsync("/deck/presets/p2", Json("""{"name":"One"}"""));
            Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        }
    }

    [Fact]
    public async Task UpdatePreset_RepaintsEveryPhysicalInstanceOnIt()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            var worker = factory.Services.GetRequiredService<StreamDeckConnectionWorker>();
            var mini = StreamDeckModels.ByProductId(0x0063)!;
            try
            {
                Assert.True(worker.SetSimulatedModel(mini.ProductId));
                var serial = worker.Surfaces[StreamDeckConnectionWorker.SimulatedKey].Serial;

                store.Update(s =>
                {
                    s.StreamDeck.Presets.Clear();
                    s.StreamDeck.Presets.Add(new DeckPreset
                    {
                        Id = "p1",
                        Name = "Repaint",
                        Cols = mini.Columns,
                        Rows = mini.Rows,
                        Deck = new DeckConfig { Pages = { new DeckPage { Slots = { new DeckSlot { Label = "Before", Color = "#ff0000" } } } } },
                    });
                    s.StreamDeck.Instances["streamdeck:" + serial] = new DeckInstance { Mode = "custom", ActivePresetId = "p1" };
                });
                // Seeds a stable baseline: OnSurfaceConnected already painted
                // the deck before the preset above existed, so its key
                // content and SetKeyImage count would otherwise reflect that
                // earlier state.
                worker.RefreshView(serial);
                var sim = (SimulatedStreamDeckSurface)worker.Surfaces[StreamDeckConnectionWorker.SimulatedKey];
                var callsBefore = sim.SetKeyImageCallCount;

                var hub = factory.Services.GetRequiredService<MultiplexHub>();
                using var tilesSub = hub.AddTestSubscription(PanelTopics.StreamDeckTiles);
                var topics = new List<string>();
                void OnBroadcast(string topic, ReadOnlyMemory<byte> _) => topics.Add(topic);
                hub.OnBroadcastForTest += OnBroadcast;
                try
                {
                    var res = await client.PutAsync("/deck/presets/p1", Json(
                        """{"deck":{"pages":[{"slots":[{"label":"After","color":"#00ff00"}]}]}}"""));
                    Assert.True(res.IsSuccessStatusCode);
                }
                finally
                {
                    hub.OnBroadcastForTest -= OnBroadcast;
                }

                Assert.True(sim.SetKeyImageCallCount > callsBefore, "PUT never repainted the physical deck");
                Assert.Contains(PanelTopics.StreamDeckTiles, topics);
            }
            finally
            {
                worker.ClearSimulatedModel();
            }
        }
    }

    [Fact]
    public async Task DeletePreset_ReassignsInstancesToTheFirstRemainingPreset()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s =>
            {
                s.StreamDeck.Presets.Add(new DeckPreset { Id = "p1", Name = "One", Cols = 2, Rows = 2 });
                s.StreamDeck.Presets.Add(new DeckPreset { Id = "p2", Name = "Two", Cols = 2, Rows = 2 });
                s.StreamDeck.Instances["widget:w1"] = new DeckInstance { Mode = "custom", ActivePresetId = "p1" };
            });

            var res = await client.DeleteAsync("/deck/presets/p1");
            Assert.True(res.IsSuccessStatusCode);

            var settings = store.Load().StreamDeck;
            Assert.DoesNotContain(settings.Presets, p => p.Id == "p1");
            Assert.Equal("p2", settings.Instances["widget:w1"].ActivePresetId);
        }
    }

    [Theory]
    [InlineData("p2", "p3")]
    [InlineData("p3", "p2")]
    public async Task DeletePreset_ReassignsInstancesToTheNextThenThePreviousPreset(string deleted, string expected)
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s =>
            {
                s.StreamDeck.Presets.Add(new DeckPreset { Id = "p1", Name = "One", Cols = 2, Rows = 2 });
                s.StreamDeck.Presets.Add(new DeckPreset { Id = "p2", Name = "Two", Cols = 2, Rows = 2 });
                s.StreamDeck.Presets.Add(new DeckPreset { Id = "p3", Name = "Three", Cols = 2, Rows = 2 });
                s.StreamDeck.Instances["widget:w1"] = new DeckInstance { Mode = "custom", ActivePresetId = deleted };
            });

            var res = await client.DeleteAsync($"/deck/presets/{deleted}");
            Assert.True(res.IsSuccessStatusCode);

            Assert.Equal(expected, store.Load().StreamDeck.Instances["widget:w1"].ActivePresetId);
        }
    }

    [Fact]
    public async Task DeletePreset_ReassignsAPhysicalInstance_ResetsNavAndRepaints()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            var worker = factory.Services.GetRequiredService<StreamDeckConnectionWorker>();
            var mini = StreamDeckModels.ByProductId(0x0063)!;
            try
            {
                Assert.True(worker.SetSimulatedModel(mini.ProductId));
                var serial = worker.Surfaces[StreamDeckConnectionWorker.SimulatedKey].Serial;

                store.Update(s =>
                {
                    s.StreamDeck.Presets.Clear();
                    s.StreamDeck.Presets.Add(new DeckPreset { Id = "p1", Name = "One", Cols = mini.Columns, Rows = mini.Rows });
                    s.StreamDeck.Presets.Add(new DeckPreset
                    {
                        Id = "p2",
                        Name = "Two",
                        Cols = mini.Columns,
                        Rows = mini.Rows,
                        Deck = new DeckConfig { Pages = { new DeckPage { Slots = { new DeckSlot { Label = "Two", Color = "#0000ff" } } } } },
                    });
                    s.StreamDeck.Instances["streamdeck:" + serial] = new DeckInstance { Mode = "custom", ActivePresetId = "p1" };
                });
                worker.RefreshView(serial);
                var sim = (SimulatedStreamDeckSurface)worker.Surfaces[StreamDeckConnectionWorker.SimulatedKey];
                var callsBefore = sim.SetKeyImageCallCount;

                var res = await client.DeleteAsync("/deck/presets/p1");
                Assert.True(res.IsSuccessStatusCode);

                Assert.Equal("p2", store.Load().StreamDeck.Instances["streamdeck:" + serial].ActivePresetId);
                Assert.True(sim.SetKeyImageCallCount > callsBefore, "DELETE never repainted the reassigned physical deck");
            }
            finally
            {
                worker.ClearSimulatedModel();
            }
        }
    }

    [Fact]
    public async Task DeletePreset_LastPresetInUse_Returns409()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s =>
            {
                s.StreamDeck.Presets.Add(new DeckPreset { Id = "p1", Name = "Only", Cols = 2, Rows = 2 });
                s.StreamDeck.Instances["widget:w1"] = new DeckInstance { Mode = "custom", ActivePresetId = "p1" };
            });

            var res = await client.DeleteAsync("/deck/presets/p1");
            Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
            Assert.Contains(store.Load().StreamDeck.Presets, p => p.Id == "p1");
        }
    }

    [Fact]
    public async Task DeletePreset_NotInUse_RemovesItEvenIfItIsTheLastOne()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s => s.StreamDeck.Presets.Add(new DeckPreset { Id = "p1", Name = "Only", Cols = 2, Rows = 2 }));

            var res = await client.DeleteAsync("/deck/presets/p1");
            Assert.True(res.IsSuccessStatusCode);
            Assert.Empty(store.Load().StreamDeck.Presets);
        }
    }

    // ───────────────────────── instances ─────────────────────────

    [Fact]
    public async Task GetInstances_ReturnsEveryPersistedRow()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s => s.StreamDeck.Instances["widget:w1"] = new DeckInstance { Mode = "custom", ActivePresetId = "p1" });

            var res = await client.GetAsync("/deck/instances");
            Assert.True(res.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal("p1", doc.RootElement.GetProperty("instances").GetProperty("widget:w1").GetProperty("activePresetId").GetString());
        }
    }

    [Fact]
    public async Task GetInstance_UnknownWidgetInstance_LazilyCreatesAnEssentialsPreset()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.GetAsync("/deck/instances/widget:fresh?cols=4&rows=2");
            Assert.True(res.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var presetId = doc.RootElement.GetProperty("instance").GetProperty("activePresetId").GetString();
            Assert.NotNull(presetId);

            var store = factory.Services.GetRequiredService<IConfigStore>();
            var preset = Assert.Single(store.Load().StreamDeck.Presets, p => p.Id == presetId);
            Assert.Equal((4, 2), (preset.Cols, preset.Rows));
            var slots = Assert.Single(preset.Deck.Pages).Slots;
            Assert.Equal(8, slots.Count);
            Assert.Equal(
                ["volumeDown", "volumeUp", "screenshot", "taskManager"],
                slots.Take(4).Select(sl => sl.Action!.SystemAction!.Op));
            Assert.All(slots.Skip(4), sl => Assert.Null(sl.Action));
            Assert.Equal("custom", store.Load().StreamDeck.Instances["widget:fresh"].Mode);
        }
    }

    [Fact]
    public async Task GetInstance_UnknownWidgetInstance_SkipsEmptyPresetsAndCreatesEssentials()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s => s.StreamDeck.Presets.Add(new DeckPreset { Id = "empty", Name = "Deck", Cols = 2, Rows = 2 }));

            var res = await client.GetAsync("/deck/instances/widget:fresh?cols=4&rows=1");
            Assert.True(res.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var presetId = doc.RootElement.GetProperty("instance").GetProperty("activePresetId").GetString();

            Assert.NotEqual("empty", presetId);
            var created = Assert.Single(store.Load().StreamDeck.Presets, p => p.Id == presetId);
            Assert.Equal(4, created.Deck.Pages[0].Slots.Count(sl => sl.Action is not null));
            Assert.Equal("Deck (widget)", created.Name);
            Assert.Equal(2, store.Load().StreamDeck.Presets.Count);
        }
    }

    [Fact]
    public async Task GetInstance_ExistingWidgetInstance_IsLeftUntouched()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s =>
            {
                s.StreamDeck.Presets.Add(new DeckPreset { Id = "empty", Name = "Deck", Cols = 2, Rows = 2 });
                s.StreamDeck.Instances["widget:old"] = new DeckInstance { Mode = "custom", ActivePresetId = "empty" };
            });

            var res = await client.GetAsync("/deck/instances/widget:old?cols=4&rows=1");
            Assert.True(res.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());

            Assert.Equal("empty", doc.RootElement.GetProperty("instance").GetProperty("activePresetId").GetString());
            Assert.Single(store.Load().StreamDeck.Presets);
            Assert.Empty(store.Load().StreamDeck.Presets[0].Deck.Pages.SelectMany(p => p.Slots));
        }
    }

    [Fact]
    public async Task GetInstance_UnknownWidgetInstance_JoinsTheFirstExistingPreset()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s =>
            {
                var withKey = () => new DeckConfig { Pages = { new DeckPage { Slots = { new DeckSlot { Label = "Key" } } } } };
                s.StreamDeck.Presets.Add(new DeckPreset { Id = "p1", Name = "First", Cols = 5, Rows = 3, Deck = withKey() });
                s.StreamDeck.Presets.Add(new DeckPreset { Id = "p2", Name = "Second", Cols = 5, Rows = 3, Deck = withKey() });
            });

            var res = await client.GetAsync("/deck/instances/widget:fresh");
            Assert.True(res.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal("p1", doc.RootElement.GetProperty("instance").GetProperty("activePresetId").GetString());
            Assert.Equal(2, store.Load().StreamDeck.Presets.Count);
        }
    }

    [Fact]
    public async Task GetInstance_UnknownWidgetInstance_DoesNotJoinAPresetAStreamDeckUses_AndCreatesEssentials()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s =>
            {
                s.StreamDeck.Presets.Add(new DeckPreset
                {
                    Id = "x", Name = "Stream Deck+", Cols = 4, Rows = 2,
                    Deck = new DeckConfig { Pages = { new DeckPage { Slots = { new DeckSlot { Label = "Key" } } } } },
                });
                s.StreamDeck.Instances["streamdeck:SN-1"] = new DeckInstance { Mode = "custom", ActivePresetId = "x" };
            });

            var res = await client.GetAsync("/deck/instances/widget:fresh?cols=4&rows=2");
            Assert.True(res.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var presetId = doc.RootElement.GetProperty("instance").GetProperty("activePresetId").GetString();

            Assert.NotEqual("x", presetId);
            var settings = store.Load().StreamDeck;
            var created = Assert.Single(settings.Presets, p => p.Id == presetId);
            Assert.Equal(
                ["volumeDown", "volumeUp", "screenshot", "taskManager"],
                created.Deck.Pages[0].Slots.Take(4).Select(sl => sl.Action!.SystemAction!.Op));
            Assert.Equal("x", settings.Instances["streamdeck:SN-1"].ActivePresetId);
            var x = Assert.Single(settings.Presets, p => p.Id == "x");
            Assert.Equal("Key", Assert.Single(x.Deck.Pages[0].Slots).Label);
        }
    }

    [Fact]
    public async Task GetInstance_UnknownWidgetInstance_SkipsEssentialsInUse_AndJoinsAnUnusedKeyedPreset()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s =>
            {
                DeckDefaultPresets.SeedOnce(s);
                s.StreamDeck.Instances["streamdeck:SN-1"] = new DeckInstance { Mode = "custom", ActivePresetId = DeckDefaultPresets.EssentialsId };
            });
            var presetCount = store.Load().StreamDeck.Presets.Count;

            var res = await client.GetAsync("/deck/instances/widget:fresh");
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());

            Assert.Equal(DeckDefaultPresets.MediaId, doc.RootElement.GetProperty("instance").GetProperty("activePresetId").GetString());
            Assert.Equal(presetCount, store.Load().StreamDeck.Presets.Count);
            Assert.Equal(DeckDefaultPresets.EssentialsId, store.Load().StreamDeck.Instances["streamdeck:SN-1"].ActivePresetId);
        }
    }

    /// <summary>A removed widget's row is never dropped, so it still holds its preset.</summary>
    [Fact]
    public async Task GetInstance_UnknownWidgetInstance_DoesNotJoinAnOrphanedWidgetRowsPreset()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s =>
            {
                s.StreamDeck.Presets.Add(new DeckPreset
                {
                    Id = "old", Name = "Old", Cols = 2, Rows = 2,
                    Deck = new DeckConfig { Pages = { new DeckPage { Slots = { new DeckSlot { Label = "Key" } } } } },
                });
                s.StreamDeck.Instances["widget:removed"] = new DeckInstance { Mode = "custom", ActivePresetId = "old" };
            });

            var res = await client.GetAsync("/deck/instances/widget:fresh");
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());

            Assert.NotEqual("old", doc.RootElement.GetProperty("instance").GetProperty("activePresetId").GetString());
            Assert.Equal(2, store.Load().StreamDeck.Presets.Count);
            Assert.Equal("old", store.Load().StreamDeck.Instances["widget:removed"].ActivePresetId);
        }
    }

    [Fact]
    public async Task GetInstance_UnknownStreamdeckInstance_Returns404()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.GetAsync("/deck/instances/streamdeck:NEVER-SEEN");
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }
    }

    [Fact]
    public async Task GetInstance_UnknownWidgetInstance_JoinsSeededEssentialsOverAnEarlierKeyedPreset()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s =>
            {
                s.StreamDeck.Presets.Add(new DeckPreset
                {
                    Id = "mine", Name = "Mine", Cols = 5, Rows = 3,
                    Deck = new DeckConfig { Pages = { new DeckPage { Slots = { new DeckSlot { Label = "Key" } } } } },
                });
                DeckDefaultPresets.SeedOnce(s);
                s.StreamDeck.Instances["widget:old"] = new DeckInstance { Mode = "custom", ActivePresetId = "mine" };
            });

            var res = await client.GetAsync("/deck/instances/widget:fresh");
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal(DeckDefaultPresets.EssentialsId, doc.RootElement.GetProperty("instance").GetProperty("activePresetId").GetString());
            Assert.Equal("mine", store.Load().StreamDeck.Instances["widget:old"].ActivePresetId);
        }
    }

    [Fact]
    public async Task GetInstance_UnknownWidgetInstance_WithEssentialsDeleted_FallsBackToTheFirstKeyedPreset()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s =>
            {
                DeckDefaultPresets.SeedOnce(s);
                s.StreamDeck.Presets.RemoveAll(p => p.Id == DeckDefaultPresets.EssentialsId);
            });

            var res = await client.GetAsync("/deck/instances/widget:fresh");
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal(DeckDefaultPresets.MediaId, doc.RootElement.GetProperty("instance").GetProperty("activePresetId").GetString());
        }
    }

    /// <summary>A Decks row can exist with no Instances row (a deck migrated or upserted before this route existed); GET must lazily create one, joining the first existing preset, instead of 404ing.</summary>
    [Fact]
    public async Task GetInstance_StreamdeckWithADecksRowButNoInstanceRow_LazilyJoinsTheFirstPreset()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            var mini = StreamDeckModels.ByProductId(0x0063)!;
            store.Update(s =>
            {
                s.StreamDeck.Decks["SN-ORPHAN"] = new PhysicalDeckSettings { ProductId = mini.ProductId };
                s.StreamDeck.Presets.Add(new DeckPreset { Id = "p1", Name = "First", Cols = 5, Rows = 3 });
            });

            var res = await client.GetAsync("/deck/instances/streamdeck:SN-ORPHAN");
            Assert.True(res.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal("p1", doc.RootElement.GetProperty("instance").GetProperty("activePresetId").GetString());
            Assert.Equal("p1", store.Load().StreamDeck.Instances["streamdeck:SN-ORPHAN"].ActivePresetId);
        }
    }

    /// <summary>Same orphaned-Decks-row case with no preset at all yet: seeds a fresh empty one sized to the persisted ProductId's model grid.</summary>
    [Fact]
    public async Task GetInstance_StreamdeckWithADecksRowButNoInstanceRow_AndNoPresets_SeedsAFreshOne()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            var mini = StreamDeckModels.ByProductId(0x0063)!;
            store.Update(s => s.StreamDeck.Decks["SN-ORPHAN"] = new PhysicalDeckSettings { ProductId = mini.ProductId });

            var res = await client.GetAsync("/deck/instances/streamdeck:SN-ORPHAN");
            Assert.True(res.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var presetId = doc.RootElement.GetProperty("instance").GetProperty("activePresetId").GetString();

            var preset = store.Load().StreamDeck.Presets.Find(p => p.Id == presetId);
            Assert.NotNull(preset);
            Assert.Equal((mini.Columns, mini.Rows), (preset!.Cols, preset.Rows));
        }
    }

    /// <summary>A simulated deck's Instances row must reappear across a disconnect (DELETE purges it) and reconnect - the fix must not be a one-time migration-style effect.</summary>
    [Fact]
    public async Task GetInstance_AfterSimulateDeleteAndReSimulate_InstanceRowExistsAgain()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var worker = factory.Services.GetRequiredService<StreamDeckConnectionWorker>();
            var mini = StreamDeckModels.ByProductId(0x0063)!;
            try
            {
                var firstConnect = await client.PostAsync("/streamdeck/dev/simulate", Json($"{{\"productId\":{mini.ProductId}}}"));
                Assert.True(firstConnect.IsSuccessStatusCode);
                var serial = worker.Surfaces[StreamDeckConnectionWorker.SimulatedKey].Serial;

                var firstGet = await client.GetAsync($"/deck/instances/streamdeck:{serial}");
                Assert.True(firstGet.IsSuccessStatusCode);

                Assert.True((await client.DeleteAsync("/streamdeck/dev/simulate")).IsSuccessStatusCode);
                var afterDelete = await client.GetAsync($"/deck/instances/streamdeck:{serial}");
                Assert.Equal(HttpStatusCode.NotFound, afterDelete.StatusCode);

                var reconnect = await client.PostAsync("/streamdeck/dev/simulate", Json($"{{\"productId\":{mini.ProductId}}}"));
                Assert.True(reconnect.IsSuccessStatusCode);
                var secondGet = await client.GetAsync($"/deck/instances/streamdeck:{serial}");
                Assert.True(secondGet.IsSuccessStatusCode);
            }
            finally
            {
                worker.ClearSimulatedModel();
            }
        }
    }

    [Fact]
    public async Task GetInstance_InvalidId_Returns400()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.GetAsync("/deck/instances/not-a-valid-prefix");
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }
    }

    [Fact]
    public async Task GetInstance_WidgetIdWithNonAsciiCharacters_Returns400()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.GetAsync($"/deck/instances/{Uri.EscapeDataString("widget:café")}");
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }
    }

    [Fact]
    public async Task PutInstance_ChangesModeAndActivePreset()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s => s.StreamDeck.Presets.Add(new DeckPreset { Id = "p1", Name = "One", Cols = 2, Rows = 2 }));

            var res = await client.PutAsync("/deck/instances/widget:w1", Json("""{"mode":"recentApps","activePresetId":"p1"}"""));
            Assert.True(res.IsSuccessStatusCode);

            var instance = store.Load().StreamDeck.Instances["widget:w1"];
            Assert.Equal("recentApps", instance.Mode);
            Assert.Equal("p1", instance.ActivePresetId);
        }
    }

    [Fact]
    public async Task PutInstance_LegacyFixedMode_StoresAsCustom()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s => s.StreamDeck.Presets.Add(new DeckPreset { Id = "p1", Name = "One", Cols = 2, Rows = 2 }));

            var res = await client.PutAsync("/deck/instances/widget:w1", Json("""{"mode":"fixed","activePresetId":"p1"}"""));
            Assert.True(res.IsSuccessStatusCode);

            var instance = store.Load().StreamDeck.Instances["widget:w1"];
            Assert.Equal("custom", instance.Mode);
        }
    }

    [Fact]
    public async Task PutInstance_InvalidMode_Returns400()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PutAsync("/deck/instances/widget:w1", Json("""{"mode":"sideways"}"""));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }
    }

    [Fact]
    public async Task PutInstance_UnknownActivePresetId_Returns404()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PutAsync("/deck/instances/widget:w1", Json("""{"activePresetId":"missing"}"""));
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }
    }

    // ───────────────────────── recent apps ─────────────────────────
    // RecentAppsService is a real hosted service on this full app host and
    // may add the test runner's own focused app to the ring in the
    // background, so these assert on the specific entries each test seeds
    // rather than on the ring being empty.

    [Fact]
    public async Task GetRecentApps_ReturnsSeededEntryAndExcluded()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            // GET /deck/recent-apps reads the live RecentAppsState, not
            // settings.json directly - RecentAppsService (stripped as a
            // hosted service on this test host) owns mirroring the two.
            var state = factory.Services.GetRequiredService<RecentAppsState>();
            state.Seed(new[] { new RecentApp { ProcessKey = "discord", Name = "Discord" } }, new[] { "steam" });

            var res = await client.GetAsync("/deck/recent-apps");
            Assert.True(res.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var apps = doc.RootElement.GetProperty("apps");
            Assert.Contains(System.Linq.Enumerable.Range(0, apps.GetArrayLength()), i => apps[i].GetProperty("processKey").GetString() == "discord");
            var excluded = doc.RootElement.GetProperty("excluded");
            Assert.Contains(System.Linq.Enumerable.Range(0, excluded.GetArrayLength()), i => excluded[i].GetString() == "steam");
        }
    }

    [Fact]
    public async Task PutRecentAppsExcluded_RemovesAlreadyRingedMatch()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            var state = factory.Services.GetRequiredService<RecentAppsState>();
            state.Seed(new[] { new RecentApp { ProcessKey = "notion", Name = "Notion" } }, Array.Empty<string>());

            var res = await client.PutAsync("/deck/recent-apps/excluded", Json("""{"processKeys":["notion"]}"""));
            Assert.True(res.IsSuccessStatusCode);

            // The route force-persists immediately (unlike the focus-driven
            // ring, this is an explicit user edit), so settings.json already
            // reflects it by the time the response returns.
            Assert.Contains("notion", state.ExcludedSnapshot());
            Assert.DoesNotContain(state.RingSnapshot(), a => a.ProcessKey == "notion");
            var settings = store.Load().StreamDeck;
            Assert.Contains("notion", settings.RecentAppsExcluded);
            Assert.DoesNotContain(settings.RecentApps, a => a.ProcessKey == "notion");
        }
    }

    [Fact]
    public async Task DeleteRecentApps_RemovesSeededEntry()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            var state = factory.Services.GetRequiredService<RecentAppsState>();
            state.Seed(new[] { new RecentApp { ProcessKey = "figma", Name = "Figma" } }, Array.Empty<string>());

            var res = await client.DeleteAsync("/deck/recent-apps");
            Assert.True(res.IsSuccessStatusCode);
            Assert.DoesNotContain(state.RingSnapshot(), a => a.ProcessKey == "figma");
            Assert.DoesNotContain(store.Load().StreamDeck.RecentApps, a => a.ProcessKey == "figma");
        }
    }

    [Fact]
    public async Task ActivateRecentApp_UnknownProcessKey_Returns404()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PostAsync("/deck/recent-apps/activate", Json("""{"processKey":"never-seen-app"}"""));
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }
    }

    // ───────────────────────── App Aware bindings ─────────────────────────

    [Fact]
    public async Task PutPresetApps_BindsAndReturnsSummary()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s => s.StreamDeck.Presets.Add(new DeckPreset { Id = "p1", Name = "Discord", Cols = 3, Rows = 2 }));

            var res = await client.PutAsync("/deck/presets/p1/apps", Json("""{"apps":[{"id":"proc:discord","name":"Discord"}]}"""));
            Assert.True(res.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var apps = doc.RootElement.GetProperty("preset").GetProperty("apps");
            Assert.Equal(1, apps.GetArrayLength());
            Assert.Equal("discord", apps[0].GetProperty("processName").GetString());

            var stored = store.Load().StreamDeck.Presets.Find(p => p.Id == "p1");
            Assert.Single(stored!.Apps!);
        }
    }

    [Fact]
    public async Task PutPresetApps_UnknownPreset_Returns404()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PutAsync("/deck/presets/missing/apps", Json("""{"apps":[]}"""));
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }
    }

    [Fact]
    public async Task PutPresetApps_AppAlreadyBoundElsewhere_Returns409AndLeavesBothPresetsUnchanged()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s =>
            {
                s.StreamDeck.Presets.Add(new DeckPreset
                {
                    Id = "p1",
                    Name = "Discord",
                    Cols = 3,
                    Rows = 2,
                    Apps = new System.Collections.Generic.List<PresetAppBinding> { new() { Id = "proc:discord", Name = "Discord", ProcessName = "discord" } },
                });
                s.StreamDeck.Presets.Add(new DeckPreset { Id = "p2", Name = "Other", Cols = 3, Rows = 2 });
            });

            var res = await client.PutAsync("/deck/presets/p2/apps", Json("""{"apps":[{"id":"proc:discord","name":"Discord"}]}"""));
            Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal("app_already_bound", doc.RootElement.GetProperty("msg").GetString());

            Assert.Null(store.Load().StreamDeck.Presets.Find(p => p.Id == "p2")!.Apps);
        }
    }

    [Fact]
    public async Task PutPresetApps_RebindingToAnotherPreset_UnbindsTheFirst()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var store = factory.Services.GetRequiredService<IConfigStore>();
            store.Update(s =>
            {
                s.StreamDeck.Presets.Add(new DeckPreset
                {
                    Id = "p1",
                    Name = "Discord",
                    Cols = 3,
                    Rows = 2,
                    Apps = new System.Collections.Generic.List<PresetAppBinding> { new() { Id = "proc:discord", Name = "Discord", ProcessName = "discord" } },
                });
                s.StreamDeck.Presets.Add(new DeckPreset { Id = "p2", Name = "Other", Cols = 3, Rows = 2 });
            });

            // Unbind p1 first (an empty apps list), then bind the same app on p2 - not a clash since p1 no longer claims it.
            var unbind = await client.PutAsync("/deck/presets/p1/apps", Json("""{"apps":[]}"""));
            Assert.True(unbind.IsSuccessStatusCode);

            var res = await client.PutAsync("/deck/presets/p2/apps", Json("""{"apps":[{"id":"proc:discord","name":"Discord"}]}"""));
            Assert.True(res.IsSuccessStatusCode);

            Assert.Empty(store.Load().StreamDeck.Presets.Find(p => p.Id == "p1")!.Apps!);
            Assert.Single(store.Load().StreamDeck.Presets.Find(p => p.Id == "p2")!.Apps!);
        }
    }
}
