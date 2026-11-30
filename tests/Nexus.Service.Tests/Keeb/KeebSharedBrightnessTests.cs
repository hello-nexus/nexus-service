using System.Collections.Generic;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Peripherals.Hyte.Keeb;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.Keeb;

/// <summary>The keeb has one brightness: cards, the stream level and the one-time fold of the old two values.</summary>
public class KeebSharedBrightnessTests
{
    private const string Hub = "keeb:TESTKEEB";

    private static NexusSettings Settings(int firmware, int keys, int underglow)
    {
        var s = new NexusSettings();
        s.Keeb.FirmwareLighting.Brightness = firmware;
        s.Devices.LightingDevicePrefs[Hub + ":keys"] = new LightingDevicePreference { Brightness = keys };
        s.Devices.LightingDevicePrefs[Hub + ":underglow"] = new LightingDevicePreference { Brightness = underglow };
        return s;
    }

    [Fact]
    public void Every_card_shows_the_shared_level_whatever_the_stored_zone_levels_are()
    {
        var cards = KeebLightingDeviceProvider.BuildCards(Hub, KeebKeyMap.Ansi, Settings(firmware: 4, keys: 100, underglow: 70));

        Assert.Equal(2, cards.Count);
        Assert.All(cards, c => Assert.Equal(4, c.Brightness));
    }

    [Fact]
    public void A_custom_partition_shows_the_shared_level_on_every_zone()
    {
        var settings = Settings(firmware: 35, keys: 100, underglow: 100);
        settings.Devices.ZonePartitions[Hub] = new List<ZoneDef>
        {
            new() { Name = "A", Slices = { new ZoneSlice { Segment = 0, Start = 0, Count = 40 } } },
            new() { Name = "B", Slices = { new ZoneSlice { Segment = 1, Start = 0, Count = KeebLayout.SurroundLedCount } } },
        };

        var cards = KeebLightingDeviceProvider.BuildCards(Hub, KeebKeyMap.Ansi, settings);

        Assert.Equal(2, cards.Count);
        Assert.All(cards, c => Assert.Equal(35, c.Brightness));
    }

    [Fact]
    public void The_zone_level_override_replaces_the_stored_zone_level_and_keeps_the_colour_trim()
    {
        var prefs = new Dictionary<string, LightingDevicePreference>
        {
            ["z"] = new() { Brightness = 20, AdjustRed = 0.5f },
        };
        var none = new List<string>();
        var master = new MasterLevel(1f, false);

        var plain = SegmentFrameComposer.ComputeBrightnessMul("z", none, none, prefs, master, out _);
        var shared = SegmentFrameComposer.ComputeBrightnessMul("z", none, none, prefs, master, out var adjust, zoneBrightness: 60);

        Assert.Equal(0.2, plain, 3);
        Assert.Equal(0.6, shared, 3);
        Assert.False(adjust.IsIdentity);
    }

    [Theory]
    [InlineData(4, 100, 100, 4)]
    [InlineData(100, 100, 100, 100)]
    [InlineData(100, 40, 100, 40)]
    [InlineData(50, 50, 10, 25)]
    [InlineData(4, 50, 100, 2)]
    public void Fold_keeps_the_product_of_the_keys_level_and_the_firmware_level(int firmware, int keys, int underglow, int expected)
    {
        var doc = Settings(firmware, keys, underglow);

        KeebSharedBrightness.Apply(doc);

        Assert.Equal(expected, doc.Keeb.FirmwareLighting.Brightness);
    }

    [Fact]
    public void Fold_without_a_stored_keys_level_leaves_the_firmware_level()
    {
        var doc = new NexusSettings();
        doc.Keeb.FirmwareLighting.Brightness = 55;

        Assert.False(KeebSharedBrightness.Apply(doc));
        Assert.Equal(55, doc.Keeb.FirmwareLighting.Brightness);
    }
}
