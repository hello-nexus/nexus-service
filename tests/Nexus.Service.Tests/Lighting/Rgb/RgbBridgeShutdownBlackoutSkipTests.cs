using Nexus.Service.Devices.Detection;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Sockets;

namespace Nexus.Service.Tests.Lighting.Rgb;

public class RgbBridgeShutdownBlackoutSkipTests : IDisposable
{
    private sealed class RecordingController : IRgbController
    {
        private int _pushes;
        public System.Collections.Concurrent.ConcurrentBag<int> PushedAddresses { get; } = new();
        public System.Collections.Concurrent.ConcurrentBag<int> ModeSetAddresses { get; } = new();
        public System.Collections.Concurrent.ConcurrentBag<int> ResizedAddresses { get; } = new();

        public bool Connected { get; set; } = true;
        public bool IsConnected => Connected;
        public int Pushes => Volatile.Read(ref _pushes);
        public event Action? DeviceListChanged { add { } remove { } }
        public event Action<bool>? DetectionStateChanged;
        public event Action? DetectionProgress { add { } remove { } }
        public event Action<int, uint, uint>? WriteRejected { add { } remove { } }

        public void RaiseDetecting(bool detecting) => DetectionStateChanged?.Invoke(detecting);

        public IReadOnlyList<RgbDevice> Devices { get; set; } = Array.Empty<RgbDevice>();
        public Task<IReadOnlyList<int>> GetControllerAddressesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<int>>(Devices.Select(d => d.Address).ToList());

        // A refresh parks here, after it fetched its list and before it installs it, until the test releases it.
        public TaskCompletionSource? SetDirectGate { get; set; }
        public TaskCompletionSource SetDirectArrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Every list fetch parks here once armed.
        public TaskCompletionSource? FetchGate { get; set; }
        public TaskCompletionSource FetchArrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> RescanAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> SetSettingsAsync(string key, string valueJson, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> TryConnectAsync(CancellationToken ct = default) { Connected = true; return Task.FromResult(true); }
        public Task DisconnectAsync() => Task.CompletedTask;
        public async Task<IReadOnlyList<RgbDevice>> GetDevicesAsync(CancellationToken ct = default)
        {
            if (FetchGate is { } gate)
            {
                FetchArrived.TrySetResult();
                await gate.Task;
            }
            return Devices;
        }

        public async Task SetDirectModeAsync(RgbDevice device, CancellationToken ct = default)
        {
            ModeSetAddresses.Add(device.Address);
            if (SetDirectGate is { } gate)
            {
                SetDirectArrived.TrySetResult();
                await gate.Task;
            }
        }

        public Task PushFrameAsync(int address, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _pushes);
            PushedAddresses.Add(address);
            return Task.CompletedTask;
        }

        public Task SetOffAsync(int address, int ledCount, CancellationToken ct = default) => Task.CompletedTask;
        public Task PushZoneFrameAsync(int address, int zoneIndex, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResizeZoneAsync(int address, int zoneIndex, int newSize, CancellationToken ct = default) { ResizedAddresses.Add(address); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private const int MotherboardAddress = 0;
    private const int GpuAddress = 1;
    private const int DramAddress = 2;

    private readonly string _tempDir;
    private readonly RecordingController _controller = new();
    private readonly LightingEngine _engine = new();
    private readonly RgbBridge _bridge;

    public RgbBridgeShutdownBlackoutSkipTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nexus-test-shutdownskip-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _controller.Devices = new[]
        {
            new RgbDevice
            {
                Index = 0, Address = MotherboardAddress, Name = "X870E AORUS MASTER X3D ICE", LedCount = 4,
                Vendor = "Gigabyte", Location = @"HID: \\?\HID#VID_048D&PID_5711&MI_00#7&1&0&0000#{4d1e55b2}",
            },
            new RgbDevice
            {
                Index = 1, Address = GpuAddress, Name = "Gigabyte GeForce RTX 5070 Ti Aero OC", LedCount = 4,
                Vendor = "Gigabyte", Location = "I2C: NVIDIA i2c adapter 1, address 0x75",
            },
            new RgbDevice { Index = 2, Address = DramAddress, Name = "DRAM", LedCount = 4, Vendor = "ENE", Location = "I2C: SMBus, address 0x71" },
        };
        _bridge = new RgbBridge(
            new OpenRgbProcessManager(Path.Combine(_tempDir, "missing-openrgb")),
            _controller,
            _engine,
            new TestableConfigStore(Path.Combine(_tempDir, "settings.json")),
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
        await WaitAsync(() => _bridge.PhysicalBufferCount >= 3, 20, "physical buffers reach 3");
        Assert.Equal(3, _bridge.PhysicalBufferCount);
        _controller.RaiseDetecting(false);
        await WaitAsync(() => !_bridge.DeviceListIsSettling && _engine.Devices.Length >= 3, 20, "device list settles with 3 engine devices");
    }

    // Names the state at the deadline so a red run says which wait stalled: the poll
    // gated by DetectionInProgress, the process-wide detector hold, or poll cadence.
    private async Task WaitAsync(Func<bool> done, int seconds, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (!done())
        {
            if (DateTime.UtcNow >= deadline)
            {
                var devices = _bridge.Devices;
                Assert.Fail(
                    $"Timed out after {seconds}s waiting for: {what}. bridge.Devices.Count={devices.Count}, " +
                    $"bridge.Devices[0]={(devices.Count > 0 ? devices[0].Name : "none")}, " +
                    $"engine.Devices.Length={_engine.Devices.Length}, PhysicalBufferCount={_bridge.PhysicalBufferCount}, " +
                    $"DeviceListIsSettling={_bridge.DeviceListIsSettling}, " +
                    $"pushed={_controller.PushedAddresses.Count}, modeSets={_controller.ModeSetAddresses.Count}");
            }
            await Task.Delay(20);
        }
    }

    private static ReadOnlyMemory<byte> Wire(DeviceFrame[] devices)
    {
        var bytes = new List<byte> { 0x03, 1, 0, 1, 0, 0, 0, 0, (byte)devices.Length };
        foreach (var d in devices)
        {
            bytes.Add(DeviceFrameIndex.WireByte(d));
            bytes.Add((byte)(d.LedCount & 0xFF));
            bytes.Add((byte)(d.LedCount >> 8));
            bytes.AddRange(d.LedBytes.ToArray());
        }
        return bytes.ToArray();
    }

    private void PaintAndPush(byte level)
    {
        foreach (var f in _engine.Devices)
        {
            for (var i = 0; i < f.LedCount; i++)
            {
                f.SetLed(i, (byte)(level + i), level, 10);
            }
            f.Publish();
        }
        _bridge.OnFrame(Wire(_engine.Devices));
    }

    private static DateTime Until(double seconds) => DateTime.UtcNow + TimeSpan.FromSeconds(seconds);

    [Theory]
    [InlineData("Gigabyte", @"HID: \\?\HID#VID_048D&PID_5711&MI_00#7&1&0&0000", true)]
    [InlineData("Gigabyte", "I2C: NVIDIA i2c adapter 1, address 0x75", true)]
    [InlineData("Gigabyte", "I2C: NVIDIA i2c adapter 1, address 0x71", false)]
    [InlineData("Gigabyte", @"HID: \\?\HID#VID_048D&PID_8297&MI_00#7&1&0&0000", false)]
    [InlineData("ASUS", "I2C: NVIDIA i2c adapter 1, address 0x75", false)]
    [InlineData("ENE", "I2C: SMBus, address 0x71", false)]
    public void Matches_only_the_two_gigabyte_controllers(string vendor, string location, bool expected)
    {
        var d = new RgbDevice { Vendor = vendor, Location = location };
        Assert.Equal(expected, RgbBridge.SkipsBlackoutOnOsShutdown(d));
    }

    [Fact]
    public async Task Os_shutdown_blackout_skips_the_gigabyte_controllers_and_pushes_the_rest()
    {
        await ActivateAsync();
        _bridge.BeginShutdownBlank();

        var report = await _bridge.BlackoutSettledAsync(Until(5));

        Assert.Equal(BlackoutSkip.None, report.Skipped);
        Assert.Equal(1, report.Pushed);
        Assert.Equal(1, report.Known);
        Assert.Equal("pushed 1/1", report.ToString());
        Assert.Equal(new[] { DramAddress }, _controller.PushedAddresses.Distinct().ToArray());
    }

    [Fact]
    public async Task Other_blackouts_still_push_every_device()
    {
        await ActivateAsync();

        var report = await _bridge.BlackoutSettledAsync(Until(5));

        Assert.Equal(3, report.Pushed);
        Assert.Equal(new[] { MotherboardAddress, GpuAddress, DramAddress }, _controller.PushedAddresses.Distinct().OrderBy(a => a).ToArray());
    }

    [Fact]
    public async Task Engine_driven_fade_and_black_never_write_the_gigabyte_controllers_once_shutdown_starts()
    {
        await ActivateAsync();
        var coordinator = new SleepBlackoutCoordinator(
            _engine, new TestableConfigStore(Path.Combine(_tempDir, "coordinator-settings.json")), _bridge);
        // Each push check advances the clock past the DRAM's I2C default cap period.
        long clock = 1_000_000;
        _bridge.ClockMs = () => clock += 40;

        PaintAndPush(100);
        Assert.Contains(GpuAddress, _controller.PushedAddresses);
        Assert.Contains(MotherboardAddress, _controller.PushedAddresses);
        while (_controller.PushedAddresses.TryTake(out _)) { }

        _bridge.BeginShutdownBlank();
        PaintAndPush(60);
        PaintAndPush(30);
        _engine.SetBlackout(true);
        PaintAndPush(0);
        coordinator.OnHostShutdown();
        PaintAndPush(1);

        var written = _controller.PushedAddresses.Distinct().ToArray();
        Assert.Equal(new[] { DramAddress }, written);
        Assert.True(_controller.PushedAddresses.Count(a => a == DramAddress) >= 3);
    }

    private SleepBlackoutCoordinator NewCoordinator(bool sleepBlackout)
    {
        var store = new TestableConfigStore(Path.Combine(_tempDir, "coordinator-settings.json"));
        store.Update(s => s.Lighting.SleepBlackout = sleepBlackout);
        return new SleepBlackoutCoordinator(_engine, store, _bridge);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Host_shutdown_alone_starts_the_skip_even_with_sleep_blackout_off(bool sleepBlackout)
    {
        await ActivateAsync();
        var coordinator = NewCoordinator(sleepBlackout);

        coordinator.OnHostShutdown();
        while (_controller.PushedAddresses.TryTake(out _)) { }
        PaintAndPush(80);
        PaintAndPush(40);

        Assert.Equal(new[] { DramAddress }, _controller.PushedAddresses.Distinct().ToArray());
    }

    [Fact]
    public async Task A_reordered_device_list_moves_the_skip_with_the_gigabyte_devices()
    {
        await ActivateAsync();
        _bridge.BeginShutdownBlank();

        // The daemon re-detects and numbers the same hardware differently.
        var d = _controller.Devices;
        _controller.Devices = new[]
        {
            Clone(d[2], 10),
            Clone(d[0], 11),
            Clone(d[1], 12),
        };
        await WaitAsync(() => _bridge.Devices.Count == 3 && _bridge.Devices[0].Name == "DRAM", 30, "reordered list adopted with DRAM first");
        await WaitAsync(() => OnlyAddressesAtOrAbove(10), 20, "every engine frame and physical buffer on the new addresses");
        while (_controller.PushedAddresses.TryTake(out _)) { }

        PaintAndPush(90);
        PaintAndPush(20);
        var report = await _bridge.BlackoutSettledAsync(Until(5));

        Assert.Equal(new[] { 10 }, _controller.PushedAddresses.Distinct().ToArray());
        Assert.Equal("pushed 1/1", report.ToString());
    }

    private bool OnlyAddressesAtOrAbove(int floor) =>
        _engine.Devices.Length >= 3
        && _engine.Devices.All(f => f.PhysicalIndex >= floor)
        && _bridge.PhysicalBufferCount >= 3
        && _bridge.PhysicalBufferAddresses.All(a => a >= floor);

    // Publishes the same three controllers renumbered so the Gigabyte ones land on addresses the first list gave to
    // other devices (the address sequence must differ or the poll sees no change), and returns the first list.
    // Devices commits after the sync and the frames, so once it shows the new list those are in place; the commit's own tail (restore, events) may still run.
    private async Task<RgbDevice[]> AdoptPermutedListAsync()
    {
        var first = _controller.Devices.ToArray();
        _controller.Devices = new[] { Clone(first[2], 0), Clone(first[0], 2), Clone(first[1], 3) };
        await WaitAsync(() => _bridge.Devices.Count == 3 && _bridge.Devices[0].Name == "DRAM", 30, "permuted list adopted with DRAM first");
        return first;
    }

    [Fact]
    public async Task A_published_list_always_has_its_frames_and_buffers_already_in_place()
    {
        await ActivateAsync();
        var d = _controller.Devices;
        _controller.Devices = new[] { Clone(d[2], 10), Clone(d[0], 11), Clone(d[1], 12) };

        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (_bridge.Devices.Count != 3 || _bridge.Devices[0].Address != 10)
        {
            Assert.True(DateTime.UtcNow < deadline, "the reordered list was never published");
            await Task.Delay(1);
        }

        Assert.True(OnlyAddressesAtOrAbove(10), "the list was published before its frames or buffers");
    }

    [Fact]
    public async Task The_frame_set_is_announced_only_once_its_device_list_is_published()
    {
        await ActivateAsync();
        var seen = new System.Collections.Concurrent.ConcurrentQueue<(int FirstAddress, bool Matches)>();
        _bridge.DeviceSetChanged += () => seen.Enqueue((_bridge.Devices[0].Address, OnlyAddressesAtOrAbove(_bridge.Devices[0].Address >= 10 ? 10 : 0)));
        var d = _controller.Devices;
        _controller.Devices = new[] { Clone(d[2], 10), Clone(d[0], 11), Clone(d[1], 12) };

        await WaitAsync(() => seen.Any(e => e.FirstAddress == 10), 30, "the reordered set announced");

        Assert.All(seen.Where(e => e.FirstAddress == 10), e => Assert.True(e.Matches));
    }

    [Fact]
    public async Task Buffers_swapped_in_for_a_new_list_are_never_pushed_to_a_gigabyte_address_of_either_list()
    {
        await ActivateAsync();
        var first = await AdoptPermutedListAsync();

        // The middle of a refresh: buffers rebuilt for the first list again, the permuted list still published.
        _bridge.SyncPhysicalBuffers(first);
        PaintAndPush(70);
        Assert.Contains(MotherboardAddress, _controller.PushedAddresses);
        Assert.Contains(DramAddress, _controller.PushedAddresses);
        _bridge.BeginShutdownBlank();
        while (_controller.PushedAddresses.TryTake(out _)) { }

        PaintAndPush(30);
        PaintAndPush(90);

        Assert.Empty(_controller.PushedAddresses);
    }

    [Fact]
    public async Task A_blackout_skips_the_gigabyte_addresses_of_both_the_buffers_and_the_published_list()
    {
        await ActivateAsync();
        var first = await AdoptPermutedListAsync();
        _bridge.BeginShutdownBlank();
        while (_controller.PushedAddresses.TryTake(out _)) { }
        _bridge.SyncPhysicalBuffers(first);

        var report = await _bridge.BlackoutSettledAsync(Until(5));

        Assert.Empty(_controller.PushedAddresses);
        Assert.Equal("pushed 0/0", report.ToString());
    }

    [Fact]
    public async Task A_list_fetched_but_not_yet_installed_already_protects_its_gigabyte_addresses()
    {
        await ActivateAsync();
        _bridge.BeginShutdownBlank();
        var first = _controller.Devices.ToArray();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _controller.SetDirectGate = gate;
        try
        {
            // The fetched list marks the first list's DRAM address as a Gigabyte controller.
            _controller.Devices = new[] { Clone(first[2], 3), Clone(first[0], 2), Clone(first[1], 0) };
            await _controller.SetDirectArrived.Task.WaitAsync(TimeSpan.FromSeconds(30));
            while (_controller.PushedAddresses.TryTake(out _)) { }

            PaintAndPush(50);
            PaintAndPush(20);

            Assert.Empty(_controller.PushedAddresses);
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    [Fact]
    public async Task A_refresh_that_fetched_before_a_reconnect_installs_nothing_for_the_new_daemon()
    {
        await ActivateAsync();
        var first = _controller.Devices.ToArray();
        var setDirect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _controller.SetDirectGate = setDirect;
        try
        {
            // The old daemon's list, fetched and parked before install.
            _controller.Devices = new[] { Clone(first[2], 10), Clone(first[0], 11), Clone(first[1], 12) };
            await _controller.SetDirectArrived.Task.WaitAsync(TimeSpan.FromSeconds(30));

            // The new daemon restarts with the first numbering; its own refresh parks at the fetch.
            _controller.FetchGate = fetch;
            _controller.Connected = false;
            _controller.Devices = first;
            await WaitAsync(() =>
            {
                _bridge.OnFrame(Wire(_engine.Devices));
                return _bridge.PhysicalBufferCount == 0;
            }, 30, "reconnect reset the physical buffers");

            setDirect.TrySetResult();
            await _controller.FetchArrived.Task.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Empty(_bridge.PhysicalBufferAddresses);
            Assert.All(_bridge.Devices, d => Assert.True(d.Address < 10));
            Assert.All(_engine.Devices, f => Assert.True(f.PhysicalIndex < 10));
        }
        finally
        {
            setDirect.TrySetResult();
            fetch.TrySetResult();
        }
    }

    [Fact]
    public async Task No_push_reaches_a_gigabyte_address_of_either_list_while_the_list_is_reordered_under_load()
    {
        await ActivateAsync();
        _bridge.BeginShutdownBlank();
        while (_controller.PushedAddresses.TryTake(out _)) { }
        using var stop = new CancellationTokenSource();
        var painter = Task.Run(async () =>
        {
            var level = (byte)1;
            while (!stop.IsCancellationRequested)
            {
                PaintAndPush(level++);
                await Task.Delay(1);
            }
        });

        try
        {
            await WaitAsync(() => _controller.PushedAddresses.Contains(DramAddress), 30, "a push to the first list's DRAM address");
            var d = _controller.Devices;
            _controller.Devices = new[] { Clone(d[2], 10), Clone(d[0], 11), Clone(d[1], 12) };
            await WaitAsync(() => _controller.PushedAddresses.Contains(10), 30, "a push to the reordered list's DRAM address");
        }
        finally
        {
            stop.Cancel();
            await painter;
        }

        // None of the Gigabyte addresses of either list may have been written.
        var pushed = _controller.PushedAddresses.Distinct().ToArray();
        Assert.Empty(pushed.Intersect(new[] { MotherboardAddress, GpuAddress, 11, 12 }));
        Assert.Subset(new HashSet<int> { DramAddress, 10 }, new HashSet<int>(pushed));
    }

    private static RgbDevice Clone(RgbDevice d, int address) => new()
    {
        Index = address, Address = address, Name = d.Name, LedCount = d.LedCount, Vendor = d.Vendor, Location = d.Location,
    };

    [Fact]
    public async Task A_reconnect_after_the_shutdown_blank_sends_no_mode_set_or_resize_to_the_gigabyte_devices()
    {
        await ActivateAsync();
        _bridge.BeginShutdownBlank();
        while (_controller.ModeSetAddresses.TryTake(out _)) { }

        _bridge.RequestZoneResize(MotherboardAddress, 0, 10);
        _bridge.RequestZoneResize(GpuAddress, 0, 10);
        _bridge.RequestZoneResize(DramAddress, 0, 10);
        _controller.Connected = false;
        await WaitAsync(() =>
        {
            _bridge.OnFrame(Wire(_engine.Devices));
            return _controller.ModeSetAddresses.Contains(DramAddress);
        }, 30, "mode set reaches the DRAM device after reconnect");

        Assert.Contains(DramAddress, _controller.ModeSetAddresses);
        Assert.DoesNotContain(MotherboardAddress, _controller.ModeSetAddresses);
        Assert.DoesNotContain(GpuAddress, _controller.ModeSetAddresses);
        Assert.DoesNotContain(MotherboardAddress, _controller.ResizedAddresses);
        Assert.DoesNotContain(GpuAddress, _controller.ResizedAddresses);
    }

    [Fact]
    public async Task Suspend_blank_drives_the_gigabyte_controllers_as_before()
    {
        await ActivateAsync();
        var coordinator = new SleepBlackoutCoordinator(
            _engine, new TestableConfigStore(Path.Combine(_tempDir, "coordinator-settings.json")), _bridge);

        coordinator.OnSuspending();
        PaintAndPush(100);

        Assert.Contains(GpuAddress, _controller.PushedAddresses);
        Assert.Contains(MotherboardAddress, _controller.PushedAddresses);
    }

    private const int UserSession = 1;
    private const int HelperPid = 100;
    private static readonly nint LogoffLParam = unchecked((nint)0x80000000);
    private long _signalMs = 1_000;

    private static void Ending(FastStartupShutdownSignal signal, nint lParam, int session = UserSession, int pid = HelperPid) =>
        signal.OnSessionEnding(session, pid, FastStartupShutdownSignal.IsShutdownOrRestart(lParam));

    private static void FastStartupSignals(FastStartupShutdownSignal signal)
    {
        Ending(signal, 0);
        signal.OnSessionLogoff(UserSession);
    }

    private static readonly Dictionary<string, Action<RgbBridgeShutdownBlackoutSkipTests, FastStartupShutdownSignal>> SuspendLeadIns = new()
    {
        ["fast startup shutdown"] = (_, s) => FastStartupSignals(s),
        ["fast startup shutdown, two users"] = (_, s) =>
        {
            Ending(s, 0, session: 1, pid: 100);
            Ending(s, 0, session: 2, pid: 200);
            s.OnSessionLogoff(1);
            // The registry re-raises Connected for the helper routing moves to.
            s.OnHelperConnected(2, 200);
            s.OnSessionLogoff(2);
        },
        ["fast startup shutdown, forced close"] = (_, s) => { Ending(s, 0x40000000); s.OnSessionLogoff(UserSession); },
        ["sleep or hibernate"] = (_, _) => { },
        ["sign-out then sleep"] = (_, s) => { Ending(s, LogoffLParam); s.OnSessionLogoff(UserSession); },
        ["signal missing"] = (_, s) => s.OnSessionLogoff(UserSession),
        ["logoff not seen yet"] = (_, s) => Ending(s, 0),
        ["another session logged off"] = (_, s) => { Ending(s, 0); s.OnSessionLogoff(UserSession + 1); },
        ["restart manager close"] = (_, s) => { Ending(s, 1); s.OnSessionLogoff(UserSession); },
        ["cancelled, helper relaunched, then sleep"] = (_, s) => { Ending(s, 0); s.OnHelperConnected(UserSession, HelperPid + 1); s.OnSessionLogoff(UserSession); },
        ["cancelled, then sign-out and sleep"] = (_, s) => { Ending(s, 0); Ending(s, LogoffLParam); s.OnSessionLogoff(UserSession); },
        ["abandoned after logoff, then an old signal"] = (t, s) => { FastStartupSignals(s); t._signalMs += (long)FastStartupShutdownSignal.MaxAge.TotalMilliseconds + 1; },
    };

    private SleepBlackoutCoordinator NewSignalledCoordinator() => new(
        _engine, new TestableConfigStore(Path.Combine(_tempDir, "coordinator-settings.json")), _bridge)
    {
        FastStartupShutdown = new FastStartupShutdownSignal(() => _signalMs),
    };

    private int[] TakePushes()
    {
        var pushed = _controller.PushedAddresses.OrderBy(a => a).ToArray();
        while (_controller.PushedAddresses.TryTake(out _)) { }
        return pushed;
    }

    // The render loop is not running, so every push recorded is the suspend's own.
    [Theory]
    [InlineData("fast startup shutdown", true)]
    [InlineData("fast startup shutdown, two users", true)]
    [InlineData("fast startup shutdown, forced close", true)]
    [InlineData("sleep or hibernate", false)]
    [InlineData("sign-out then sleep", false)]
    [InlineData("signal missing", false)]
    [InlineData("logoff not seen yet", false)]
    [InlineData("another session logged off", false)]
    [InlineData("restart manager close", false)]
    [InlineData("cancelled, helper relaunched, then sleep", false)]
    [InlineData("cancelled, then sign-out and sleep", false)]
    [InlineData("abandoned after logoff, then an old signal", false)]
    public async Task Only_a_fast_startup_shutdown_suspend_skips_the_gigabyte_controllers(string leadIn, bool skips)
    {
        await ActivateAsync();
        var coordinator = NewSignalledCoordinator();
        TakePushes();

        SuspendLeadIns[leadIn](this, coordinator.FastStartupShutdown);
        Assert.Empty(TakePushes());
        coordinator.OnSuspending();

        Assert.Equal(
            skips ? new[] { DramAddress } : new[] { MotherboardAddress, GpuAddress, DramAddress },
            TakePushes());
        Assert.Empty(_controller.ResizedAddresses);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_resume_lifts_the_fast_startup_skip_and_a_later_sleep_drives_every_controller(bool standbyResumeOnly)
    {
        await ActivateAsync();
        var coordinator = NewSignalledCoordinator();
        FastStartupSignals(coordinator.FastStartupShutdown);
        coordinator.OnSuspending();
        TakePushes();

        if (standbyResumeOnly) coordinator.EndFastStartupShutdown();
        else coordinator.OnResumed();
        await _bridge.BlackoutSettledAsync(Until(5));
        Assert.Equal(new[] { MotherboardAddress, GpuAddress, DramAddress }, TakePushes());

        coordinator.OnSuspending();
        Assert.Equal(new[] { MotherboardAddress, GpuAddress, DramAddress }, TakePushes());
    }

    [Fact]
    public async Task A_signal_that_arrives_after_the_suspend_began_changes_neither_that_suspend_nor_the_next()
    {
        await ActivateAsync();
        var coordinator = NewSignalledCoordinator();
        TakePushes();

        coordinator.OnSuspending();
        FastStartupSignals(coordinator.FastStartupShutdown);
        Assert.Equal(new[] { MotherboardAddress, GpuAddress, DramAddress }, TakePushes());

        coordinator.OnResumed();
        coordinator.OnSuspending();
        Assert.Equal(new[] { MotherboardAddress, GpuAddress, DramAddress }, TakePushes());
    }

    // A restart and a full shutdown deliver the same window message, then the service control instead of a suspend.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_full_shutdown_or_restart_keeps_its_skip_through_a_resume_notification(bool afterFastStartupSuspend)
    {
        await ActivateAsync();
        var coordinator = NewSignalledCoordinator();
        FastStartupSignals(coordinator.FastStartupShutdown);
        if (afterFastStartupSuspend) coordinator.OnSuspending();
        TakePushes();

        coordinator.OnHostShutdown();
        Assert.Equal(new[] { DramAddress }, TakePushes());

        coordinator.EndFastStartupShutdown();
        await _bridge.BlackoutSettledAsync(Until(5));
        Assert.Equal(new[] { DramAddress }, TakePushes());
    }
}
