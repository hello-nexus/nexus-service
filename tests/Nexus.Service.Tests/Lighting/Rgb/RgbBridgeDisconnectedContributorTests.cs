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
    private sealed class NeverConnectedController : IRgbController
    {
        public bool IsConnected => false;
        public event Action? DeviceListChanged { add { } remove { } }
        public event Action<bool>? DetectionStateChanged { add { } remove { } }
        public event Action? DetectionProgress { add { } remove { } }
        public event Action<int, uint, uint>? WriteRejected { add { } remove { } }
        public Task<IReadOnlyList<int>> GetControllerAddressesAsync(CancellationToken ct = default) => throw new InvalidOperationException("not connected");
        public Task<bool> RescanAsync(CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> SetSettingsAsync(string key, string valueJson, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> TryConnectAsync(CancellationToken ct = default) => Task.FromResult(false);
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task<IReadOnlyList<RgbDevice>> GetDevicesAsync(CancellationToken ct = default) => throw new InvalidOperationException("not connected");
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
    private readonly LightingEngine _engine = new();
    private readonly FakeContributor _contributor = new();
    private readonly RgbBridge _bridge;

    public RgbBridgeDisconnectedContributorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nexus-test-disc-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _bridge = new RgbBridge(
            new OpenRgbProcessManager(Path.Combine(_tempDir, "missing-openrgb")),
            new NeverConnectedController(),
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
        await Task.Delay(200);

        Assert.Empty(_engine.Devices);
    }
}
