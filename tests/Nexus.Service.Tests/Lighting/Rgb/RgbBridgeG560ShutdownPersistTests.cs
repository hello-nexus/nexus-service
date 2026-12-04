using Nexus.Service.Devices.Detection;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Sockets;

namespace Nexus.Service.Tests.Lighting.Rgb;

public class RgbBridgeG560ShutdownPersistTests : IDisposable
{
    private sealed class RecordingController : IRgbController
    {
        public System.Collections.Concurrent.ConcurrentQueue<(int Address, string Mode)> Saves { get; } = new();
        public TaskCompletionSource? SaveGate { get; set; }
        public bool SaveResult { get; set; } = true;
        public Action<string>? OnSave { get; set; }
        public System.Collections.Concurrent.ConcurrentQueue<string> Events { get; } = new();
        public IReadOnlyList<RgbDevice> Devices { get; set; } = Array.Empty<RgbDevice>();

        public bool IsConnected => true;
        public event Action? DeviceListChanged { add { } remove { } }
        public event Action<bool>? DetectionStateChanged;
        public event Action? DetectionProgress { add { } remove { } }
        public event Action<int, uint, uint>? WriteRejected { add { } remove { } }

        public void RaiseDetecting(bool detecting) => DetectionStateChanged?.Invoke(detecting);

        public async Task<bool> SaveModeAsync(int address, RgbMode mode, CancellationToken ct = default)
        {
            Saves.Enqueue((address, mode.Name));
            Events.Enqueue("save:" + mode.Name);
            OnSave?.Invoke(mode.Name);
            if (SaveGate is { } gate)
            {
                await gate.Task.WaitAsync(ct);
            }
            return SaveResult;
        }

        public async Task<IReadOnlyList<int>> GetControllerAddressesAsync(CancellationToken ct = default) =>
            (await GetDevicesAsync(ct)).Select(d => d.Address).ToList();
        public Task<bool> RescanAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> SetSettingsAsync(string key, string valueJson, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> TryConnectAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task<IReadOnlyList<RgbDevice>> GetDevicesAsync(CancellationToken ct = default) => Task.FromResult(Devices);
        public Task SetDirectModeAsync(RgbDevice device, CancellationToken ct = default)
        {
            Events.Enqueue("direct:" + device.Address);
            return Task.CompletedTask;
        }

        public Task PushFrameAsync(int address, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default)
        {
            if (colors.Span.IndexOfAnyExcept(default(RgbColor)) < 0)
            {
                Events.Enqueue("black:" + address);
            }
            return Task.CompletedTask;
        }
        public Task SetOffAsync(int address, int ledCount, CancellationToken ct = default) => Task.CompletedTask;
        public Task PushZoneFrameAsync(int address, int zoneIndex, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResizeZoneAsync(int address, int zoneIndex, int newSize, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private const int G560Address = 0;
    private const int OtherLogitechAddress = 1;

    private readonly string _tempDir;
    private readonly RecordingController _controller = new();
    private readonly LightingEngine _engine = new();
    private readonly TestableConfigStore _store;
    private readonly RgbBridge _bridge;

    private static List<RgbMode> Modes() => new()
    {
        new RgbMode { Index = 0, Name = "Direct", ColorMode = 1 },
        new RgbMode { Index = 1, Name = "Off", ColorMode = 0 },
        new RgbMode { Index = 2, Name = "Static", ColorMode = 1 },
        new RgbMode { Index = 3, Name = "Audio Visualizer", ColorMode = 1 },
        new RgbMode { Index = 4, Name = "Spectrum Cycle", ColorMode = 0 },
    };

    public RgbBridgeG560ShutdownPersistTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nexus-test-g560persist-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _controller.Devices = new[]
        {
            new RgbDevice { Index = 0, Address = G560Address, Name = "Logitech G560 Lightsync Gaming Speaker", LedCount = 4, Vendor = "Logitech", Modes = Modes() },
            new RgbDevice { Index = 1, Address = OtherLogitechAddress, Name = "Logitech G502", LedCount = 2, Vendor = "Logitech", Modes = Modes() },
        };
        _store = new TestableConfigStore(Path.Combine(_tempDir, "settings.json"));
        _bridge = new RgbBridge(
            new OpenRgbProcessManager(Path.Combine(_tempDir, "missing-openrgb")),
            _controller,
            _engine,
            _store,
            new StubUsbEnumerator());
    }

    public void Dispose()
    {
        _bridge.Dispose();
        _bridge.AwaitShutdown();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private async Task ActivateAsync()
    {
        _bridge.Activate();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline && _bridge.PhysicalBufferCount < 2)
        {
            await Task.Delay(20);
        }
        Assert.Equal(2, _bridge.PhysicalBufferCount);
        _controller.RaiseDetecting(false);
        var settled = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < settled && _bridge.DeviceListIsSettling)
        {
            await Task.Delay(20);
        }
        Assert.False(_bridge.DeviceListIsSettling);
    }

    [Fact]
    public async Task Shutdown_blackout_saves_off_on_the_g560_only()
    {
        await ActivateAsync();

        var report = await _bridge.BlackoutSettledAsync(null, CancellationToken.None, persistOff: true);

        Assert.Equal(new[] { (G560Address, "Off") }, _controller.Saves.ToArray());
        Assert.Equal(1, report.Persisted);
        Assert.Equal(1, report.PersistTargets);
        Assert.Contains("saved off 1/1", report.ToString());
    }

    [Fact]
    public async Task Sleep_blackout_never_saves_to_the_device()
    {
        await ActivateAsync();

        var report = await _bridge.BlackoutSettledAsync(null, CancellationToken.None);

        Assert.Empty(_controller.Saves);
        Assert.DoesNotContain("saved off", report.ToString());
    }

    [Fact]
    public async Task A_g560_without_an_off_mode_is_left_alone()
    {
        _controller.Devices = new[]
        {
            new RgbDevice { Index = 0, Address = G560Address, Name = "Logitech G560", LedCount = 4, Vendor = "Logitech", Modes = new() { new RgbMode { Index = 0, Name = "Direct", ColorMode = 1 } } },
        };
        _bridge.Activate();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline && _bridge.PhysicalBufferCount < 1)
        {
            await Task.Delay(20);
        }
        Assert.Equal(1, _bridge.PhysicalBufferCount);
        _controller.RaiseDetecting(false);

        await _bridge.BlackoutSettledAsync(null, CancellationToken.None, persistOff: true);

        Assert.Empty(_controller.Saves);
    }

    [Fact]
    public async Task A_stalled_save_ends_at_the_deadline_instead_of_blocking_shutdown()
    {
        await ActivateAsync();
        _controller.SaveGate = new TaskCompletionSource();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var started = DateTime.UtcNow;

        var report = await _bridge.BlackoutSettledAsync(null, cts.Token, persistOff: true);

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
        Assert.Equal(0, report.Persisted);
        Assert.Equal(1, report.PersistTargets);
    }

    [Fact]
    public async Task Coordinator_saves_only_on_host_shutdown_and_only_with_sleep_blackout_on()
    {
        await ActivateAsync();
        _store.Update(s => s.Lighting.SleepBlackout = true);
        var coordinator = new SleepBlackoutCoordinator(_engine, _store, _bridge);

        coordinator.OnSuspending();
        Assert.Empty(_controller.Saves);

        coordinator.OnHostShutdown();
        Assert.Single(_controller.Saves);
    }

    [Fact]
    public async Task Coordinator_does_not_save_on_shutdown_when_sleep_blackout_is_off()
    {
        await ActivateAsync();
        _store.Update(s => s.Lighting.SleepBlackout = false);
        var coordinator = new SleepBlackoutCoordinator(_engine, _store, _bridge);

        coordinator.OnHostShutdown();

        Assert.Empty(_controller.Saves);
    }

    private string? _g560Id;

    private string G560Id => _g560Id ??= _bridge.Devices.Single(d => d.IsLogitechG560).StableId;

    private void Flag() => _store.Update(s => s.Devices.OffSavedLightingDevices = [G560Id]);

    private bool IsFlagged() => _store.Load().Devices.OffSavedLightingDevices.Contains(G560Id);

    [Fact]
    public async Task Shutdown_save_flags_the_device_and_the_flag_survives_a_restart()
    {
        await ActivateAsync();
        var id = G560Id;

        await _bridge.BlackoutSettledAsync(null, CancellationToken.None, persistOff: true);

        Assert.True(IsFlagged());
        var reloaded = new TestableConfigStore(_store.SettingsPath);
        Assert.Equal(new[] { id }, reloaded.Load().Devices.OffSavedLightingDevices);
    }

    [Fact]
    public async Task Shutdown_saves_off_again_when_the_device_is_already_flagged()
    {
        await ActivateAsync();
        Flag();

        var report = await _bridge.BlackoutSettledAsync(null, CancellationToken.None, persistOff: true);

        Assert.Equal(new[] { (G560Address, "Off") }, _controller.Saves.ToArray());
        Assert.Equal(1, report.Persisted);
        Assert.True(IsFlagged());
    }

    [Fact]
    public async Task Turning_sleep_blackout_off_restores_a_flagged_g560_and_clears_the_flag()
    {
        await ActivateAsync();
        _store.Update(s => s.Lighting.SleepBlackout = true);
        Flag();

        _store.Update(s => s.Lighting.SleepBlackout = false);
        await _bridge.PendingRestore;

        Assert.Equal(new[] { (G560Address, "Audio Visualizer") }, _controller.Saves.ToArray());
        Assert.False(IsFlagged());
    }

    [Fact]
    public async Task Marking_the_g560_uncontrolled_restores_it()
    {
        await ActivateAsync();
        _store.Update(s => s.Lighting.SleepBlackout = true);
        Flag();

        var id = G560Id;
        _store.Update(s => s.Devices.UncontrolledLightingDevices = [id]);
        await _bridge.PendingRestore;

        Assert.Equal(new[] { (G560Address, "Audio Visualizer") }, _controller.Saves.ToArray());
        Assert.False(IsFlagged());
    }

    [Fact]
    public async Task Turning_lighting_off_restores_a_flagged_g560()
    {
        await ActivateAsync();
        _store.Update(s => s.Lighting.SleepBlackout = true);
        Flag();

        _bridge.RestoreSavedOffForLightingOff();

        Assert.Equal(new[] { (G560Address, "Audio Visualizer") }, _controller.Saves.ToArray());
        Assert.False(IsFlagged());
    }

    [Fact]
    public async Task Nothing_is_restored_while_the_g560_is_not_flagged()
    {
        await ActivateAsync();

        _store.Update(s => s.Lighting.SleepBlackout = false);
        _store.Update(s => s.Devices.UncontrolledLightingDevices = [G560Id]);
        await _bridge.PendingRestore;
        _bridge.RestoreSavedOffForLightingOff();

        Assert.Equal(0, await _bridge.RestoreSavedOffAsync(lightingOff: true, CancellationToken.None));
        Assert.Empty(_controller.Saves);
    }

    [Fact]
    public async Task A_flagged_g560_is_left_alone_while_nexus_still_drives_it_for_blackout()
    {
        await ActivateAsync();
        _store.Update(s => s.Lighting.SleepBlackout = true);
        Flag();

        _store.Update(s => s.Ui.ShowUncontrolledLightingDevices = true);
        await _bridge.PendingRestore;

        Assert.Equal(0, await _bridge.RestoreSavedOffAsync(lightingOff: false, CancellationToken.None));
        Assert.Empty(_controller.Saves);
        Assert.True(IsFlagged());
    }

    [Fact]
    public async Task An_unrelated_settings_change_does_not_queue_a_restore()
    {
        await ActivateAsync();
        _controller.SaveResult = false;
        _store.Update(s => s.Lighting.SleepBlackout = false);
        Flag();
        await _bridge.PendingRestore;
        var first = _controller.Saves.Count;

        _store.Update(s => s.Ui.ShowUncontrolledLightingDevices = true);
        await _bridge.PendingRestore;

        Assert.Equal(first, _controller.Saves.Count);
        Assert.True(IsFlagged());
    }

    [Fact]
    public async Task The_restore_mode_is_a_colors_none_effect_when_there_is_no_audio_visualizer_and_never_static()
    {
        _controller.Devices = new[]
        {
            new RgbDevice { Index = 0, Address = G560Address, Name = "Logitech G560", LedCount = 4, Vendor = "Logitech", Modes = new()
            {
                new RgbMode { Index = 0, Name = "Direct", ColorMode = 1 },
                new RgbMode { Index = 1, Name = "Off", ColorMode = 0 },
                new RgbMode { Index = 2, Name = "Static", ColorMode = 1 },
                new RgbMode { Index = 3, Name = "Spectrum Cycle", ColorMode = 0 },
            } },
        };
        _bridge.Activate();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline && _bridge.PhysicalBufferCount < 1)
        {
            await Task.Delay(20);
        }
        Flag();

        await _bridge.RestoreSavedOffAsync(lightingOff: true, CancellationToken.None);

        Assert.Equal(new[] { (G560Address, "Spectrum Cycle") }, _controller.Saves.ToArray());
    }

    [Fact]
    public async Task With_only_buffer_colored_modes_nothing_is_saved_and_the_flag_stays()
    {
        _controller.Devices = new[]
        {
            new RgbDevice { Index = 0, Address = G560Address, Name = "Logitech G560", LedCount = 4, Vendor = "Logitech", Modes = new()
            {
                new RgbMode { Index = 0, Name = "Direct", ColorMode = 1 },
                new RgbMode { Index = 1, Name = "Off", ColorMode = 0 },
                new RgbMode { Index = 2, Name = "Static", ColorMode = 1 },
            } },
        };
        _bridge.Activate();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline && _bridge.PhysicalBufferCount < 1)
        {
            await Task.Delay(20);
        }
        Flag();

        Assert.Equal(0, await _bridge.RestoreSavedOffAsync(lightingOff: true, CancellationToken.None));

        Assert.Empty(_controller.Saves);
        Assert.True(IsFlagged());
    }

    [Fact]
    public async Task The_feature_off_blackout_restores_before_the_engine_goes_dark()
    {
        await ActivateAsync();
        _store.Update(s => s.Lighting.SleepBlackout = true);
        Flag();
        var darkAtSave = (bool?)null;
        _controller.OnSave = _ => darkAtSave = _engine.Blackout;
        var coordinator = new SleepBlackoutCoordinator(_engine, _store, _bridge);

        coordinator.BlankOutForFeatureOff();

        Assert.False(darkAtSave);
        Assert.False(IsFlagged());
    }

    [Fact]
    public async Task Suspend_restores_a_flagged_g560_before_the_bridge_stops()
    {
        await ActivateAsync();
        _store.Update(s => s.Lighting.SleepBlackout = true);
        Flag();
        var activeAtSave = (bool?)null;
        _controller.OnSave = _ => activeAtSave = _bridge.IsActive;
        using var gpu = new Nexus.Service.Lighting.Engine.Gpu.GpuContext(160, 90);
        using var provider = new LightingProvider(_store, _engine, new LightingOutputHub(), gpu, new Nexus.Service.Media.MediaLibrary(), new Nexus.Service.Platform.DefaultMonitorEnumerator(), rgb: _bridge);

        provider.Suspend();

        Assert.True(activeAtSave);
        Assert.False(IsFlagged());
        Assert.False(_bridge.IsActive);
    }

    [Fact]
    public async Task A_restore_in_flight_finishes_before_the_shutdown_off_so_it_cannot_overwrite_it()
    {
        await ActivateAsync();
        _store.Update(s => s.Lighting.SleepBlackout = true);
        Flag();
        _controller.SaveGate = new TaskCompletionSource();
        var restore = _bridge.RestoreSavedOffAsync(lightingOff: true, CancellationToken.None);
        using var shortCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        var blocked = await _bridge.BlackoutSettledAsync(null, shortCts.Token, persistOff: true);

        Assert.Equal(0, blocked.PersistTargets);
        Assert.Equal(new[] { (G560Address, "Audio Visualizer") }, _controller.Saves.ToArray());

        _controller.SaveGate.SetResult();
        await restore;
        var report = await _bridge.BlackoutSettledAsync(null, CancellationToken.None, persistOff: true);

        Assert.Equal(new[] { (G560Address, "Audio Visualizer"), (G560Address, "Off") }, _controller.Saves.ToArray());
        Assert.Equal(1, report.Persisted);
        Assert.True(IsFlagged());
    }

    [Fact]
    public async Task Restore_touches_only_the_flagged_device_and_keeps_the_flag_when_the_save_fails()
    {
        await ActivateAsync();
        _controller.SaveResult = false;
        Flag();

        var restored = await _bridge.RestoreSavedOffAsync(lightingOff: true, CancellationToken.None);

        Assert.Equal(0, restored);
        Assert.Equal(new[] { (G560Address, "Audio Visualizer") }, _controller.Saves.ToArray());
        Assert.True(IsFlagged());
    }

    [Fact]
    public async Task A_controlled_restore_pushes_black_before_the_save_and_reclaims_direct_mode_after()
    {
        await ActivateAsync();
        _store.Update(s => s.Lighting.SleepBlackout = false);
        Flag();
        await _bridge.PendingRestore;
        while (_controller.Events.TryDequeue(out _)) { }
        Flag();

        await _bridge.RestoreSavedOffAsync(lightingOff: false, CancellationToken.None);

        var events = _controller.Events.ToList();
        var save = events.IndexOf("save:Audio Visualizer");
        Assert.True(save > events.IndexOf("black:" + G560Address) && events.IndexOf("black:" + G560Address) >= 0);
        Assert.True(events.IndexOf("direct:" + G560Address) > save);
    }

    [Fact]
    public async Task A_lighting_off_restore_pushes_black_but_does_not_reclaim_direct_mode()
    {
        await ActivateAsync();
        _store.Update(s => s.Lighting.SleepBlackout = true);
        Flag();
        while (_controller.Events.TryDequeue(out _)) { }

        await _bridge.RestoreSavedOffAsync(lightingOff: true, CancellationToken.None);

        var events = _controller.Events.ToList();
        Assert.True(events.IndexOf("black:" + G560Address) is >= 0 and var black && black < events.IndexOf("save:Audio Visualizer"));
        Assert.DoesNotContain("direct:" + G560Address, events);
    }
}
