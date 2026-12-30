using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Panel.Streams;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.BulkPanels;

/// <summary>Worker, hub, discovery and coordinator together on the MAX E87, which shares its driver with the LMK100.</summary>
public sealed class BulkPanelListingTests : IDisposable
{
    private readonly string _configPath = Path.Combine(
        Path.GetTempPath(), "nexus-listing-" + Guid.NewGuid().ToString("N") + ".json");
    private readonly string _storePath = Path.Combine(
        Path.GetTempPath(), "nexus-listingst-" + Guid.NewGuid().ToString("N") + ".json");
    private readonly JsonConfigStore _config;

    public BulkPanelListingTests() => _config = new JsonConfigStore(_configPath);

    public void Dispose()
    {
        _config.Dispose();
        try { File.Delete(_configPath); } catch { }
        try { File.Delete(_storePath); } catch { }
    }

    [Theory]
    [InlineData(40)]
    [InlineData(null)]
    public async Task A_max_e87_stays_listed_through_its_own_reopen_and_is_unlisted_only_while_unplugged(int? stored)
    {
        var model = ZMatricesModel.MaxE87;
        var driver = new ZMatricesPanelDriver(model);
        using var hub = new BulkPanelHub(driver);
        var gate = new DeviceControlGate(_config);
        gate.SetEnabled(driver.HandlerId, true);
        var registry = new PanelDeviceRegistry(_config);
        var coordinator = new StreamedPanelCoordinator(
            new[] { new BulkPanelDiscovery(hub) }, new StreamedPanelStore(_storePath), registry, gate, notifyOverlay: null);
        var usb = new OneDeviceUsb(model.VendorId, model.ProductId);
        var pipes = new PipeFactory();
        var worker = new BulkPanelConnectionWorker(
            new NoHid(), pipes, hub, gate, new HardwarePresence(usb), connectPollMs: 50, presencePollMs: 50);
        var listedAtFlips = new ConcurrentQueue<bool>();

        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await Eventually(() => hub.IsConnected));
            coordinator.TickOnce();
            var panelId = Assert.Single(coordinator.LivePanelDeviceIds());
            if (stored is { } level)
            {
                registry.Patch(panelId, new PanelDevicePatch { LcdBrightness = level });
            }
            hub.ConnectionChanged += () => listedAtFlips.Enqueue(coordinator.LivePanelDeviceIds().Contains(panelId));

            Assert.True(pipes.Opened.TryPeek(out var first));
            first!.Gone = true;
            // The flips of the detach and of the attach, each raised after the hub releases its lock.
            Assert.True(await Eventually(() => pipes.Opened.Count == 2 && listedAtFlips.Count >= 2));
            // A new handshake on the open pipe, which the driver asks for itself, must not unlist either.
            Assert.True(hub.Renegotiate());
            coordinator.TickOnce();

            Assert.DoesNotContain(false, listedAtFlips);
            Assert.Equal(panelId, Assert.Single(coordinator.LivePanelDeviceIds()));

            usb.Present = false;
            Assert.True(await Eventually(() => hub.IsRemoved && !hub.IsConnected));
            coordinator.TickOnce();
            Assert.Empty(coordinator.LivePanelDeviceIds());

            // Handlers run in subscription order, so the coordinator has sent the backlight by the time this one runs.
            var relit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            hub.ConnectionChanged += () =>
            {
                if (hub.IsConnected)
                {
                    relit.TrySetResult();
                }
            };
            usb.Present = true;
            await relit.Task.WaitAsync(TimeSpan.FromSeconds(4));
            coordinator.TickOnce();
            Assert.Equal(panelId, Assert.Single(coordinator.LivePanelDeviceIds()));

            var returned = pipes.Opened.Last();
            var expected = stored is { } kept ? new[] { kept } : Array.Empty<int>();
            Assert.Equal(expected, returned.Levels);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            await coordinator.StopAsync(CancellationToken.None);
            coordinator.Dispose();
        }
    }

    // Both displays are wide, a single-instance surface, so the two hold one record between them.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_record_two_wide_panels_share_stays_listed_until_both_are_unplugged(bool lmk100First)
    {
        using var lmk100 = new BulkPanelHub(new ZMatricesPanelDriver(ZMatricesModel.Lmk100));
        using var maxE87 = new BulkPanelHub(new ZMatricesPanelDriver(ZMatricesModel.MaxE87));
        Assert.True(lmk100.Attach(new Pipe(), null));
        Assert.True(maxE87.Attach(new Pipe(), null));
        var gate = new DeviceControlGate(_config);
        gate.SetEnabled(lmk100.Driver.HandlerId, true);
        gate.SetEnabled(maxE87.Driver.HandlerId, true);
        var coordinator = new StreamedPanelCoordinator(
            new[] { new BulkPanelDiscovery(lmk100), new BulkPanelDiscovery(maxE87) },
            new StreamedPanelStore(_storePath), new PanelDeviceRegistry(_config), gate, notifyOverlay: null);
        try
        {
            coordinator.TickOnce();
            var panelId = Assert.Single(coordinator.LivePanelDeviceIds());
            var (first, second) = lmk100First ? (lmk100, maxE87) : (maxE87, lmk100);

            first.SetRemoved(true);
            first.Detach();
            Assert.Equal(panelId, Assert.Single(coordinator.LivePanelDeviceIds()));

            second.SetRemoved(true);
            second.Detach();
            Assert.Empty(coordinator.LivePanelDeviceIds());
        }
        finally
        {
            await coordinator.StopAsync(CancellationToken.None);
            coordinator.Dispose();
        }
    }

    private static async Task<bool> Eventually(Func<bool> condition, int timeoutMs = 4000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition())
            {
                return true;
            }
            await Task.Delay(20);
        }
        return condition();
    }

    private sealed class OneDeviceUsb : IUsbEnumerator
    {
        private readonly int _vendorId;
        private readonly int _productId;
        public volatile bool Present = true;

        public OneDeviceUsb(int vendorId, int productId) => (_vendorId, _productId) = (vendorId, productId);

        public List<UsbDeviceEntry> Enumerate() =>
            Present ? new List<UsbDeviceEntry> { new() { VendorId = _vendorId, ProductId = _productId } } : new();
    }

    private sealed class PipeFactory : IBulkUsbPipeFactory
    {
        public readonly ConcurrentQueue<Pipe> Opened = new();

        public IBulkUsbPipe? Open(int vendorId, int productId, byte writePipeId, byte readPipeId)
        {
            var pipe = new Pipe();
            Opened.Enqueue(pipe);
            return pipe;
        }
    }

    private sealed class Pipe : IBulkUsbPipe
    {
        public volatile bool Gone;
        /// <summary>Backlight percents written to this pipe.</summary>
        public ConcurrentQueue<int> Levels { get; } = new();

        public bool IsGone => Gone;
        public bool Write(ReadOnlySpan<byte> data) => true;

        public bool Write(byte pipeId, ReadOnlySpan<byte> data)
        {
            if (data.Length > 4 && data[2] == 0x04)
            {
                Levels.Enqueue(data[4]);
            }
            return true;
        }

        public int Read(Span<byte> buffer, int timeoutMs)
        {
            Thread.Sleep(Math.Min(timeoutMs, 5));
            return 0;
        }

        public void Dispose() { }
    }

    private sealed class NoHid : IHidEnumerator
    {
        public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId) => Array.Empty<HidDeviceInfo>();
        public IReadOnlyList<HidDeviceInfo> FindAll() => Array.Empty<HidDeviceInfo>();
        public IHidDevice? Open(string path, bool forInput = false) => null;
    }
}
