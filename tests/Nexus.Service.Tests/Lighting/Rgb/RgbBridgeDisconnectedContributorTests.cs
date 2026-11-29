using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Rgb;

namespace Nexus.Service.Tests.Lighting.Rgb;

/// <summary>
/// First-party contributor frames must reach the engine even when the OpenRGB
/// daemon never connects (blocked by antivirus, or unable to start on the
/// platform). Without them the first-party frame writers see an empty device
/// list and never paint a Nexus color.
/// </summary>
public class RgbBridgeDisconnectedContributorTests : IDisposable
{
    private sealed class ToggleController : IRgbController
    {
        private volatile bool _connected;
        public bool IsConnected => _connected;
        public void SetConnected(bool connected) => _connected = connected;
        public List<RgbDevice> Devices { get; } = new();
        // Non-null parks GetDevicesAsync like a silent daemon socket until released.
        public TaskCompletionSource? Park { get; set; }
        public int Fetches;
        public event Action? DeviceListChanged { add { } remove { } }
        public event Action<bool>? DetectionStateChanged { add { } remove { } }
        public event Action? DetectionProgress { add { } remove { } }
        public event Action<int, uint, uint>? WriteRejected { add { } remove { } }
        public Task<IReadOnlyList<int>> GetControllerAddressesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<int>>(Devices.Select(d => d.Address).ToList());
        public Task<bool> RescanAsync(CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> SetSettingsAsync(string key, string valueJson, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> TryConnectAsync(CancellationToken ct = default) => Task.FromResult(false);
        public Task DisconnectAsync() => Task.CompletedTask;
        public async Task<IReadOnlyList<RgbDevice>> GetDevicesAsync(CancellationToken ct = default)
        {
            if (!_connected)
            {
                throw new InvalidOperationException("not connected");
            }
            Interlocked.Increment(ref Fetches);
            if (Park is { } park)
            {
                await park.Task.ConfigureAwait(false);
            }
            return Devices.ToList();
        }
        public Task SetDirectModeAsync(RgbDevice device, CancellationToken ct = default) => Task.CompletedTask;
        public Task PushFrameAsync(int address, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOffAsync(int address, int ledCount, CancellationToken ct = default) => Task.CompletedTask;
        public Task PushZoneFrameAsync(int address, int zoneIndex, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResizeZoneAsync(int address, int zoneIndex, int newSize, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeContributor : ILightingFrameContributor
    {
        public string[] Ids { get; set; } = { "fake-keeb-keys" };
        public event Action? DevicesChanged;
        public void Raise() => DevicesChanged?.Invoke();

        public IReadOnlyList<DeviceFrame> BuildFrames(int startingIndex)
        {
            var list = new List<DeviceFrame>();
            for (var i = 0; i < Ids.Length; i++)
            {
                list.Add(new DeviceFrame(startingIndex + i, Ids[i], 8));
            }
            return list;
        }
    }

    private readonly string _tempDir;
    private readonly ToggleController _controller = new();
    private readonly LightingEngine _engine = new();
    private readonly FakeContributor _contributor = new();
    private readonly RgbBridge _bridge;

    public RgbBridgeDisconnectedContributorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nexus-test-disc-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _bridge = new RgbBridge(
            new OpenRgbProcessManager(Path.Combine(_tempDir, "missing-openrgb")),
            _controller,
            _engine,
            new TestableConfigStore(Path.Combine(_tempDir, "settings.json")),
            new StubUsbEnumerator(),
            frameContributors: new ILightingFrameContributor[] { _contributor });
    }

    public void Dispose()
    {
        _bridge.Dispose();
        _bridge.AwaitShutdown();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private async Task<bool> WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }
            await Task.Delay(10);
        }
        return condition();
    }

    [Fact]
    public async Task Contributor_frames_reach_the_engine_while_the_daemon_never_connects()
    {
        _bridge.Activate();

        Assert.True(await WaitForAsync(() => _engine.Devices.Length == 1));
        Assert.Equal("fake-keeb-keys", _engine.Devices[0].Id);
        Assert.False(_bridge.IsConnected);
    }

    [Fact]
    public async Task Contributor_change_republishes_while_disconnected()
    {
        _bridge.Activate();
        Assert.True(await WaitForAsync(() => _engine.Devices.Length == 1));

        _contributor.Ids = new[] { "fake-keeb-keys", "fake-keeb-underglow" };
        _contributor.Raise();

        Assert.True(await WaitForAsync(() => _engine.Devices.Length == 2));
        Assert.Equal(new[] { "fake-keeb-keys", "fake-keeb-underglow" }, _engine.Devices.Select(d => d.Id).ToArray());
    }

    [Fact]
    public async Task Inactive_bridge_publishes_nothing()
    {
        _contributor.Raise();

        Assert.Empty(_engine.Devices);
    }

    private static RgbDevice Strip() => new() { Index = 0, Address = 0, Name = "Generic ARGB Strip", LedCount = 8, Location = "COM5" };

    private static bool HasOpenRgbFrame(LightingEngine engine) =>
        engine.Devices.Any(f => f.Id.StartsWith("openrgb-l-COM5", StringComparison.Ordinal));

    [Fact]
    public async Task OpenRgb_frames_survive_a_disconnect_and_reconnect_replaces_them()
    {
        _controller.Devices.Add(Strip());
        _controller.SetConnected(true);
        _bridge.Activate();
        Assert.True(await WaitForAsync(() => HasOpenRgbFrame(_engine) && _engine.Devices.Any(f => f.Id == "fake-keeb-keys")));

        _controller.SetConnected(false);
        _contributor.Ids = new[] { "fake-keeb-keys", "fake-keeb-underglow" };
        _contributor.Raise();

        Assert.True(await WaitForAsync(() => _engine.Devices.Any(f => f.Id == "fake-keeb-underglow")));
        var frames = _engine.Devices;
        var openRgbCount = frames.Count(f => f.Id.StartsWith("openrgb-", StringComparison.Ordinal));
        Assert.True(openRgbCount > 0);
        for (var i = 0; i < frames.Length; i++)
        {
            Assert.Equal(i, frames[i].Index);
        }
        Assert.All(frames.Take(openRgbCount), f => Assert.StartsWith("openrgb-", f.Id, StringComparison.Ordinal));
        Assert.Equal("fake-keeb-keys", frames[openRgbCount].Id);

        // Past the detection quiet window, which holds a shown list steady.
        _bridge.NowTicks = () => DateTime.UtcNow.AddMinutes(10).Ticks;
        _controller.Devices.Clear();
        _controller.SetConnected(true);
        _contributor.Raise();

        Assert.True(await WaitForAsync(() => !HasOpenRgbFrame(_engine) && _engine.Devices.Length == 2));
    }

    [Fact]
    public async Task Reactivating_without_a_daemon_does_not_resurrect_the_previous_openrgb_cards()
    {
        _controller.Devices.Add(Strip());
        _controller.SetConnected(true);
        _bridge.Activate();
        Assert.True(await WaitForAsync(() => HasOpenRgbFrame(_engine)));

        _bridge.Deactivate();
        _bridge.AwaitShutdown();
        _controller.SetConnected(false);
        _bridge.Activate();

        Assert.True(await WaitForAsync(() => _engine.Devices.Length == 1 && !HasOpenRgbFrame(_engine)));
        Assert.Equal("fake-keeb-keys", _engine.Devices[0].Id);
    }

    [Fact]
    public async Task Shutdown_does_not_wait_on_a_refresh_parked_on_a_silent_daemon()
    {
        _controller.Devices.Add(Strip());
        _controller.Park = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _controller.SetConnected(true);
        try
        {
            _bridge.Activate();
            Assert.True(await WaitForAsync(() => Volatile.Read(ref _controller.Fetches) > 0));

            _bridge.Deactivate();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _bridge.AwaitShutdown(TimeSpan.FromSeconds(10));

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"shutdown took {sw.Elapsed}");
        }
        finally
        {
            _controller.Park.SetResult();
        }
    }
}
