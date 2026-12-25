using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Mappings;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Lighting.Scene;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;

namespace Nexus.Service.Tests.Lighting.Rgb;

/// <summary>
/// Verifies the one-time MS-7E56 zone-key remap after the phantom JAF zone is
/// removed, including real RgbBridge, ProfileManager, reset, 3D scene, and
/// scrubbed four-zone settings fixture coverage.
/// </summary>
public class Msi761JafRemovedMigrationTests
{
    private const string Serial = "7E5600000001";
    private const string BaseId = "openrgb-s-7E5600000001";

    private sealed class FakeBoardController : IRgbController
    {
        public readonly SemaphoreSlim GetDevicesCalled = new(0);
        public readonly List<(int ZoneIndex, int NewSize)> Resizes = new();
        private readonly IReadOnlyList<RgbDevice> _devices;

        public FakeBoardController(IReadOnlyList<RgbDevice> devices) => _devices = devices;

        public bool IsConnected => true;
        public event Action? DeviceListChanged { add { } remove { } }
        public event Action<bool>? DetectionStateChanged { add { } remove { } }
        public event Action? DetectionProgress { add { } remove { } }
        public event Action<int, uint, uint>? WriteRejected { add { } remove { } }
        public Task<IReadOnlyList<int>> GetControllerAddressesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<int>>(_devices.Select(d => d.Address).ToList());
        public Task<bool> RescanAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> SetSettingsAsync(string key, string valueJson, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> TryConnectAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task DisconnectAsync() => Task.CompletedTask;

        public Task<IReadOnlyList<RgbDevice>> GetDevicesAsync(CancellationToken ct = default)
        {
            GetDevicesCalled.Release();
            return Task.FromResult(_devices);
        }

        public Task SetDirectModeAsync(RgbDevice device, CancellationToken ct = default) => Task.CompletedTask;
        public Task PushFrameAsync(int address, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOffAsync(int address, int ledCount, CancellationToken ct = default) => Task.CompletedTask;
        public Task PushZoneFrameAsync(int address, int zoneIndex, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default) => Task.CompletedTask;

        public Task ResizeZoneAsync(int address, int zoneIndex, int newSize, CancellationToken ct = default)
        {
            lock (Resizes) { Resizes.Add((zoneIndex, newSize)); }
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static RgbDevice Ms7E56ThreeZone(string serial = Serial) => new()
    {
        Index = 0,
        Address = 0,
        Name = "MSI MYSTIC LIGHT",
        Vendor = "MSI",
        Serial = serial,
        Type = 0,
        Zones =
        {
            new RgbZone { Name = "JARGB 1", LedCount = 240, LedsMin = 0, LedsMax = 240, ZoneType = 1, Flags = RgbZone.FlagConfigurableSize },
            new RgbZone { Name = "JARGB 2", LedCount = 240, LedsMin = 0, LedsMax = 240, ZoneType = 1, Flags = RgbZone.FlagConfigurableSize },
            new RgbZone { Name = "JARGB 3", LedCount = 240, LedsMin = 0, LedsMax = 240, ZoneType = 1, Flags = RgbZone.FlagConfigurableSize },
        },
    };

    private static RgbDevice Msi761FourZone(string name, string serial) => new()
    {
        Index = 0,
        Address = 0,
        Name = name,
        Vendor = "MSI",
        Serial = serial,
        Type = 0,
        Zones =
        {
            new RgbZone { Name = "JAF", LedCount = 60, ZoneType = 1 },
            new RgbZone { Name = "JARGB 1", LedCount = 60, ZoneType = 1 },
            new RgbZone { Name = "JARGB 2", LedCount = 60, ZoneType = 1 },
            new RgbZone { Name = "JARGB 3", LedCount = 60, ZoneType = 1 },
        },
    };

    private static string MakeTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nexus-msi761-{tag}-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static NexusSettings FourZonePinnedSettings()
    {
        var s = new NexusSettings();
        s.Lighting.Sync = "sweepcomet";
        s.Lighting.DeviceLayouts["openrgb-l-I2C__PawnIO_SMBus_PIIX4_0__address_0x71"] =
            new DeviceLayout { X = 0, Y = 0, W = 1000, H = 600 };
        s.Lighting.DeviceLayouts[$"{BaseId}-0"] = new DeviceLayout { X = 0, Y = 0, W = 1000, H = 600 };
        s.Lighting.DeviceLayouts[$"{BaseId}-1"] = new DeviceLayout { X = 10, Y = 0, W = 1000, H = 600 };
        s.Lighting.DeviceLayouts[$"{BaseId}-2"] = new DeviceLayout { X = 20, Y = 0, W = 1000, H = 600 };
        s.Lighting.DeviceLayouts[$"{BaseId}-3"] = new DeviceLayout
        {
            X = 173.38628f,
            Y = 104.03176f,
            W = 653.2275f,
            H = 391.93646f,
        };
        s.Lighting.DeviceLayouts["ibp:km10-keyboard:p-00000001:leds"] =
            new DeviceLayout { X = 0, Y = 0, W = 1000, H = 600 };

        s.Lighting.DevicePins["openrgb-l-I2C__PawnIO_SMBus_PIIX4_0__address_0x71"] =
            new DevicePin { Kind = "animate", Effect = "sensorheat" };
        s.Lighting.DevicePins[$"{BaseId}-0"] = new DevicePin { Kind = "animate", Effect = "sensorheat" };
        s.Lighting.DevicePins[$"{BaseId}-1"] = new DevicePin { Kind = "animate", Effect = "sensorheat" };
        s.Lighting.DevicePins[$"{BaseId}-2"] = new DevicePin { Kind = "animate", Effect = "plasma" };
        s.Lighting.DevicePins[$"{BaseId}-3"] = new DevicePin { Kind = "animate", Effect = "rainbow" };
        s.Lighting.DevicePins["ibp:km10-keyboard:p-00000001:leds"] =
            new DevicePin { Kind = "animate", Effect = "liquidchrome" };

        s.Devices.ZoneLedCounts[$"{BaseId}-0"] = 60;
        s.Devices.ZoneLedCounts[$"{BaseId}-1"] = 60;
        s.Devices.ZoneLedCounts[$"{BaseId}-2"] = 60;
        s.Devices.ZoneLedCounts[$"{BaseId}-3"] = 60;

        s.Devices.MappingKnownDevices = new List<string>
        {
            "openrgb-l-I2C__PawnIO_SMBus_PIIX4_0__address_0x71",
            $"{BaseId}-0",
            $"{BaseId}-1",
            $"{BaseId}-2",
            $"{BaseId}-3",
            "ibp:km10-keyboard:p-00000001:leds",
        };
        return s;
    }

    [Fact]
    public void Scrubbed_four_zone_fixture_remaps_and_persists_cleanly()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "msi761-ms7e56-four-zone", "settings.json");
        Assert.True(File.Exists(fixture), $"Missing fixture at {fixture}");

        var dir = MakeTempDir("four-zone-fixture");
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.Copy(fixture, path);
            var devices = new[] { Ms7E56ThreeZone() };

            using (var store = new JsonConfigStore(path))
            {
                var loaded = store.Load();
                Assert.True(Msi761JafRemovedMigration.NeedsApply(loaded, devices));
                store.Update(s => Msi761JafRemovedMigration.Apply(s, devices));
            }

            using var reloadedStore = new JsonConfigStore(path);
            var reloaded = reloadedStore.Load();
            Assert.False(Msi761JafRemovedMigration.NeedsApply(reloaded, devices));

            Assert.False(reloaded.Lighting.DeviceLayouts.ContainsKey($"{BaseId}-3"));
            Assert.Equal(173.38628f, reloaded.Lighting.DeviceLayouts[$"{BaseId}-2"].X);
            Assert.Equal(104.03176f, reloaded.Lighting.DeviceLayouts[$"{BaseId}-2"].Y);
            Assert.Equal(653.2275f, reloaded.Lighting.DeviceLayouts[$"{BaseId}-2"].W);
            Assert.Equal(391.93646f, reloaded.Lighting.DeviceLayouts[$"{BaseId}-2"].H);

            Assert.False(reloaded.Lighting.DevicePins.ContainsKey($"{BaseId}-3"));
            Assert.Equal("sensorheat", reloaded.Lighting.DevicePins[$"{BaseId}-0"].Effect);
            Assert.Equal("sensorheat", reloaded.Lighting.DevicePins[$"{BaseId}-1"].Effect);
            Assert.Equal("sensorheat", reloaded.Lighting.DevicePins[$"{BaseId}-2"].Effect);
            Assert.Equal("liquidchrome", reloaded.Lighting.DevicePins["ibp:km10-keyboard:p-00000001:leds"].Effect);

            Assert.Equal(3, reloaded.Devices.ZoneLedCounts.Count);
            Assert.Equal(60, reloaded.Devices.ZoneLedCounts[$"{BaseId}-0"]);
            Assert.Equal(60, reloaded.Devices.ZoneLedCounts[$"{BaseId}-1"]);
            Assert.Equal(60, reloaded.Devices.ZoneLedCounts[$"{BaseId}-2"]);
            Assert.DoesNotContain($"{BaseId}-3", reloaded.Devices.MappingKnownDevices);
            Assert.Contains($"{BaseId}-2", reloaded.Devices.MappingKnownDevices);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task RgbBridge_refresh_runs_split_migration_before_jaf_remap_and_migrates_scene_outside_config_lock()
    {
        var dir = MakeTempDir("bridge-refresh");
        try
        {
            var settingsPath = Path.Combine(dir, "settings.json");
            var seed = FourZonePinnedSettings();
            seed.Devices.ZoneLedCounts[$"{BaseId}-0"] = 12;
            seed.Devices.ZoneLedCounts[$"{BaseId}-1"] = 24;
            seed.Devices.ZoneLedCounts[$"{BaseId}-2"] = 36;
            seed.Devices.ZoneLedCounts[$"{BaseId}-3"] = 48;
            seed.Devices.DeviceLedOverrides[BaseId] = new()
            {
                new SegmentLedOverride { Segment = 0, LedIndex = 1, U = 0.1f, V = 0.1f },
                new SegmentLedOverride { Segment = 2, LedIndex = 7, U = 0.5f, V = 0.5f },
            };
            File.WriteAllText(settingsPath, JsonSerializer.Serialize(seed, PersistenceJsonContext.Default.NexusSettings));

            var sceneStore = new LightingSceneStore(dir);
            sceneStore.Save(new LightingSceneDoc
            {
                Bindings = new()
                {
                    new SceneBinding { DeviceId = $"{BaseId}-0", Targets = { new SceneTarget { ObjectId = "case", AnchorId = "a0" } } },
                    new SceneBinding { DeviceId = $"{BaseId}-1", Targets = { new SceneTarget { ObjectId = "case", AnchorId = "a1" } } },
                    new SceneBinding { DeviceId = $"{BaseId}-3", Targets = { new SceneTarget { ObjectId = "case", AnchorId = "a3" } } },
                    new SceneBinding { DeviceId = "other-device", Targets = { new SceneTarget { ObjectId = "case", AnchorId = "a9" } } },
                },
            });

            var store = new TestableConfigStore(settingsPath);
            var sceneChangedSawMigratedConfig = false;
            // Exercises the LightingSceneService.Apply -> _config.Load() call path from sceneStore.Changed
            // to prove sceneStore.Save runs outside _store.Update without lock-order inversion.
            sceneStore.Changed += () =>
            {
                var cfg = store.Load();
                sceneChangedSawMigratedConfig = cfg.Devices.Msi761JafRemovedMigrated.Contains(BaseId);
            };

            var controller = new FakeBoardController(new[] { Ms7E56ThreeZone() });
            var engine = new LightingEngine();
            var setChanged = new SemaphoreSlim(0);

            using var bridge = new RgbBridge(
                new OpenRgbProcessManager(Path.Combine(dir, "missing-openrgb")),
                controller,
                engine,
                store,
                new StubUsbEnumerator(),
                sceneStore: sceneStore);
            bridge.DeviceSetChanged += () => setChanged.Release();

            bridge.Activate();
            Assert.True(await setChanged.WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.True(sceneChangedSawMigratedConfig);

            var after = store.Load();
            Assert.False(after.Devices.DeviceLedOverrides.ContainsKey(BaseId));
            Assert.False(after.Devices.DeviceLedOverrides.ContainsKey($"{BaseId}-0"));
            Assert.Equal(7, Assert.Single(after.Devices.DeviceLedOverrides[$"{BaseId}-1"]).LedIndex);

            Assert.Equal(24, after.Devices.ZoneLedCounts[$"{BaseId}-0"]);
            Assert.Equal(36, after.Devices.ZoneLedCounts[$"{BaseId}-1"]);
            Assert.Equal(48, after.Devices.ZoneLedCounts[$"{BaseId}-2"]);
            Assert.False(after.Devices.ZoneLedCounts.ContainsKey($"{BaseId}-3"));
            lock (controller.Resizes)
            {
                Assert.Contains((0, 24), controller.Resizes);
                Assert.Contains((1, 36), controller.Resizes);
                Assert.Contains((2, 48), controller.Resizes);
            }

            var scene = sceneStore.Load();
            Assert.Equal(
                new[] { $"{BaseId}-0", $"{BaseId}-2", "other-device" },
                scene.Bindings.Select(b => b.DeviceId).ToArray());
            Assert.Contains(BaseId, scene.Msi761JafRemovedMigrated);

            bridge.Dispose();
            bridge.AwaitShutdown();
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Scene_remap_is_idempotent_even_if_scene_marker_is_lost()
    {
        var dir = MakeTempDir("scene-idempotent");
        try
        {
            var sceneStore = new LightingSceneStore(dir);
            sceneStore.Save(new LightingSceneDoc
            {
                Bindings = new()
                {
                    new SceneBinding { DeviceId = $"{BaseId}-0", Targets = { new SceneTarget { ObjectId = "case", AnchorId = "a0" } } },
                    new SceneBinding { DeviceId = $"{BaseId}-1", Targets = { new SceneTarget { ObjectId = "case", AnchorId = "a1" } } },
                    new SceneBinding { DeviceId = $"{BaseId}-3", Targets = { new SceneTarget { ObjectId = "case", AnchorId = "a3" } } },
                },
            });

            var devices = new[] { Ms7E56ThreeZone() };
            Assert.True(Msi761JafRemovedMigration.ApplyScene(sceneStore, devices));
            Assert.False(Msi761JafRemovedMigration.ApplyScene(sceneStore, devices));

            // Even if the scene doc's marker were cleared, absence of trailing old-layout binding blocks a second shift
            var doc = sceneStore.Load();
            doc.Msi761JafRemovedMigrated.Clear();
            sceneStore.Save(doc);

            Assert.True(Msi761JafRemovedMigration.ApplyScene(sceneStore, devices));
            Assert.False(Msi761JafRemovedMigration.ApplyScene(sceneStore, devices));
            Assert.Equal(
                new[] { $"{BaseId}-0", $"{BaseId}-2" },
                sceneStore.Load().Bindings.Select(b => b.DeviceId).ToArray());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Lighting_reset_after_migration_never_re_runs_remap_or_drops_new_jargb1()
    {
        var dir = MakeTempDir("reset-guard");
        try
        {
            var settingsPath = Path.Combine(dir, "settings.json");
            File.WriteAllText(settingsPath, JsonSerializer.Serialize(FourZonePinnedSettings(), PersistenceJsonContext.Default.NexusSettings));

            using var store = new JsonConfigStore(settingsPath);
            using var pm = new ProfileManager(store);
            pm.Initialize();
            var devices = new[] { Ms7E56ThreeZone() };

            store.Update(s => Msi761JafRemovedMigration.Apply(s, devices));
            Assert.False(Msi761JafRemovedMigration.NeedsApply(store.Load(), devices));

            var activeId = pm.GetManifest().ActiveProfileId;
            pm.ResetCategory(activeId, ProfileSharing.Lighting);

            store.Update(s =>
            {
                s.Lighting.DevicePins[$"{BaseId}-0"] = new DevicePin { Kind = "animate", Effect = "fire" };
                s.Lighting.DeviceLayouts[$"{BaseId}-0"] = new DeviceLayout { X = 42f };
            });

            Assert.False(Msi761JafRemovedMigration.NeedsApply(store.Load(), devices));
            Assert.False(Msi761JafRemovedMigration.Apply(store.Load(), devices));
            Assert.Equal("fire", store.Load().Lighting.DevicePins[$"{BaseId}-0"].Effect);
            Assert.Equal(42f, store.Load().Lighting.DeviceLayouts[$"{BaseId}-0"].X);

            store.Update(s => s.Lighting.Msi761JafRemovedMigrated = new List<string>());
            Assert.False(Msi761JafRemovedMigration.NeedsApply(store.Load(), devices));
            Assert.False(Msi761JafRemovedMigration.Apply(store.Load(), devices));
            Assert.Equal("fire", store.Load().Lighting.DevicePins[$"{BaseId}-0"].Effect);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ProfileManager_switch_remaps_older_saved_profile_even_without_trailing_zone_key()
    {
        var dir = MakeTempDir("profile-switch");
        try
        {
            var settingsPath = Path.Combine(dir, "settings.json");
            File.WriteAllText(settingsPath, JsonSerializer.Serialize(FourZonePinnedSettings(), PersistenceJsonContext.Default.NexusSettings));

            using var store = new JsonConfigStore(settingsPath);
            using var pm = new ProfileManager(store);
            pm.Initialize();
            var primaryId = pm.GetManifest().ActiveProfileId;
            var second = pm.CreateProfile("Second");

            // Give the second profile keys ONLY on old JARGB 1 and JARGB 2 (no trailing -3 key)
            store.Update(s =>
            {
                s.Lighting.DeviceLayouts.Clear();
                s.Lighting.DevicePins.Clear();
                s.Lighting.DevicePins[$"{BaseId}-1"] = new DevicePin { Kind = "animate", Effect = "ocean" };
                s.Lighting.DevicePins[$"{BaseId}-2"] = new DevicePin { Kind = "animate", Effect = "fire" };
            });
            pm.SwitchProfile(primaryId);

            // Migrate live hardware while on primary
            var devices = new[] { Ms7E56ThreeZone() };
            store.Update(s => Msi761JafRemovedMigration.Apply(s, devices));

            // Switch to the unmigrated second profile: remaps -1 -> -0 and -2 -> -1 once
            pm.SwitchProfile(second.Id);
            var afterFirstSwitch = store.Load();
            Assert.Equal("ocean", afterFirstSwitch.Lighting.DevicePins[$"{BaseId}-0"].Effect);
            Assert.Equal("fire", afterFirstSwitch.Lighting.DevicePins[$"{BaseId}-1"].Effect);
            Assert.False(afterFirstSwitch.Lighting.DevicePins.ContainsKey($"{BaseId}-2"));

            // Switch away and back: idempotent
            pm.SwitchProfile(primaryId);
            pm.SwitchProfile(second.Id);
            var afterSecondSwitch = store.Load();
            Assert.Equal("ocean", afterSecondSwitch.Lighting.DevicePins[$"{BaseId}-0"].Effect);
            Assert.Equal("fire", afterSecondSwitch.Lighting.DevicePins[$"{BaseId}-1"].Effect);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Uniform_effect_four_zone_counts_remap_without_creating_pins_or_layouts()
    {
        var s = new NexusSettings();
        s.Lighting.Sync = "rainbow";
        s.Devices.ZoneLedCounts[$"{BaseId}-0"] = 60;
        s.Devices.ZoneLedCounts[$"{BaseId}-1"] = 60;
        s.Devices.ZoneLedCounts[$"{BaseId}-2"] = 60;
        s.Devices.ZoneLedCounts[$"{BaseId}-3"] = 60;

        var devices = new[] { Ms7E56ThreeZone() };
        Assert.True(Msi761JafRemovedMigration.Apply(s, devices));

        Assert.Empty(s.Lighting.DevicePins);
        Assert.Empty(s.Lighting.DeviceLayouts);
        Assert.Equal(3, s.Devices.ZoneLedCounts.Count);
        Assert.Equal(60, s.Devices.ZoneLedCounts[$"{BaseId}-0"]);
        Assert.Equal(60, s.Devices.ZoneLedCounts[$"{BaseId}-1"]);
        Assert.Equal(60, s.Devices.ZoneLedCounts[$"{BaseId}-2"]);
    }

    [Fact]
    public void Every_zone_keyed_setting_remaps_and_drops_jaf_including_presets_groups_chains_and_suffixes()
    {
        var s = new NexusSettings();

        s.Lighting.DeviceNames[$"{BaseId}-0"] = "Old JAF";
        s.Lighting.DeviceNames[$"{BaseId}-1"] = "Top Fans";
        s.Lighting.DeviceNames[$"{BaseId}-3:z0"] = "Rear Fan";
        s.Lighting.LedColorLocks[$"{BaseId}-0"] = new() { [0] = "#ff0000" };
        s.Lighting.LedColorLocks[$"{BaseId}-2"] = new() { [1] = "#00ff00" };
        s.Lighting.BrightnessScale[$"{BaseId}-0"] = 0.5f;
        s.Lighting.BrightnessScale[$"{BaseId}-3"] = 0.8f;
        s.Lighting.SpeedScale[$"{BaseId}-0"] = 1;
        s.Lighting.SpeedScale[$"{BaseId}-1"] = 4;
        s.Lighting.DeviceGroups.Add(new DeviceGroup
        {
            Id = "grp-1",
            Name = "Fans",
            After = $"{BaseId}-2",
            Members = new List<string> { $"{BaseId}-0", $"{BaseId}-1", $"{BaseId}-3:z0", "other-dev" },
        });
        s.Lighting.DeviceStacks.Add(new DeviceGroup
        {
            Id = "stk-1",
            Name = "Stack",
            After = $"{BaseId}-0",
            Members = new List<string> { $"{BaseId}-0", $"{BaseId}-2" },
        });
        s.Lighting.LayoutPresets.Add(new LayoutPreset
        {
            Id = "p-1",
            Name = "Gaming",
            Layouts = new()
            {
                [$"{BaseId}-0"] = new DeviceLayout { X = 1 },
                [$"{BaseId}-3"] = new DeviceLayout { X = 33 },
            },
            DisabledDevices = new() { $"{BaseId}-0", $"{BaseId}-2" },
            UncontrolledDevices = new() { $"{BaseId}-0", $"{BaseId}-1" },
            DevicePins = new()
            {
                [$"{BaseId}-0"] = new DevicePin { Kind = "static", Effect = "solid" },
                [$"{BaseId}-2"] = new DevicePin { Kind = "animate", Effect = "fire" },
            },
            DevicePrefs = new()
            {
                [$"{BaseId}-0"] = new LightingDevicePreference { Brightness = 10 },
                [$"{BaseId}-1"] = new LightingDevicePreference { Brightness = 75 },
            },
        });

        s.Devices.ZoneLedCounts[$"{BaseId}-0"] = 10;
        s.Devices.ZoneLedCounts[$"{BaseId}-1"] = 20;
        s.Devices.ZoneLedCounts[$"{BaseId}-2"] = 30;
        s.Devices.ZoneLedCounts[$"{BaseId}-3"] = 40;
        s.Devices.LightingDevicePrefs[$"{BaseId}-0"] = new LightingDevicePreference { Brightness = 15 };
        s.Devices.LightingDevicePrefs[$"{BaseId}-2"] = new LightingDevicePreference { Brightness = 80 };
        s.Devices.DisabledLightingDevices = new() { $"{BaseId}-0", $"{BaseId}-3" };
        s.Devices.UncontrolledLightingDevices = new() { $"{BaseId}-0", $"{BaseId}-1:z1" };
        s.Devices.SamplingModes[$"{BaseId}-0"] = "nearest";
        s.Devices.SamplingModes[$"{BaseId}-2"] = "rows";
        s.Devices.ColorSamplingModes[$"{BaseId}-0"] = "vivid";
        s.Devices.ColorSamplingModes[$"{BaseId}-3"] = "ignore-black";
        s.Devices.LightingMaxRates[$"{BaseId}-0"] = 15;
        s.Devices.LightingMaxRates[$"{BaseId}-1"] = 30;
        s.Devices.ZonePartitions[$"{BaseId}-0"] = new() { new ZoneDef { Name = "jaf-part" } };
        s.Devices.ZonePartitions[$"{BaseId}-3"] = new() { new ZoneDef { Name = "jargb3-part" } };
        s.Devices.PortChains[$"{BaseId}-0:seg0"] = new() { new ChainEntry { Key = "generic:strip", LedCount = 10 } };
        s.Devices.PortChains[$"{BaseId}-2:seg0"] = new() { new ChainEntry { Key = "generic:strip", LedCount = 30 } };
        s.Devices.DeviceLedOverrides[$"{BaseId}-0"] = new() { new SegmentLedOverride { LedIndex = 0 } };
        s.Devices.DeviceLedOverrides[$"{BaseId}-1"] = new() { new SegmentLedOverride { LedIndex = 5 } };
        s.Devices.DeviceAspectRatios[$"{BaseId}-0"] = 1.0f;
        s.Devices.DeviceAspectRatios[$"{BaseId}-3"] = 2.5f;
        s.Devices.AppliedMappings[$"{BaseId}-0"] = new AppliedMappingRef { MappingId = "m0" };
        s.Devices.AppliedMappings[$"{BaseId}-2"] = new AppliedMappingRef { MappingId = "m2" };
        s.Devices.LedGroups[$"{BaseId}-0"] = new() { new MappingGroup { Name = "g0" } };
        s.Devices.LedGroups[$"{BaseId}-1"] = new() { new MappingGroup { Name = "g1" } };
        s.Devices.MappingAutoApplyDeclined = new() { $"{BaseId}-0", $"{BaseId}-3" };

        Assert.True(Msi761JafRemovedMigration.Apply(s, new[] { Ms7E56ThreeZone() }));

        Assert.Equal("Top Fans", s.Lighting.DeviceNames[$"{BaseId}-0"]);
        Assert.Equal("Rear Fan", s.Lighting.DeviceNames[$"{BaseId}-2:z0"]);
        Assert.False(s.Lighting.DeviceNames.ContainsKey($"{BaseId}-1"));
        Assert.Equal("#00ff00", s.Lighting.LedColorLocks[$"{BaseId}-1"][1]);
        Assert.False(s.Lighting.LedColorLocks.ContainsKey($"{BaseId}-0"));
        Assert.Equal(0.8f, s.Lighting.BrightnessScale[$"{BaseId}-2"]);
        Assert.Equal(4, s.Lighting.SpeedScale[$"{BaseId}-0"]);

        Assert.Equal($"{BaseId}-1", s.Lighting.DeviceGroups[0].After);
        Assert.Equal(new[] { $"{BaseId}-0", $"{BaseId}-2:z0", "other-dev" }, s.Lighting.DeviceGroups[0].Members);
        Assert.Null(s.Lighting.DeviceStacks[0].After);
        Assert.Equal(new[] { $"{BaseId}-1" }, s.Lighting.DeviceStacks[0].Members);

        var preset = s.Lighting.LayoutPresets[0];
        Assert.Single(preset.Layouts);
        Assert.Equal(33f, preset.Layouts[$"{BaseId}-2"].X);
        Assert.Equal(new[] { $"{BaseId}-1" }, preset.DisabledDevices);
        Assert.Equal(new[] { $"{BaseId}-0" }, preset.UncontrolledDevices);
        Assert.Equal("fire", preset.DevicePins![$"{BaseId}-1"].Effect);
        Assert.Equal(75, preset.DevicePrefs![$"{BaseId}-0"].Brightness);

        Assert.Equal(20, s.Devices.ZoneLedCounts[$"{BaseId}-0"]);
        Assert.Equal(30, s.Devices.ZoneLedCounts[$"{BaseId}-1"]);
        Assert.Equal(40, s.Devices.ZoneLedCounts[$"{BaseId}-2"]);
        Assert.False(s.Devices.ZoneLedCounts.ContainsKey($"{BaseId}-3"));
        Assert.Equal(80, s.Devices.LightingDevicePrefs[$"{BaseId}-1"].Brightness);
        Assert.Equal(new[] { $"{BaseId}-2" }, s.Devices.DisabledLightingDevices);
        Assert.Equal(new[] { $"{BaseId}-0:z1" }, s.Devices.UncontrolledLightingDevices);
        Assert.Equal("rows", s.Devices.SamplingModes[$"{BaseId}-1"]);
        Assert.Equal("ignore-black", s.Devices.ColorSamplingModes[$"{BaseId}-2"]);
        Assert.Equal(30, s.Devices.LightingMaxRates[$"{BaseId}-0"]);
        Assert.Equal("jargb3-part", Assert.Single(s.Devices.ZonePartitions[$"{BaseId}-2"]).Name);
        Assert.Equal(30, Assert.Single(s.Devices.PortChains[$"{BaseId}-1:seg0"]).LedCount);
        Assert.Equal(5, Assert.Single(s.Devices.DeviceLedOverrides[$"{BaseId}-0"]).LedIndex);
        Assert.Equal(2.5f, s.Devices.DeviceAspectRatios[$"{BaseId}-2"]);
        Assert.Equal("m2", s.Devices.AppliedMappings[$"{BaseId}-1"].MappingId);
        Assert.Equal("g1", Assert.Single(s.Devices.LedGroups[$"{BaseId}-0"]).Name);
        Assert.Equal(new[] { $"{BaseId}-2" }, s.Devices.MappingAutoApplyDeclined);
    }

    [Fact]
    public void Sibling_device_whose_whole_stable_id_collides_with_zone_pattern_is_not_remapped()
    {
        var s = FourZonePinnedSettings();
        var collidingDevice = new RgbDevice
        {
            Index = 1,
            Name = "Other Peripheral",
            Vendor = "Other",
            Serial = $"{Serial}-1",
            Type = 5,
        };
        Assert.Equal($"{BaseId}-1", collidingDevice.StableId);

        Assert.True(Msi761JafRemovedMigration.Apply(s, new[] { Ms7E56ThreeZone(), collidingDevice }));

        Assert.Equal("sensorheat", s.Lighting.DevicePins[$"{BaseId}-1"].Effect);
        Assert.Equal(10f, s.Lighting.DeviceLayouts[$"{BaseId}-1"].X);
    }

    [Fact]
    public void Other_msi_761_board_with_jaf_is_never_modified()
    {
        const string tomahawkSerial = "7E5900000001";
        const string tomahawkBase = "openrgb-s-7E5900000001";
        var s = new NexusSettings();
        s.Devices.ZoneLedCounts[$"{tomahawkBase}-0"] = 24;
        s.Devices.ZoneLedCounts[$"{tomahawkBase}-1"] = 60;
        s.Devices.ZoneLedCounts[$"{tomahawkBase}-2"] = 60;
        s.Devices.ZoneLedCounts[$"{tomahawkBase}-3"] = 60;
        s.Lighting.DevicePins[$"{tomahawkBase}-0"] = new DevicePin { Kind = "animate", Effect = "fire" };
        s.Lighting.DeviceLayouts[$"{tomahawkBase}-3"] = new DeviceLayout { X = 123f };

        var tomahawk = Msi761FourZone("MSI MAG X870E TOMAHAWK WIFI (MS-7E59)", tomahawkSerial);
        Assert.False(Msi761JafRemovedMigration.IsTargetBoard(tomahawk));
        Assert.False(Msi761JafRemovedMigration.NeedsApply(s, new[] { tomahawk }));
        Assert.False(Msi761JafRemovedMigration.Apply(s, new[] { tomahawk }));

        Assert.Equal(24, s.Devices.ZoneLedCounts[$"{tomahawkBase}-0"]);
        Assert.Equal(60, s.Devices.ZoneLedCounts[$"{tomahawkBase}-3"]);
        Assert.Equal("fire", s.Lighting.DevicePins[$"{tomahawkBase}-0"].Effect);
        Assert.Equal(123f, s.Lighting.DeviceLayouts[$"{tomahawkBase}-3"].X);
    }

    [Fact]
    public void Fresh_install_marks_settled_without_remapping_and_stops_scanning()
    {
        var fresh = new NexusSettings();
        var devices = new[] { Ms7E56ThreeZone() };

        // First refresh records settled marker without remapping or setting Remapped
        Assert.True(Msi761JafRemovedMigration.NeedsApply(fresh, devices));
        Assert.True(Msi761JafRemovedMigration.Apply(fresh, devices));
        Assert.Contains(BaseId, fresh.Devices.Msi761JafRemovedMigrated);
        Assert.DoesNotContain(BaseId, fresh.Devices.Msi761JafRemovedRemapped);
        Assert.Contains(BaseId, fresh.Lighting.Msi761JafRemovedMigrated);

        // Subsequent refreshes stop scanning immediately and never shift user edits
        fresh.Devices.ZoneLedCounts[$"{BaseId}-0"] = 30;
        fresh.Lighting.DevicePins[$"{BaseId}-0"] = new DevicePin { Kind = "animate", Effect = "fire" };
        Assert.False(Msi761JafRemovedMigration.NeedsApply(fresh, devices));
        Assert.False(Msi761JafRemovedMigration.Apply(fresh, devices));
        Assert.Equal(30, fresh.Devices.ZoneLedCounts[$"{BaseId}-0"]);

        // Absent device or legacy 4-zone daemon on upgrade settings does not fire early
        var upgrade = FourZonePinnedSettings();
        Assert.False(Msi761JafRemovedMigration.NeedsApply(upgrade, Array.Empty<RgbDevice>()));
        var oldDaemonBoard = Msi761FourZone("MSI MYSTIC LIGHT", Serial);
        Assert.False(Msi761JafRemovedMigration.NeedsApply(upgrade, new[] { oldDaemonBoard }));
    }

    [Fact]
    public void Switching_lighting_to_shared_when_primary_is_inactive_remaps_primary_lighting_into_live()
    {
        var dir = MakeTempDir("shared-toggle");
        try
        {
            var settingsPath = Path.Combine(dir, "settings.json");
            File.WriteAllText(settingsPath, JsonSerializer.Serialize(FourZonePinnedSettings(), PersistenceJsonContext.Default.NexusSettings));

            using var store = new JsonConfigStore(settingsPath);
            using var pm = new ProfileManager(store);
            pm.Initialize();
            var primaryId = pm.GetManifest().ActiveProfileId;
            var second = pm.CreateProfile("Second");
            // CreateProfile leaves second active; migrate live hardware while on second
            // so primary's JSON on disk still holds the old unmigrated lighting keys.
            var devices = new[] { Ms7E56ThreeZone() };
            store.Update(s => Msi761JafRemovedMigration.Apply(s, devices));

            // Make Lighting shared while second (non-primary) is active: Primary's old lighting
            // is copied into live settings and must be remapped.
            pm.SetCategoryShared(ProfileSharing.Lighting, true);
            var live = store.Load();
            Assert.False(live.Lighting.DeviceLayouts.ContainsKey($"{BaseId}-3"));
            Assert.Equal(173.38628f, live.Lighting.DeviceLayouts[$"{BaseId}-2"].X);
            Assert.Equal("rainbow", live.Lighting.DevicePins[$"{BaseId}-2"].Effect);
            Assert.Contains(BaseId, live.Lighting.Msi761JafRemovedMigrated);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ApplyScene_uses_device_remapped_evidence_and_settles_new_layout_scenes()
    {
        var dir = MakeTempDir("scene-evidence");
        try
        {
            var devices = new[] { Ms7E56ThreeZone() };

            // Case 1: scene only has -1 and -2 bindings (no -3), but device was remapped
            var sceneStore = new LightingSceneStore(dir);
            sceneStore.Save(new LightingSceneDoc
            {
                Bindings = new()
                {
                    new SceneBinding { DeviceId = $"{BaseId}-1", Targets = { new SceneTarget { ObjectId = "case", AnchorId = "a1" } } },
                    new SceneBinding { DeviceId = $"{BaseId}-2", Targets = { new SceneTarget { ObjectId = "case", AnchorId = "a2" } } },
                },
            });
            Assert.True(Msi761JafRemovedMigration.ApplyScene(sceneStore, devices, new[] { BaseId }));
            Assert.Equal(
                new[] { $"{BaseId}-0", $"{BaseId}-1" },
                sceneStore.Load().Bindings.Select(b => b.DeviceId).ToArray());
            // Settled: second call returns false without remapping again
            Assert.False(Msi761JafRemovedMigration.ApplyScene(sceneStore, devices, new[] { BaseId }));

            // Case 2: new-layout scene with no evidence settles the marker without shifting bindings
            var freshDir = MakeTempDir("scene-fresh");
            try
            {
                var freshScene = new LightingSceneStore(freshDir);
                freshScene.Save(new LightingSceneDoc
                {
                    Bindings = new()
                    {
                        new SceneBinding { DeviceId = $"{BaseId}-0", Targets = { new SceneTarget { ObjectId = "case", AnchorId = "a0" } } },
                    },
                });
                Assert.True(Msi761JafRemovedMigration.ApplyScene(freshScene, devices, Array.Empty<string>()));
                Assert.Equal(new[] { $"{BaseId}-0" }, freshScene.Load().Bindings.Select(b => b.DeviceId).ToArray());
                Assert.True(freshScene.IsMsi761JafRemovedMigrated(BaseId));
                Assert.False(Msi761JafRemovedMigration.ApplyScene(freshScene, devices, Array.Empty<string>()));
            }
            finally
            {
                try { Directory.Delete(freshDir, recursive: true); } catch { }
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Null_marker_lists_from_hand_edited_json_do_not_throw()
    {
        var s = FourZonePinnedSettings();
        s.Devices.Msi761JafRemovedMigrated = null!;
        s.Devices.Msi761JafRemovedRemapped = null!;
        s.Lighting.Msi761JafRemovedMigrated = null!;

        var devices = new[] { Ms7E56ThreeZone() };
        Assert.True(Msi761JafRemovedMigration.NeedsApply(s, devices));
        Assert.True(Msi761JafRemovedMigration.Apply(s, devices));
        Assert.Contains(BaseId, s.Devices.Msi761JafRemovedMigrated);
        Assert.Contains(BaseId, s.Devices.Msi761JafRemovedRemapped);
        Assert.Contains(BaseId, s.Lighting.Msi761JafRemovedMigrated);

        s.Lighting.Msi761JafRemovedMigrated = null!;
        ProfileSharing.ResetCategory(s, ProfileSharing.Lighting);
        Assert.NotNull(s.Lighting.Msi761JafRemovedMigrated);
    }
}
