using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Handlers;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;
using Nexus.Service.Serialization;

namespace Nexus.Service.Tests.Lighting.Rgb;

public class MsiMysticLightTests
{
    private static byte[] BuildRawModeBytes(string name, uint protocolVersion, int colorCount = 1)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name + "\0");
        var fixedLen = (protocolVersion >= 6 ? 0 : 4) + 11 * 4;
        var buf = new byte[2 + nameBytes.Length + fixedLen + 2 + (colorCount * 4)];
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0, 2), (ushort)nameBytes.Length);
        nameBytes.CopyTo(buf, 2);
        var fixedStart = 2 + nameBytes.Length - (protocolVersion >= 6 ? 4 : 0);
        // speed_min=0, speed_max=2, brightness_min=1, brightness_max=5, colors_min=0, colors_max=4
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(fixedStart + 8, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(fixedStart + 12, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(fixedStart + 16, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(fixedStart + 20, 4), 5);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(fixedStart + 24, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(fixedStart + 28, 4), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(fixedStart + 48, 2), (ushort)colorCount);
        return buf;
    }

    private static RgbDevice MakeMsi761Device(int address = 3, uint protocolVersion = OpenRgbProtocol.CurrentProtocolVersion)
    {
        var modeNames = new[] { "Direct", "Off", "Wave", "Steady", "Flame", "Lightning", "Meteor" };
        var modes = new List<RgbMode>();
        for (var i = 0; i < modeNames.Length; i++)
        {
            modes.Add(new RgbMode
            {
                Index = i,
                Name = modeNames[i],
                ColorMode = i == 0 ? 1u : 2u,
                Flags = i == 0 ? RgbMode.FlagHasPerLedColor : 0u,
                Bytes = BuildRawModeBytes(modeNames[i], protocolVersion, colorCount: 1),
            });
        }

        return new RgbDevice
        {
            Index = 0,
            Address = address,
            Name = "MSI PRO B850-VC EVO WIFI6E (MS-7E56)",
            Vendor = "MSI",
            Serial = "MSI761SERIAL",
            Location = "HID: \\\\?\\HID#VID_0DB0&PID_0076",
            Type = 0,
            LedCount = 90,
            Zones = new List<RgbZone>
            {
                new() { Name = "JARGB 1", ZoneType = 1, LedCount = 30, LedsMin = 0, LedsMax = 240 },
                new() { Name = "JARGB 2", ZoneType = 1, LedCount = 30, LedsMin = 0, LedsMax = 240 },
                new() { Name = "JARGB 3", ZoneType = 1, LedCount = 30, LedsMin = 0, LedsMax = 240 },
            },
            Modes = modes,
        };
    }

    private sealed class FakeConfigStore : IConfigStore
    {
        private NexusSettings _settings;

        public FakeConfigStore(NexusSettings? initial = null)
        {
            _settings = initial ?? new NexusSettings();
        }

        public string SettingsPath => "";
        public event Action? OnChanged;

        public NexusSettings Load() => _settings;

        public void Update(Action<NexusSettings> mutate)
        {
            mutate(_settings);
            OnChanged?.Invoke();
        }

        public void FlushNow() { }
        public void Reload() { }
        public void Replace(NexusSettings next) => _settings = next;
    }

    private sealed class FakeHidEnumerator : IHidEnumerator
    {
        public List<HidDeviceInfo> Devices { get; } = new();

        public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId) =>
            Devices.FindAll(d => d.VendorId == vendorId && d.ProductId == productId);

        public IHidDevice? Open(string path, bool forInput = false) => null;
    }

    private sealed class RecordingRgbController : IRgbController
    {
        public bool IsConnected { get; set; } = true;
        public List<(int Address, RgbMode Mode)> Updates { get; } = new();
        public List<(int Address, RgbMode Mode)> Saves { get; } = new();
        public List<RgbDevice> DirectModeCalls { get; } = new();

        public event Action? DeviceListChanged { add { } remove { } }
        public event Action<bool>? DetectionStateChanged { add { } remove { } }
        public event Action? DetectionProgress { add { } remove { } }
        public event Action<int, uint, uint>? WriteRejected { add { } remove { } }

        public Task<bool> TryConnectAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task<IReadOnlyList<int>> GetControllerAddressesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<int>>(Array.Empty<int>());
        public Task<IReadOnlyList<RgbDevice>> GetDevicesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RgbDevice>>(Array.Empty<RgbDevice>());
        public Task SetDirectModeAsync(RgbDevice device, CancellationToken ct = default)
        {
            DirectModeCalls.Add(device);
            return Task.CompletedTask;
        }
        public Task<bool> UpdateModeAsync(int address, RgbMode mode, CancellationToken ct = default)
        {
            lock (Updates) { Updates.Add((address, mode)); }
            return Task.FromResult(true);
        }
        public Task<bool> SaveModeAsync(int address, RgbMode mode, CancellationToken ct = default)
        {
            lock (Saves) { Saves.Add((address, mode)); }
            return Task.FromResult(true);
        }
        public Task PushFrameAsync(int address, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOffAsync(int address, int ledCount, CancellationToken ct = default) => Task.CompletedTask;
        public Task PushZoneFrameAsync(int address, int zoneIndex, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResizeZoneAsync(int address, int zoneIndex, int newSize, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> RescanAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> SetSettingsAsync(string key, string valueJson, CancellationToken ct = default) => Task.FromResult(true);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(3u)]
    [InlineData(6u)]
    public void PatchModeBytes_patches_fields_and_colors_for_protocol_v3_and_v6(uint protocolVersion)
    {
        var raw = BuildRawModeBytes("Flame", protocolVersion, colorCount: 1);
        var originalCopy = raw.ToArray();
        var colors = new[] { new RgbColor(0xFE, 0xFF, 0x0B), new RgbColor(0x44, 0x59, 0xFF) };

        var patched = OpenRgbProtocol.PatchModeBytes(
            raw,
            protocolVersion,
            speed: 2,
            brightness: 4,
            direction: 1,
            colorMode: MsiMysticLightLightingModes.ColorModeSpecific,
            colors: colors,
            replaceColors: true);

        // Input buffer is never mutated.
        Assert.Equal(originalCopy, raw);

        var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(patched.AsSpan(0, 2));
        var fixedStart = 2 + nameLen - (protocolVersion >= 6 ? 4 : 0);
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(patched.AsSpan(fixedStart + 32, 4)));
        Assert.Equal(4u, BinaryPrimitives.ReadUInt32LittleEndian(patched.AsSpan(fixedStart + 36, 4)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(patched.AsSpan(fixedStart + 40, 4)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(patched.AsSpan(fixedStart + 44, 4)));
        Assert.Equal((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(patched.AsSpan(fixedStart + 48, 2)));

        var c0 = fixedStart + 50;
        Assert.Equal(0xFE, patched[c0 + 0]);
        Assert.Equal(0xFF, patched[c0 + 1]);
        Assert.Equal(0x0B, patched[c0 + 2]);
        Assert.Equal(0x00, patched[c0 + 3]);

        var c1 = c0 + 4;
        Assert.Equal(0x44, patched[c1 + 0]);
        Assert.Equal(0x59, patched[c1 + 1]);
        Assert.Equal(0xFF, patched[c1 + 2]);
        Assert.Equal(0x00, patched[c1 + 3]);
    }

    [Fact]
    public void Handler_detects_only_761_usage_and_ignores_185_byte_board()
    {
        var store = new FakeConfigStore();
        var controller = new RecordingRgbController();
        var hid = new FakeHidEnumerator();
        hid.Devices.Add(new HidDeviceInfo { VendorId = 0x0DB0, ProductId = 0x0076, UsagePage = 0x0001, Usage = 0x00 });

        using var service = new MsiMysticLightService(store, controller, hid);
        var handler = new MsiMysticLightHandler(service);

        Assert.Equal("msi-mystic-light", handler.Id);
        Assert.Equal("MSI Mystic Light", handler.Name);
        Assert.False(handler.SupportsNexusControl);
        Assert.False(handler.IsConnected(Array.Empty<UsbDeviceEntry>()));

        hid.Devices.Add(new HidDeviceInfo { VendorId = 0x0DB0, ProductId = 0x0076, UsagePage = 0xFF00, Usage = 0x01 });
        Assert.True(handler.IsConnected(Array.Empty<UsbDeviceEntry>()));
    }

    [Fact]
    public void GetState_serializes_null_effect_and_exact_six_catalog_entries()
    {
        var store = new FakeConfigStore();
        var controller = new RecordingRgbController();
        using var service = new MsiMysticLightService(store, controller);

        var state = service.GetState();
        Assert.Null(state.Effect);
        Assert.False(state.NexusControl);
        Assert.Equal(new[] { "off", "wave", "steady", "flame", "lightning", "meteor" }, Array.ConvertAll(state.Effects, e => e.Id));

        var json = JsonSerializer.Serialize(state, AppJsonContext.Default.MsiMysticLightLightingResponse);
        Assert.Contains("\"effect\":null", json);
        Assert.Contains("\"nexusControl\":false", json);
    }

    [Theory]
    [InlineData("breathing", null, null, null, null)]
    [InlineData("recreation", null, null, null, null)]
    [InlineData("wave", 3, null, null, null)]
    [InlineData("wave", -1, null, null, null)]
    [InlineData("steady", null, 0, null, null)]
    [InlineData("steady", null, 6, null, null)]
    [InlineData("meteor", null, null, 2, null)]
    [InlineData("steady", null, null, null, "not-a-color")]
    public async Task ApplyUpdateAsync_rejects_invalid_inputs_with_error(
        string? effect, int? speed, int? brightness, int? direction, string? badColor)
    {
        var store = new FakeConfigStore();
        var controller = new RecordingRgbController();
        using var service = new MsiMysticLightService(store, controller);

        var req = new MsiMysticLightLightingRequest
        {
            Effect = effect,
            Speed = speed,
            Brightness = brightness,
            Direction = direction,
            Colors = badColor is not null ? new[] { badColor } : null,
        };

        var (resp, err) = await service.ApplyUpdateAsync(req);
        Assert.Null(resp);
        Assert.NotNull(err);
        Assert.Empty(controller.Updates);
        Assert.Empty(controller.Saves);
    }

    [Fact]
    public async Task Burst_of_updates_applies_live_immediately_and_debounces_to_one_flash_save()
    {
        var store = new FakeConfigStore();
        var controller = new RecordingRgbController();
        var board = MakeMsi761Device(address: 7);
        var saveDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var service = new MsiMysticLightService(store, controller, saveDebounce: TimeSpan.FromMilliseconds(80))
        {
            DevicesProvider = () => new[] { board },
            DetectorMapOverride = new Dictionary<string, string> { [board.Name] = OpenRgbGamepadDefaults.Msi761Detector },
            OnFlashSaveCompleted = ok => saveDone.TrySetResult(ok),
        };

        for (var bri = 1; bri <= 5; bri++)
        {
            var (resp, err) = await service.ApplyUpdateAsync(new MsiMysticLightLightingRequest
            {
                Effect = "steady",
                Colors = new[] { "#00FF00" },
                Brightness = bri,
            });
            Assert.Null(err);
            Assert.NotNull(resp);
            Assert.Equal("steady", resp!.Effect);
            Assert.Equal(bri, resp.Brightness);
            Assert.False(resp.NexusControl);
        }

        // All 5 live updates went out immediately; no flash save yet.
        Assert.Equal(5, controller.Updates.Count);
        Assert.Empty(controller.Saves);

        var saved = await saveDone.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(saved);
        Assert.Single(controller.Saves);
        Assert.Equal(7, controller.Saves[0].Address);
        Assert.Equal("Steady", controller.Saves[0].Mode.Name);
        Assert.Empty(controller.DirectModeCalls);
    }

    [Fact]
    public async Task Dispose_cancels_pending_flash_save_so_exit_never_writes_flash()
    {
        var store = new FakeConfigStore();
        var controller = new RecordingRgbController();
        var board = MakeMsi761Device(address: 4);

        var service = new MsiMysticLightService(store, controller, saveDebounce: TimeSpan.FromMilliseconds(150))
        {
            DevicesProvider = () => new[] { board },
            DetectorMapOverride = new Dictionary<string, string> { [board.Name] = OpenRgbGamepadDefaults.Msi761Detector },
        };

        await service.ApplyUpdateAsync(new MsiMysticLightLightingRequest { Effect = "wave", Speed = 2, Brightness = 5 });
        Assert.Single(controller.Updates);
        service.Dispose();

        await Task.Delay(250);
        Assert.Empty(controller.Saves);
    }

    [Fact]
    public async Task NexusControl_on_off_transitions_and_detector_exclusion_behavior()
    {
        var settings = new NexusSettings();
        settings.Devices.OpenRgbGamepadDetectorsAllowed.Add(OpenRgbGamepadDefaults.Msi761Detector);
        var store = new FakeConfigStore(settings);
        var controller = new RecordingRgbController();
        var board = MakeMsi761Device(address: 2);
        var detectorMap = new Dictionary<string, string> { [board.Name] = OpenRgbGamepadDefaults.Msi761Detector };

        using var service = new MsiMysticLightService(store, controller, saveDebounce: TimeSpan.FromMilliseconds(80))
        {
            DevicesProvider = () => new[] { board },
            DetectorMapOverride = detectorMap,
        };

        // Initially Nexus Control is ON (migrated existing install).
        Assert.True(service.IsNexusControlActive());

        // Turning Nexus Control OFF with no built-in effect selected:
        // marks cards uncontrolled, leaves HardwareModeActive=false so OpenRgbDetectorExclusions
        // excludes the detector, and explicitly applies default Wave via live UpdateModeAsync
        // (no flash write) so the board is never left frozen on Direct.
        await service.SetNexusControlAsync(false);
        Assert.False(service.IsNexusControlActive());
        Assert.False(settings.Devices.MsiMysticLightLighting.HardwareModeActive);
        Assert.True(OpenRgbZoneSupport.IsFullyUncontrolled(board, settings));
        var deltaNoEffect = OpenRgbDetectorExclusions.Compute(new[] { board }, settings, detectorMap);
        Assert.Single(deltaNoEffect.Add);
        Assert.Single(controller.Updates);
        Assert.Equal("Wave", controller.Updates[0].Mode.Name);
        Assert.Empty(controller.Saves);

        // User picks a built-in effect ("flame"): HardwareModeActive becomes true,
        // live UpdateModeAsync runs immediately, and OpenRgbDetectorExclusions keeps the detector open.
        var (resp, err) = await service.ApplyUpdateAsync(new MsiMysticLightLightingRequest
        {
            Effect = "flame",
            Colors = new[] { "#FF0000", "#FF6400" },
            Speed = 1,
            Brightness = 5,
        });
        Assert.Null(err);
        Assert.False(resp!.NexusControl);
        Assert.True(settings.Devices.MsiMysticLightLighting.HardwareModeActive);
        Assert.Equal(2, controller.Updates.Count);
        Assert.Equal("Flame", controller.Updates[1].Mode.Name);
        var deltaWithEffect = OpenRgbDetectorExclusions.Compute(new[] { board }, settings, detectorMap);
        Assert.True(deltaWithEffect.IsEmpty);

        // Turning Nexus Control ON clears HardwareModeActive and uncontrolled cards.
        await service.SetNexusControlAsync(true);
        Assert.True(service.IsNexusControlActive());
        Assert.False(settings.Devices.MsiMysticLightLighting.HardwareModeActive);
        Assert.False(OpenRgbZoneSupport.IsFullyUncontrolled(board, settings));

        // Turning Nexus Control OFF again with "flame" already selected returns immediately
        // to "flame" via live UpdateModeAsync (never frozen on Direct, no flash write).
        await service.SetNexusControlAsync(false);
        Assert.False(service.IsNexusControlActive());
        Assert.True(settings.Devices.MsiMysticLightLighting.HardwareModeActive);
        Assert.Equal(3, controller.Updates.Count);
        Assert.Equal("Flame", controller.Updates[2].Mode.Name);
        Assert.Empty(controller.Saves);
    }

    [Fact]
    public async Task Wakeup_from_held_off_applies_once_and_settled_reconnect_never_writes()
    {
        var settings = new NexusSettings();
        var heldOffKey = OpenRgbGamepadDefaults.KeyOf(OpenRgbGamepadDefaults.Msi761Detector);
        settings.Devices.OpenRgbDetectorExclusions[heldOffKey] = new OpenRgbDetectorExclusion
        {
            DetectorName = OpenRgbGamepadDefaults.Msi761Detector,
        };
        settings.Devices.OpenRgbDetectorExclusions["openrgb-s-MSI761"] = new OpenRgbDetectorExclusion
        {
            DetectorName = OpenRgbGamepadDefaults.Msi761Detector,
        };
        settings.Devices.UncontrolledLightingDevices.Add(heldOffKey);

        var store = new FakeConfigStore(settings);
        var controller = new RecordingRgbController();
        var board = MakeMsi761Device(address: 5);
        var detectorMap = new Dictionary<string, string> { [board.Name] = OpenRgbGamepadDefaults.Msi761Detector };
        var liveDevices = new List<RgbDevice>();
        var saveDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var service = new MsiMysticLightService(store, controller, saveDebounce: TimeSpan.FromMilliseconds(60))
        {
            DevicesProvider = () => liveDevices,
            DetectorMapOverride = detectorMap,
            OnFlashSaveCompleted = ok => saveDone.TrySetResult(ok),
        };

        // Pick an effect while the board is held off (not yet in OpenRGB).
        var (resp, err) = await service.ApplyUpdateAsync(new MsiMysticLightLightingRequest
        {
            Effect = "meteor",
            Colors = new[] { "#112233" },
            Speed = 2,
            Brightness = 4,
            Rainbow = false,
            Direction = 1,
        });
        Assert.Null(err);
        Assert.NotNull(resp);
        Assert.True(settings.Devices.MsiMysticLightLighting.HardwareModeActive);
        Assert.Empty(settings.Devices.OpenRgbDetectorExclusions);
        Assert.DoesNotContain(OpenRgbGamepadDefaults.Msi761Detector, OpenRgbGamepadDefaults.HeldOffDetectors(settings));
        Assert.Empty(controller.Updates);

        // Board arrives after OpenRGB redetect: pending effect applies live + schedules one flash save.
        liveDevices.Add(board);
        await service.OnBridgeDevicesUpdatedAsync(liveDevices);
        Assert.Single(controller.Updates);
        Assert.Equal("Meteor", controller.Updates[0].Mode.Name);
        Assert.True(OpenRgbZoneSupport.IsFullyUncontrolled(board, settings));
        Assert.True(await saveDone.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Single(controller.Saves);

        // Subsequent settled reconnect / startup does NOT write live or flash again.
        await service.OnBridgeDevicesUpdatedAsync(liveDevices);
        Assert.Single(controller.Updates);
        Assert.Single(controller.Saves);
    }

    [Fact]
    public async Task Lighting_page_card_toggle_synchronizes_with_hardware_mode_and_allowed_list()
    {
        var settings = new NexusSettings();
        var store = new FakeConfigStore(settings);
        var controller = new RecordingRgbController();
        var board = MakeMsi761Device(address: 6);
        var detectorMap = new Dictionary<string, string> { [board.Name] = OpenRgbGamepadDefaults.Msi761Detector };

        using var service = new MsiMysticLightService(store, controller, saveDebounce: TimeSpan.FromMilliseconds(200))
        {
            DevicesProvider = () => new[] { board },
            DetectorMapOverride = detectorMap,
        };

        // Fresh install picks a built-in effect (not yet in OpenRgbGamepadDetectorsAllowed).
        var (_, err) = await service.ApplyUpdateAsync(new MsiMysticLightLightingRequest { Effect = "lightning", Colors = new[] { "#0000FF" } });
        Assert.Null(err);
        Assert.True(settings.Devices.MsiMysticLightLighting.HardwareModeActive);
        Assert.False(OpenRgbGamepadDefaults.IsAllowed(settings, OpenRgbGamepadDefaults.Msi761Detector));

        // User enables one of the board's cards on the Lighting page -> detector becomes allowed and Nexus Control active.
        var cardIds = MsiMysticLightService.CollectCardIds(board, settings);
        Assert.NotEmpty(cardIds);
        settings.Devices.UncontrolledLightingDevices.Remove(cardIds[0]);
        await service.OnLightingCardControlledChangedAsync(cardIds[0], controlled: true);
        Assert.False(settings.Devices.MsiMysticLightLighting.HardwareModeActive);
        Assert.True(OpenRgbGamepadDefaults.IsAllowed(settings, OpenRgbGamepadDefaults.Msi761Detector));
        Assert.True(service.IsNexusControlActive());

        // User disables every card on the Lighting page -> returns immediately to "lightning" without flash-write.
        foreach (var id in cardIds)
        {
            if (!settings.Devices.UncontrolledLightingDevices.Contains(id))
                settings.Devices.UncontrolledLightingDevices.Add(id);
        }
        await service.OnLightingCardControlledChangedAsync(cardIds[0], controlled: false);
        Assert.True(settings.Devices.MsiMysticLightLighting.HardwareModeActive);
        Assert.False(service.IsNexusControlActive());
        Assert.Equal(2, controller.Updates.Count);
        Assert.Equal("Lightning", controller.Updates[1].Mode.Name);
        Assert.Empty(controller.Saves);
    }

    [Fact]
    public async Task Lighting_page_card_off_with_no_saved_effect_applies_default_wave()
    {
        var settings = new NexusSettings();
        settings.Devices.OpenRgbGamepadDetectorsAllowed.Add(OpenRgbGamepadDefaults.Msi761Detector);
        var store = new FakeConfigStore(settings);
        var controller = new RecordingRgbController();
        var board = MakeMsi761Device(address: 8);
        var detectorMap = new Dictionary<string, string> { [board.Name] = OpenRgbGamepadDefaults.Msi761Detector };

        using var service = new MsiMysticLightService(store, controller)
        {
            DevicesProvider = () => new[] { board },
            DetectorMapOverride = detectorMap,
        };

        var cardIds = MsiMysticLightService.CollectCardIds(board, settings);
        foreach (var id in cardIds)
            settings.Devices.UncontrolledLightingDevices.Add(id);

        await service.OnLightingCardControlledChangedAsync(cardIds[0], controlled: false);
        Assert.Single(controller.Updates);
        Assert.Equal("Wave", controller.Updates[0].Mode.Name);
        Assert.Empty(controller.Saves);
    }

    [Fact]
    public async Task RestoreForShutdownAsync_applies_persisted_or_default_effect_when_under_nexus_control_and_skips_otherwise()
    {
        var board = MakeMsi761Device(address: 9);
        var detectorMap = new Dictionary<string, string> { [board.Name] = OpenRgbGamepadDefaults.Msi761Detector };

        // Case 1: Nexus Control active, no persisted effect -> applies default Wave via UpdateMode, no SaveMode.
        var s1 = new NexusSettings();
        s1.Devices.OpenRgbGamepadDetectorsAllowed.Add(OpenRgbGamepadDefaults.Msi761Detector);
        var c1 = new RecordingRgbController();
        using (var svc1 = new MsiMysticLightService(new FakeConfigStore(s1), c1)
        {
            DevicesProvider = () => new[] { board },
            DetectorMapOverride = detectorMap,
        })
        {
            await svc1.RestoreForShutdownAsync(new[] { board });
            Assert.Single(c1.Updates);
            Assert.Equal("Wave", c1.Updates[0].Mode.Name);
            Assert.Empty(c1.Saves);
        }

        // Case 2: Nexus Control active, persisted effect "flame" -> applies Flame via UpdateMode, no SaveMode.
        var s2 = new NexusSettings();
        s2.Devices.OpenRgbGamepadDetectorsAllowed.Add(OpenRgbGamepadDefaults.Msi761Detector);
        s2.Devices.MsiMysticLightLighting.Effect = "flame";
        s2.Devices.MsiMysticLightLighting.Colors = new List<string> { "#FF0000", "#0000FF" };
        var c2 = new RecordingRgbController();
        using (var svc2 = new MsiMysticLightService(new FakeConfigStore(s2), c2)
        {
            DevicesProvider = () => new[] { board },
            DetectorMapOverride = detectorMap,
        })
        {
            await svc2.RestoreForShutdownAsync(new[] { board });
            Assert.Single(c2.Updates);
            Assert.Equal("Flame", c2.Updates[0].Mode.Name);
            Assert.Empty(c2.Saves);
        }

        // Case 3: HardwareModeActive (Nexus Control OFF) -> no-op on shutdown, zero writes.
        var s3 = new NexusSettings();
        s3.Devices.MsiMysticLightLighting.Effect = "steady";
        s3.Devices.MsiMysticLightLighting.HardwareModeActive = true;
        var c3 = new RecordingRgbController();
        using (var svc3 = new MsiMysticLightService(new FakeConfigStore(s3), c3)
        {
            DevicesProvider = () => new[] { board },
            DetectorMapOverride = detectorMap,
        })
        {
            await svc3.RestoreForShutdownAsync(new[] { board });
            Assert.Empty(c3.Updates);
            Assert.Empty(c3.Saves);
        }
    }

    [Fact]
    public void BuildPatchedMode_encodes_all_six_effects_with_expected_color_modes_and_counts()
    {
        var board = MakeMsi761Device(address: 1);

        var off = MsiMysticLightLightingModes.BuildPatchedMode(board, new MsiMysticLightLightingSettings { Effect = "off" });
        Assert.NotNull(off);
        Assert.Equal(MsiMysticLightLightingModes.ColorModeNone, off!.ColorMode);

        var wave = MsiMysticLightLightingModes.BuildPatchedMode(board, new MsiMysticLightLightingSettings { Effect = "wave", Speed = 2, Brightness = 3 });
        Assert.NotNull(wave);
        Assert.Equal(MsiMysticLightLightingModes.ColorModeRandom, wave!.ColorMode);

        var steady = MsiMysticLightLightingModes.BuildPatchedMode(board, new MsiMysticLightLightingSettings { Effect = "steady", Brightness = 4, Colors = new List<string> { "#123456" } });
        Assert.NotNull(steady);
        Assert.Equal(MsiMysticLightLightingModes.ColorModeSpecific, steady!.ColorMode);

        var flame = MsiMysticLightLightingModes.BuildPatchedMode(board, new MsiMysticLightLightingSettings { Effect = "flame", Speed = 0, Brightness = 5, Colors = new List<string> { "#FF0000", "#00FF00" } });
        Assert.NotNull(flame);
        Assert.Equal(MsiMysticLightLightingModes.ColorModeSpecific, flame!.ColorMode);

        var meteorRainbow = MsiMysticLightLightingModes.BuildPatchedMode(board, new MsiMysticLightLightingSettings { Effect = "meteor", Rainbow = true, Direction = 1 });
        Assert.NotNull(meteorRainbow);
        Assert.Equal(MsiMysticLightLightingModes.ColorModeRandom, meteorRainbow!.ColorMode);

        var meteorCustom = MsiMysticLightLightingModes.BuildPatchedMode(board, new MsiMysticLightLightingSettings { Effect = "meteor", Rainbow = false, Direction = 0, Colors = new List<string> { "#ABCDEF" } });
        Assert.NotNull(meteorCustom);
        Assert.Equal(MsiMysticLightLightingModes.ColorModeSpecific, meteorCustom!.ColorMode);
    }
}
