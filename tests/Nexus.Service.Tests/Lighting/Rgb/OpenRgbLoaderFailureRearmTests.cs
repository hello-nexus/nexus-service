using Nexus.Service.Devices.Detection;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Rgb;

namespace Nexus.Service.Tests.Lighting.Rgb;

/// <summary>
/// The supervisor's loader-failure give-up: engaged only where asked (ARM64 OS in production),
/// refuses to start once given up, and is re-armed by every deliberate restart path.
/// </summary>
public class OpenRgbLoaderFailureRearmTests : IDisposable
{
    private static readonly int InvalidImageFormat = unchecked((int)0xC000007B);
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(1);

    private sealed class ConnectedEmptyController : IRgbController
    {
        public readonly SemaphoreSlim GetDevicesCalled = new(0);

        public bool IsConnected => true;
        public event Action? DeviceListChanged { add { } remove { } }
        public event Action<bool>? DetectionStateChanged { add { } remove { } }
        public event Action? DetectionProgress { add { } remove { } }
        public event Action<int, uint, uint>? WriteRejected { add { } remove { } }
        public Task<IReadOnlyList<int>> GetControllerAddressesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<int>>(Array.Empty<int>());
        public Task<bool> RescanAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> SetSettingsAsync(string key, string valueJson, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> TryConnectAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task DisconnectAsync() => Task.CompletedTask;

        public Task<IReadOnlyList<RgbDevice>> GetDevicesAsync(CancellationToken ct = default)
        {
            GetDevicesCalled.Release();
            return Task.FromResult<IReadOnlyList<RgbDevice>>(Array.Empty<RgbDevice>());
        }

        public Task SetDirectModeAsync(RgbDevice device, CancellationToken ct = default) => Task.CompletedTask;
        public Task PushFrameAsync(int address, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOffAsync(int address, int ledCount, CancellationToken ct = default) => Task.CompletedTask;
        public Task PushZoneFrameAsync(int address, int zoneIndex, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResizeZoneAsync(int address, int zoneIndex, int newSize, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private readonly string _dir;

    public OpenRgbLoaderFailureRearmTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "nexus-test-loaderfail-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private OpenRgbProcessManager Manager(bool giveUp)
    {
        var exe = Path.Combine(_dir, "OpenRGB-headless-stub");
        File.WriteAllText(exe, "x");
        return new OpenRgbProcessManager(exe, giveUpOnLoaderFailures: giveUp);
    }

    private static void FailRepeatedly(OpenRgbProcessManager m)
    {
        for (var i = 0; i < OpenRgbLoaderFailureTracker.MaxConsecutive; i++)
        {
            m.ShouldStopRespawning(InvalidImageFormat, Short);
        }
    }

    [Fact]
    public void Stops_respawning_after_consecutive_loader_failures_when_engaged()
    {
        using var m = Manager(giveUp: true);
        Assert.False(m.ShouldStopRespawning(InvalidImageFormat, Short));
        Assert.False(m.ShouldStopRespawning(InvalidImageFormat, Short));
        Assert.True(m.ShouldStopRespawning(InvalidImageFormat, Short));
        Assert.True(m.LoaderGaveUp);
    }

    [Fact]
    public void Never_gives_up_when_not_engaged()
    {
        using var m = Manager(giveUp: false);
        for (var i = 0; i < 10; i++)
        {
            Assert.False(m.ShouldStopRespawning(InvalidImageFormat, Short));
        }
        Assert.False(m.LoaderGaveUp);
    }

    [Fact]
    public void An_uptime_past_the_stable_window_resets_the_count()
    {
        using var m = Manager(giveUp: true);
        m.ShouldStopRespawning(InvalidImageFormat, Short);
        m.ShouldStopRespawning(InvalidImageFormat, Short);
        Assert.False(m.ShouldStopRespawning(InvalidImageFormat, TimeSpan.FromMinutes(5)));
        Assert.False(m.ShouldStopRespawning(InvalidImageFormat, Short));
        Assert.False(m.LoaderGaveUp);
    }

    [Fact]
    public void Start_refuses_after_give_up_and_resumes_after_reset()
    {
        using var m = Manager(giveUp: true);
        FailRepeatedly(m);

        m.Start();
        Assert.False(m.IsRunning);
        Assert.True(m.LoaderGaveUp);

        m.ResetLoaderFailures();
        Assert.False(m.LoaderGaveUp);
    }

    private (RgbBridge Bridge, OpenRgbProcessManager Proc) Bridge(bool giveUp)
    {
        var proc = Manager(giveUp);
        var bridge = new RgbBridge(proc, new ConnectedEmptyController(), new LightingEngine(),
            new TestableConfigStore(Path.Combine(_dir, "settings.json")), new StubUsbEnumerator());
        return (bridge, proc);
    }

    private static async Task<bool> WaitAsync(Func<bool> cond)
    {
        var end = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < end)
        {
            if (cond())
            {
                return true;
            }
            await Task.Delay(20);
        }
        return cond();
    }

    [Fact]
    public async Task Activate_re_arms_a_given_up_manager()
    {
        var (bridge, proc) = Bridge(giveUp: true);
        try
        {
            FailRepeatedly(proc);
            bridge.Activate();
            Assert.True(await WaitAsync(() => !proc.LoaderGaveUp));
        }
        finally
        {
            bridge.Dispose();
            bridge.AwaitShutdown();
            proc.Dispose();
        }
    }

    [Fact]
    public async Task Bounce_re_arms_a_given_up_manager()
    {
        var (bridge, proc) = Bridge(giveUp: true);
        try
        {
            bridge.Activate();
            // Activate's deferred spawn resets the count; let it run first so it cannot undo the failures below.
            await bridge.PendingStart;
            FailRepeatedly(proc);
            Assert.True(proc.LoaderGaveUp);

            bridge.BounceForManualDevices();
            Assert.True(await WaitAsync(() => !proc.LoaderGaveUp));
        }
        finally
        {
            bridge.Dispose();
            bridge.AwaitShutdown();
            proc.Dispose();
        }
    }
}
