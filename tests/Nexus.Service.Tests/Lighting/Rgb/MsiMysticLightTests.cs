using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Devices.Handlers;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;
using Nexus.Service.Serialization;

namespace Nexus.Service.Tests.Lighting.Rgb;

public class MsiMysticLightTests
{
    private static byte[] BuildRawModeBytes(
        string name,
        uint protocolVersion,
        int colorCount = 1,
        uint speed = 1,
        uint brightness = 5,
        uint direction = 0,
        uint colorMode = 2,
        RgbColor[]? colors = null)
    {
        var actualColors = colors ?? new RgbColor[colorCount];
        var nameBytes = Encoding.UTF8.GetBytes(name + "\0");
        var fixedLen = (protocolVersion >= 6 ? 0 : 4) + 11 * 4;
        var buf = new byte[2 + nameBytes.Length + fixedLen + 2 + (actualColors.Length * 4)];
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
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(fixedStart + 32, 4), speed);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(fixedStart + 36, 4), brightness);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(fixedStart + 40, 4), direction);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(fixedStart + 44, 4), colorMode);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(fixedStart + 48, 2), (ushort)actualColors.Length);
        for (var i = 0; i < actualColors.Length; i++)
        {
            var off = fixedStart + 50 + (i * 4);
            buf[off + 0] = actualColors[i].R;
            buf[off + 1] = actualColors[i].G;
            buf[off + 2] = actualColors[i].B;
        }
        return buf;
    }

    private static RgbDevice MakeMsi761Device(
        int address = 3,
        uint protocolVersion = OpenRgbProtocol.CurrentProtocolVersion,
        int activeMode = 0,
        uint activeBrightness = 5,
        uint activeSpeed = 1,
        RgbColor[]? steadyColors = null,
        uint? activeColorMode = null,
        uint activeDirection = 0)
    {
        var modeNames = new[] { "Direct", "Off", "Wave", "Steady", "Flame", "Lightning", "Meteor" };
        var modes = new List<RgbMode>();
        for (var i = 0; i < modeNames.Length; i++)
        {
            var colors = modeNames[i] == "Steady" && steadyColors is not null ? steadyColors : null;
            var bri = i == activeMode ? activeBrightness : 5u;
            var spd = i == activeMode ? activeSpeed : 1u;
            var cm = i == 0 ? 1u : (modeNames[i] == "Wave" ? 3u : 2u);
            if (i == activeMode && activeColorMode is { } activeCm)
            {
                cm = activeCm;
            }
            var dir = i == activeMode ? activeDirection : 0u;
            modes.Add(new RgbMode
            {
                Index = i,
                Name = modeNames[i],
                ColorMode = cm,
                Flags = i == 0 ? RgbMode.FlagHasPerLedColor : 0u,
                Bytes = BuildRawModeBytes(modeNames[i], protocolVersion, colorCount: colors?.Length ?? 1, speed: spd, brightness: 5, direction: dir, colorMode: cm, colors: colors),
                ReportedBrightness = bri,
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
            ActiveMode = activeMode,
            Zones = new List<RgbZone>
            {
                new() { Name = "JARGB 1", ZoneType = 1, LedCount = 30, LedsMin = 0, LedsMax = 240 },
                new() { Name = "JARGB 2", ZoneType = 1, LedCount = 30, LedsMin = 0, LedsMax = 240 },
                new() { Name = "JARGB 3", ZoneType = 1, LedCount = 30, LedsMin = 0, LedsMax = 240 },
            },
            Modes = modes,
        };
    }

    private sealed class FakeDelayController
    {
        private readonly object _lock = new();
        private readonly List<(TaskCompletionSource<bool> Tcs, CancellationTokenRegistration Reg)> _pending = new();

        public int ScheduledCount { get; private set; }
        public int CancelledCount { get; private set; }

        public Task DelayAsync(TimeSpan delay, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (ct.IsCancellationRequested)
            {
                CancelledCount++;
                return Task.FromCanceled(ct);
            }
            var reg = ct.Register(() =>
            {
                lock (_lock) { CancelledCount++; }
                tcs.TrySetCanceled(ct);
            });
            lock (_lock)
            {
                ScheduledCount++;
                _pending.Add((tcs, reg));
            }
            return tcs.Task;
        }

        public void FireLatest()
        {
            TaskCompletionSource<bool>? target = null;
            CancellationTokenRegistration reg = default;
            lock (_lock)
            {
                for (var i = _pending.Count - 1; i >= 0; i--)
                {
                    if (!_pending[i].Tcs.Task.IsCompleted)
                    {
                        target = _pending[i].Tcs;
                        reg = _pending[i].Reg;
                        _pending.RemoveAt(i);
                        break;
                    }
                }
            }
            reg.Dispose();
            target?.TrySetResult(true);
        }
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
        public List<RgbDevice> ReturnedDevices { get; set; } = new();
        public List<(int Address, RgbMode Mode)> Updates { get; } = new();
        public List<(int Address, RgbMode Mode)> Saves { get; } = new();
        public List<RgbDevice> DirectModeCalls { get; } = new();
        public List<string> CallLog { get; } = new();
        public Func<int, RgbMode, CancellationToken, Task<bool>>? OnUpdateMode { get; set; }
        public Func<int, RgbMode, CancellationToken, Task<bool>>? OnSaveMode { get; set; }

        public event Action? DeviceListChanged { add { } remove { } }
        public event Action<bool>? DetectionStateChanged;
        public event Action? DetectionProgress { add { } remove { } }
        public event Action<int, uint, uint>? WriteRejected { add { } remove { } }

        public void SignalDetectionComplete() => DetectionStateChanged?.Invoke(false);

        public Task<bool> TryConnectAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task DisconnectAsync()
        {
            lock (CallLog) { CallLog.Add("disconnect"); }
            return Task.CompletedTask;
        }
        public Task<GracefulExitRequest> RequestGracefulExitAsync(Func<TimeSpan> drainBudget, CancellationToken ct = default, bool release = false)
        {
            lock (CallLog) { CallLog.Add(release ? "graceful-exit-release" : "graceful-exit"); }
            return Task.FromResult(GracefulExitRequest.Drained);
        }
        public Task<IReadOnlyList<int>> GetControllerAddressesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<int>>(Array.Empty<int>());
        public Task<IReadOnlyList<RgbDevice>> GetDevicesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RgbDevice>>(ReturnedDevices);
        public Task SetDirectModeAsync(RgbDevice device, CancellationToken ct = default)
        {
            lock (DirectModeCalls) { DirectModeCalls.Add(device); }
            lock (CallLog) { CallLog.Add($"direct:{device.Address}"); }
            return Task.CompletedTask;
        }
        public async Task<bool> UpdateModeAsync(int address, RgbMode mode, CancellationToken ct = default)
        {
            if (OnUpdateMode is not null)
            {
                var ok = await OnUpdateMode(address, mode, ct).ConfigureAwait(false);
                lock (Updates) { Updates.Add((address, mode)); }
                lock (CallLog) { CallLog.Add($"update:{mode.Name}"); }
                return ok;
            }
            lock (Updates) { Updates.Add((address, mode)); }
            lock (CallLog) { CallLog.Add($"update:{mode.Name}"); }
            return true;
        }
        public async Task<bool> SaveModeAsync(int address, RgbMode mode, CancellationToken ct = default)
        {
            if (OnSaveMode is not null)
            {
                var ok = await OnSaveMode(address, mode, ct).ConfigureAwait(false);
                lock (Saves) { Saves.Add((address, mode)); }
                lock (CallLog) { CallLog.Add($"save:{mode.Name}"); }
                return ok;
            }
            lock (Saves) { Saves.Add((address, mode)); }
            lock (CallLog) { CallLog.Add($"save:{mode.Name}"); }
            return true;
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
    public void PatchModeBytes_and_TryReadModeFields_round_trip_for_protocol_v3_and_v6(uint protocolVersion)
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

        Assert.Equal(originalCopy, raw);
        Assert.True(OpenRgbProtocol.TryReadModeFields(patched, protocolVersion, out var spd, out var bri, out var dir, out var cm, out var readColors));
        Assert.Equal(2u, spd);
        Assert.Equal(4u, bri);
        Assert.Equal(1u, dir);
        Assert.Equal(2u, cm);
        Assert.Equal(2, readColors.Length);
        Assert.Equal(new RgbColor(0xFE, 0xFF, 0x0B), readColors[0]);
        Assert.Equal(new RgbColor(0x44, 0x59, 0xFF), readColors[1]);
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
    public void GetState_and_PersistenceJsonContext_serialize_AOT_types_cleanly()
    {
        var store = new FakeConfigStore(NexusControlOffSettings());
        var controller = new RecordingRgbController();
        using var service = new MsiMysticLightService(store, controller);

        var state = service.GetState();
        Assert.Null(state.Effect);
        Assert.False(state.NexusControl);
        Assert.Equal(new[] { "off", "wave", "steady", "flame", "lightning", "meteor" }, Array.ConvertAll(state.Effects, e => e.Id));

        var json = JsonSerializer.Serialize(state, AppJsonContext.Default.MsiMysticLightLightingResponse);
        Assert.Contains("\"effect\":null", json);
        Assert.Contains("\"nexusControl\":false", json);

        var persisted = new MsiMysticLightLightingSettings
        {
            Effect = "flame",
            HardwareModeActive = true,
            LastSavedSignature = "flame|1|5|0|0|#FF0000,#FF6400",
            PreNexusBaseline = new MsiMysticLightBaselineSettings { Effect = "steady", Brightness = 3, Colors = new List<string> { "#112233" } },
        };
        var pJson = JsonSerializer.Serialize(persisted, PersistenceJsonContext.Default.MsiMysticLightLightingSettings);
        var roundTrip = JsonSerializer.Deserialize(pJson, PersistenceJsonContext.Default.MsiMysticLightLightingSettings);
        Assert.NotNull(roundTrip);
        Assert.Equal("flame", roundTrip!.Effect);
        Assert.Equal("steady", roundTrip.PreNexusBaseline?.Effect);
        Assert.Equal(3, roundTrip.PreNexusBaseline?.Brightness);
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
    public async Task Burst_of_updates_applies_live_immediately_and_debounces_deterministically_to_one_flash_save()
    {
        var store = new FakeConfigStore(NexusControlOffSettings());
        var controller = new RecordingRgbController();
        var board = MakeMsi761Device(address: 7);
        var clock = new FakeDelayController();
        var saveDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var service = new MsiMysticLightService(store, controller, delayAsync: clock.DelayAsync)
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
            Assert.Equal(bri, resp!.Brightness);
        }

        Assert.Equal(5, controller.Updates.Count);
        Assert.Equal(5, clock.ScheduledCount);
        Assert.Equal(4, clock.CancelledCount);
        Assert.Empty(controller.Saves);

        clock.FireLatest();
        Assert.True(await saveDone.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Single(controller.Saves);
        Assert.Equal("Steady", controller.Saves[0].Mode.Name);
        Assert.Equal(MsiMysticLightLightingModes.ComputeSignature(store.Load().Devices.MsiMysticLightLighting),
            store.Load().Devices.MsiMysticLightLighting.LastSavedSignature);
        Assert.Empty(controller.DirectModeCalls);
    }

    [Fact]
    public async Task Same_effect_put_while_save_is_in_flight_does_not_write_flash_twice()
    {
        var store = new FakeConfigStore(NexusControlOffSettings());
        var saveEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSave = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var saveDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new FakeDelayController();

        var controller = new RecordingRgbController
        {
            OnSaveMode = async (_, _, _) =>
            {
                saveEntered.TrySetResult(true);
                await releaseSave.Task.ConfigureAwait(false);
                return true;
            },
        };
        var board = MakeMsi761Device(address: 7);

        using var service = new MsiMysticLightService(store, controller, delayAsync: clock.DelayAsync)
        {
            DevicesProvider = () => new[] { board },
            DetectorMapOverride = new Dictionary<string, string> { [board.Name] = OpenRgbGamepadDefaults.Msi761Detector },
            OnFlashSaveCompleted = ok => saveDone.TrySetResult(ok),
        };

        await service.ApplyUpdateAsync(new MsiMysticLightLightingRequest { Effect = "steady", Colors = new[] { "#FF0000" }, Brightness = 5 });
        clock.FireLatest();
        await saveEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // While SaveModeAsync is blocked on the wire for the same signature, start an identical PUT.
        var scheduledBefore = clock.ScheduledCount;
        var overlappingPut = service.ApplyUpdateAsync(new MsiMysticLightLightingRequest { Effect = "steady", Colors = new[] { "#FF0000" }, Brightness = 5 });
        Assert.False(overlappingPut.IsCompleted);

        releaseSave.TrySetResult(true);
        await saveDone.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var (resp, err) = await overlappingPut.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Null(err);
        Assert.NotNull(resp);
        Assert.Equal(scheduledBefore, clock.ScheduledCount);
        Assert.Single(controller.Saves);
    }

    [Fact]
    public async Task Bridge_refresh_during_pending_debounce_does_not_flush_flash_save_early()
    {
        var store = new FakeConfigStore(NexusControlOffSettings());
        var controller = new RecordingRgbController();
        var board = MakeMsi761Device(address: 7);
        var clock = new FakeDelayController();
        var saveDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var service = new MsiMysticLightService(store, controller, delayAsync: clock.DelayAsync)
        {
            DevicesProvider = () => new[] { board },
            DetectorMapOverride = new Dictionary<string, string> { [board.Name] = OpenRgbGamepadDefaults.Msi761Detector },
            OnFlashSaveCompleted = ok => saveDone.TrySetResult(ok),
        };

        await service.ApplyUpdateAsync(new MsiMysticLightLightingRequest { Effect = "steady", Colors = new[] { "#112233" }, Brightness = 4 });
        Assert.Single(controller.Updates);
        Assert.Empty(controller.Saves);

        // Background device-list refresh during the 2s debounce must not trigger an early flash write.
        await service.OnBridgeDevicesUpdatedAsync(new[] { board });
        Assert.Single(controller.Updates);
        Assert.Empty(controller.Saves);

        clock.FireLatest();
        Assert.True(await saveDone.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Single(controller.Saves);
    }

    [Fact]
    public async Task Effect_changed_while_nexus_control_on_is_reconciled_and_flash_saved_on_off()
    {
        var settings = new NexusSettings();
        settings.Devices.OpenRgbGamepadDetectorsAllowed.Add(OpenRgbGamepadDefaults.Msi761Detector);
        var store = new FakeConfigStore(settings);
        var controller = new RecordingRgbController();
        var board = MakeMsi761Device(address: 5);
        var clock = new FakeDelayController();
        var saveDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var service = new MsiMysticLightService(store, controller, delayAsync: clock.DelayAsync)
        {
            DevicesProvider = () => new[] { board },
            DetectorMapOverride = new Dictionary<string, string> { [board.Name] = OpenRgbGamepadDefaults.Msi761Detector },
            OnFlashSaveCompleted = ok => saveDone.TrySetResult(ok),
        };

        Assert.True(service.IsNexusControlActive());

        // Changing effect while Nexus Control is ON persists the choice without touching hardware.
        var (resp, err) = await service.ApplyUpdateAsync(new MsiMysticLightLightingRequest { Effect = "flame", Colors = new[] { "#FF1100", "#FF8800" }, Speed = 2, Brightness = 4 });
        Assert.Null(err);
        Assert.Equal("flame", resp!.Effect);
        Assert.Empty(controller.Updates);
        Assert.Empty(controller.Saves);

        // Turning Nexus Control OFF applies Flame immediately and schedules the debounced flash save.
        await service.SetNexusControlAsync(false);
        Assert.Single(controller.Updates);
        Assert.Equal("Flame", controller.Updates[0].Mode.Name);
        Assert.Empty(controller.Saves);

        clock.FireLatest();
        Assert.True(await saveDone.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Single(controller.Saves);
        Assert.Equal("Flame", controller.Saves[0].Mode.Name);
    }

    [Fact]
    public async Task Dispose_cancels_pending_flash_save_deterministically_without_writing_flash()
    {
        var store = new FakeConfigStore(NexusControlOffSettings());
        var controller = new RecordingRgbController();
        var board = MakeMsi761Device(address: 4);
        var clock = new FakeDelayController();

        var service = new MsiMysticLightService(store, controller, delayAsync: clock.DelayAsync)
        {
            DevicesProvider = () => new[] { board },
            DetectorMapOverride = new Dictionary<string, string> { [board.Name] = OpenRgbGamepadDefaults.Msi761Detector },
        };

        await service.ApplyUpdateAsync(new MsiMysticLightLightingRequest { Effect = "wave", Speed = 2, Brightness = 5 });
        Assert.Single(controller.Updates);
        Assert.Equal(1, clock.ScheduledCount);

        service.Dispose();
        Assert.Equal(1, clock.CancelledCount);
        Assert.Empty(controller.Saves);
    }

    [Fact]
    public async Task Pre_nexus_non_direct_mode_is_captured_and_restored_while_direct_is_never_persisted_as_baseline()
    {
        var settings = new NexusSettings();
        settings.Devices.OpenRgbGamepadDetectorsAllowed.Add(OpenRgbGamepadDefaults.Msi761Detector);
        var store = new FakeConfigStore(settings);
        var controller = new RecordingRgbController();
        var directBoard = MakeMsi761Device(address: 2, activeMode: 0); // Direct
        var steadyBoard = MakeMsi761Device(address: 2, activeMode: 3, activeBrightness: 3, steadyColors: new[] { new RgbColor(0x11, 0x22, 0x33) }); // Steady
        var detectorMap = new Dictionary<string, string> { [directBoard.Name] = OpenRgbGamepadDefaults.Msi761Detector };

        using var service = new MsiMysticLightService(store, controller)
        {
            DevicesProvider = () => new[] { steadyBoard },
            DetectorMapOverride = detectorMap,
        };

        // Direct mode is never persisted as the pre-Nexus baseline.
        await service.OnBridgeDevicesUpdatedAsync(new[] { directBoard });
        Assert.Null(settings.Devices.MsiMysticLightLighting.PreNexusBaseline);

        // First non-Direct sighting ("Steady" #112233 at brightness 3) is persisted.
        await service.OnBridgeDevicesUpdatedAsync(new[] { steadyBoard });
        Assert.NotNull(settings.Devices.MsiMysticLightLighting.PreNexusBaseline);
        Assert.Equal("steady", settings.Devices.MsiMysticLightLighting.PreNexusBaseline!.Effect);
        Assert.Equal(3, settings.Devices.MsiMysticLightLighting.PreNexusBaseline.Brightness);
        Assert.Equal(new[] { "#112233" }, settings.Devices.MsiMysticLightLighting.PreNexusBaseline.Colors);

        // Turning Nexus Control OFF with no user-selected effect restores that Steady baseline, not Wave.
        await service.SetNexusControlAsync(false);
        Assert.Single(controller.Updates);
        Assert.Equal("Steady", controller.Updates[0].Mode.Name);
        Assert.True(OpenRgbProtocol.TryReadModeFields(controller.Updates[0].Mode.Bytes, OpenRgbProtocol.CurrentProtocolVersion,
            out _, out var bri, out _, out _, out var cols));
        Assert.Equal(3u, bri);
        Assert.Equal(new RgbColor(0x11, 0x22, 0x33), cols[0]);
        Assert.Empty(controller.Saves);
    }

    [Fact]
    public async Task Graceful_exit_flushes_pending_flash_save_and_crash_recovery_reconciles_unsaved_effect_on_next_connect()
    {
        var store = new FakeConfigStore(NexusControlOffSettings());
        var controller = new RecordingRgbController();
        var board = MakeMsi761Device(address: 5);
        var clock = new FakeDelayController();
        var detectorMap = new Dictionary<string, string> { [board.Name] = OpenRgbGamepadDefaults.Msi761Detector };

        using var service = new MsiMysticLightService(store, controller, delayAsync: clock.DelayAsync)
        {
            DevicesProvider = () => new[] { board },
            DetectorMapOverride = detectorMap,
        };

        // User picks "meteor" -> debounce pending, not yet flash-saved.
        await service.ApplyUpdateAsync(new MsiMysticLightLightingRequest { Effect = "meteor", Speed = 2, Brightness = 4, Rainbow = true, Direction = 1 });
        Assert.Single(controller.Updates);
        Assert.Empty(controller.Saves);

        // Graceful shutdown flushes the pending flash save within the exit budget.
        await service.RestoreForShutdownAsync(new[] { board });
        Assert.Single(controller.Saves);
        Assert.Equal("Meteor", controller.Saves[0].Mode.Name);
        Assert.Equal(MsiMysticLightLightingModes.ComputeSignature(store.Load().Devices.MsiMysticLightLighting),
            store.Load().Devices.MsiMysticLightLighting.LastSavedSignature);

        // Settled reconnect when LastSavedSignature matches and the board runs it does zero writes.
        var meteorBoard = MakeMsi761Device(address: 5, activeMode: 6, activeBrightness: 4, activeSpeed: 2,
            activeColorMode: MsiMysticLightLightingModes.ColorModeRandom, activeDirection: 1);
        await service.OnBridgeDevicesUpdatedAsync(new[] { meteorBoard });
        Assert.Single(controller.Updates);
        Assert.Single(controller.Saves);

        // Simulated crash before save: stored effect differs from LastSavedSignature -> next connect reconciles.
        store.Update(s =>
        {
            s.Devices.MsiMysticLightLighting.Effect = "lightning";
            s.Devices.MsiMysticLightLighting.Colors = new List<string> { "#00FFAA" };
        });
        await service.OnBridgeDevicesUpdatedAsync(new[] { board });
        Assert.Equal(2, controller.Updates.Count);
        Assert.Equal("Lightning", controller.Updates[1].Mode.Name);
        Assert.Equal(2, controller.Saves.Count);
        Assert.Equal("Lightning", controller.Saves[1].Mode.Name);
    }

    [Fact]
    public async Task Lighting_page_re_enabling_one_card_clears_all_board_cards_and_preserves_prefix_siblings()
    {
        var settings = NexusControlOffSettings();
        var store = new FakeConfigStore(settings);
        var controller = new RecordingRgbController();
        var board = MakeMsi761Device(address: 6);
        var detectorMap = new Dictionary<string, string> { [board.Name] = OpenRgbGamepadDefaults.Msi761Detector };
        var clock = new FakeDelayController();

        using var service = new MsiMysticLightService(store, controller, delayAsync: clock.DelayAsync)
        {
            DevicesProvider = () => new[] { board },
            DetectorMapOverride = detectorMap,
        };

        await service.ApplyUpdateAsync(new MsiMysticLightLightingRequest { Effect = "flame", Colors = new[] { "#FF0000", "#FF6400" } });
        var cardIds = MsiMysticLightService.CollectCardIds(board, settings);
        Assert.True(cardIds.Count >= 3);

        // Add an unrelated sibling whose id shares board.StableId as a prefix.
        var prefixSibling = board.StableId + "-other-device";
        settings.Devices.UncontrolledLightingDevices.Add(prefixSibling);

        // User re-enables only the first card on the Lighting page.
        await service.OnLightingCardControlledChangedAsync(cardIds[0], controlled: true);
        Assert.False(settings.Devices.MsiMysticLightLighting.HardwareModeActive);
        Assert.True(service.IsNexusControlActive());
        Assert.True(OpenRgbGamepadDefaults.IsAllowed(settings, OpenRgbGamepadDefaults.Msi761Detector));
        foreach (var id in cardIds)
        {
            Assert.DoesNotContain(id, settings.Devices.UncontrolledLightingDevices);
        }
        Assert.Contains(prefixSibling, settings.Devices.UncontrolledLightingDevices);
    }

    [Fact]
    public async Task Lighting_page_re_enabling_one_card_during_nexus_control_preserves_other_uncontrolled_cards()
    {
        var settings = new NexusSettings();
        settings.Devices.OpenRgbGamepadDetectorsAllowed.Add(OpenRgbGamepadDefaults.Msi761Detector);
        var store = new FakeConfigStore(settings);
        var controller = new RecordingRgbController();
        var board = MakeMsi761Device(address: 6);
        var detectorMap = new Dictionary<string, string> { [board.Name] = OpenRgbGamepadDefaults.Msi761Detector };

        using var service = new MsiMysticLightService(store, controller)
        {
            DevicesProvider = () => new[] { board },
            DetectorMapOverride = detectorMap,
        };

        var cardIds = MsiMysticLightService.CollectCardIds(board, settings);
        Assert.True(cardIds.Count >= 3);

        // User is in normal Nexus Control (HardwareModeActive = false) and turned off cards 0 and 1.
        settings.Devices.UncontrolledLightingDevices.Add(cardIds[0]);
        settings.Devices.UncontrolledLightingDevices.Add(cardIds[1]);

        // Re-enabling card 0 must not wipe the user's choice to keep card 1 uncontrolled.
        await service.OnLightingCardControlledChangedAsync(cardIds[0], controlled: true);
        Assert.False(settings.Devices.MsiMysticLightLighting.HardwareModeActive);
        Assert.Contains(cardIds[1], settings.Devices.UncontrolledLightingDevices);
    }

    [Fact]
    public async Task Baseline_capture_skips_unexposed_mode_minus_one_and_direct_at_upgrade()
    {
        var settings = new NexusSettings();
        settings.Devices.OpenRgbGamepadDetectorsAllowed.Add(OpenRgbGamepadDefaults.Msi761Detector);
        var store = new FakeConfigStore(settings);
        var controller = new RecordingRgbController();
        var unexposedBoard = MakeMsi761Device(address: 2, activeMode: -1);
        var directBoard = MakeMsi761Device(address: 2, activeMode: 0);
        var detectorMap = new Dictionary<string, string> { [unexposedBoard.Name] = OpenRgbGamepadDefaults.Msi761Detector };

        using var service = new MsiMysticLightService(store, controller)
        {
            DevicesProvider = () => new[] { directBoard },
            DetectorMapOverride = detectorMap,
        };

        await service.OnBridgeDevicesUpdatedAsync(new[] { unexposedBoard });
        Assert.Null(settings.Devices.MsiMysticLightLighting.PreNexusBaseline);

        await service.OnBridgeDevicesUpdatedAsync(new[] { directBoard });
        Assert.Null(settings.Devices.MsiMysticLightLighting.PreNexusBaseline);

        // With no baseline captured and no user effect, leaving Direct falls back to Wave.
        await service.SetNexusControlAsync(false);
        Assert.Single(controller.Updates);
        Assert.Equal("Wave", controller.Updates[0].Mode.Name);
    }

    [Fact]
    public async Task Baseline_capture_skips_after_service_writes_update_mode_or_direct_mode()
    {
        var detectorMap = new Dictionary<string, string> { ["MSI PRO B850-VC EVO WIFI6E (MS-7E56)"] = OpenRgbGamepadDefaults.Msi761Detector };

        // Case A: service already wrote UpdateMode via ApplyUpdateAsync.
        {
            var settings = NexusControlOffSettings();
            var store = new FakeConfigStore(settings);
            var controller = new RecordingRgbController();
            var steadyBoard = MakeMsi761Device(address: 3, activeMode: 3, activeBrightness: 2, steadyColors: new[] { new RgbColor(0xAA, 0xBB, 0xCC) });
            var clock = new FakeDelayController();

            using var service = new MsiMysticLightService(store, controller, delayAsync: clock.DelayAsync)
            {
                DevicesProvider = () => new[] { steadyBoard },
                DetectorMapOverride = detectorMap,
            };

            await service.ApplyUpdateAsync(new MsiMysticLightLightingRequest { Effect = "flame", Colors = new[] { "#FF0000", "#FF6400" } });
            await service.OnBridgeDevicesUpdatedAsync(new[] { steadyBoard });
            Assert.Null(settings.Devices.MsiMysticLightLighting.PreNexusBaseline);
        }

        // Case B: RgbBridge already wrote SetDirectMode to the board before a non-Direct mode is seen.
        {
            var settings = new NexusSettings();
            settings.Devices.OpenRgbGamepadDetectorsAllowed.Add(OpenRgbGamepadDefaults.Msi761Detector);
            var store = new FakeConfigStore(settings);
            var controller = new RecordingRgbController();
            var steadyBoard = MakeMsi761Device(address: 3, activeMode: 3, activeBrightness: 4);

            using var service = new MsiMysticLightService(store, controller)
            {
                DevicesProvider = () => new[] { steadyBoard },
                DetectorMapOverride = detectorMap,
            };

            service.NoteDirectModeWritten();
            await service.OnBridgeDevicesUpdatedAsync(new[] { steadyBoard });
            Assert.Null(settings.Devices.MsiMysticLightLighting.PreNexusBaseline);
        }
    }

    [Fact]
    public async Task New_install_holds_the_board_off_so_the_built_in_effect_reaches_it()
    {
        var store = new FakeConfigStore();
        var controller = new RecordingRgbController();
        var board = MakeMsi761Device(address: 4);

        using var service = new MsiMysticLightService(store, controller, delayAsync: new FakeDelayController().DelayAsync)
        {
            DevicesProvider = () => new[] { board },
            DetectorMapOverride = new Dictionary<string, string> { [board.Name] = OpenRgbGamepadDefaults.Msi761Detector },
        };

        Assert.False(service.IsNexusControlActive());
        Assert.False(service.GetState().NexusControl);
        await service.ApplyUpdateAsync(new MsiMysticLightLightingRequest { Effect = "wave", Speed = 2, Brightness = 5 });
        Assert.Single(controller.Updates);
        Assert.Equal("Wave", controller.Updates[0].Mode.Name);
    }

    // Nexus Control off for the board, so built-in effect writes reach it.
    private static NexusSettings NexusControlOffSettings()
    {
        var s = new NexusSettings();
        s.Devices.MsiMysticLightLighting.HardwareModeActive = true;
        return s;
    }

    private static (FakeConfigStore Store, RecordingRgbController Controller, MsiMysticLightService Service) MeteorSavedService(RgbDevice board)
    {
        var store = new FakeConfigStore();
        store.Update(s =>
        {
            var ls = s.Devices.MsiMysticLightLighting;
            ls.HardwareModeActive = true;
            ls.Effect = "meteor";
            ls.Speed = 2;
            ls.Brightness = 4;
            ls.Rainbow = true;
            ls.Direction = 1;
            ls.LastSavedSignature = MsiMysticLightLightingModes.ComputeSignature(ls);
        });
        var controller = new RecordingRgbController();
        var service = new MsiMysticLightService(store, controller, delayAsync: new FakeDelayController().DelayAsync)
        {
            DevicesProvider = () => new[] { board },
            DetectorMapOverride = new Dictionary<string, string> { [board.Name] = OpenRgbGamepadDefaults.Msi761Detector },
        };
        return (store, controller, service);
    }

    [Fact]
    public async Task Board_that_comes_up_on_another_effect_gets_the_saved_one_back_and_saved_once()
    {
        // The board came up on Wave after a reboot while settings say Meteor was saved.
        var waveBoard = MakeMsi761Device(address: 5, activeMode: 2);
        var setup = MeteorSavedService(waveBoard);
        using var service = setup.Service;
        var controller = setup.Controller;

        await service.OnBridgeDevicesUpdatedAsync(new[] { waveBoard }, connectionGen: 1);

        Assert.Equal("Meteor", Assert.Single(controller.Updates).Mode.Name);
        Assert.Equal("Meteor", Assert.Single(controller.Saves).Mode.Name);
    }

    [Fact]
    public async Task Board_overwritten_while_nexus_runs_gets_a_live_write_and_no_flash_save()
    {
        var meteorBoard = MakeMsi761Device(address: 5, activeMode: 6, activeBrightness: 4, activeSpeed: 2,
            activeColorMode: MsiMysticLightLightingModes.ColorModeRandom, activeDirection: 1);
        var setup = MeteorSavedService(meteorBoard);
        using var service = setup.Service;
        var controller = setup.Controller;

        // Matching readback: nothing is written, whatever colors a rainbow effect reads back.
        await service.OnBridgeDevicesUpdatedAsync(new[] { meteorBoard }, connectionGen: 1);
        Assert.Empty(controller.Updates);
        Assert.Empty(controller.Saves);

        await service.ApplyUpdateAsync(new MsiMysticLightLightingRequest { Effect = "meteor", Speed = 2, Brightness = 4, Rainbow = true, Direction = 1 });
        var writesBefore = controller.Updates.Count;

        // Another app put the board on Wave while Nexus runs.
        var waveBoard = MakeMsi761Device(address: 5, activeMode: 2);
        await service.OnBridgeDevicesUpdatedAsync(new[] { waveBoard }, connectionGen: 1);

        Assert.Equal(writesBefore + 1, controller.Updates.Count);
        Assert.Equal("Meteor", controller.Updates[^1].Mode.Name);
        Assert.Empty(controller.Saves);
    }

    [Fact]
    public async Task Failed_re_apply_of_a_differing_board_retries_once_per_connection()
    {
        var waveBoard = MakeMsi761Device(address: 5, activeMode: 2);
        var setup = MeteorSavedService(waveBoard);
        using var service = setup.Service;
        var controller = setup.Controller;
        var store = setup.Store;
        controller.OnSaveMode = (_, _, _) => Task.FromResult(false);
        var savedSig = store.Load().Devices.MsiMysticLightLighting.LastSavedSignature;

        await service.OnBridgeDevicesUpdatedAsync(new[] { waveBoard }, connectionGen: 1);
        await service.OnBridgeDevicesUpdatedAsync(new[] { waveBoard }, connectionGen: 1);
        Assert.Single(controller.Saves);

        await service.OnBridgeDevicesUpdatedAsync(new[] { waveBoard }, connectionGen: 2);
        Assert.Equal(2, controller.Saves.Count);
        Assert.Equal(savedSig, store.Load().Devices.MsiMysticLightLighting.LastSavedSignature);
    }

    [Fact]
    public async Task Board_not_in_a_built_in_effect_is_never_compared_or_written()
    {
        var waveBoard = MakeMsi761Device(address: 5, activeMode: 2);
        var setup = MeteorSavedService(waveBoard);
        using var service = setup.Service;
        var controller = setup.Controller;
        var store = setup.Store;
        store.Update(s => s.Devices.MsiMysticLightLighting.HardwareModeActive = false);

        await service.OnBridgeDevicesUpdatedAsync(new[] { waveBoard }, connectionGen: 1);

        Assert.Empty(controller.Updates);
        Assert.Empty(controller.Saves);
    }

    [Fact]
    public async Task Connect_time_reconcile_retries_only_once_per_connection_or_controller_address()
    {
        var settings = new NexusSettings();
        settings.Devices.MsiMysticLightLighting.Effect = "lightning";
        settings.Devices.MsiMysticLightLighting.Colors = new List<string> { "#00FFAA" };
        settings.Devices.MsiMysticLightLighting.HardwareModeActive = true;
        settings.Devices.MsiMysticLightLighting.LastSavedSignature = "steady|0|5|0|0|#FF0000";

        var store = new FakeConfigStore(settings);
        var controller = new RecordingRgbController
        {
            OnSaveMode = (_, _, _) => Task.FromResult(false),
        };
        var boardAddr5 = MakeMsi761Device(address: 5);
        var boardAddr8 = MakeMsi761Device(address: 8);
        var detectorMap = new Dictionary<string, string> { [boardAddr5.Name] = OpenRgbGamepadDefaults.Msi761Detector };

        using var service = new MsiMysticLightService(store, controller)
        {
            DevicesProvider = () => new[] { boardAddr5 },
            DetectorMapOverride = detectorMap,
        };

        // First refresh on connectionGen=1 attempts reconcile once and fails.
        await service.OnBridgeDevicesUpdatedAsync(new[] { boardAddr5 }, connectionGen: 1);
        Assert.Single(controller.Updates);
        Assert.Single(controller.Saves);

        // Subsequent refreshes on the same connectionGen + address must NOT retry.
        await service.OnBridgeDevicesUpdatedAsync(new[] { boardAddr5 }, connectionGen: 1);
        await service.OnBridgeDevicesUpdatedAsync(new[] { boardAddr5 }, connectionGen: 1);
        Assert.Single(controller.Updates);
        Assert.Single(controller.Saves);

        // Daemon restart (connectionGen=2) retries once.
        await service.OnBridgeDevicesUpdatedAsync(new[] { boardAddr5 }, connectionGen: 2);
        await service.OnBridgeDevicesUpdatedAsync(new[] { boardAddr5 }, connectionGen: 2);
        Assert.Equal(2, controller.Updates.Count);
        Assert.Equal(2, controller.Saves.Count);

        // New controller address on the same connection retries once.
        await service.OnBridgeDevicesUpdatedAsync(new[] { boardAddr8 }, connectionGen: 2);
        await service.OnBridgeDevicesUpdatedAsync(new[] { boardAddr8 }, connectionGen: 2);
        Assert.Equal(3, controller.Updates.Count);
        Assert.Equal(3, controller.Saves.Count);
    }

    [Fact]
    public async Task ControlGate_rapid_off_then_on_is_serialized_and_latest_state_wins()
    {
        var settings = new NexusSettings();
        settings.Devices.OpenRgbGamepadDetectorsAllowed.Add(OpenRgbGamepadDefaults.Msi761Detector);
        var store = new FakeConfigStore(settings);
        var events = new List<string>();
        var firstOffEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstOff = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var onApplied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var controller = new RecordingRgbController
        {
            OnUpdateMode = async (_, _, _) =>
            {
                lock (events) { events.Add("off-update-start"); }
                firstOffEntered.TrySetResult(true);
                await releaseFirstOff.Task.ConfigureAwait(false);
                lock (events) { events.Add("off-update-end"); }
                return true;
            },
        };
        var board = MakeMsi761Device(address: 3);
        var gate = new DeviceControlGate(store);
        var detectorMap = new Dictionary<string, string> { [board.Name] = OpenRgbGamepadDefaults.Msi761Detector };

        using var service = new MsiMysticLightService(store, controller, gate: gate)
        {
            DevicesProvider = () => new[] { board },
            DetectorMapOverride = detectorMap,
        };

        store.OnChanged += () =>
        {
            if (firstOffEntered.Task.IsCompleted
                && !settings.Devices.MsiMysticLightLighting.HardwareModeActive
                && settings.Devices.UncontrolledLightingDevices.Count == 0)
            {
                lock (events) { events.Add("on-store-applied"); }
                onApplied.TrySetResult(true);
            }
        };

        // Trigger OFF first and hold its UpdateModeAsync write in flight.
        gate.SetEnabled(MsiMysticLightHandler.HandlerId, false);
        Assert.True(await firstOffEntered.Task.WaitAsync(TimeSpan.FromSeconds(2)));

        // Trigger ON while OFF is still in flight; ON must not start until OFF finishes.
        gate.SetEnabled(MsiMysticLightHandler.HandlerId, true);
        var transition = service.WaitForControlTransitionAsync();
        Assert.False(transition.IsCompleted);
        Assert.False(onApplied.Task.IsCompleted);
        Assert.False(service.IsNexusControlActive());

        // Release OFF and verify strict serialization order and final ON state.
        releaseFirstOff.TrySetResult(true);
        Assert.True(await onApplied.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        await transition.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(new[] { "off-update-start", "off-update-end", "on-store-applied" }, events);
        Assert.True(service.IsNexusControlActive());
        Assert.False(settings.Devices.MsiMysticLightLighting.HardwareModeActive);
    }

    [Fact]
    public async Task Real_RgbBridge_skips_direct_mode_in_hardware_mode_and_honors_StopAll_Suspend_and_Shutdown_restore()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nexus-msi761-bridge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var settingsPath = Path.Combine(dir, "settings.json");
            using var store = new JsonConfigStore(settingsPath);
            var board = MakeMsi761Device(address: 4, activeMode: 2); // Wave
            var controller = new RecordingRgbController { ReturnedDevices = new List<RgbDevice> { board } };
            var manager = new OpenRgbProcessManager(Path.Combine(dir, "missing-openrgb"));
            using var engine = new LightingEngine();
            using var bridge = new RgbBridge(manager, controller, engine, store, new StubUsbEnumerator())
            {
                OsShuttingDown = () => false,
            };
            using var service = new MsiMysticLightService(store, controller, bridge: bridge)
            {
                DetectorMapOverride = new Dictionary<string, string> { [board.Name] = OpenRgbGamepadDefaults.Msi761Detector },
            };

            // 1. HardwareModeActive skips SetDirectModeAsync during RgbBridge refresh.
            store.Update(s =>
            {
                s.Devices.MsiMysticLightLighting.Effect = "steady";
                s.Devices.MsiMysticLightLighting.HardwareModeActive = true;
                s.Devices.MsiMysticLightLighting.LastSavedSignature = MsiMysticLightLightingModes.ComputeSignature(s.Devices.MsiMysticLightLighting);
            });
            bridge.Activate();
            await bridge.WaitForPendingStartAsync();
            controller.SignalDetectionComplete();
            await bridge.RefreshDevicesAsync();
            Assert.Single(bridge.Devices);
            Assert.Empty(controller.DirectModeCalls);

            // 2. Enable Nexus Control: RgbBridge claims Direct mode.
            await service.SetNexusControlAsync(true);
            controller.SignalDetectionComplete();
            Assert.True(bridge.IsActive);
            Assert.False(bridge.IsRescanning);
            Assert.False(store.Load().Devices.MsiMysticLightLighting.HardwareModeActive);
            Assert.Empty(store.Load().Devices.UncontrolledLightingDevices);
            await bridge.RefreshDevicesAsync();
            Assert.Single(controller.DirectModeCalls);

            // 3. StopAll calls Deactivate(release: false, restoreMsi761: false): NO UpdateMode sent (board stays dark).
            controller.Updates.Clear();
            bridge.Deactivate();
            bridge.AwaitShutdown(TimeSpan.FromSeconds(2));
            Assert.Empty(controller.Updates);

            // 4. Suspend calls Deactivate(release: true, restoreMsi761: true): ONE UpdateMode sent.
            bridge.Activate();
            await bridge.WaitForPendingStartAsync();
            controller.SignalDetectionComplete();
            await bridge.RefreshDevicesAsync();
            controller.Updates.Clear();
            bridge.Deactivate(release: true, restoreMsi761: true);
            bridge.AwaitShutdown(TimeSpan.FromSeconds(2));
            Assert.Single(controller.Updates);
            Assert.Equal("Steady", controller.Updates[0].Mode.Name);

            // 5. OS shutdown suppresses restore even on Suspend Deactivate.
            bridge.OsShuttingDown = () => true;
            bridge.Activate();
            await bridge.WaitForPendingStartAsync();
            controller.SignalDetectionComplete();
            await bridge.RefreshDevicesAsync();
            controller.Updates.Clear();
            bridge.Deactivate(release: true, restoreMsi761: true);
            bridge.AwaitShutdown(TimeSpan.FromSeconds(2));
            Assert.Empty(controller.Updates);

            // 6. StopDaemonForShutdownAsync(osShutdown: false) restores BEFORE stopping daemon.
            bridge.OsShuttingDown = () => false;
            bridge.Activate();
            await bridge.WaitForPendingStartAsync();
            controller.SignalDetectionComplete();
            await bridge.RefreshDevicesAsync();
            controller.Updates.Clear();
            controller.CallLog.Clear();
            await bridge.StopDaemonForShutdownAsync(osShutdown: false, TimeSpan.Zero);
            Assert.Single(controller.Updates);
            Assert.Equal("Steady", controller.Updates[0].Mode.Name);

            // 7. StopDaemonForShutdownAsync(osShutdown: true) does NOT restore.
            controller.Updates.Clear();
            await bridge.StopDaemonForShutdownAsync(osShutdown: true, TimeSpan.Zero);
            Assert.Empty(controller.Updates);

            // 8. Graceful Dispose restores when not on OS shutdown.
            bridge.OsShuttingDown = () => false;
            bridge.Activate();
            await bridge.WaitForPendingStartAsync();
            controller.SignalDetectionComplete();
            await bridge.RefreshDevicesAsync();
            controller.Updates.Clear();
            bridge.Dispose();
            Assert.Single(controller.Updates);
            Assert.Equal("Steady", controller.Updates[0].Mode.Name);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Real_RgbBridge_Dispose_skips_restore_on_os_shutdown()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nexus-msi761-dispose-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var settingsPath = Path.Combine(dir, "settings.json");
            using var store = new JsonConfigStore(settingsPath);
            store.Update(s =>
            {
                s.Devices.OpenRgbGamepadDetectorsAllowed.Add(OpenRgbGamepadDefaults.Msi761Detector);
                s.Devices.MsiMysticLightLighting.Effect = "steady";
            });
            var board = MakeMsi761Device(address: 4, activeMode: 0);
            var controller = new RecordingRgbController { ReturnedDevices = new List<RgbDevice> { board } };
            var manager = new OpenRgbProcessManager(Path.Combine(dir, "missing-openrgb"));
            using var engine = new LightingEngine();
            using var bridge = new RgbBridge(manager, controller, engine, store, new StubUsbEnumerator())
            {
                OsShuttingDown = () => true,
            };
            using var service = new MsiMysticLightService(store, controller, bridge: bridge)
            {
                DetectorMapOverride = new Dictionary<string, string> { [board.Name] = OpenRgbGamepadDefaults.Msi761Detector },
            };

            bridge.Activate();
            await bridge.WaitForPendingStartAsync();
            controller.SignalDetectionComplete();
            await bridge.RefreshDevicesAsync();
            controller.Updates.Clear();
            bridge.Dispose();
            Assert.Empty(controller.Updates);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("steady", 1)]
    public async Task Real_RgbBridge_restores_a_Direct_board_only_when_an_effect_was_chosen(string? effect, int writes)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nexus-msi761-direct-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            using var store = new JsonConfigStore(Path.Combine(dir, "settings.json"));
            store.Update(s =>
            {
                s.Devices.OpenRgbGamepadDetectorsAllowed.Add(OpenRgbGamepadDefaults.Msi761Detector);
                s.Devices.MsiMysticLightLighting.Effect = effect;
            });
            var board = MakeMsi761Device(address: 4, activeMode: 0);
            var controller = new RecordingRgbController { ReturnedDevices = new List<RgbDevice> { board } };
            var manager = new OpenRgbProcessManager(Path.Combine(dir, "missing-openrgb"));
            using var engine = new LightingEngine();
            using var bridge = new RgbBridge(manager, controller, engine, store, new StubUsbEnumerator())
            {
                OsShuttingDown = () => false,
            };
            using var service = new MsiMysticLightService(store, controller, bridge: bridge)
            {
                DetectorMapOverride = new Dictionary<string, string> { [board.Name] = OpenRgbGamepadDefaults.Msi761Detector },
            };

            async Task ClaimAsync()
            {
                bridge.Activate();
                await bridge.WaitForPendingStartAsync();
                controller.SignalDetectionComplete();
                await bridge.RefreshDevicesAsync();
                controller.Updates.Clear();
            }

            // Lighting off.
            await ClaimAsync();
            Assert.Single(controller.DirectModeCalls);
            bridge.Deactivate(release: true, restoreMsi761: true);
            bridge.AwaitShutdown(TimeSpan.FromSeconds(2));
            Assert.Equal(writes, controller.Updates.Count);

            // Service stop.
            await ClaimAsync();
            await bridge.StopDaemonForShutdownAsync(osShutdown: false, TimeSpan.Zero);
            Assert.Equal(writes, controller.Updates.Count);
            Assert.Empty(controller.Saves);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
