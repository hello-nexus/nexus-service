using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Devices;
using Nexus.Service.Lighting.Mappings;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Models.Devices;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Nexus.Service.Tests.Integration;

namespace Nexus.Service.Tests.Profiles;

/// <summary>Shared fixtures: an MS-7E56 board as a real install stores it, with the header wiring a user builds on top.</summary>
internal static class WiringFixture
{
    public const string Board = "openrgb-s-7E5600000001";
    public const string Serial = "7E5600000001";
    public const string Header = Board + "-1";
    public const string AbsentHeader = "openrgb-s-0BSENT000002-0";
    public const string Keyboard = "keeb:hub-K1";

    /// <summary>The fixture's settings.json: four headers seeded at the 60 default, nothing wired, as a fresh install leaves them.</summary>
    public static NexusSettings PriorState()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "msi761-ms7e56-four-zone", "settings.json");
        return JsonSerializer.Deserialize(File.ReadAllText(path), PersistenceJsonContext.Default.NexusSettings)!;
    }

    /// <summary>The same board with two fans chained on header 1, a mapping on the first fan's card, a resized header 2, and a header on a board this PC lacks.</summary>
    public static NexusSettings Wired()
    {
        var s = PriorState();
        var d = s.Devices;
        d.PortChains[Header + ":seg0"] = [new ChainEntry { Key = "generic:fan", LedCount = 24 }, new ChainEntry { Key = "generic:fan", LedCount = 24 }];
        d.ZoneLedCounts[Header] = 48;
        d.ZonePartitions[Header] =
        [
            new ZoneDef { Name = "Fan 1", Slices = [new ZoneSlice { Segment = 0, Start = 0, Count = 24 }] },
            new ZoneDef { Name = "Fan 2", Slices = [new ZoneSlice { Segment = 0, Start = 24, Count = 24 }] },
        ];
        d.AppliedMappings[Header + ":z0"] = new AppliedMappingRef { Source = "file", Name = "Ring fan", ContentHash = "abc" };
        d.LedGroups[Header + ":z1"] = [new MappingGroup { Name = "Outer" }];
        d.DeviceLedOverrides[Header] = [new SegmentLedOverride { Segment = 0, LedIndex = 3, Disabled = true }];
        d.DeviceAspectRatios[Header] = 1.5f;
        d.ZoneLedCounts[Board + "-2"] = 30;
        d.ZoneLedCounts[AbsentHeader] = 90;
        d.PortChains[AbsentHeader + ":seg0"] = [new ChainEntry { Key = "generic:strip", LedCount = 90 }];
        return s;
    }

    public static readonly string[] LiveCards = [Board + "-0", Header, Board + "-2", Board + "-3", Keyboard];

    public const string Galleon = "galleon-sd:SN-G1";
    public const string Lancool = "slv3:AA11BB22";

    /// <summary>One structure per header, as the split motherboard registers them: the port's id is its card's id.</summary>
    public static List<DeviceStructure> Headers() =>
        [.. new[] { Board + "-0", Header, Board + "-2", Board + "-3" }.Select(id => Single(id, id, 60, resizable: true))];

    public static DeviceStructure Single(string deviceId, string zoneId, int leds, bool resizable = false) => new()
    {
        DeviceId = deviceId,
        Name = deviceId,
        Segments = [new StructureSegment { Index = 0, Name = "Port", LedCount = leds, FrameLedCount = leds, Resizable = resizable }],
        DefaultZones = [new DefaultZoneDef { Id = zoneId, Name = zoneId, Slices = [new ZoneSlice { Segment = 0, Start = 0, Count = leds }] }],
    };

    /// <summary>This PC: the four headers, a keyboard card no structure owns, and whatever <paramref name="extra"/> adds.</summary>
    public static WiringPresence Presence(NexusSettings live, params DeviceStructure[] extra) =>
        WiringPresence.From(Headers().Concat(extra), live, [Keyboard]);

    public static void AddKeyboardWiring(DevicesSettings d)
    {
        d.DeviceLedOverrides[Keyboard] = [new SegmentLedOverride { Segment = 0, LedIndex = 7, U = 0.5f, V = 0.5f }];
        d.LedGroups[Keyboard] = [new MappingGroup { Name = "WASD" }];
    }
}

public class DeviceWiringBackupTests
{
    private static DeviceWiring CaptureOf(NexusSettings s)
    {
        return DeviceWiringBackup.Capture(new FixedStore(s))!;
    }

    [Theory]
    [InlineData("openrgb-s-7E5600000001-1:seg0", "openrgb-s-7E5600000001-1")]
    [InlineData("openrgb-s-7E5600000001-1:z3", "openrgb-s-7E5600000001-1")]
    [InlineData("openrgb-s-7E5600000001-1", "openrgb-s-7E5600000001-1")]
    [InlineData("smarthub:ABC:port2", "smarthub:ABC:port2")]
    public void StripOwnedSuffix_strips_only_chain_and_partition_suffixes(string key, string owner)
    {
        Assert.Equal(owner, DeviceWiringBackup.StripOwnedSuffix(key));
    }

    [Fact]
    public void Presence_owns_provider_shaped_default_cards_by_their_structures_device_id()
    {
        var live = WiringFixture.PriorState();
        var p = WiringFixture.Presence(live,
            WiringFixture.Single(WiringFixture.Galleon, WiringFixture.Galleon + ":leds", 82),
            WiringFixture.Single(WiringFixture.Lancool, WiringFixture.Lancool + ":lancool217", 44));

        Assert.Equal(WiringFixture.Galleon, p.OwnerOf(WiringFixture.Galleon + ":leds"));
        Assert.Equal(WiringFixture.Lancool, p.OwnerOf(WiringFixture.Lancool + ":lancool217"));
        Assert.Equal(WiringFixture.Header, p.OwnerOf(WiringFixture.Header + ":z1"));
        Assert.Equal(WiringFixture.Header, p.OwnerOf(WiringFixture.Header + ":seg0"));
        Assert.Equal(WiringFixture.Keyboard, p.OwnerOf(WiringFixture.Keyboard));
        Assert.Contains(WiringFixture.Galleon, p.Devices);
        Assert.DoesNotContain(WiringFixture.Galleon + ":leds", p.Devices);
    }

    [Theory]
    [InlineData("galleon-sd:SN-G1", "galleon-sd:SN-G1:leds", false)]
    [InlineData("galleon-sd:SN-G1", "galleon-sd:SN-G1:leds", true)]
    [InlineData("openrgb-s-B0ARD0000003", "openrgb-s-B0ARD0000003-0", true)]
    [InlineData("slv3:AA11BB22", "slv3:AA11BB22:lancool217", false)]
    public void A_file_saved_on_the_default_partition_restores_onto_a_device_since_split(string deviceId, string defaultCard, bool withBareId)
    {
        var saved = WiringFixture.PriorState();
        saved.Devices.AppliedMappings[defaultCard] = new AppliedMappingRef { Name = "Default card" };
        saved.Devices.LedGroups[defaultCard] = [new MappingGroup { Name = "Ring" }];
        if (withBareId)
        {
            saved.Devices.DeviceLedOverrides[deviceId] = [new SegmentLedOverride { Segment = 0, LedIndex = 2, Disabled = true }];
        }
        var file = CaptureOf(saved);
        var live = WiringFixture.PriorState();
        live.Devices.ZonePartitions[deviceId] =
        [
            new ZoneDef { Name = "A", Slices = [new ZoneSlice { Segment = 0, Start = 0, Count = 40 }] },
            new ZoneDef { Name = "B", Slices = [new ZoneSlice { Segment = 0, Start = 40, Count = 40 }] },
        ];
        live.Devices.AppliedMappings[deviceId + ":z1"] = new AppliedMappingRef { Name = "Split" };
        var device = WiringFixture.Single(deviceId, defaultCard, 80);
        var presence = WiringFixture.Presence(live, device);
        Assert.Equal([deviceId + ":z0", deviceId + ":z1"], presence.Zones[deviceId]);

        var result = DeviceWiringBackup.Restore(live, file, presence, keepLayouts: false);

        Assert.Empty(result.Absent);
        Assert.Contains(deviceId, result.RestoredIds);
        Assert.False(live.Devices.ZonePartitions.ContainsKey(deviceId));
        Assert.False(live.Devices.AppliedMappings.ContainsKey(deviceId + ":z1"));
        Assert.Equal("Default card", live.Devices.AppliedMappings[defaultCard].Name);
        Assert.Equal("Ring", Assert.Single(live.Devices.LedGroups[defaultCard]).Name);
        Assert.Equal(withBareId, live.Devices.DeviceLedOverrides.ContainsKey(deviceId));
    }

    [Fact]
    public void A_device_id_keeps_its_own_owner_even_when_another_structure_lists_it_as_a_zone()
    {
        var live = WiringFixture.PriorState();
        var parent = WiringFixture.Single("hub-1", "hub-1-port", 30);
        parent.DefaultZones.Add(new DefaultZoneDef { Id = "hub-1:child", Name = "child", Slices = [new ZoneSlice { Segment = 0, Start = 0, Count = 30 }] });
        var child = WiringFixture.Single("hub-1:child", "hub-1:child:leds", 30);

        var before = WiringPresence.From([parent, child], live, []);
        var after = WiringPresence.From([child, parent], live, []);

        Assert.Equal("hub-1:child", before.OwnerOf("hub-1:child"));
        Assert.Equal("hub-1:child", after.OwnerOf("hub-1:child"));
    }

    [Fact]
    public void Restore_reaches_devices_whose_cards_use_provider_suffixes()
    {
        var wired = WiringFixture.PriorState();
        var d = wired.Devices;
        d.DeviceLedOverrides[WiringFixture.Galleon] = [new SegmentLedOverride { Segment = 0, LedIndex = 4, Disabled = true }];
        d.DeviceAspectRatios[WiringFixture.Galleon] = 2.5f;
        d.LedGroups[WiringFixture.Galleon + ":leds"] = [new MappingGroup { Name = "Dials" }];
        d.DeviceLedOverrides[WiringFixture.Lancool] = [new SegmentLedOverride { Segment = 0, LedIndex = 1, U = 0.2f, V = 0.8f }];
        d.AppliedMappings[WiringFixture.Lancool + ":lancool217"] = new AppliedMappingRef { Name = "Lancool 217" };
        var file = CaptureOf(wired);
        var live = WiringFixture.PriorState();

        var result = DeviceWiringBackup.Restore(live, file, WiringFixture.Presence(live,
            WiringFixture.Single(WiringFixture.Galleon, WiringFixture.Galleon + ":leds", 82),
            WiringFixture.Single(WiringFixture.Lancool, WiringFixture.Lancool + ":lancool217", 44)), keepLayouts: false);

        Assert.Empty(result.Absent);
        Assert.Contains(WiringFixture.Galleon, result.RestoredIds);
        Assert.Contains(WiringFixture.Lancool, result.RestoredIds);
        Assert.Equal(4, Assert.Single(live.Devices.DeviceLedOverrides[WiringFixture.Galleon]).LedIndex);
        Assert.Equal(2.5f, live.Devices.DeviceAspectRatios[WiringFixture.Galleon]);
        Assert.Equal("Dials", Assert.Single(live.Devices.LedGroups[WiringFixture.Galleon + ":leds"]).Name);
        Assert.Single(live.Devices.DeviceLedOverrides[WiringFixture.Lancool]);
        Assert.Equal("Lancool 217", live.Devices.AppliedMappings[WiringFixture.Lancool + ":lancool217"].Name);
    }

    private static DeviceWiring FileWithHeaderAndKeyboard()
    {
        var wired = WiringFixture.Wired();
        WiringFixture.AddKeyboardWiring(wired.Devices);
        wired.Devices.LedGroups[WiringFixture.Keyboard] = [new MappingGroup { Name = "From file" }];
        return CaptureOf(wired);
    }

    [Fact]
    public void Only_unwired_fills_a_seeded_header_and_keeps_a_device_with_any_wiring()
    {
        foreach (var header in WiringFixture.Headers())
        {
            Nexus.Service.Lighting.Zones.ZoneSeedCounts.Note(header.DeviceId, 60);
        }
        var live = WiringFixture.PriorState();
        WiringFixture.AddKeyboardWiring(live.Devices);

        var result = DeviceWiringBackup.Restore(live, FileWithHeaderAndKeyboard(), WiringFixture.Presence(live), keepLayouts: false, onlyUnwired: true);

        Assert.Equal(4, result.Restored);
        Assert.Equal([WiringFixture.Keyboard], result.Kept);
        Assert.Equal([WiringFixture.AbsentHeader], result.Absent);
        Assert.Equal(48, live.Devices.ZoneLedCounts[WiringFixture.Header]);
        Assert.Equal(2, live.Devices.PortChains[WiringFixture.Header + ":seg0"].Count);
        Assert.Equal(30, live.Devices.ZoneLedCounts[WiringFixture.Board + "-2"]);
        Assert.Equal("WASD", Assert.Single(live.Devices.LedGroups[WiringFixture.Keyboard]).Name);
    }

    [Fact]
    public void Only_unwired_keeps_a_hand_set_count_and_a_count_no_detection_seeded()
    {
        var live = WiringFixture.PriorState();
        var handSet = WiringFixture.Board + "-2";
        var neverSeeded = "openrgb-s-UNSEEDED0001-0";
        Nexus.Service.Lighting.Zones.ZoneSeedCounts.Note(handSet, 60);
        live.Devices.ZoneLedCounts[handSet] = 45;
        live.Devices.ZoneLedCounts[neverSeeded] = 60;
        var saved = WiringFixture.PriorState();
        saved.Devices.ZoneLedCounts[handSet] = 30;
        saved.Devices.ZoneLedCounts[neverSeeded] = 90;

        var result = DeviceWiringBackup.Restore(live, CaptureOf(saved), WiringFixture.Presence(live, WiringFixture.Single("openrgb-s-UNSEEDED0001", neverSeeded, 60)),
            keepLayouts: false, onlyUnwired: true);

        Assert.Contains(handSet, result.Kept);
        Assert.Contains("openrgb-s-UNSEEDED0001", result.Kept);
        Assert.Equal(45, live.Devices.ZoneLedCounts[handSet]);
        Assert.Equal(60, live.Devices.ZoneLedCounts[neverSeeded]);
    }

    [Fact]
    public void Only_unwired_reads_a_nollie_port_at_its_own_seed_as_unwired()
    {
        // A Nollie seeds min(channel seed, port max): a 40-LED port seeds 40, not the OpenRGB 60.
        const string Nollie = "nollie:NL16-SYNTH01";
        var port = Nollie + ":ch1";
        var other = Nollie + ":ch2";
        Nexus.Service.Lighting.Zones.ZoneSeedCounts.Note(port, 40);
        Nexus.Service.Lighting.Zones.ZoneSeedCounts.Note(other, 40);
        var live = WiringFixture.PriorState();
        live.Devices.ZoneLedCounts[port] = 40;
        live.Devices.ZoneLedCounts[other] = 60;
        var saved = WiringFixture.PriorState();
        saved.Devices.ZoneLedCounts[port] = 32;
        saved.Devices.ZoneLedCounts[other] = 20;
        var presence = WiringFixture.Presence(live, WiringFixture.Single(port, port, 40), WiringFixture.Single(other, other, 40));

        var result = DeviceWiringBackup.Restore(live, CaptureOf(saved), presence, keepLayouts: false, onlyUnwired: true);

        Assert.Equal(32, live.Devices.ZoneLedCounts[port]);
        Assert.Equal(60, live.Devices.ZoneLedCounts[other]);
        Assert.Contains(other, result.Kept);
    }

    [Fact]
    public void Only_unwired_fills_a_partitioned_file_onto_an_unwired_header_and_leaves_its_card_state_alone()
    {
        Nexus.Service.Lighting.Zones.ZoneSeedCounts.Note(WiringFixture.Header, 60);
        var live = WiringFixture.PriorState();
        live.Devices.LightingDevicePrefs[WiringFixture.Header] = new LightingDevicePreference { Brightness = 10 };
        live.Lighting.DeviceLayouts[WiringFixture.Header] = new DeviceLayout { X = 222 };
        live.Lighting.DevicePins[WiringFixture.Header] = new DevicePin { Effect = "fire" };

        var result = DeviceWiringBackup.Restore(live, CaptureOf(WiringFixture.Wired()), WiringFixture.Presence(live), keepLayouts: false, onlyUnwired: true);

        Assert.True(result.Restored > 0);
        Assert.Equal(2, live.Devices.ZonePartitions[WiringFixture.Header].Count);
        Assert.Equal(10, live.Devices.LightingDevicePrefs[WiringFixture.Header].Brightness);
        Assert.Equal(222, live.Lighting.DeviceLayouts[WiringFixture.Header].X);
        Assert.Equal("fire", live.Lighting.DevicePins[WiringFixture.Header].Effect);
    }

    [Fact]
    public void Only_unwired_keeps_a_device_imported_before_detection_seeded_it()
    {
        // Seeds are noted per process on detection, so an import that runs first sees a count with no seed.
        const string Late = "openrgb-s-LATESEED0001-0";
        var live = WiringFixture.PriorState();
        live.Devices.ZoneLedCounts[Late] = 60;
        var saved = WiringFixture.PriorState();
        saved.Devices.ZoneLedCounts[Late] = 24;

        var result = DeviceWiringBackup.Restore(live, CaptureOf(saved), WiringFixture.Presence(live, WiringFixture.Single("openrgb-s-LATESEED0001", Late, 60)),
            keepLayouts: false, onlyUnwired: true);

        Assert.Contains("openrgb-s-LATESEED0001", result.Kept);
        Assert.Equal(60, live.Devices.ZoneLedCounts[Late]);
    }

    [Fact]
    public void Capture_copies_every_wiring_field_detached_from_the_live_settings()
    {
        var wired = WiringFixture.Wired();

        var w = CaptureOf(wired);

        Assert.Equal(48, w.ZoneLedCounts[WiringFixture.Header]);
        Assert.Equal(2, w.PortChains[WiringFixture.Header + ":seg0"].Count);
        Assert.Equal(2, w.ZonePartitions[WiringFixture.Header].Count);
        Assert.Equal("Ring fan", w.AppliedMappings[WiringFixture.Header + ":z0"].Name);
        Assert.Single(w.LedGroups[WiringFixture.Header + ":z1"]);
        Assert.Single(w.DeviceLedOverrides[WiringFixture.Header]);
        Assert.Equal(1.5f, w.DeviceAspectRatios[WiringFixture.Header]);
        w.PortChains[WiringFixture.Header + ":seg0"].Clear();
        Assert.Equal(2, wired.Devices.PortChains[WiringFixture.Header + ":seg0"].Count);
    }

    [Fact]
    public void Capture_of_an_unwired_install_is_null_so_the_file_gains_no_field()
    {
        var s = WiringFixture.PriorState();
        s.Devices.ZoneLedCounts.Clear();
        Assert.Null(DeviceWiringBackup.Capture(new FixedStore(s)));
    }

    [Fact]
    public void Restore_wires_present_devices_skips_absent_ones_and_keeps_every_other_devices_wiring()
    {
        var file = CaptureOf(WiringFixture.Wired());
        var live = WiringFixture.PriorState();
        WiringFixture.AddKeyboardWiring(live.Devices);
        // A header the file covers takes the file's state, even one rewired here since.
        live.Devices.ZoneLedCounts[WiringFixture.Board + "-3"] = 72;

        var result = DeviceWiringBackup.Restore(live, file, WiringFixture.Presence(live), keepLayouts: false);

        var d = live.Devices;
        Assert.Equal(48, d.ZoneLedCounts[WiringFixture.Header]);
        Assert.Equal(2, d.PortChains[WiringFixture.Header + ":seg0"].Count);
        Assert.Equal(2, d.ZonePartitions[WiringFixture.Header].Count);
        Assert.Equal("Ring fan", d.AppliedMappings[WiringFixture.Header + ":z0"].Name);
        Assert.Single(d.LedGroups[WiringFixture.Header + ":z1"]);
        Assert.Single(d.DeviceLedOverrides[WiringFixture.Header]);
        Assert.Equal(30, d.ZoneLedCounts[WiringFixture.Board + "-2"]);
        Assert.Equal(60, d.ZoneLedCounts[WiringFixture.Board + "-0"]);

        Assert.False(d.ZoneLedCounts.ContainsKey(WiringFixture.AbsentHeader));
        Assert.False(d.PortChains.ContainsKey(WiringFixture.AbsentHeader + ":seg0"));
        Assert.DoesNotContain(WiringFixture.AbsentHeader, result.RestoredIds);
        Assert.Equal([WiringFixture.AbsentHeader], result.Absent);
        Assert.Equal(4, result.Restored);
        Assert.Equal(1.5f, d.DeviceAspectRatios[WiringFixture.Header]);

        Assert.Equal(60, d.ZoneLedCounts[WiringFixture.Board + "-3"]);
        Assert.Equal(7, Assert.Single(d.DeviceLedOverrides[WiringFixture.Keyboard]).LedIndex);
        Assert.Equal("WASD", Assert.Single(d.LedGroups[WiringFixture.Keyboard]).Name);
    }

    [Fact]
    public void Restore_finds_a_device_whose_live_cards_are_already_partitioned()
    {
        var file = CaptureOf(WiringFixture.Wired());
        var live = WiringFixture.PriorState();
        live.Devices.PortChains[WiringFixture.Header + ":seg0"] = [new ChainEntry { Key = "generic:strip", LedCount = 10 }];
        live.Devices.ZonePartitions[WiringFixture.Header] = [new ZoneDef { Name = "Strip", Slices = [new ZoneSlice { Count = 60 }] }];
        live.Devices.AppliedMappings[WiringFixture.Header + ":z0"] = new AppliedMappingRef { Name = "Stale" };

        DeviceWiringBackup.Restore(live, file, WiringFixture.Presence(live), keepLayouts: false);

        Assert.Equal("generic:fan", live.Devices.PortChains[WiringFixture.Header + ":seg0"][0].Key);
        Assert.Equal(2, live.Devices.ZonePartitions[WiringFixture.Header].Count);
        Assert.Equal("Ring fan", live.Devices.AppliedMappings[WiringFixture.Header + ":z0"].Name);
    }

    [Fact]
    public void Restore_drops_a_negative_count_but_still_clears_the_devices_old_one()
    {
        var file = CaptureOf(WiringFixture.Wired());
        file.ZoneLedCounts[WiringFixture.Board + "-2"] = -5;
        var live = WiringFixture.PriorState();

        DeviceWiringBackup.Restore(live, file, WiringFixture.Presence(live), keepLayouts: false);

        Assert.False(live.Devices.ZoneLedCounts.ContainsKey(WiringFixture.Board + "-2"));
    }

    private static DeviceWiring Parse(string json) =>
        JsonSerializer.Deserialize(json, PersistenceJsonContext.Default.DeviceWiring)!;

    [Theory]
    [InlineData("""{"zonePartitions":{"H":[null]}}""")]
    [InlineData("""{"zonePartitions":{"H":[{"name":"A","slices":[null]}]}}""")]
    [InlineData("""{"portChains":{"H:seg0":[null]}}""")]
    [InlineData("""{"deviceLedOverrides":{"H":[null]}}""")]
    [InlineData("""{"ledGroups":{"H:z0":[{"name":"G","ranges":[null]}]}}""")]
    [InlineData("""{"appliedMappings":{"H:z0":{"name":"M","artifact":{"zones":[null]}}}}""")]
    [InlineData("""{"zonePartitions":{"H":null},"zoneLedCounts":{"H":40}}""")]
    public void A_device_with_a_null_element_in_the_file_keeps_its_live_wiring(string json)
    {
        var file = Parse(json.Replace("\"H", "\"" + WiringFixture.Header));
        var live = WiringFixture.PriorState();
        live.Devices.ZonePartitions[WiringFixture.Header] = [new ZoneDef { Name = "Live", Slices = [new ZoneSlice { Count = 60 }] }];
        var before = JsonSerializer.Serialize(live.Devices, PersistenceJsonContext.Default.DevicesSettings);

        var result = DeviceWiringBackup.Restore(live, file, WiringFixture.Presence(live), keepLayouts: false);

        Assert.Equal([WiringFixture.Header], result.Invalid);
        Assert.Equal(0, result.Restored);
        Assert.Equal(before, JsonSerializer.Serialize(live.Devices, PersistenceJsonContext.Default.DevicesSettings));
    }

    [Fact]
    public void A_null_property_in_the_file_restores_as_its_default_and_never_as_null()
    {
        var file = Parse("""{"zonePartitions":{"H":[{"name":null,"slices":null}]},"ledGroups":{"H:z0":[{"name":null,"ranges":null}]}}""".Replace("\"H", "\"" + WiringFixture.Header));
        var live = WiringFixture.PriorState();

        var result = DeviceWiringBackup.Restore(live, file, WiringFixture.Presence(live), keepLayouts: false);

        Assert.Equal(1, result.Restored);
        var def = Assert.Single(live.Devices.ZonePartitions[WiringFixture.Header]);
        Assert.Equal("", def.Name);
        Assert.NotNull(def.Slices);
        var group = Assert.Single(live.Devices.LedGroups[WiringFixture.Header + ":z0"]);
        Assert.Equal("", group.Name);
        Assert.NotNull(group.Ranges);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_restore_that_changes_a_partition_drops_the_old_cards_per_zone_state_and_their_layouts_unless_the_file_loaded_them(bool keepLayouts)
    {
        var file = CaptureOf(WiringFixture.Wired());
        var live = WiringFixture.PriorState();
        var oldCard = WiringFixture.Header + ":z0";
        live.Devices.ZonePartitions[WiringFixture.Header] = [new ZoneDef { Name = "Strip", Slices = [new ZoneSlice { Count = 60 }] }];
        live.Devices.LightingDevicePrefs[oldCard] = new LightingDevicePreference { Brightness = 10 };
        live.Devices.DisabledLightingDevices = [oldCard, WiringFixture.Board + "-0"];
        live.Lighting.DeviceLayouts[oldCard] = new DeviceLayout();
        live.Devices.LightingDevicePrefs[WiringFixture.Board + "-2"] = new LightingDevicePreference { Brightness = 20 };

        DeviceWiringBackup.Restore(live, file, WiringFixture.Presence(live), keepLayouts);

        Assert.False(live.Devices.LightingDevicePrefs.ContainsKey(oldCard));
        Assert.Equal([WiringFixture.Board + "-0"], live.Devices.DisabledLightingDevices);
        Assert.Equal(keepLayouts, live.Lighting.DeviceLayouts.ContainsKey(oldCard));
        Assert.Equal("Ring fan", live.Devices.AppliedMappings[oldCard].Name);
        // Header 2's partition is unchanged, so its card keeps its state.
        Assert.Equal(20, live.Devices.LightingDevicePrefs[WiringFixture.Board + "-2"].Brightness);
    }

    [Fact]
    public void Restore_with_no_present_device_changes_nothing()
    {
        var file = CaptureOf(WiringFixture.Wired());
        var live = WiringFixture.PriorState();
        var before = JsonSerializer.Serialize(live.Devices, PersistenceJsonContext.Default.DevicesSettings);

        Assert.Equal(0, DeviceWiringBackup.Restore(live, file, WiringPresence.From([], live, ["corsair-something"]), keepLayouts: false).Restored);
        Assert.Equal(before, JsonSerializer.Serialize(live.Devices, PersistenceJsonContext.Default.DevicesSettings));
    }

    [Fact]
    public void The_shareable_extract_used_by_cloud_sync_carries_no_wiring_and_no_device_serial()
    {
        var extract = ProfileSharing.ExtractShareable(WiringFixture.Wired());

        var d = extract.Devices;
        Assert.Empty(d.ZoneLedCounts);
        Assert.Empty(d.PortChains);
        Assert.Empty(d.ZonePartitions);
        Assert.Empty(d.DeviceLedOverrides);
        Assert.Empty(d.AppliedMappings);
        Assert.Empty(d.LedGroups);
        Assert.DoesNotContain(WiringFixture.Serial, JsonSerializer.Serialize(d, PersistenceJsonContext.Default.DevicesSettings));
        // The Lighting category names cards by id on its own; the wiring adds nothing to the payload.
        var unwired = WiringFixture.Wired();
        unwired.Devices = new DevicesSettings();
        Assert.Equal(
            JsonSerializer.Serialize(ProfileSharing.ExtractShareable(unwired), PersistenceJsonContext.Default.NexusSettings),
            JsonSerializer.Serialize(extract, PersistenceJsonContext.Default.NexusSettings));
    }
}

internal sealed class FixedStore(NexusSettings settings) : IConfigStore
{
    public string SettingsPath => ":memory:";
    public NexusSettings Load() => settings;
    public void Update(Action<NexusSettings> mutator) => mutator(settings);
    public void FlushNow() { }
    public void Reload() { }
    public event Action? OnChanged { add { } remove { } }
}

public sealed class WiringHostFactory : NexusAppFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ILightingDeviceProvider>();
            services.AddSingleton<ILightingDeviceProvider>(sp =>
                new WiringCardsProvider(new StubDeviceProvider(sp.GetRequiredService<IConfigStore>())));
            services.AddSingleton<IDeviceStructureSource>(new FixtureHeaders());
        });
    }
}

internal sealed class FixtureHeaders : IDeviceStructureSource
{
    public IReadOnlyList<DeviceStructure> GetStructures() => WiringFixture.Headers();
}

/// <summary>Shows the fixture board's header cards and a keyboard, as this PC's lighting device list.</summary>
internal sealed class WiringCardsProvider(StubDeviceProvider inner) : ILightingDeviceProvider
{
    public bool IsConnected => true;

    public GetLightingDevicesResponse GetAll() => new()
    {
        IsInit = true,
        Devices = WiringFixture.LiveCards.Select(id => new LightingDevice { Id = id, Name = id, LedCount = 60 }).ToList(),
    };

    public void SetDisabled(IReadOnlyList<string> ids) => inner.SetDisabled(ids);
    public void SetPower(string id, bool on) => inner.SetPower(id, on);
    public void SetBrightness(string id, int brightness) => inner.SetBrightness(id, brightness);
    public void SetHue(string id, float hue) => inner.SetHue(id, hue);
    public void SetSaturation(string id, float saturation) => inner.SetSaturation(id, saturation);
    public void SetZoneLedCount(string id, int count) => inner.SetZoneLedCount(id, count);
    public void Identify(string id, int durationMs) => inner.Identify(id, durationMs);
}

/// <summary>The local profile file through the real routes: it carries and restores the wiring; cloud sync and a rep's export never see it.</summary>
public sealed class DeviceWiringRoutesTests : IClassFixture<WiringHostFactory>
{
    private readonly WiringHostFactory _factory;

    public DeviceWiringRoutesTests(WiringHostFactory factory)
    {
        _factory = factory;
        _factory.ResetSettings();
        Store.Update(s => s.Devices = WiringFixture.Wired().Devices);
    }

    private IConfigStore Store => _factory.Services.GetRequiredService<IConfigStore>();
    private ProfileManager Profiles => _factory.Services.GetRequiredService<ProfileManager>();

    private HttpClient Desktop(bool rep = false)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _factory.Services.GetRequiredService<TokenService>().Token);
        if (rep)
        {
            client.DefaultRequestHeaders.Add(RemoteAssistDenylist.ActorHeader, RemoteAssistDenylist.ActorRep);
        }
        return client;
    }

    /// <summary>Exports a fresh profile; the caller deletes it.</summary>
    private async Task<(string Json, string Id)> Export(bool rep = false)
    {
        var created = await Desktop().PostAsync("/profiles/create", new StringContent($$"""{"name":"Wiring{{Guid.NewGuid():N}}"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using var made = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = made.RootElement.GetProperty("profile").GetProperty("id").GetString()!;
        return (await Nexus.Service.Tests.Integration.ProfileExportFile.GetJsonAsync(Desktop(rep), id), id);
    }

    private async Task<string> ExportAndDelete(bool rep = false)
    {
        var (json, id) = await Export(rep);
        await Desktop().DeleteAsync("/profiles/" + id);
        return json;
    }

    /// <summary>The response's wiring outcome.</summary>
    private async Task<JsonElement> Import(string json, bool replace)
    {
        var res = await Desktop().PostAsync("/profiles/import" + (replace ? "?replace=true" : ""), new StringContent(json, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        // The shared host caps the profile library, so each import cleans up after itself.
        await Desktop().DeleteAsync("/profiles/" + doc.RootElement.GetProperty("profile").GetProperty("id").GetString());
        return doc.RootElement.GetProperty("wiring").Clone();
    }

    /// <summary>The importing PC: the fixture's fresh-install headers plus a keyboard wired here.</summary>
    private void ReinstalledPc() => Store.Update(s =>
    {
        s.Devices = WiringFixture.PriorState().Devices;
        WiringFixture.AddKeyboardWiring(s.Devices);
    });

    [Fact]
    public async Task The_file_carries_the_wiring_and_a_replace_import_restores_it_for_devices_on_this_pc()
    {
        var json = await ExportAndDelete();
        using (var doc = JsonDocument.Parse(json))
        {
            var wiring = doc.RootElement.GetProperty("deviceWiring");
            Assert.Equal(48, wiring.GetProperty("zoneLedCounts").GetProperty(WiringFixture.Header).GetInt32());
            Assert.True(wiring.GetProperty("portChains").TryGetProperty(WiringFixture.Header + ":seg0", out _));
        }
        ReinstalledPc();

        var outcome = await Import(json, replace: true);

        Assert.Equal("applied", outcome.GetProperty("outcome").GetString());
        Assert.Equal(4, outcome.GetProperty("restored").GetInt32());
        Assert.Equal(WiringFixture.AbsentHeader, Assert.Single(outcome.GetProperty("absent").EnumerateArray()).GetString());
        Assert.Empty(outcome.GetProperty("invalid").EnumerateArray());
        var d = Store.Load().Devices;
        Assert.Equal(48, d.ZoneLedCounts[WiringFixture.Header]);
        Assert.Equal(2, d.PortChains[WiringFixture.Header + ":seg0"].Count);
        Assert.Equal(2, d.ZonePartitions[WiringFixture.Header].Count);
        Assert.Equal("Ring fan", d.AppliedMappings[WiringFixture.Header + ":z0"].Name);
        Assert.Equal(30, d.ZoneLedCounts[WiringFixture.Board + "-2"]);
        Assert.False(d.ZoneLedCounts.ContainsKey(WiringFixture.AbsentHeader));
        Assert.False(d.PortChains.ContainsKey(WiringFixture.AbsentHeader + ":seg0"));
        Assert.Equal("WASD", Assert.Single(d.LedGroups[WiringFixture.Keyboard]).Name);
    }

    [Fact]
    public async Task A_file_imported_as_a_new_profile_fills_only_devices_with_no_wiring_here()
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(await ExportAndDelete())!.AsObject();
        node["name"] = "Fresh" + Guid.NewGuid().ToString("N");
        ReinstalledPc();
        // Detection seeded headers 0, 1 and 3; the user set header 2 by hand.
        foreach (var header in WiringFixture.Headers())
        {
            Nexus.Service.Lighting.Zones.ZoneSeedCounts.Note(header.DeviceId, 60);
        }
        Store.Update(s => s.Devices.ZoneLedCounts[WiringFixture.Board + "-2"] = 45);

        var outcome = await Import(node.ToJsonString(), replace: false);

        Assert.Equal("filled", outcome.GetProperty("outcome").GetString());
        Assert.Equal(3, outcome.GetProperty("restored").GetInt32());
        Assert.Equal(WiringFixture.Board + "-2", Assert.Single(outcome.GetProperty("kept").EnumerateArray()).GetString());
        Assert.Equal(WiringFixture.AbsentHeader, Assert.Single(outcome.GetProperty("absent").EnumerateArray()).GetString());
        var d = Store.Load().Devices;
        Assert.Equal(48, d.ZoneLedCounts[WiringFixture.Header]);
        Assert.Equal(2, d.PortChains[WiringFixture.Header + ":seg0"].Count);
        Assert.Equal("Ring fan", d.AppliedMappings[WiringFixture.Header + ":z0"].Name);
        Assert.Equal(45, d.ZoneLedCounts[WiringFixture.Board + "-2"]);
        Assert.Equal("WASD", Assert.Single(d.LedGroups[WiringFixture.Keyboard]).Name);
    }

    private const string OldCard = WiringFixture.Header + ":z0";

    /// <summary>The file's layout for the restored first fan card, carried in the export.</summary>
    private void FileLayoutOnFirstFan() => Store.Update(s => s.Lighting.DeviceLayouts[OldCard] = new DeviceLayout { X = 111 });

    /// <summary>This PC before the import: header 1 as one strip, with its card's state and a layout from that partition.</summary>
    private void StripOnHeader() => Store.Update(s =>
    {
        s.Devices = WiringFixture.PriorState().Devices;
        s.Devices.ZonePartitions[WiringFixture.Header] = [new ZoneDef { Name = "Strip", Slices = [new ZoneSlice { Count = 60 }] }];
        s.Devices.LightingDevicePrefs[OldCard] = new LightingDevicePreference { Brightness = 10 };
        s.Lighting.DeviceLayouts[OldCard] = new DeviceLayout { X = 222 };
    });

    private async Task<JsonElement> ImportKeeping(string json, bool replace)
    {
        var res = await Desktop().PostAsync("/profiles/import" + (replace ? "?replace=true" : ""), new StringContent(json, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("wiring").Clone();
    }

    [Fact]
    public async Task Replacing_the_active_profile_restores_the_wiring_and_keeps_the_layouts_it_loaded_from_the_file()
    {
        FileLayoutOnFirstFan();
        var (json, id) = await Export();
        Assert.Equal(id, Profiles.ActiveProfileId);
        StripOnHeader();

        var outcome = await ImportKeeping(json, replace: true);

        var s = Store.Load();
        Assert.Equal("applied", outcome.GetProperty("outcome").GetString());
        Assert.Equal(2, s.Devices.ZonePartitions[WiringFixture.Header].Count);
        Assert.False(s.Devices.LightingDevicePrefs.ContainsKey(OldCard));
        Assert.Equal(111, s.Lighting.DeviceLayouts[OldCard].X);
        await Desktop().DeleteAsync("/profiles/" + id);
    }

    [Fact]
    public async Task Replacing_an_inactive_profile_restores_the_wiring_and_drops_the_old_partitions_layouts()
    {
        FileLayoutOnFirstFan();
        var (json, id) = await Export();
        var (_, activeId) = await Export();
        Assert.NotEqual(id, Profiles.ActiveProfileId);
        StripOnHeader();

        var outcome = await ImportKeeping(json, replace: true);

        var s = Store.Load();
        Assert.Equal("applied", outcome.GetProperty("outcome").GetString());
        Assert.Equal(2, s.Devices.ZonePartitions[WiringFixture.Header].Count);
        Assert.False(s.Devices.LightingDevicePrefs.ContainsKey(OldCard));
        Assert.False(s.Lighting.DeviceLayouts.ContainsKey(OldCard));
        await Desktop().DeleteAsync("/profiles/" + id);
        await Desktop().DeleteAsync("/profiles/" + activeId);
    }

    [Fact]
    public async Task A_reps_export_and_the_cloud_sync_payload_carry_no_wiring_and_no_device_serial()
    {
        var repJson = await ExportAndDelete(rep: true);
        using (var doc = JsonDocument.Parse(repJson))
        {
            Assert.False(doc.RootElement.TryGetProperty("deviceWiring", out _));
            Assert.DoesNotContain(WiringFixture.Serial, doc.RootElement.GetProperty("settings").GetProperty("devices").GetRawText());
        }

        var (_, id) = await Export();
        var sync = Profiles.ExportProfileForSync(id);
        await Desktop().DeleteAsync("/profiles/" + id);
        Assert.NotNull(sync);
        Assert.Null(sync.DeviceWiring);
        Assert.DoesNotContain("deviceWiring", JsonSerializer.Serialize(sync, PersistenceJsonContext.Default.ProfileExport));
        Assert.DoesNotContain("deviceWiring", JsonSerializer.Serialize(sync, AppJsonContext.Default.ProfileExport));
        Assert.DoesNotContain(WiringFixture.Serial, JsonSerializer.Serialize(sync.Settings!.Devices, PersistenceJsonContext.Default.DevicesSettings));
    }
}
