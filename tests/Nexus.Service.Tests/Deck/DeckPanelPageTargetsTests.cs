using System.Collections.Generic;
using Nexus.Service.Deck;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.Deck;

public sealed class DeckPanelPageTargetsTests
{
    private static DeckSlot Goto(string? pageId, string? deviceId = null, string? label = null) =>
        new() { Label = label, Action = new DeckAction { Type = "panelPage", Op = "goto", PageId = pageId, DeviceId = deviceId } };

    private static DeckConfig Deck(params List<DeckSlot>[] pages)
    {
        var deck = new DeckConfig();
        foreach (var slots in pages)
        {
            deck.Pages.Add(new DeckPage { Slots = slots });
        }
        return deck;
    }

    [Fact]
    public void FirstKeyKeepsThePage_LaterKeysChooseAPage()
    {
        var folder = new DeckSlot { Folder = new DeckFolder { Slots = new() { Goto("p2"), Goto("p1") } } };
        var deck = Deck(new List<DeckSlot> { Goto("p1", label: "First"), folder }, new List<DeckSlot> { Goto("p1"), Goto("p3") });

        Assert.True(DeckPanelPageTargets.ClearDuplicates(deck));

        Assert.Equal("p1", deck.Pages[0].Slots[0].Action!.PageId);
        Assert.Equal("p2", folder.Folder!.Slots[0].Action!.PageId);
        Assert.Equal("", folder.Folder.Slots[1].Action!.PageId);
        Assert.Equal("", deck.Pages[1].Slots[0].Action!.PageId);
        Assert.Equal("p3", deck.Pages[1].Slots[1].Action!.PageId);
    }

    [Fact]
    public void AKeyComesBeforeTheKeysInItsFolder()
    {
        var folder = new DeckSlot { Action = null, Folder = new DeckFolder { Slots = new() { Goto("p1") } } };
        var deck = Deck(new List<DeckSlot> { folder, Goto("p1") });

        DeckPanelPageTargets.ClearDuplicates(deck);

        Assert.Equal("p1", folder.Folder!.Slots[0].Action!.PageId);
        Assert.Equal("", deck.Pages[0].Slots[1].Action!.PageId);
    }

    [Fact]
    public void OtherPanelsStepKeysAndUnsetKeysAreLeftAlone()
    {
        var step = new DeckSlot { Action = new DeckAction { Type = "panelPage", Op = "next" } };
        var deck = Deck(new List<DeckSlot> { Goto("p1"), Goto("p1", deviceId: "other"), step, step, Goto(""), Goto(""), Goto(null) });

        Assert.False(DeckPanelPageTargets.ClearDuplicates(deck));

        Assert.Equal("p1", deck.Pages[0].Slots[1].Action!.PageId);
        Assert.Null(deck.Pages[0].Slots[6].Action!.PageId);
    }

    [Fact]
    public void ASecondPassChangesNothing()
    {
        var deck = Deck(new List<DeckSlot> { Goto("p1"), Goto("p1") });

        Assert.True(DeckPanelPageTargets.ClearDuplicates(deck));
        Assert.False(DeckPanelPageTargets.ClearDuplicates(deck));
    }

    [Fact]
    public void EachPresetIsItsOwnDeck()
    {
        var settings = new NexusSettings();
        settings.StreamDeck.Presets.Add(new DeckPreset { Id = "a", Deck = Deck(new List<DeckSlot> { Goto("p1") }) });
        settings.StreamDeck.Presets.Add(new DeckPreset { Id = "b", Deck = Deck(new List<DeckSlot> { Goto("p1"), Goto("p1") }) });

        Assert.True(DeckPanelPageTargets.ClearDuplicates(settings));

        Assert.Equal("p1", settings.StreamDeck.Presets[0].Deck.Pages[0].Slots[0].Action!.PageId);
        Assert.Equal("p1", settings.StreamDeck.Presets[1].Deck.Pages[0].Slots[0].Action!.PageId);
        Assert.Equal("", settings.StreamDeck.Presets[1].Deck.Pages[0].Slots[1].Action!.PageId);
    }
}
