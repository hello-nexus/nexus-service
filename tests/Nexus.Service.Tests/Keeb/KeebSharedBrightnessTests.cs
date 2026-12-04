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
        var s = new NexusSettings { FeaturesOnboardingCompleted = true };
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
        var doc = new NexusSettings { FeaturesOnboardingCompleted = true };
        doc.Keeb.FirmwareLighting.Brightness = 55;

        Assert.False(KeebSharedBrightness.Apply(doc));
        Assert.Equal(55, doc.Keeb.FirmwareLighting.Brightness);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("uncontrolled")]
    [InlineData("lighting off")]
    [InlineData("not onboarded")]
    public void Fold_leaves_the_firmware_level_when_the_keys_zone_never_scaled_what_the_user_saw(string why)
    {
        var doc = Settings(firmware: 80, keys: 0, underglow: 100);
        switch (why)
        {
            case "disabled": doc.Devices.DisabledLightingDevices.Add(Hub + ":keys"); break;
            case "uncontrolled": doc.Devices.UncontrolledLightingDevices.Add(Hub + ":keys"); break;
            case "lighting off": doc.Features.Lighting = false; break;
            default: doc.FeaturesOnboardingCompleted = false; break;
        }

        KeebSharedBrightness.Apply(doc);

        Assert.Equal(80, doc.Keeb.FirmwareLighting.Brightness);
        Assert.Equal(100, doc.KeebSharedBrightnessFoldPercent);
    }

    [Fact]
    public void A_controlled_keys_card_at_zero_folds_to_zero_because_the_keyboard_showed_black()
    {
        var doc = Settings(firmware: 80, keys: 0, underglow: 100);

        KeebSharedBrightness.Apply(doc);

        Assert.Equal(0, doc.Keeb.FirmwareLighting.Brightness);
    }

    [Fact]
    public void Folding_twice_changes_nothing_the_second_time()
    {
        var doc = Settings(firmware: 80, keys: 50, underglow: 100);

        Assert.True(KeebSharedBrightness.Apply(doc));
        Assert.Equal(40, doc.Keeb.FirmwareLighting.Brightness);
        Assert.Equal(100, doc.Devices.LightingDevicePrefs[Hub + ":keys"].Brightness);
        Assert.Equal(50, doc.KeebSharedBrightnessFoldPercent);

        Assert.False(KeebSharedBrightness.Apply(doc));
        Assert.Equal(40, doc.Keeb.FirmwareLighting.Brightness);
        Assert.Equal(50, doc.KeebSharedBrightnessFoldPercent);
    }

    [Fact]
    public void Several_keys_prefs_fold_the_first_keeb_by_id_whatever_the_insertion_order()
    {
        var a = Settings(firmware: 80, keys: 100, underglow: 100);
        a.Devices.LightingDevicePrefs.Clear();
        a.Devices.LightingDevicePrefs["keeb:B:keys"] = new LightingDevicePreference { Brightness = 10 };
        a.Devices.LightingDevicePrefs["keeb:A:keys"] = new LightingDevicePreference { Brightness = 50 };
        var b = Settings(firmware: 80, keys: 100, underglow: 100);
        b.Devices.LightingDevicePrefs.Clear();
        b.Devices.LightingDevicePrefs["keeb:A:keys"] = new LightingDevicePreference { Brightness = 50 };
        b.Devices.LightingDevicePrefs["keeb:B:keys"] = new LightingDevicePreference { Brightness = 10 };

        KeebSharedBrightness.Apply(a);
        KeebSharedBrightness.Apply(b);

        Assert.Equal(40, a.Keeb.FirmwareLighting.Brightness);
        Assert.Equal(40, b.Keeb.FirmwareLighting.Brightness);
    }

    [Fact]
    public void A_custom_partition_folds_the_first_zone_that_covers_the_keys()
    {
        var doc = Settings(firmware: 80, keys: 10, underglow: 100);
        doc.Devices.ZonePartitions[Hub] = new List<ZoneDef>
        {
            new() { Name = "Glow", Slices = { new ZoneSlice { Segment = 1, Start = 0, Count = KeebLayout.SurroundLedCount } } },
            new() { Name = "Keys", Slices = { new ZoneSlice { Segment = 0, Start = 0, Count = 87 } } },
        };
        doc.Devices.LightingDevicePrefs[Hub + ":z0"] = new LightingDevicePreference { Brightness = 20 };
        doc.Devices.LightingDevicePrefs[Hub + ":z1"] = new LightingDevicePreference { Brightness = 50 };

        KeebSharedBrightness.Apply(doc);

        Assert.Equal(40, doc.Keeb.FirmwareLighting.Brightness);
    }

    [Fact]
    public void A_profile_file_folds_the_recorded_factor_once_and_a_stamped_file_is_left_alone()
    {
        var file = new NexusSettings { SchemaVersion = 32 };
        file.Keeb.FirmwareLighting.Brightness = 80;

        Assert.True(KeebSharedBrightness.ApplyProfile(file, 50));
        Assert.Equal(40, file.Keeb.FirmwareLighting.Brightness);
        Assert.Equal(NexusSettings.CurrentSchemaVersion, file.SchemaVersion);

        Assert.False(KeebSharedBrightness.ApplyProfile(file, 50));
        Assert.Equal(40, file.Keeb.FirmwareLighting.Brightness);
    }

    [Fact]
    public void A_profile_file_is_gated_on_the_fold_schema_not_on_the_current_one()
    {
        var future = new NexusSettings { SchemaVersion = NexusSettings.CurrentSchemaVersion + 1 };
        future.Keeb.FirmwareLighting.Brightness = 80;
        var old = new NexusSettings { SchemaVersion = KeebSharedBrightness.SchemaVersion - 1 };
        old.Keeb.FirmwareLighting.Brightness = 80;

        Assert.False(KeebSharedBrightness.ApplyProfile(future, 50));
        Assert.Equal(80, future.Keeb.FirmwareLighting.Brightness);
        Assert.True(KeebSharedBrightness.ApplyProfile(old, 50));
        Assert.Equal(KeebSharedBrightness.SchemaVersion, old.SchemaVersion);
    }

    [Fact]
    public void A_preset_folds_its_own_keys_level_with_the_firmware_level_and_every_keeb_entry_follows()
    {
        var doc = Settings(firmware: 80, keys: 100, underglow: 100);
        doc.Lighting.LayoutPresets.Add(new LayoutPreset
        {
            Id = "a",
            Name = "A",
            DevicePrefs = new Dictionary<string, LightingDevicePreference>
            {
                [Hub + ":keys"] = new() { Brightness = 50 },
                [Hub + ":underglow"] = new() { Brightness = 10 },
                ["dev-1"] = new() { Brightness = 30 },
            },
        });
        doc.Lighting.LayoutPresets.Add(new LayoutPreset
        {
            Id = "b",
            Name = "B",
            DisabledDevices = new List<string> { Hub + ":keys" },
            DevicePrefs = new Dictionary<string, LightingDevicePreference>
            {
                [Hub + ":keys"] = new() { Brightness = 0 },
            },
        });

        KeebSharedBrightness.Apply(doc);

        var a = doc.Lighting.LayoutPresets[0].DevicePrefs!;
        Assert.Equal(40, a[Hub + ":keys"].Brightness);
        Assert.Equal(40, a[Hub + ":underglow"].Brightness);
        Assert.Equal(30, a["dev-1"].Brightness);
        Assert.Equal(80, doc.Lighting.LayoutPresets[1].DevicePrefs![Hub + ":keys"].Brightness);
    }
}
