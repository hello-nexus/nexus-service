using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Deck;
using Nexus.Service.Persistence;
using Nexus.Service.Peripherals.StreamDeck;
using Xunit;

namespace Nexus.Service.Tests.Deck;

/// <summary>
/// NEX-629: every page of a multi-page deck gets auto prev/next keys at fit
/// time, so the key set a Stream Deck renders (the physical instance's fitted
/// config) matches the widget's. The stored preset is never rewritten.
/// </summary>
public sealed class DeckPageNavFitTests
{
    private static DeckSlot Labeled(string label) => new() { Label = label };

    private static StreamDeckSettings Settings(params List<DeckSlot>[] pages)
    {
        var deck = new DeckConfig();
        foreach (var slots in pages)
        {
            deck.Pages.Add(new DeckPage { Slots = slots });
        }
        var settings = new StreamDeckSettings();
        settings.Presets.Add(new DeckPreset { Id = "p", Name = "p", Cols = 4, Rows = 1, Deck = deck });
        settings.Instances["streamdeck:S1"] = new DeckInstance { ActivePresetId = "p" };
        settings.Instances["widget:w1"] = new DeckInstance { ActivePresetId = "p" };
        return settings;
    }

    private static string Describe(DeckConfig config) =>
        string.Join("|", config.Pages.Select(p => string.Join(",", p.Slots.Select(s =>
            s.Auto == true ? "<" + s.Action!.Op : s.Label ?? "_"))));

    [Fact]
    public void PhysicalDeck_EveryPageHasNavKeysAndDisplacedKeyMovesToAnExtraPage()
    {
        var settings = Settings(
            new List<DeckSlot> { Labeled("a"), Labeled("b"), Labeled("c"), Labeled("d") },
            new List<DeckSlot> { Labeled("e") });

        var fitted = DeckInstanceResolver.ResolveFittedConfig(settings, "streamdeck:S1", 4, 1, DeckTargetKind.Physical);

        Assert.Equal("a,b,c,<next|<prev,d,_,<next|<prev,e,_,_", Describe(fitted));
        var labels = fitted.Pages.SelectMany(p => p.Slots).Select(s => s.Label).Where(l => l is not null).ToList();
        Assert.Equal(new[] { "a", "b", "c", "d", "e" }, labels);
    }

    [Fact]
    public void WidgetAndPhysicalFitIdentically()
    {
        var settings = Settings(
            new List<DeckSlot> { Labeled("a") },
            new List<DeckSlot> { Labeled("b") },
            new List<DeckSlot> { Labeled("c") });

        var physical = DeckInstanceResolver.ResolveFittedConfig(settings, "streamdeck:S1", 4, 1, DeckTargetKind.Physical);
        var widget = DeckInstanceResolver.ResolveFittedConfig(settings, "widget:w1", 4, 1, DeckTargetKind.Widget);

        Assert.Equal("a,_,_,<next|<prev,b,_,<next|<prev,c,_,_", Describe(physical));
        Assert.Equal(Describe(physical), Describe(widget));
    }

    [Fact]
    public void SinglePageDeck_GetsNoNavKeys()
    {
        var settings = Settings(new List<DeckSlot> { Labeled("a"), Labeled("b"), Labeled("c"), Labeled("d") });

        var fitted = DeckInstanceResolver.ResolveFittedConfig(settings, "streamdeck:S1", 4, 1, DeckTargetKind.Physical);

        Assert.Equal("a,b,c,d", Describe(fitted));
    }

    [Fact]
    public void StoredPreset_IsNeverRewrittenByFitting()
    {
        var settings = Settings(
            new List<DeckSlot> { Labeled("a"), Labeled("b"), Labeled("c"), Labeled("d") },
            new List<DeckSlot> { Labeled("e") });

        _ = DeckInstanceResolver.ResolveFittedConfig(settings, "streamdeck:S1", 4, 1, DeckTargetKind.Physical);

        var stored = settings.Presets[0].Deck;
        Assert.Equal(2, stored.Pages.Count);
        Assert.All(stored.Pages.SelectMany(p => p.Slots), s => Assert.NotEqual(true, s.Auto));
        Assert.Equal(4, stored.Pages[0].Slots.Count);
    }

    [Fact]
    public void InputOnlyModel_HasNoKeyDisplays_ScreenedModelsDo()
    {
        Assert.False(StreamDeckModels.ByProductId(0x0086)!.HasKeyDisplays);
        Assert.All(StreamDeckModels.All.Where(m => m.Name != "Pedal"), m => Assert.True(m.HasKeyDisplays));
    }

    [Fact]
    public void DisplayLessSurface_KeepsAuthoredKeysOnEveryPage()
    {
        var settings = Settings(
            new List<DeckSlot> { Labeled("A"), Labeled("B"), Labeled("C") },
            new List<DeckSlot> { Labeled("D"), Labeled("E"), Labeled("F") });
        settings.Presets[0].Cols = 3;
        var pedal = StreamDeckModels.ByProductId(0x0086)!;

        var fitted = DeckInstanceResolver.ResolveFittedConfig(
            settings, "streamdeck:S1", pedal.Columns, pedal.Rows, DeckTargetKind.Physical, pedal.HasKeyDisplays);

        Assert.Equal("A,B,C|D,E,F", Describe(fitted));
    }
}
