using System.Diagnostics;
using System.Text.Json.Nodes;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Sensors;
using Nexus.Service.Tests.Common;

namespace Nexus.Service.Tests.Lighting.Rgb;

/// <summary>A recovered RAM bus gets exactly one rescan with the RAM detectors back on, whenever the recovery lands.</summary>
[Collection(StuckRamBusCollection.Name)]
public class RgbBridgeRamBusRecoveryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bridge-stuck-").FullName;
    private readonly FakeController _controller = new();
    private readonly RamBusState _bus = new();
    private readonly OpenRgbProcessManager _proc;
    private readonly RgbBridge _bridge;
    private readonly ManualResetEventSlim _spawning = new();
    private readonly ManualResetEventSlim _spawnMayFinish = new(initialState: true);
    private Action _beforePrepare = () => { };
    private volatile bool _stuck = true;
    private int _rechecks;
    private int _spawns;
    private Func<Process?> _spawn = () => null;
    private Process? _child;

    public RgbBridgeRamBusRecoveryTests()
    {
        var dir = Path.Combine(_root, "openrgb-config");
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(_root, "daemon");
        File.WriteAllText(exe, "");
        _bus.Connect(() => _stuck, () => Interlocked.Increment(ref _rechecks));
        _proc = new OpenRgbProcessManager(exe, null, null, null, new OpenRgbProcessManager.StartStrategy(() => { }, () => _beforePrepare(), () =>
        {
            Interlocked.Increment(ref _spawns);
            _spawning.Set();
            _spawnMayFinish.Wait(TimeSpan.FromSeconds(10));
            return _spawn();
        }), _bus)
        { ConfigDirOverride = dir };
        _bridge = new RgbBridge(_proc, _controller, new LightingEngine(), new TestableConfigStore(Path.Combine(_root, "settings.json")), new StubUsbEnumerator(), ramBus: _bus)
        { RefreshInterval = TimeSpan.FromMilliseconds(50) };
    }

    public void Dispose()
    {
        _spawnMayFinish.Set();
        _bridge.Dispose();
        _bridge.AwaitShutdown();
        try { _child?.Kill(); } catch { }
        _child?.Dispose();
        _stuck = false;
        _proc.PrepareConfig(Path.Combine(_root, "openrgb-config"));
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private void Recover()
    {
        _stuck = false;
        _bus.ReportRecovered();
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> cond, double seconds)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (!cond() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
        return cond();
    }

    /// <summary>Waits until a poll that began after this call has ended.</summary>
    private async Task PollAsync()
    {
        var target = _bridge.PollsDone + 2;
        Assert.True(await WaitUntilAsync(() => _bridge.PollsDone >= target, 10), "the bridge stopped polling");
    }

    private async Task StartAsync()
    {
        _bridge.Activate();
        Assert.True(await WaitUntilAsync(() => _controller.IsConnected, 10));
        _controller.Detecting(false);
    }

    private async Task AssertOneRescanWithRamDetectorsOnAsync()
    {
        Assert.True(await WaitUntilAsync(() => _controller.Rescans == 1, 10), "no rescan after the recovery");
        var pushed = JsonNode.Parse(Assert.Single(_controller.Detectors))!["detectors"]!;
        Assert.All(OpenRgbProcessManager.SmbusDramDetectors, name => Assert.NotEqual("false", pushed[name]?.ToJsonString()));
        _controller.Detecting(true);
        _controller.Detecting(false);
        await PollAsync();
        Assert.Equal(1, _controller.Rescans);
        Assert.False(_proc.RamScanOwed);
    }

    [Fact]
    public async Task A_recovery_rescans_once()
    {
        await StartAsync();
        Recover();
        await AssertOneRescanWithRamDetectorsOnAsync();
    }

    [Fact]
    public async Task A_recovery_during_the_pending_start_is_not_lost()
    {
        _spawnMayFinish.Reset();
        _bridge.Activate();
        Assert.True(await WaitUntilAsync(() => _spawning.IsSet, 10));

        Recover();
        Assert.False(_controller.IsConnected);
        _spawnMayFinish.Set();
        Assert.True(await WaitUntilAsync(() => _controller.IsConnected, 10));
        _controller.Detecting(false);

        await AssertOneRescanWithRamDetectorsOnAsync();
    }

    [Fact]
    public async Task A_recovery_during_a_running_detection_waits_for_it()
    {
        await StartAsync();
        _controller.Detecting(true);

        Recover();
        await PollAsync();
        Assert.Equal(0, _controller.Rescans);
        _controller.Detecting(false);

        await AssertOneRescanWithRamDetectorsOnAsync();
    }

    [Fact]
    public async Task A_recovery_before_the_daemon_got_its_config_needs_no_rescan()
    {
        _beforePrepare = Recover;
        await StartAsync();

        await PollAsync();

        Assert.Equal(0, _controller.Rescans);
        Assert.False(_proc.RamScanOwed);
    }

    [Fact]
    public async Task A_bus_that_stays_stuck_never_rescans()
    {
        await StartAsync();
        await PollAsync();
        Assert.Equal(0, _controller.Rescans);
        Assert.Empty(_controller.Detectors);
    }

    [Fact]
    public async Task A_bus_that_was_never_stuck_never_rescans_or_rechecks()
    {
        _stuck = false;
        await StartAsync();
        for (var i = 0; i < 5; i++)
        {
            await PollAsync();
        }
        _controller.Detecting(true);
        _controller.Detecting(false);
        await PollAsync();
        // A RAM group rebuild on a healthy bus is no recovery either.
        _bus.ReportIfDropped(_bus.Capture());
        await PollAsync();

        Assert.Equal(0, _controller.Rescans);
        Assert.Empty(_controller.Detectors);
        Assert.Equal(0, _bus.Recoveries);
        Assert.Equal(1, Volatile.Read(ref _spawns));
        Assert.Equal(0, _bridge.BounceCount);
        Assert.False(_proc.RamScanOwed);
        Assert.False(Directory.Exists(OpenRgbStuckRunConfig.DirFor(Path.Combine(_root, "openrgb-config"))));

        // The user's own rescan is the only one, and asks the bus nothing.
        _bridge.ForceRescan();
        _bridge.RecoverAfterConflictExit();
        _bridge.OnSystemResume();
        Assert.Equal(0, _rechecks);
    }

    private Process SpawnChild() => _child = Process.Start(OperatingSystem.IsWindows()
        ? new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1 >nul") { UseShellExecute = false, CreateNoWindow = true }
        : new ProcessStartInfo("/bin/sleep", "60") { UseShellExecute = false, CreateNoWindow = true })!;

    [Fact]
    public async Task A_relaunch_that_fails_while_detectors_are_sent_is_tried_again()
    {
        await StartAsync();
        // Another relaunch gets in between and brings up no daemon.
        _controller.BeforeSend = () =>
        {
            _controller.BeforeSend = () => { };
            _proc.Start();
        };

        Recover();

        Assert.True(await WaitUntilAsync(() => _controller.Refused == 1, 10));
        Assert.True(await WaitUntilAsync(() => Volatile.Read(ref _spawns) == 3, 10), "nothing restarted the daemon after the failed launch");
    }

    [Fact]
    public async Task Detectors_for_a_daemon_that_was_relaunched_are_not_sent_to_the_new_one()
    {
        await StartAsync();
        _spawn = SpawnChild;
        _controller.BeforeSend = () => _proc.Start();

        Recover();
        Assert.True(await WaitUntilAsync(() => _controller.Refused == 1, 10));
        await PollAsync();

        Assert.Empty(_controller.Detectors);
        Assert.Equal(0, _controller.Rescans);
        Assert.Equal(2, _spawns);
        Assert.Equal(0, _bridge.BounceCount);
        Assert.False(_proc.RamScanOwed);
    }

    [Fact]
    public async Task User_rescan_conflict_exit_and_resume_recheck_the_bus()
    {
        await StartAsync();
        _bridge.ForceRescan();
        Assert.Equal(1, _rechecks);
        _bridge.RecoverAfterConflictExit();
        Assert.Equal(2, _rechecks);
        _bridge.OnSystemResume();
        Assert.Equal(3, _rechecks);

        _stuck = false;
        _bridge.ForceRescan();
        Assert.Equal(3, _rechecks);
    }

    private sealed class FakeController : IRgbController
    {
        private volatile bool _connected;
        private int _rescans;
        private readonly List<string> _detectors = new();

        public bool IsConnected => _connected;
        public int Rescans => Volatile.Read(ref _rescans);
        public IReadOnlyList<string> Detectors { get { lock (_detectors) { return _detectors.ToArray(); } } }
        public event Action? DeviceListChanged { add { } remove { } }
        public event Action<bool>? DetectionStateChanged;
        public event Action? DetectionProgress { add { } remove { } }
        public event Action<int, uint, uint>? WriteRejected { add { } remove { } }

        public Action BeforeSend { get; set; } = () => { };
        private int _refused;
        public int Refused => Volatile.Read(ref _refused);

        public Task<bool> SetSettingsAsync(string key, string valueJson, Func<bool> stillValid, CancellationToken ct = default)
        {
            BeforeSend();
            if (stillValid())
            {
                return SetSettingsAsync(key, valueJson, ct);
            }
            Interlocked.Increment(ref _refused);
            return Task.FromResult(false);
        }

        public void Detecting(bool running) => DetectionStateChanged?.Invoke(running);

        public Task<bool> TryConnectAsync(CancellationToken ct = default)
        {
            _connected = true;
            return Task.FromResult(true);
        }

        public Task DisconnectAsync()
        {
            _connected = false;
            return Task.CompletedTask;
        }

        public Task<bool> RescanAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _rescans);
            return Task.FromResult(true);
        }

        public Task<bool> SetSettingsAsync(string key, string valueJson, CancellationToken ct = default)
        {
            Assert.Equal("Detectors", key);
            lock (_detectors) { _detectors.Add(valueJson); }
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<int>> GetControllerAddressesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<int>>(Array.Empty<int>());
        public Task<IReadOnlyList<RgbDevice>> GetDevicesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RgbDevice>>(Array.Empty<RgbDevice>());
        public Task SetDirectModeAsync(RgbDevice device, CancellationToken ct = default) => Task.CompletedTask;
        public Task PushFrameAsync(int address, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOffAsync(int address, int ledCount, CancellationToken ct = default) => Task.CompletedTask;
        public Task PushZoneFrameAsync(int address, int zoneIndex, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResizeZoneAsync(int address, int zoneIndex, int newSize, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
