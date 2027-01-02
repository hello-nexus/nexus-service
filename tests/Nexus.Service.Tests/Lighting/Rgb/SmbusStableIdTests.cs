using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Lighting.Scene;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Serialization;

namespace Nexus.Service.Tests.Lighting.Rgb;

/// <summary>Linux i2c device ids without the /dev/i2c-N bus number, and the one-time move of keys saved under it.</summary>
public class SmbusStableIdTests
{
    private const string Piix4 = "SMBus PIIX4 adapter port 0 at 0b00";
    private const string OldPrefix = "openrgb-l-I2C__SMBus_PIIX4_adapter_port_0_at_0b00___dev_i2c-0___address_";
    private const string NewPrefix = "openrgb-l-I2C__SMBus_PIIX4_adapter_port_0_at_0b00__address_";
    private const string OldA = OldPrefix + "0x3B";
    private const string OldB = OldPrefix + "0x3C";
    private const string OldBoard = OldPrefix + "0x4E";
    private const string NewA = NewPrefix + "0x3B";
    private const string NewB = NewPrefix + "0x3C";
    private const string NewBoard = NewPrefix + "0x4E";
    private const string Gpu = "AMDGPU DM i2c hw bus 0";
    private const string OldGpu1 = "openrgb-l-I2C__AMDGPU_DM_i2c_hw_bus_0___dev_i2c-3___address_0x29";
    private const string OldGpu2 = "openrgb-l-I2C__AMDGPU_DM_i2c_hw_bus_0___dev_i2c-7___address_0x29";
    private const string NewGpu = "openrgb-l-I2C__AMDGPU_DM_i2c_hw_bus_0__address_0x29";
    private const string MsiBoard = "openrgb-s-7E5600000001";
    private const string LiveA = "openrgb-l-I2C__SMBus_PIIX4_adapter_port_0_at_0b00___dev_i2c-5___address_0x3B";

    private static RgbDevice Linux(string adapter, int bus, string address, int index = 0, string name = "ENE DRAM") => new()
    {
        Index = index,
        Name = name,
        Location = $"I2C: {adapter} (/dev/i2c-{bus}), address {address}",
    };

    /// <summary>The fixture's PC after a distro change: the PIIX4 adapter on i2c-5, the two GPUs on i2c-4 and i2c-9.</summary>
    private static List<RgbDevice> MovedPc() =>
    [
        Linux(Piix4, 5, "0x3B", 0),
        Linux(Piix4, 5, "0x3C", 1),
        Linux(Piix4, 5, "0x4E", 2, "ASUS Aura SMBus Motherboard"),
        Linux(Gpu, 4, "0x29", 3, "AMD Radeon RX 7900 XTX"),
        Linux(Gpu, 9, "0x29", 4, "AMD Radeon RX 7900 XTX"),
        new() { Index = 5, Name = "MSI MYSTIC LIGHT", Serial = "7E5600000001", Location = "HID: /dev/hidraw2" },
    ];

    /// <summary>A map for every pair on one of <paramref name="devices"/>.</summary>
    private static SmbusIdMap MapFor(List<RgbDevice> devices) =>
        SmbusIdMap.For(devices, devices.Select(OpenRgbSmbusIds.BuslessId).OfType<string>());

    private static string FixturePath => Path.Combine(AppContext.BaseDirectory, "Fixtures", "linux-smbus-numbered", "settings.json");

    private static NexusSettings Fixture() =>
        JsonSerializer.Deserialize(File.ReadAllText(FixturePath), PersistenceJsonContext.Default.NexusSettings)!;

    // The fixture's PIIX4 keys under the bus MovedPc has them on, as a file the move never saw would hold them.
    private static NexusSettings FixtureOnLiveBus() =>
        JsonSerializer.Deserialize(File.ReadAllText(FixturePath).Replace("___dev_i2c-0___", "___dev_i2c-5___"), PersistenceJsonContext.Default.NexusSettings)!;

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nexus-smbus-ids-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>A PC's saved state on disk: settings.json, its profiles and the 3D scene.</summary>
    private sealed class Pc : IDisposable
    {
        public readonly string Dir = TempDir();
        public readonly JsonConfigStore Store;
        public readonly ProfileManager Profiles;
        public readonly LightingSceneStore Scene;

        public Pc(NexusSettings settings)
        {
            var path = Path.Combine(Dir, "settings.json");
            File.WriteAllText(path, JsonSerializer.Serialize(settings, PersistenceJsonContext.Default.NexusSettings));
            Store = new JsonConfigStore(path);
            Store.Load();
            Profiles = new ProfileManager(Store, autosave: false);
            Profiles.Initialize();
            Store.FlushNow();
            Scene = new LightingSceneStore(Dir);
        }

        public string SettingsPath => Path.Combine(Dir, "settings.json");

        public SmbusIdSettlement.Session Session { get; private set; } = new();

        /// <summary>A service restart: the session state goes, what is on disk stays.</summary>
        public void NewRun() => Session = new SmbusIdSettlement.Session();

        public SmbusIdSettlement.Outcome Settle(List<RgbDevice> devices, bool settled = true) =>
            SmbusIdSettlement.Apply(devices, Store, Scene, Profiles, Session, detecting: !settled);

        public string ProfilePath(string id) => Path.Combine(Dir, $"profile-{id}.json");

        /// <summary>A profile other than the active one, its file holding <paramref name="data"/>.</summary>
        public string SavedProfile(string name, NexusSettings data)
        {
            var active = Profiles.ActiveProfileId;
            var id = Profiles.CreateProfile(name).Id;
            Profiles.SwitchProfile(active);
            SafeJsonFile.Write(ProfilePath(id), JsonSerializer.Serialize(data, PersistenceJsonContext.Default.NexusSettings));
            return id;
        }

        public NexusSettings ProfileOnDisk(string id) =>
            JsonSerializer.Deserialize(SafeJsonFile.ReadText(ProfilePath(id))!, PersistenceJsonContext.Default.NexusSettings)!;

        public DevicesSettings Devices => Store.Load().Devices;

        public void Dispose()
        {
            Profiles.Dispose();
            Store.Dispose();
            try { Directory.Delete(Dir, recursive: true); } catch { }
        }
    }

    private static NexusSettings WithPins(params string[] ids)
    {
        var s = new NexusSettings();
        foreach (var id in ids)
        {
            s.Lighting.DevicePins[id] = new DevicePin { Effect = "rainbow" };
        }
        return s;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void A_linux_i2c_device_keeps_its_bus_number_until_its_keys_moved(int bus)
    {
        var d = Linux(Piix4, bus, "0x3B");
        Assert.Equal(OldPrefix.Replace("i2c-0", $"i2c-{bus}") + "0x3B", d.StableId);

        var moved = Linux(Piix4, bus, "0x3B");
        OpenRgbSmbusIds.Assign([moved], [NewA], []);
        Assert.Equal(NewA, moved.StableId);
    }

    // Location strings as openrgb-headless builds them: i2c_smbus/Windows (PawnIO, NvAPI, AMD ADL) and i2c_smbus/MacOS (PIIX4, i801, NCT6775).
    [Theory]
    [InlineData("I2C: PawnIO SMBus PIIX4 0, address 0x71")]
    [InlineData("I2C: Nvidia NvAPI I2C on GPU 0, address 0x49")]
    [InlineData("I2C: AMD ADL, address 0x29")]
    [InlineData("I2C: Advanced Micro Devices, Inc PIIX4 SMBus at 0x0B00, address 0x72")]
    [InlineData("I2C: Intel(R) SMBus - 7A23, address 0x58")]
    [InlineData("I2C: Nuvoton NCT6798D SMBus at 290, address 0x70")]
    [InlineData("HID: /dev/hidraw3")]
    [InlineData(@"HID: \\?\HID#VID_0B05&PID_19AF#7&1b2c&0&0000#{4d1e55b2}")]
    [InlineData("COM4")]
    [InlineData("/dev/i2c-3")]
    [InlineData("I2C: /dev/i2c-3, address 0x50")]
    [InlineData("I2C: A (/dev/i2c-1) B (/dev/i2c-2), address 0x50")]
    public void Every_other_location_keeps_its_id_byte_for_byte(string location)
    {
        var d = new RgbDevice { Location = location };
        var id = "openrgb-l-" + PreviousSanitize(location);
        OpenRgbSmbusIds.Assign([d], [id], []);
        Assert.Equal(id, d.StableId);
    }

    [Fact]
    public void The_windows_fixture_id_is_unchanged()
    {
        var d = new RgbDevice { Location = "I2C: PawnIO SMBus PIIX4 0, address 0x71" };
        Assert.Equal("openrgb-l-I2C__PawnIO_SMBus_PIIX4_0__address_0x71", d.StableId);
    }

    /// <summary>The sanitizer as it was before bus-less ids, kept here so the test does not share code with what it checks.</summary>
    private static string PreviousSanitize(string s) =>
        new(s.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_').ToArray());

    [Fact]
    public void Serial_pinned_and_index_ids_are_unchanged()
    {
        var serial = new RgbDevice { Serial = "AB 12", Location = $"I2C: {Piix4} (/dev/i2c-0), address 0x3B" };
        var pinned = new RgbDevice { Index = 4, PinnedId = "openrgb-9" };
        var indexed = new RgbDevice { Index = 3 };
        OpenRgbSmbusIds.Assign([serial, pinned, indexed], [NewA], []);

        Assert.Equal("openrgb-s-AB_12", serial.StableId);
        Assert.Equal("openrgb-9", pinned.StableId);
        Assert.Equal("openrgb-3", indexed.StableId);
    }

    [Fact]
    public void Two_adapters_sharing_a_name_keep_their_bus_numbered_ids_report_it_once_and_log_it_once()
    {
        var adapter = "AMDGPU DM i2c hw bus " + Guid.NewGuid().ToString("N")[..6];
        var shared = "openrgb-l-" + PreviousSanitize($"I2C: {adapter}, address 0x29");
        var lines = new List<string>();
        void Capture(string line) { lock (lines) { lines.Add(line); } }
        ServiceLog.LineWritten += Capture;
        try
        {
            var known = new List<string>();
            for (var scan = 0; scan < 3; scan++)
            {
                var gpus = new List<RgbDevice> { Linux(adapter, 3, "0x29", 0), Linux(adapter, 7, "0x29", 1), Linux(Piix4, 0, "0x3B", 2) };
                var newlyShared = OpenRgbSmbusIds.Assign(gpus, [shared, NewA], known);
                Assert.Equal(scan == 0 ? [shared] : [], newlyShared);
                known.AddRange(newlyShared);
                Assert.Contains("___dev_i2c-3___address_0x29", gpus[0].StableId);
                Assert.Contains("___dev_i2c-7___address_0x29", gpus[1].StableId);
                Assert.Equal(NewA, gpus[2].StableId);
            }
        }
        finally
        {
            ServiceLog.LineWritten -= Capture;
        }
        lock (lines)
        {
            Assert.Single(lines, l => l.Contains(adapter.Replace(' ', '_'), StringComparison.Ordinal));
        }
    }

    [Fact]
    public void The_fixture_moves_to_bus_less_ids_everywhere_and_a_second_run_changes_nothing()
    {
        var s = Fixture();
        var map = MapFor(MovedPc());

        Assert.True(SmbusIdMigration.Apply(s, map));

        var l = s.Lighting;
        var d = s.Devices;
        Assert.Equal("Left stick", l.DeviceNames[NewA]);
        Assert.Equal("Right stick", l.DeviceNames[NewB]);
        Assert.Equal("sensorheat", l.DevicePins[NewA].Effect);
        Assert.Equal("fire", l.DevicePins[NewBoard + "-0"].Effect);
        Assert.Equal("ocean", l.DevicePins[NewBoard + "-1:z1"].Effect);
        Assert.Equal(10, l.DeviceLayouts[NewBoard + "-0"].X);
        var stack = Assert.Single(l.DeviceStacks);
        Assert.Equal([NewA, NewB], stack.Members);
        Assert.Equal(NewBoard + "-1", stack.After);
        Assert.Equal(48, d.ZoneLedCounts[NewBoard + "-0"]);
        Assert.Equal(2, d.PortChains[NewBoard + "-0:seg0"].Count);
        Assert.Equal(2, d.ZonePartitions[NewBoard + "-0"].Count);
        Assert.Equal("Ring fan", d.AppliedMappings[NewBoard + "-0:z0"].Name);
        Assert.Contains(NewA, d.MappingKnownDevices);
        Assert.Contains(NewBoard + "-0", d.MappingKnownDevices);
        Assert.Equal([NewBoard + "-1"], d.UncontrolledLightingDevices);

        // The two GPUs share adapter name and address: no key of theirs maps.
        Assert.Equal("rainbow", l.DevicePins[OldGpu1].Effect);
        Assert.Equal("breathing", l.DevicePins[OldGpu2].Effect);
        Assert.Equal([OldGpu2], d.DisabledLightingDevices);
        Assert.Equal(60, d.ZoneLedCounts[MsiBoard + "-0"]);
        Assert.Contains(MsiBoard + "-3", d.MappingKnownDevices);

        var json = JsonSerializer.Serialize(s, PersistenceJsonContext.Default.NexusSettings);
        Assert.DoesNotContain("___dev_i2c-0_", json);
        Assert.False(SmbusIdMigration.Apply(s, map));
        Assert.Equal(json, JsonSerializer.Serialize(s, PersistenceJsonContext.Default.NexusSettings));
    }

    [Fact]
    public void Nothing_maps_without_a_live_device_or_where_two_share_the_adapter_and_address()
    {
        var s = Fixture();
        var before = JsonSerializer.Serialize(s, PersistenceJsonContext.Default.NexusSettings);

        Assert.True(MapFor([new RgbDevice { Location = "I2C: PawnIO SMBus PIIX4 0, address 0x71" }]).IsEmpty);
        // Two sticks reported at one address on two same-named adapters: their old keys stay.
        Assert.True(MapFor([Linux(Piix4, 5, "0x3B", 0), Linux(Piix4, 6, "0x3B", 1)]).IsEmpty);
        Assert.False(SmbusIdMigration.Apply(s, MapFor([Linux(Piix4, 5, "0x3B", 0), Linux(Piix4, 6, "0x3B", 1)])));
        Assert.Equal(before, JsonSerializer.Serialize(s, PersistenceJsonContext.Default.NexusSettings));
    }

    [Fact]
    public void A_moved_key_beats_a_bus_less_key_already_there_and_two_bus_numbers_in_one_document_map_neither()
    {
        var map = MapFor(MovedPc());
        var withNew = new JsonObject { [NewA] = "bus-less", [OldA] = "from i2c-0" };
        var list = new JsonArray(OldA, NewB, OldB);
        var bothOld = new JsonObject { [OldA] = "from i2c-0", [LiveA] = "from i2c-5" };
        var bothOldBefore = bothOld.ToJsonString();

        Assert.True(SmbusIdMigration.Rewrite(withNew, map));
        Assert.True(SmbusIdMigration.Rewrite(list, map));
        Assert.False(SmbusIdMigration.Rewrite(bothOld, SmbusIdMigration.Unambiguous(map, bothOld)));

        Assert.Equal("""{"openrgb-l-I2C__SMBus_PIIX4_adapter_port_0_at_0b00__address_0x3B":"from i2c-0"}""", withNew.ToJsonString());
        Assert.Equal([NewA, NewB], list.Select(n => n!.GetValue<string>()));
        Assert.Equal(bothOldBefore, bothOld.ToJsonString());
    }

    [Fact]
    public void Ids_stay_numbered_until_a_settled_detection_moved_every_document_then_the_pairs_go_bus_less_once()
    {
        var settings = Fixture();
        // A bus-less key no real data is behind: the user's numbered data wins over it.
        settings.Lighting.DeviceNames[NewA] = "made this boot";
        using var pc = new Pc(settings);

        var partial = MovedPc();
        Assert.Equal(SmbusIdSettlement.Outcome.None, pc.Settle(partial, settled: false));
        Assert.Equal(LiveA, partial[0].StableId);
        Assert.Empty(pc.Devices.SmbusBuslessIds);
        Assert.False(File.Exists(pc.SettingsPath + ".pre-smbus-ids"));
        pc.Store.FlushNow();
        var original = File.ReadAllBytes(pc.SettingsPath);

        var devices = MovedPc();
        Assert.Equal(SmbusIdSettlement.Outcome.Settled, pc.Settle(devices));

        Assert.Equal(NewA, devices[0].StableId);
        Assert.Equal(NewBoard, devices[2].StableId);
        Assert.Contains("___dev_i2c-4_", devices[3].StableId);
        Assert.Contains("___dev_i2c-9_", devices[4].StableId);
        var saved = pc.Store.Load();
        Assert.Equal("Left stick", saved.Lighting.DeviceNames[NewA]);
        Assert.Equal("rainbow", saved.Lighting.DevicePins[OldGpu1].Effect);
        Assert.Equal([NewA, NewB, NewBoard], saved.Devices.SmbusBuslessIds.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(LiveA, saved.Devices.SmbusBuslessIds[NewA].Origin);
        Assert.Equal([OldA], saved.Devices.SmbusBuslessIds[NewA].MovedFrom!);
        Assert.Equal([NewGpu], saved.Devices.SmbusSharedIds);
        Assert.Equal(original, File.ReadAllBytes(pc.SettingsPath + ".pre-smbus-ids"));
        Assert.DoesNotContain(OldA, File.ReadAllText(pc.ProfilePath(pc.Profiles.ActiveProfileId)));

        var next = MovedPc();
        Assert.Equal(SmbusIdSettlement.Outcome.None, pc.Settle(next));
        Assert.Equal(NewA, next[0].StableId);
        pc.NewRun();
        Assert.Equal(SmbusIdSettlement.Outcome.None, pc.Settle(MovedPc()));
        Assert.Equal(LiveA, pc.Devices.SmbusBuslessIds[NewA].Origin);
        Assert.Single(Directory.GetFiles(pc.Dir, "settings.json.pre-smbus-ids*"));
    }

    [Fact]
    public void A_pair_saved_under_two_bus_numbers_with_one_device_missing_stays_numbered_for_good()
    {
        using var pc = new Pc(Fixture());

        var gpu2Silent = new List<RgbDevice> { Linux(Piix4, 0, "0x3B", 0), Linux(Gpu, 3, "0x29", 1) };
        Assert.Equal(SmbusIdSettlement.Outcome.Settled, pc.Settle(gpu2Silent));
        Assert.Equal(OldGpu1, gpu2Silent[1].StableId);
        Assert.Equal(NewA, gpu2Silent[0].StableId);
        Assert.Contains(NewGpu, pc.Devices.SmbusSharedIds);
        Assert.False(pc.Devices.SmbusBuslessIds.ContainsKey(NewGpu));
        var pins = pc.Store.Load().Lighting.DevicePins;
        Assert.Equal("rainbow", pins[OldGpu1].Effect);
        Assert.Equal("breathing", pins[OldGpu2].Effect);

        pc.NewRun();
        var both = new List<RgbDevice> { Linux(Gpu, 3, "0x29", 0), Linux(Gpu, 7, "0x29", 1) };
        pc.Settle(both);
        Assert.Equal([OldGpu1, OldGpu2], both.Select(d => d.StableId));
        pc.NewRun();
        var again = new List<RgbDevice> { Linux(Gpu, 3, "0x29", 0) };
        pc.Settle(again);
        Assert.Equal(OldGpu1, again[0].StableId);
        Assert.Equal("breathing", pc.Store.Load().Lighting.DevicePins[OldGpu2].Effect);
    }

    [Fact]
    public void A_pair_once_seen_on_two_devices_even_in_a_partial_list_never_moves()
    {
        using var pc = new Pc(WithPins(OldGpu1));

        pc.Settle([Linux(Gpu, 3, "0x29", 0), Linux(Gpu, 7, "0x29", 1)], settled: false);
        Assert.Equal([NewGpu], pc.Devices.SmbusSharedIds);

        var one = new List<RgbDevice> { Linux(Gpu, 3, "0x29", 0) };
        pc.Settle(one);
        Assert.Equal(OldGpu1, one[0].StableId);
        Assert.True(pc.Store.Load().Lighting.DevicePins.ContainsKey(OldGpu1));
    }

    private static string GpuOn(int bus) => OldGpu1.Replace("i2c-3", $"i2c-{bus}");

    /// <summary>The GPU settled bus-less on i2c-3, then a run lists two GPUs on <paramref name="buses"/>.</summary>
    [Theory]
    [InlineData(new[] { 3, 8 }, false)]
    [InlineData(new[] { 4, 9 }, true)]
    [InlineData(new[] { 3, 5 }, true)]
    public void When_the_id_turns_shared_every_device_it_names_gets_a_copy_of_its_keys(int[] buses, bool restart)
    {
        using var pc = new Pc(WithPins(OldGpu1));
        var first = new List<RgbDevice> { Linux(Gpu, 3, "0x29", 0) };
        Assert.Equal(SmbusIdSettlement.Outcome.Settled, pc.Settle(first));
        Assert.Equal(NewGpu, first[0].StableId);
        if (restart)
        {
            pc.NewRun();
        }

        var two = buses.Select((bus, i) => Linux(Gpu, bus, "0x29", i)).ToList();
        Assert.Equal(SmbusIdSettlement.Outcome.Settled, pc.Settle(two));

        Assert.Equal(buses.Select(GpuOn), two.Select(d => d.StableId));
        var pins = pc.Store.Load().Lighting.DevicePins;
        Assert.All(buses, bus => Assert.Equal("rainbow", pins[GpuOn(bus)].Effect));
        Assert.False(pins.ContainsKey(NewGpu));
        Assert.Contains(NewGpu, pc.Devices.SmbusSharedIds);
        Assert.Equal(buses.Select(GpuOn).Order(StringComparer.Ordinal), pc.Devices.SmbusBuslessIds[NewGpu].CopiedTo!);
        var active = File.ReadAllText(pc.ProfilePath(pc.Profiles.ActiveProfileId));
        Assert.DoesNotContain(NewGpu, active);
        Assert.All(buses, bus => Assert.Contains(GpuOn(bus), active));

        pc.NewRun();
        var one = new List<RgbDevice> { Linux(Gpu, buses[0], "0x29", 0) };
        pc.Settle(one);
        Assert.Equal(GpuOn(buses[0]), one[0].StableId);
    }

    [Fact]
    public void A_group_holding_a_copied_id_stays_one_group_with_both_devices()
    {
        var settings = WithPins(OldGpu1);
        settings.Lighting.DeviceGroups.Add(new DeviceGroup { Id = "g1", Name = "Front", Members = [OldGpu1, NewA] });
        settings.Lighting.DeviceStacks.Add(new DeviceGroup { Id = "s1", Name = "Stack", Members = [NewA, OldGpu1] });
        using var pc = new Pc(settings);
        pc.Settle([Linux(Gpu, 3, "0x29", 0)]);
        Assert.Equal(SmbusIdSettlement.Outcome.Settled, pc.Settle([Linux(Gpu, 3, "0x29", 0), Linux(Gpu, 8, "0x29", 1)]));

        var lighting = pc.Store.Load().Lighting;
        var group = Assert.Single(lighting.DeviceGroups);
        Assert.Equal("g1", group.Id);
        Assert.Equal([GpuOn(3), GpuOn(8), NewA], group.Members);
        var stack = Assert.Single(lighting.DeviceStacks);
        Assert.Equal("s1", stack.Id);
        Assert.Equal([NewA, GpuOn(3), GpuOn(8)], stack.Members);
    }

    [Fact]
    public void An_array_of_objects_naming_a_copied_id_is_not_cloned()
    {
        var node = JsonNode.Parse($$$"""
            {"actions":[{"id":"a1","device":"{{{NewGpu}}}","targets":["{{{NewGpu}}}","{{{NewA}}}"]},{"id":"a2","device":"{{{NewA}}}"}]}
            """)!;
        var map = SmbusIdMap.Copy([new(NewGpu, [GpuOn(3), GpuOn(8)])]);

        Assert.True(SmbusIdMigration.Rewrite(node, map));

        var actions = node["actions"]!.AsArray();
        Assert.Equal(2, actions.Count);
        Assert.Equal("a1", (string?)actions[0]!["id"]);
        Assert.Equal(GpuOn(3), (string?)actions[0]!["device"]);
        Assert.Equal([GpuOn(3), GpuOn(8), NewA], actions[0]!["targets"]!.AsArray().Select(t => (string?)t));
        Assert.Equal("a2", (string?)actions[1]!["id"]);
    }

    [Fact]
    public void A_file_left_with_a_copied_id_gets_the_copies_when_it_is_read()
    {
        using var pc = new Pc(WithPins(OldGpu1));
        var other = pc.SavedProfile("Other", new NexusSettings());
        pc.Settle([Linux(Gpu, 3, "0x29", 0)]);
        pc.Settle([Linux(Gpu, 3, "0x29", 0), Linux(Gpu, 8, "0x29", 1)]);

        SafeJsonFile.Write(pc.ProfilePath(other), JsonSerializer.Serialize(WithPins(NewGpu), PersistenceJsonContext.Default.NexusSettings));
        pc.Profiles.SwitchProfile(other);

        var pins = pc.Store.Load().Lighting.DevicePins;
        Assert.True(pins.ContainsKey(GpuOn(3)) && pins.ContainsKey(GpuOn(8)));
        Assert.False(pins.ContainsKey(NewGpu));
    }

    [Fact]
    public void A_pair_waiting_for_its_copies_is_not_moved_bus_less_by_a_read()
    {
        using var pc = new Pc(WithPins(OldGpu1));
        var other = pc.SavedProfile("Other", new NexusSettings());
        pc.Settle([Linux(Gpu, 3, "0x29", 0)]);

        // Still detecting: the pair waits for a settled list before its copies are made.
        Assert.Equal(SmbusIdSettlement.Outcome.None, pc.Settle([Linux(Gpu, 3, "0x29", 0), Linux(Gpu, 8, "0x29", 1)], settled: false));
        SafeJsonFile.Write(pc.ProfilePath(other), JsonSerializer.Serialize(WithPins(GpuOn(3)), PersistenceJsonContext.Default.NexusSettings));

        var exported = pc.Profiles.ExportProfile(other)!;
        Assert.True(exported.Lighting.DevicePins.ContainsKey(GpuOn(3)));
        Assert.False(exported.Lighting.DevicePins.ContainsKey(NewGpu));
    }

    [Fact]
    public void An_account_hold_defers_the_move_until_it_is_released()
    {
        using var pc = new Pc(Fixture());
        pc.Profiles.BeginHold("account-1");

        var held = MovedPc();
        Assert.Equal(SmbusIdSettlement.Outcome.Deferred, pc.Settle(held));
        Assert.Equal(LiveA, held[0].StableId);
        Assert.False(pc.Session.Failed);
        Assert.Empty(pc.Devices.SmbusBuslessIds);
        Assert.Contains(OldA, File.ReadAllText(pc.SettingsPath));
        Assert.Empty(Directory.GetFiles(pc.Dir, "*.pre-smbus-ids*"));

        pc.Profiles.ReleaseHold();
        var released = MovedPc();
        Assert.Equal(SmbusIdSettlement.Outcome.Settled, pc.Settle(released));
        Assert.Equal(NewA, released[0].StableId);
        Assert.Equal("Left stick", pc.Store.Load().Lighting.DeviceNames[NewA]);
    }

    [Fact]
    public void A_shared_pair_is_never_moved()
    {
        var settings = Fixture();
        settings.Devices.SmbusSharedIds = [NewA];
        using var pc = new Pc(settings);

        var devices = MovedPc();
        pc.Settle(devices);

        Assert.Equal(LiveA, devices[0].StableId);
        Assert.Equal("Left stick", pc.Store.Load().Lighting.DeviceNames[OldA]);
        Assert.False(pc.Devices.SmbusBuslessIds.ContainsKey(NewA));
        Assert.Equal(NewB, devices[1].StableId);
    }

    [Fact]
    public void Profile_files_move_with_a_copy_each_and_an_unreadable_one_is_left_alone()
    {
        using var pc = new Pc(new NexusSettings());
        var saved = pc.SavedProfile("Saved", Fixture());
        var broken = pc.Profiles.CreateProfile("Broken");
        var savedBefore = File.ReadAllBytes(pc.ProfilePath(saved));
        var brokenPath = pc.ProfilePath(broken.Id);
        File.WriteAllText(brokenPath, "{\"lighting\": {\"devicePins\": {\"" + OldA + "\": ");
        var brokenBefore = File.ReadAllBytes(brokenPath);

        Assert.Equal(SmbusIdSettlement.Outcome.Settled, pc.Settle(MovedPc()));

        Assert.Equal(savedBefore, File.ReadAllBytes(pc.ProfilePath(saved) + ".pre-smbus-ids"));
        var migrated = pc.ProfileOnDisk(saved);
        Assert.Equal("Left stick", migrated.Lighting.DeviceNames[NewA]);
        Assert.Equal("ocean", migrated.Lighting.DevicePins[NewBoard + "-1:z1"].Effect);
        Assert.Equal(brokenBefore, File.ReadAllBytes(brokenPath));
        Assert.False(File.Exists(brokenPath + ".pre-smbus-ids"));

        pc.NewRun();
        pc.Settle(MovedPc());
        Assert.Single(Directory.GetFiles(pc.Dir, $"profile-{saved}.json.pre-smbus-ids*"));
    }

    [Fact]
    public void A_failed_copy_before_the_commit_leaves_every_file_and_id_as_it_was()
    {
        using var pc = new Pc(Fixture());
        var first = pc.SavedProfile("First", Fixture());
        var second = pc.SavedProfile("Second", Fixture());
        // A directory where the copy goes makes the last profile's copy fail after the others were taken.
        Directory.CreateDirectory(pc.ProfilePath(second) + ".pre-smbus-ids");
        // A partial list records the two GPUs as shared first, so only the failed move is left.
        pc.Settle(MovedPc(), settled: false);
        pc.Store.FlushNow();
        var before = Directory.GetFiles(pc.Dir, "*.json").ToDictionary(f => f, File.ReadAllBytes);

        var devices = MovedPc();
        Assert.Equal(SmbusIdSettlement.Outcome.Failed, pc.Settle(devices));

        Assert.Equal(LiveA, devices[0].StableId);
        Assert.Empty(pc.Devices.SmbusBuslessIds);
        Assert.Equal("Left stick", pc.Store.Load().Lighting.DeviceNames[OldA]);
        pc.Store.FlushNow();
        foreach (var (path, bytes) in before)
        {
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        Assert.Contains(OldA, File.ReadAllText(pc.ProfilePath(first)));
        var later = MovedPc();
        Assert.Equal(SmbusIdSettlement.Outcome.None, pc.Settle(later));
        Assert.Equal(LiveA, later[0].StableId);
    }

    [Fact]
    public void A_profile_whose_rewrite_failed_after_the_commit_moves_when_it_is_next_read()
    {
        using var pc = new Pc(new NexusSettings());
        var first = pc.SavedProfile("First", Fixture());
        var second = pc.SavedProfile("Second", Fixture());
        // A directory at the temp path makes the second profile's write fail after the first was rewritten.
        var blocker = pc.ProfilePath(second) + ".tmp";
        Directory.CreateDirectory(blocker);

        Assert.Equal(SmbusIdSettlement.Outcome.Settled, pc.Settle(MovedPc()));
        Directory.Delete(blocker);

        Assert.Contains(NewA, File.ReadAllText(pc.ProfilePath(first)));
        Assert.Contains(OldA, File.ReadAllText(pc.ProfilePath(second)));
        pc.Profiles.SwitchProfile(second);
        Assert.Equal("Left stick", pc.Store.Load().Lighting.DeviceNames[NewA]);
        Assert.False(pc.Store.Load().Lighting.DeviceNames.ContainsKey(OldA));
    }

    [Fact]
    public void A_profile_written_with_numbered_ids_after_the_move_moves_when_it_is_switched_to()
    {
        using var pc = new Pc(new NexusSettings());
        var other = pc.SavedProfile("Other", new NexusSettings());
        Assert.Equal(SmbusIdSettlement.Outcome.Settled, pc.Settle(MovedPc()));

        // What a switch that raced the move, or an older build, leaves on disk.
        SafeJsonFile.Write(pc.ProfilePath(other), JsonSerializer.Serialize(FixtureOnLiveBus(), PersistenceJsonContext.Default.NexusSettings));
        pc.Profiles.SwitchProfile(other);

        Assert.Equal("Left stick", pc.Store.Load().Lighting.DeviceNames[NewA]);
        Assert.Equal("ocean", pc.Store.Load().Lighting.DevicePins[NewBoard + "-1:z1"].Effect);
        Assert.True(File.Exists(pc.ProfilePath(other) + ".pre-smbus-ids"));
    }

    [Fact]
    public void A_damaged_profile_the_move_skipped_moves_when_its_last_good_copy_is_read()
    {
        using var pc = new Pc(new NexusSettings());
        var damaged = pc.SavedProfile("Damaged", FixtureOnLiveBus());
        // A second write keeps the first as the last good copy.
        SafeJsonFile.Write(pc.ProfilePath(damaged), JsonSerializer.Serialize(FixtureOnLiveBus(), PersistenceJsonContext.Default.NexusSettings));
        File.WriteAllText(pc.ProfilePath(damaged), "{\"lighting\": {\"deviceNames\": {\"" + OnBus(OldA, 5) + "\": ");
        var damagedBytes = File.ReadAllBytes(pc.ProfilePath(damaged));

        Assert.Equal(SmbusIdSettlement.Outcome.Settled, pc.Settle(MovedPc()));
        Assert.Equal(damagedBytes, File.ReadAllBytes(pc.ProfilePath(damaged)));

        pc.Profiles.SwitchProfile(damaged);
        Assert.Equal("Left stick", pc.Store.Load().Lighting.DeviceNames[NewA]);
    }

    [Fact]
    public void The_scene_bindings_move_with_a_copy_of_the_scene_file()
    {
        var dir = TempDir();
        try
        {
            var scene = new LightingSceneStore(dir);
            var doc = scene.Load();
            doc.Bindings.Add(new SceneBinding { DeviceId = OldBoard + "-0" });
            doc.Bindings.Add(new SceneBinding { DeviceId = OldGpu1 });
            scene.Save(doc);
            var map = MapFor(MovedPc());

            Assert.True(SmbusIdMigration.ApplyToScene(scene, map));
            Assert.True(SmbusIdMigration.ApplyToScene(scene, map));

            Assert.Equal([NewBoard + "-0", OldGpu1], scene.Load().Bindings.Select(b => b.DeviceId));
            Assert.Single(Directory.GetFiles(dir, "lighting-scene.json.pre-smbus-ids*"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void An_import_moves_keys_the_way_this_pc_moved_them()
    {
        var settings = new NexusSettings();
        settings.Devices.SmbusBuslessIds = new()
        {
            [NewA] = new SmbusMovedId { Origin = LiveA },
            [NewGpu] = new SmbusMovedId { Origin = OldGpu1, CopiedTo = [OldGpu1, GpuOn(8)] },
        };
        settings.Devices.SmbusSharedIds = [NewGpu];

        var map = SmbusIdSettlement.ImportMap(settings, MovedPc());

        Assert.Equal([NewA], map.Ids);
        Assert.Equal(NewA + "-0", map.Rewrite(OldA + "-0"));
        var (text, _) = SmbusIdMigration.ApplyImport(new JsonObject { ["pins"] = new JsonObject { [NewGpu + ":z1"] = "x" } }.ToJsonString(), null, map);
        Assert.Equal($$$"""{"pins":{"{{{OldGpu1}}}:z1":"x","{{{GpuOn(8)}}}:z1":"x"}}""", text);
    }

    [Fact]
    public void An_imported_file_saved_under_numbered_ids_takes_the_live_ids()
    {
        var map = MapFor(MovedPc());
        var export = new JsonObject
        {
            ["name"] = "Fedora",
            ["profile"] = JsonNode.Parse(JsonSerializer.Serialize(Fixture(), PersistenceJsonContext.Default.NexusSettings)),
        }.ToJsonString();
        var wiring = new DeviceWiring
        {
            ZoneLedCounts = { [OldBoard + "-0"] = 48 },
            PortChains = { [OldBoard + "-0:seg0"] = [new ChainEntry { Key = "generic:fan", LedCount = 48 }] },
        };

        var (text, moved) = SmbusIdMigration.ApplyImport(export, wiring, map);

        var profile = JsonNode.Parse(text)!["profile"]!.Deserialize(PersistenceJsonContext.Default.NexusSettings)!;
        Assert.Equal("Left stick", profile.Lighting.DeviceNames[NewA]);
        Assert.DoesNotContain("___dev_i2c-0_", text);
        Assert.Equal(48, moved!.ZoneLedCounts[NewBoard + "-0"]);
        Assert.True(moved.PortChains.ContainsKey(NewBoard + "-0:seg0"));
        var damaged = "{\"lighting\": {\"" + OldA;
        Assert.Same(damaged, SmbusIdMigration.ApplyImport(damaged, null, map).Json);
        Assert.Same(export, SmbusIdMigration.ApplyImport(export, wiring, SmbusIdMap.Empty).Json);
    }

    [Fact]
    public void An_imported_file_holding_a_pair_under_two_bus_numbers_keeps_both()
    {
        var map = MapFor(MovedPc());
        var json = new JsonObject { ["lighting"] = new JsonObject { ["deviceNames"] = new JsonObject { [OldA] = "Left stick" } } }.ToJsonString();
        var wiring = new DeviceWiring { ZoneLedCounts = { [OldPrefix.Replace("i2c-0", "i2c-9") + "0x3B"] = 20 } };

        var (text, moved) = SmbusIdMigration.ApplyImport(json, wiring, map);

        Assert.Same(json, text);
        Assert.Same(wiring, moved);
    }

    private static RgbDevice Dram(int bus, string address, int index) => Typed(Linux(Piix4, bus, address, index), OpenRgbSmbusIds.DramType);

    private static RgbDevice Typed(RgbDevice d, uint type)
    {
        d.Type = type;
        return d;
    }

    private static string OnBus(string id, int bus) => id.Replace("i2c-0", $"i2c-{bus}");

    /// <summary>Two RAM sticks whose keys sit under an imported file's i2c-0 and this PC's i2c-5.</summary>
    private static NexusSettings RamUnderTwoBuses()
    {
        var s = new NexusSettings();
        s.Lighting.DevicePins[OldA] = new DevicePin { Effect = "fire" };
        s.Lighting.DevicePins[OldB] = new DevicePin { Effect = "ocean" };
        s.Lighting.DeviceLayouts[OldA] = new DeviceLayout { X = 10 };
        s.Lighting.DeviceLayouts[OldB] = new DeviceLayout { X = 20 };
        s.Lighting.DeviceNames[OldA] = "from the file";
        s.Lighting.DeviceNames[OnBus(OldA, 5)] = "from this PC";
        s.Devices.MappingKnownDevices = [OnBus(OldA, 5), OnBus(OldB, 5)];
        return s;
    }

    [Fact]
    public void Ram_keys_under_two_bus_numbers_merge_with_the_current_bus_winning()
    {
        using var pc = new Pc(RamUnderTwoBuses());
        pc.Store.FlushNow();
        var original = File.ReadAllBytes(pc.SettingsPath);

        var sticks = new List<RgbDevice> { Dram(5, "0x3B", 0), Dram(5, "0x3C", 1) };
        Assert.Equal(SmbusIdSettlement.Outcome.Settled, pc.Settle(sticks));

        Assert.Equal([NewA, NewB], sticks.Select(d => d.StableId));
        var l = pc.Store.Load().Lighting;
        Assert.Equal("from this PC", l.DeviceNames[NewA]);
        Assert.Equal("fire", l.DevicePins[NewA].Effect);
        Assert.Equal("ocean", l.DevicePins[NewB].Effect);
        Assert.Equal(10, l.DeviceLayouts[NewA].X);
        Assert.Equal(20, l.DeviceLayouts[NewB].X);
        Assert.Equal([NewA, NewB], pc.Devices.MappingKnownDevices);
        Assert.Equal(OnBus(OldA, 5), pc.Devices.SmbusBuslessIds[NewA].Origin);
        Assert.True(pc.Devices.SmbusBuslessIds[NewA].Ram);
        Assert.Empty(pc.Devices.SmbusSharedIds);
        Assert.Equal(original, File.ReadAllBytes(pc.SettingsPath + ".pre-smbus-ids"));
        Assert.All(l.DeviceNames.Keys.Concat(l.DevicePins.Keys).Concat(l.DeviceLayouts.Keys), k => Assert.DoesNotContain("___dev_i2c-", k));

        pc.NewRun();
        var again = new List<RgbDevice> { Dram(5, "0x3B", 0), Dram(5, "0x3C", 1) };
        Assert.Equal(SmbusIdSettlement.Outcome.None, pc.Settle(again));
        Assert.Equal([NewA, NewB], again.Select(d => d.StableId));
        Assert.Single(Directory.GetFiles(pc.Dir, "settings.json.pre-smbus-ids*"));
    }

    [Fact]
    public void An_import_merges_ram_keys_under_two_bus_numbers_with_the_current_bus_winning()
    {
        var settings = new NexusSettings();
        settings.Devices.SmbusBuslessIds = new() { [NewA] = new SmbusMovedId { Origin = OnBus(OldA, 5), Ram = true } };
        var map = SmbusIdSettlement.ImportMap(settings, [Dram(5, "0x3B", 0)]);
        var json = new JsonObject
        {
            ["lighting"] = new JsonObject { ["deviceNames"] = new JsonObject { [OldA] = "from the file", [OnBus(OldA, 5)] = "from this PC" } },
        }.ToJsonString();

        var (text, _) = SmbusIdMigration.ApplyImport(json, null, map);

        Assert.Equal("""{"lighting":{"deviceNames":{"openrgb-l-I2C__SMBus_PIIX4_adapter_port_0_at_0b00__address_0x3B":"from this PC"}}}""", text);
        var strict = SmbusIdSettlement.ImportMap(settings, [Linux(Piix4, 5, "0x3B", 0)]);
        Assert.Same(json, SmbusIdMigration.ApplyImport(json, null, strict).Json);
    }

    [Theory]
    [InlineData(2u)]
    [InlineData(0u)]
    [InlineData(999u)]
    public void A_non_ram_pair_under_two_bus_numbers_stays_numbered_and_shared(uint type)
    {
        using var pc = new Pc(WithPins(OldGpu1, OldGpu2));

        var gpu = new List<RgbDevice> { Typed(Linux(Gpu, 3, "0x29", 0), type) };
        pc.Settle(gpu);

        Assert.Equal(OldGpu1, gpu[0].StableId);
        Assert.Contains(NewGpu, pc.Devices.SmbusSharedIds);
        Assert.Empty(pc.Devices.SmbusBuslessIds);
        var pins = pc.Store.Load().Lighting.DevicePins;
        Assert.True(pins.ContainsKey(OldGpu1) && pins.ContainsKey(OldGpu2));
    }

    [Fact]
    public void A_shared_ram_pair_stays_numbered()
    {
        var settings = RamUnderTwoBuses();
        settings.Devices.SmbusSharedIds = [NewA];
        using var pc = new Pc(settings);

        var sticks = new List<RgbDevice> { Dram(5, "0x3B", 0), Dram(5, "0x3C", 1) };
        pc.Settle(sticks);

        Assert.Equal(OnBus(OldA, 5), sticks[0].StableId);
        Assert.Equal(NewB, sticks[1].StableId);
        var names = pc.Store.Load().Lighting.DeviceNames;
        Assert.Equal("from the file", names[OldA]);
        Assert.Equal("from this PC", names[OnBus(OldA, 5)]);
    }

    [Fact]
    public void A_heal_leaves_keys_under_a_bus_number_the_pair_was_never_known_under()
    {
        using var pc = new Pc(WithPins(OldGpu1));
        var other = pc.SavedProfile("Other", new NexusSettings());
        pc.Settle([Linux(Gpu, 3, "0x29", 0)]);

        SafeJsonFile.Write(pc.ProfilePath(other), JsonSerializer.Serialize(WithPins(GpuOn(6)), PersistenceJsonContext.Default.NexusSettings));
        pc.Profiles.SwitchProfile(other);

        var pins = pc.Store.Load().Lighting.DevicePins;
        Assert.True(pins.ContainsKey(GpuOn(6)));
        Assert.False(pins.ContainsKey(NewGpu));
    }

    [Fact]
    public void A_heal_merges_ram_keys_under_another_bus_number_with_the_recorded_one_winning()
    {
        using var pc = new Pc(new NexusSettings());
        var other = pc.SavedProfile("Other", new NexusSettings());
        pc.Settle([Dram(5, "0x3B", 0)]);
        Assert.True(pc.Devices.SmbusBuslessIds[NewA].Ram);

        var file = new NexusSettings();
        file.Lighting.DeviceNames[OldA] = "from i2c-0";
        file.Lighting.DeviceNames[OnBus(OldA, 5)] = "from i2c-5";
        file.Lighting.DevicePins[OldA] = new DevicePin { Effect = "fire" };
        SafeJsonFile.Write(pc.ProfilePath(other), JsonSerializer.Serialize(file, PersistenceJsonContext.Default.NexusSettings));
        pc.Profiles.SwitchProfile(other);

        var l = pc.Store.Load().Lighting;
        Assert.Equal("from i2c-5", l.DeviceNames[NewA]);
        Assert.Equal("fire", l.DevicePins[NewA].Effect);
    }

    [Fact]
    public void A_heal_whose_copy_fails_leaves_the_file_as_it_is()
    {
        using var pc = new Pc(new NexusSettings());
        var other = pc.SavedProfile("Other", new NexusSettings());
        Assert.Equal(SmbusIdSettlement.Outcome.Settled, pc.Settle(MovedPc()));

        SafeJsonFile.Write(pc.ProfilePath(other), JsonSerializer.Serialize(Fixture(), PersistenceJsonContext.Default.NexusSettings));
        // A directory where the copy goes makes it fail.
        Directory.CreateDirectory(pc.ProfilePath(other) + ".pre-smbus-ids");
        pc.Profiles.SwitchProfile(other);

        var names = pc.Store.Load().Lighting.DeviceNames;
        Assert.Equal("Left stick", names[OldA]);
        Assert.False(names.ContainsKey(NewA));
    }

    [Fact]
    public void A_pc_with_no_linux_i2c_pairs_reads_no_files()
    {
        using var pc = new Pc(Fixture());
        var windows = new List<RgbDevice> { new() { Location = "I2C: PawnIO SMBus PIIX4 0, address 0x71" } };

        Assert.Equal(SmbusIdSettlement.Outcome.None, pc.Settle(windows));
        Assert.False(pc.Session.Healed);
        Assert.Empty(Directory.GetFiles(pc.Dir, "*.pre-smbus-ids*"));
    }
}
