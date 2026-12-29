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
    private const string MsiBoard = "openrgb-s-7E5600000001";

    private static RgbDevice Linux(string adapter, int bus, string address, int index = 0, string name = "ENE DRAM") => new()
    {
        Index = index,
        Name = name,
        Location = $"I2C: {adapter} (/dev/i2c-{bus}), address {address}",
    };

    /// <summary>The fixture's PC after a distro change: the PIIX4 adapter on i2c-5, the two GPUs on i2c-4 and i2c-9.</summary>
    private static List<RgbDevice> MovedPc()
    {
        var devices = new List<RgbDevice>
        {
            Linux(Piix4, 5, "0x3B", 0),
            Linux(Piix4, 5, "0x3C", 1),
            Linux(Piix4, 5, "0x4E", 2, "ASUS Aura SMBus Motherboard"),
            Linux(Gpu, 4, "0x29", 3, "AMD Radeon RX 7900 XTX"),
            Linux(Gpu, 9, "0x29", 4, "AMD Radeon RX 7900 XTX"),
            new() { Index = 5, Name = "MSI MYSTIC LIGHT", Serial = "7E5600000001", Location = "HID: /dev/hidraw2" },
        };
        OpenRgbSmbusIds.Assign(devices);
        return devices;
    }

    private static string FixturePath => Path.Combine(AppContext.BaseDirectory, "Fixtures", "linux-smbus-numbered", "settings.json");

    private static NexusSettings Fixture() =>
        JsonSerializer.Deserialize(File.ReadAllText(FixturePath), PersistenceJsonContext.Default.NexusSettings)!;

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nexus-smbus-ids-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void A_linux_i2c_device_id_leaves_out_the_bus_number(int bus)
    {
        var d = Linux(Piix4, bus, "0x3B");
        Assert.Equal(NewA, d.StableId);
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
        OpenRgbSmbusIds.Assign([d]);
        Assert.Equal("openrgb-l-" + PreviousSanitize(location), d.StableId);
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
        OpenRgbSmbusIds.Assign([serial, pinned, indexed]);

        Assert.Equal("openrgb-s-AB_12", serial.StableId);
        Assert.Equal("openrgb-9", pinned.StableId);
        Assert.Equal("openrgb-3", indexed.StableId);
    }

    [Fact]
    public void Two_adapters_sharing_a_name_keep_their_bus_numbered_ids_and_log_it_once()
    {
        var adapter = "AMDGPU DM i2c hw bus " + Guid.NewGuid().ToString("N")[..6];
        var lines = new List<string>();
        void Capture(string line) { lock (lines) { lines.Add(line); } }
        ServiceLog.LineWritten += Capture;
        try
        {
            for (var scan = 0; scan < 3; scan++)
            {
                var gpus = new List<RgbDevice> { Linux(adapter, 3, "0x29", 0), Linux(adapter, 7, "0x29", 1), Linux(Piix4, 0, "0x3B", 2) };
                OpenRgbSmbusIds.Assign(gpus);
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
        var map = SmbusIdMap.From(MovedPc());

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
        // Serial ids stay as they were.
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

        Assert.True(SmbusIdMap.From([new RgbDevice { Location = "I2C: PawnIO SMBus PIIX4 0, address 0x71" }]).IsEmpty);
        Assert.False(SmbusIdMigration.Apply(s, SmbusIdMap.From([new RgbDevice { Location = "I2C: PawnIO SMBus PIIX4 0, address 0x71" }])));
        // Two sticks reported at one address on two same-named adapters: their old keys stay.
        Assert.False(SmbusIdMigration.Apply(s, SmbusIdMap.From([Linux(Piix4, 5, "0x3B", 0), Linux(Piix4, 6, "0x3B", 1)])));
        Assert.Equal(before, JsonSerializer.Serialize(s, PersistenceJsonContext.Default.NexusSettings));
    }

    [Fact]
    public void Where_old_and_new_keys_meet_an_existing_bus_less_key_wins_then_the_bus_this_boot_has()
    {
        var map = SmbusIdMap.From(MovedPc());
        const string Live = "openrgb-l-I2C__SMBus_PIIX4_adapter_port_0_at_0b00___dev_i2c-5___address_0x3B";
        var bothOld = new JsonObject { [OldA] = "from i2c-0", [Live] = "from i2c-5" };
        var withNew = new JsonObject { [OldA] = "from i2c-0", [NewA] = "bus-less", [Live] = "from i2c-5" };
        var list = new JsonArray(OldA, Live, NewB);

        Assert.True(SmbusIdMigration.Rewrite(bothOld, map));
        Assert.True(SmbusIdMigration.Rewrite(withNew, map));
        Assert.True(SmbusIdMigration.Rewrite(list, map));

        Assert.Equal("""{"openrgb-l-I2C__SMBus_PIIX4_adapter_port_0_at_0b00__address_0x3B":"from i2c-5"}""", bothOld.ToJsonString());
        Assert.Equal("""{"openrgb-l-I2C__SMBus_PIIX4_adapter_port_0_at_0b00__address_0x3B":"bus-less"}""", withNew.ToJsonString());
        Assert.Equal([NewA, NewB], list.Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public void The_store_keeps_a_copy_of_settings_json_before_rewriting_it_and_runs_once()
    {
        var dir = TempDir();
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.Copy(FixturePath, path);
            using var store = new JsonConfigStore(path);
            store.Load();
            // Loading stamps the fixture current; the copy is of the file the migration rewrites.
            store.FlushNow();
            var original = File.ReadAllBytes(path);
            Assert.Contains(OldA, File.ReadAllText(path));
            var map = SmbusIdMap.From(MovedPc());

            Assert.True(SmbusIdMigration.ApplyToStore(store, map));
            store.FlushNow();

            Assert.Equal(original, File.ReadAllBytes(path + ".pre-smbus-ids"));
            Assert.Equal("Left stick", store.Load().Lighting.DeviceNames[NewA]);
            Assert.Contains(NewA, File.ReadAllText(path));
            Assert.False(SmbusIdMigration.ApplyToStore(store, map));
            Assert.Single(Directory.GetFiles(dir, "settings.json.pre-smbus-ids*"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Profile_files_move_with_a_copy_each_and_an_unreadable_one_is_left_alone()
    {
        var dir = TempDir();
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, JsonSerializer.Serialize(new NexusSettings(), PersistenceJsonContext.Default.NexusSettings));
            using var store = new JsonConfigStore(path);
            using var pm = new ProfileManager(store, autosave: false);
            pm.Initialize();
            var saved = pm.CreateProfile("Saved");
            var broken = pm.CreateProfile("Broken");
            pm.SwitchProfile(pm.GetManifest().Profiles[0].Id);

            var savedPath = Path.Combine(dir, $"profile-{saved.Id}.json");
            var data = Fixture();
            SafeJsonFile.Write(savedPath, JsonSerializer.Serialize(data, PersistenceJsonContext.Default.NexusSettings));
            var savedBefore = File.ReadAllBytes(savedPath);
            var brokenPath = Path.Combine(dir, $"profile-{broken.Id}.json");
            File.WriteAllText(brokenPath, "{\"lighting\": {\"devicePins\": {\"" + OldA + "\": ");
            var brokenBefore = File.ReadAllBytes(brokenPath);
            var map = SmbusIdMap.From(MovedPc());

            Assert.Equal(1, pm.MigrateSmbusIds(map));

            Assert.Equal(savedBefore, File.ReadAllBytes(savedPath + ".pre-smbus-ids"));
            var migrated = JsonSerializer.Deserialize(SafeJsonFile.ReadText(savedPath)!, PersistenceJsonContext.Default.NexusSettings)!;
            Assert.Equal("Left stick", migrated.Lighting.DeviceNames[NewA]);
            Assert.Equal("ocean", migrated.Lighting.DevicePins[NewBoard + "-1:z1"].Effect);
            Assert.Equal(brokenBefore, File.ReadAllBytes(brokenPath));
            Assert.False(File.Exists(brokenPath + ".pre-smbus-ids"));

            Assert.Equal(0, pm.MigrateSmbusIds(map));
            Assert.Single(Directory.GetFiles(dir, $"profile-{saved.Id}.json.pre-smbus-ids*"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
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
            var map = SmbusIdMap.From(MovedPc());

            Assert.True(SmbusIdMigration.ApplyToScene(scene, map));

            Assert.Equal([NewBoard + "-0", OldGpu1], scene.Load().Bindings.Select(b => b.DeviceId));
            Assert.True(File.Exists(Path.Combine(dir, "lighting-scene.json.pre-smbus-ids")));
            Assert.False(SmbusIdMigration.ApplyToScene(scene, map));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void An_imported_file_saved_under_numbered_ids_takes_the_live_ids()
    {
        var map = SmbusIdMap.From(MovedPc());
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

        var text = SmbusIdMigration.ApplyText(export, map);
        var moved = SmbusIdMigration.Apply(wiring, map)!;

        var profile = JsonNode.Parse(text)!["profile"]!.Deserialize(PersistenceJsonContext.Default.NexusSettings)!;
        Assert.Equal("Left stick", profile.Lighting.DeviceNames[NewA]);
        Assert.DoesNotContain("___dev_i2c-0_", text);
        Assert.Equal(48, moved.ZoneLedCounts[NewBoard + "-0"]);
        Assert.True(moved.PortChains.ContainsKey(NewBoard + "-0:seg0"));
        var damaged = "{\"lighting\": {\"" + OldA;
        Assert.Same(damaged, SmbusIdMigration.ApplyText(damaged, map));
        Assert.Same(export, SmbusIdMigration.ApplyText(export, SmbusIdMap.Empty));
    }
}
