using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Deck;
using Nexus.Service.Peripherals.StreamDeck;
using Xunit;

namespace Nexus.Service.Tests.StreamDeck;

public sealed class StreamDeckPageKeysTests
{
    [Theory]
    [InlineData(0x0084, true, 4)] // Plus: touch strip
    [InlineData(0x00c6, true, 6)] // Plus XL: touch strip
    [InlineData(0x009a, true, 0)] // Neo: touch keys
    [InlineData(0x2b18, false, 2)] // Galleon K100 SD: dials, no touch strip
    [InlineData(0x00aa, false, 2)] // Studio: dials, no screen
    public void Off_AppliesOnDecksThatPageAnotherWay(int productId, bool swipe, int encoders)
    {
        var model = StreamDeckModels.ByProductId(productId)!;
        Assert.Equal(new PageKeysOff(swipe, encoders), model.PageKeysOffFor("off"));
        Assert.Null(model.PageKeysOffFor("auto"));
        Assert.Null(model.PageKeysOffFor(null));
        Assert.Null(model.PageKeysOffFor("bogus"));
    }

    [Theory]
    [InlineData(0x0080)] // MK.2: keys only
    [InlineData(0x006c)] // XL: keys only
    [InlineData(0x0086)] // Pedal: no key images
    public void Off_NeverAppliesOnDecksWithoutAnotherWayToPage(int productId)
    {
        Assert.Null(StreamDeckModels.ByProductId(productId)!.PageKeysOffFor("off"));
    }

    [Fact]
    public void Galleon_GetsPageKeysBack_WhenItsPageDialIsChanged()
    {
        var off = StreamDeckModels.ByProductId(0x2b18)!.PageKeysOffFor("off")!;
        var deck = new DeckConfig { Pages = { Page("a", DeckDialTypes.Page), Page("b", null) } };

        var withDial = DeckConfigNavigation.FitToGrid(3, 4, deck, 3, 4, DeckTargetKind.Physical, pageKeysOff: off);
        Assert.DoesNotContain(withDial.Pages[0].Slots, s => s.Auto == true);

        deck.Pages[0].Dials![0].Action!.Type = DeckDialTypes.Volume;
        var changed = DeckConfigNavigation.FitToGrid(3, 4, deck, 3, 4, DeckTargetKind.Physical, pageKeysOff: off);
        Assert.Contains(changed.Pages[0].Slots, s => s.Auto == true && s.Action?.Op == "next");
    }

    [Theory]
    [InlineData(0x2b18)] // Galleon K100 SD: no swipe
    [InlineData(0x0084)] // Plus: touch strip
    public void Off_DropsArrows_OnAPageWithAStackedPageDial(int productId)
    {
        var off = StreamDeckModels.ByProductId(productId)!.PageKeysOffFor("off")!;
        var stacked = new DeckPage
        {
            Slots = { new DeckSlot { Label = "a" } },
            Dials = new List<DeckDial>
            {
                new() { Stack = new List<DeckDial> { new() { Action = new DeckDialAction { Type = DeckDialTypes.Volume } }, new() { Action = new DeckDialAction { Type = DeckDialTypes.Page } } } },
            },
        };
        var deck = new DeckConfig { Pages = { stacked, Page("b", null) } };

        Assert.True(DeckConfigNavigation.TurnsWithoutPageKeys(stacked, off));
        var fitted = DeckConfigNavigation.FitToGrid(3, 4, deck, 3, 4, DeckTargetKind.Physical, pageKeysOff: off);
        Assert.DoesNotContain(fitted.Pages[0].Slots, s => s.Auto == true);

        var auto = DeckConfigNavigation.FitToGrid(3, 4, deck, 3, 4, DeckTargetKind.Physical);
        Assert.Contains(auto.Pages[0].Slots, s => s.Auto == true && s.Action?.Op == "next");
    }

    [Fact]
    public void Galleon_Off_KeepsArrows_OnAPageWithoutAPageDial()
    {
        var off = StreamDeckModels.ByProductId(0x2b18)!.PageKeysOffFor("off")!;
        var noPage = new DeckPage
        {
            Slots = { new DeckSlot { Label = "a" } },
            Dials = new List<DeckDial>
            {
                new() { Action = new DeckDialAction { Type = DeckDialTypes.Page }, Stack = new List<DeckDial> { new() { Action = new DeckDialAction { Type = DeckDialTypes.Volume } }, new() { Action = new DeckDialAction { Type = DeckDialTypes.Volume } } } },
            },
        };
        Assert.False(DeckConfigNavigation.TurnsWithoutPageKeys(noPage, off));
        Assert.False(DeckConfigNavigation.TurnsWithoutPageKeys(Page("b", null), off));
    }

    [Fact]
    public void KeyInAFreedSlot_MovesToAnExtraPage_WhenTheArrowsComeBack()
    {
        // A full first page: with Off the last slot is the user's; back on Automatic it moves to a chunk of its own.
        var slots = new List<DeckSlot>();
        for (var i = 0; i < 8; i++)
        {
            slots.Add(new DeckSlot { Label = $"k{i}" });
        }
        var deck = new DeckConfig { Pages = { new DeckPage { Slots = slots }, new DeckPage { Slots = { new DeckSlot { Label = "p2" } } } } };
        var plus = StreamDeckModels.ByProductId(0x0084)!;

        var off = DeckConfigNavigation.FitToGrid(4, 2, deck, 4, 2, DeckTargetKind.Physical, pageKeysOff: plus.PageKeysOffFor("off"));
        Assert.Equal("k7", off.Pages[0].Slots[7].Label);

        var auto = DeckConfigNavigation.FitToGrid(4, 2, deck, 4, 2, DeckTargetKind.Physical);
        var labels = auto.Pages.SelectMany(p => p.Slots).Select(s => s.Label).ToList();
        Assert.Contains("k7", labels);
        Assert.Contains("p2", labels);
    }

    private static DeckPage Page(string label, string? dialType) => new()
    {
        Slots = { new DeckSlot { Label = label } },
        Dials = dialType is null ? null : new List<DeckDial> { new() { Action = new DeckDialAction { Type = dialType } } },
    };
}
