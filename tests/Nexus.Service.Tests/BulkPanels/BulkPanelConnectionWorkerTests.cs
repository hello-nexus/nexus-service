using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Peripherals.Hid;
using Xunit;

namespace Nexus.Service.Tests.BulkPanels;

public class BulkPanelConnectionWorkerTests
{
    [Fact]
    public async Task An_unplugged_panel_is_let_go_and_taken_back_when_it_returns()
    {
        var usb = new SwitchableUsb { Present = true };
        var driver = new FakeDriver();
        var hub = new BulkPanelHub(driver);
        var store = new InMemoryConfigStore();
        store.Update(s => s.Devices.NexusControlEnabled.Add(driver.HandlerId));
        var worker = new BulkPanelConnectionWorker(
            new NoHid(), new PipeFactory(), hub, new DeviceControlGate(store), new HardwarePresence(usb),
            connectPollMs: 100, presencePollMs: 50);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await Eventually(() => hub.IsConnected));

            usb.Present = false;
            Assert.True(await Eventually(() => !hub.IsConnected));
            Assert.Equal(1, driver.Disconnects);

            usb.Present = true;
            Assert.True(await Eventually(() => hub.IsConnected));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_pipe_whose_device_is_gone_is_reopened_while_presence_never_misses()
    {
        var usb = new SwitchableUsb { Present = true };
        var driver = new FakeDriver();
        var hub = new BulkPanelHub(driver);
        var store = new InMemoryConfigStore();
        store.Update(s => s.Devices.NexusControlEnabled.Add(driver.HandlerId));
        var pipes = new PipeFactory();
        var worker = new BulkPanelConnectionWorker(
            new NoHid(), pipes, hub, new DeviceControlGate(store), new HardwarePresence(usb),
            connectPollMs: 100, presencePollMs: 50);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await Eventually(() => hub.IsConnected));
            Assert.Single(pipes.Opened);

            Assert.True(pipes.Opened.TryPeek(out var first));
            first!.Gone = true;
            Assert.True(await Eventually(() => pipes.Opened.Count == 2 && hub.IsConnected));
            Assert.Equal(1, driver.Disconnects);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_reopen_of_a_present_panel_never_reports_it_removed_and_an_unplug_does()
    {
        var usb = new SwitchableUsb { Present = true };
        var driver = new FakeDriver();
        var hub = new BulkPanelHub(driver);
        var removed = new ConcurrentQueue<bool>();
        hub.ConnectionChanged += () => removed.Enqueue(hub.IsRemoved);
        var store = new InMemoryConfigStore();
        store.Update(s => s.Devices.NexusControlEnabled.Add(driver.HandlerId));
        var pipes = new PipeFactory();
        var worker = new BulkPanelConnectionWorker(
            new NoHid(), pipes, hub, new DeviceControlGate(store), new HardwarePresence(usb),
            connectPollMs: 100, presencePollMs: 50);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await Eventually(() => hub.IsConnected));
            Assert.True(pipes.Opened.TryPeek(out var first));
            first!.Gone = true;
            Assert.True(await Eventually(() => pipes.Opened.Count == 2 && hub.IsConnected));
            Assert.DoesNotContain(true, removed);

            usb.Present = false;
            Assert.True(await Eventually(() => hub.IsRemoved && !hub.IsConnected));

            usb.Present = true;
            Assert.True(await Eventually(() => hub.IsConnected && !hub.IsRemoved));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_panel_the_service_reboots_is_not_reported_removed_while_it_is_off_the_bus()
    {
        var usb = new SwitchableUsb { Present = true };
        var driver = new FakeDriver();
        // The reboot takes the panel off the bus as its session ends.
        driver.Disconnected = () => usb.Present = false;
        var hub = new BulkPanelHub(driver);
        var store = new InMemoryConfigStore();
        store.Update(s => s.Devices.NexusControlEnabled.Add(driver.HandlerId));
        var worker = new BulkPanelConnectionWorker(
            new NoHid(), new PipeFactory(), hub, new DeviceControlGate(store), new HardwarePresence(usb),
            connectPollMs: 50, presencePollMs: 50, rebootMissLimit: 1000);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await Eventually(() => hub.IsConnected));
            driver.Reboot = true;
            Assert.True(await Eventually(() => !hub.IsConnected));
            driver.Reboot = false;
            var polls = usb.Polls;
            Assert.True(await Eventually(() => usb.Polls >= polls + 4));
            Assert.False(hub.IsRemoved);

            driver.Disconnected = null;
            usb.Present = true;
            Assert.True(await Eventually(() => hub.IsConnected));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_rebooted_panel_that_never_returns_is_reported_removed()
    {
        var usb = new SwitchableUsb { Present = true };
        var driver = new FakeDriver();
        driver.Disconnected = () => usb.Present = false;
        var hub = new BulkPanelHub(driver);
        var store = new InMemoryConfigStore();
        store.Update(s => s.Devices.NexusControlEnabled.Add(driver.HandlerId));
        var worker = new BulkPanelConnectionWorker(
            new NoHid(), new PipeFactory(), hub, new DeviceControlGate(store), new HardwarePresence(usb),
            connectPollMs: 50, presencePollMs: 50, rebootMissLimit: 3);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await Eventually(() => hub.IsConnected));
            driver.Reboot = true;
            Assert.True(await Eventually(() => hub.IsRemoved));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_denied_open_sets_the_hub_flag_and_a_later_successful_open_clears_it()
    {
        var usb = new SwitchableUsb { Present = true };
        var driver = new FakeDriver();
        var hub = new BulkPanelHub(driver);
        var store = new InMemoryConfigStore();
        store.Update(s => s.Devices.NexusControlEnabled.Add(driver.HandlerId));
        var pipes = new DenyingPipeFactory { Deny = true };
        var worker = new BulkPanelConnectionWorker(
            new NoHid(), pipes, hub, new DeviceControlGate(store), new HardwarePresence(usb),
            connectPollMs: 50, presencePollMs: 50);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await Eventually(() => hub.OpenAccessDenied));
            Assert.True(hub.OpenFailed);
            Assert.False(hub.IsConnected);

            pipes.Deny = false;
            Assert.True(await Eventually(() => hub.IsConnected));
            Assert.False(hub.OpenAccessDenied);
            Assert.False(hub.OpenFailed);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_denied_panel_that_is_unplugged_clears_the_flag()
    {
        var usb = new SwitchableUsb { Present = true };
        var driver = new FakeDriver();
        var hub = new BulkPanelHub(driver);
        var store = new InMemoryConfigStore();
        store.Update(s => s.Devices.NexusControlEnabled.Add(driver.HandlerId));
        var worker = new BulkPanelConnectionWorker(
            new NoHid(), new DenyingPipeFactory { Deny = true }, hub, new DeviceControlGate(store), new HardwarePresence(usb),
            connectPollMs: 50, presencePollMs: 50);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await Eventually(() => hub.OpenAccessDenied));

            usb.Present = false;
            Assert.True(await Eventually(() => !hub.OpenAccessDenied));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_denied_open_records_the_holder_and_unplugging_or_a_later_open_clears_it()
    {
        var usb = new SwitchableUsb { Present = true };
        var driver = new FakeDriver();
        var hub = new BulkPanelHub(driver);
        var store = new InMemoryConfigStore();
        store.Update(s => s.Devices.NexusControlEnabled.Add(driver.HandlerId));
        var pipes = new DenyingPipeFactory { Deny = true };
        var worker = new BulkPanelConnectionWorker(
            new NoHid(), pipes, hub, new DeviceControlGate(store), new HardwarePresence(usb),
            connectPollMs: 50, presencePollMs: 50, holderLookup: _ => "lian-li-l-connect");

        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await Eventually(() => hub.OpenAccessHolder == "lian-li-l-connect"));

            usb.Present = false;
            Assert.True(await Eventually(() => hub.OpenAccessHolder is null));

            usb.Present = true;
            Assert.True(await Eventually(() => hub.OpenAccessHolder == "lian-li-l-connect"));

            pipes.Deny = false;
            Assert.True(await Eventually(() => hub.IsConnected));
            Assert.Null(hub.OpenAccessHolder);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(2, true)]    // ERROR_FILE_NOT_FOUND
    [InlineData(6, true)]    // ERROR_INVALID_HANDLE
    [InlineData(433, true)]  // ERROR_NO_SUCH_DEVICE
    [InlineData(1167, true)] // ERROR_DEVICE_NOT_CONNECTED
    [InlineData(0, false)]
    [InlineData(121, false)] // ERROR_SEM_TIMEOUT
    [InlineData(995, false)] // ERROR_OPERATION_ABORTED
    [InlineData(31, false)]  // ERROR_GEN_FAILURE
    [InlineData(22, false)]  // ERROR_BAD_COMMAND
    public void BulkPipeLiveness_ClassifiesDeviceGoneWin32Errors(int errorCode, bool expectedGone)
    {
        Assert.Equal(expectedGone, BulkPipeLiveness.IsDeviceGoneError(errorCode));
    }

    [Fact]
    public void BulkPipeLiveness_DetectsMovedOrAbsentDevnodeArrival_AndIgnoresUnknownAtOpen()
    {
        Assert.False(BulkPipeLiveness.IsArrivalStale(openedArrival: 0, currentlyPresent: false, currentArrival: 0));
        Assert.False(BulkPipeLiveness.IsArrivalStale(openedArrival: 1000, currentlyPresent: true, currentArrival: 1000));
        Assert.True(BulkPipeLiveness.IsArrivalStale(openedArrival: 1000, currentlyPresent: true, currentArrival: 1001));
        Assert.True(BulkPipeLiveness.IsArrivalStale(openedArrival: 1000, currentlyPresent: false, currentArrival: 0));
    }

    [Fact]
    public void BulkPipeLiveness_IsPipeGone_EvaluatesPathEpochParentUsbEpochAndArrivalStaleness()
    {
        const string miPath = @"\\?\usb#vid_1cbe&pid_a099&mi_00#7&abc&0&0000#{11111111-2222-3333-4444-555555555555}";
        const string parentInstance = @"USB\VID_1CBE&PID_A099\UNIT99";
        const string parentLink = @"\\?\USB#VID_1CBE&PID_A099#UNIT99#{a5dcbf10-6530-11d2-901f-00c04fb951ed}";
        var pathEpoch = BulkPipeLiveness.RemovalEpoch(miPath);
        var usbEpoch = BulkPipeLiveness.RemovalEpoch(parentInstance);

        // Live device: same epochs, same arrival FILETIME.
        Assert.False(BulkPipeLiveness.IsPipeGone(miPath, pathEpoch, parentInstance, usbEpoch, "inst", 5000, _ => (true, 5000)));
        // Arrival moved (re-enumerated): gone even before any removal notification.
        Assert.True(BulkPipeLiveness.IsPipeGone(miPath, pathEpoch, parentInstance, usbEpoch, "inst", 5000, _ => (true, 5001)));
        // Devnode absent: gone.
        Assert.True(BulkPipeLiveness.IsPipeGone(miPath, pathEpoch, parentInstance, usbEpoch, "inst", 5000, _ => (false, 0)));
        // Parent USB device removal notification fires while arrival is unknown (0): gone via parent epoch.
        BulkPipeLiveness.ObserveUsbRemoval(parentLink);
        Assert.True(BulkPipeLiveness.IsPipeGone(miPath, pathEpoch, parentInstance, usbEpoch, "inst", 0, _ => (true, 0)));
    }

    [Fact]
    public void BulkPipeLiveness_RepeatedlyBumpedKey_SurvivesEviction()
    {
        const string hot = @"\\?\usb#vid_1cbe&pid_a088#hot-key#{a5dcbf10-6530-11d2-901f-00c04fb951ed}";
        // Each removal stores two keys (the link and its parent instance id). Insert hot first, then
        // fill the map to exactly MaxTrackedKeys so hot is the first-inserted entry.
        BulkPipeLiveness.ObserveUsbRemoval(hot);
        for (int i = 0; i < (BulkPipeLiveness.MaxTrackedKeys / 2) - 1; i++)
        {
            BulkPipeLiveness.ObserveUsbRemoval($@"\\?\usb#vid_1234&pid_0002#hot-fill-{i}#{{a5dcbf10-6530-11d2-901f-00c04fb951ed}}");
        }
        BulkPipeLiveness.ObserveUsbRemoval(hot);
        var bumpedEpoch = BulkPipeLiveness.RemovalEpoch(hot);
        Assert.NotEqual(0, bumpedEpoch);

        // New keys must evict the least recently removed fill entries, not hot.
        for (int i = 0; i < 4; i++)
        {
            BulkPipeLiveness.ObserveUsbRemoval($@"\\?\usb#vid_1234&pid_0003#hot-new-{i}#{{a5dcbf10-6530-11d2-901f-00c04fb951ed}}");
        }
        Assert.Equal(bumpedEpoch, BulkPipeLiveness.RemovalEpoch(hot));
    }

    [Fact]
    public void BulkPipeLiveness_EvictedKeyReAdded_GetsDistinctMonotonicEpoch()
    {
        const string target = @"\\?\usb#vid_1cbe&pid_a088#evict-target#{a5dcbf10-6530-11d2-901f-00c04fb951ed}";
        BulkPipeLiveness.ObserveUsbRemoval(target);
        var openedEpoch = BulkPipeLiveness.RemovalEpoch(target);
        Assert.NotEqual(0, openedEpoch);

        // Fill past MaxTrackedKeys to evict target from the bounded map.
        for (int i = 0; i <= BulkPipeLiveness.MaxTrackedKeys; i++)
        {
            BulkPipeLiveness.ObserveUsbRemoval($@"\\?\usb#vid_1234&pid_0001#evict-fill-{i}#{{a5dcbf10-6530-11d2-901f-00c04fb951ed}}");
        }
        Assert.Equal(0, BulkPipeLiveness.RemovalEpoch(target));

        // Re-observing removal for the evicted key must yield a fresh epoch != openedEpoch.
        BulkPipeLiveness.ObserveUsbRemoval(target);
        var readdedEpoch = BulkPipeLiveness.RemovalEpoch(target);
        Assert.NotEqual(0, readdedEpoch);
        Assert.NotEqual(openedEpoch, readdedEpoch);
    }

    [Fact]
    public async Task A_usb_removal_notification_for_the_open_path_reopens_without_presence_missing()
    {
        const string path = @"\\?\usb#vid_1cbe&pid_a034#hs2-resume-test#{a5dcbf10-6530-11d2-901f-00c04fb951ed}";
        var usb = new SwitchableUsb { Present = true };
        var driver = new FakeDriver();
        var hub = new BulkPanelHub(driver);
        var store = new InMemoryConfigStore();
        store.Update(s => s.Devices.NexusControlEnabled.Add(driver.HandlerId));
        var pipes = new PathTrackedPipeFactory(path);
        var worker = new BulkPanelConnectionWorker(
            new NoHid(), pipes, hub, new DeviceControlGate(store), new HardwarePresence(usb),
            connectPollMs: 100, presencePollMs: 50);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await Eventually(() => hub.IsConnected));
            Assert.Equal(1, hub.AttachGeneration);
            Assert.Single(pipes.Opened);

            // An unrelated USB device leaving must not disturb the open pipe.
            var pollsBefore = usb.Polls;
            BulkPipeLiveness.ObserveUsbRemoval(@"\\?\USB#VID_1234&PID_9999#other#{a5dcbf10-6530-11d2-901f-00c04fb951ed}");
            Assert.True(await Eventually(() => usb.Polls >= pollsBefore + 3));
            Assert.Single(pipes.Opened);
            Assert.Equal(1, hub.AttachGeneration);

            // Removal matching the opened path (case-insensitive, as CM_Register_Notification reports)
            // reopens the pipe on the new device instance even while UsbPresent stays true.
            BulkPipeLiveness.ObserveUsbRemoval(path.ToUpperInvariant());
            Assert.True(await Eventually(() => pipes.Opened.Count == 2 && hub.IsConnected && hub.AttachGeneration == 2));
            Assert.Equal(1, driver.Disconnects);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_composite_MI_interface_pipe_reopens_when_parent_usb_device_removal_fires()
    {
        const string compositeInterfacePath = @"\\?\usb#vid_1234&pid_5678&mi_00#7&12345&0&0000#{11111111-2222-3333-4444-555555555555}";
        const string parentUsbInstanceId = @"USB\VID_1234&PID_5678\COMPOSITE_SN";
        const string parentRemovalLink = @"\\?\USB#VID_1234&PID_5678#COMPOSITE_SN#{a5dcbf10-6530-11d2-901f-00c04fb951ed}";

        Assert.Equal(parentUsbInstanceId, BulkPipeLiveness.ExtractUsbDeviceInstanceId(parentRemovalLink));
        Assert.Equal("", BulkPipeLiveness.ExtractUsbDeviceInstanceId(compositeInterfacePath));

        var usb = new SwitchableUsb { Present = true };
        var driver = new FakeDriver();
        var hub = new BulkPanelHub(driver);
        var store = new InMemoryConfigStore();
        store.Update(s => s.Devices.NexusControlEnabled.Add(driver.HandlerId));
        var pipes = new PathTrackedPipeFactory(compositeInterfacePath, parentUsbInstanceId);
        var worker = new BulkPanelConnectionWorker(
            new NoHid(), pipes, hub, new DeviceControlGate(store), new HardwarePresence(usb),
            connectPollMs: 100, presencePollMs: 50);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await Eventually(() => hub.IsConnected));
            Assert.Equal(1, hub.AttachGeneration);

            // CM_Register_Notification fires on GUID_DEVINTERFACE_USB_DEVICE (parent link, no &MI_00);
            // the composite interface pipe must still detect removal via its parent USB device instance id.
            BulkPipeLiveness.ObserveUsbRemoval(parentRemovalLink);
            Assert.True(await Eventually(() => pipes.Opened.Count == 2 && hub.IsConnected && hub.AttachGeneration == 2));
            Assert.Equal(1, driver.Disconnects);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private sealed class PathTrackedPipeFactory : IBulkUsbPipeFactory
    {
        private readonly string _path;
        private readonly string _usbDeviceInstanceId;
        public readonly ConcurrentQueue<PathTrackedPipe> Opened = new();

        public PathTrackedPipeFactory(string path, string usbDeviceInstanceId = "")
        {
            _path = path;
            _usbDeviceInstanceId = usbDeviceInstanceId;
        }

        public IBulkUsbPipe? Open(int vendorId, int productId, byte writePipeId, byte readPipeId)
        {
            var pipe = new PathTrackedPipe(_path, _usbDeviceInstanceId);
            Opened.Enqueue(pipe);
            return pipe;
        }
    }

    private sealed class PathTrackedPipe : IBulkUsbPipe
    {
        private readonly string _path;
        private readonly int _openedEpoch;
        private readonly string _usbDeviceInstanceId;
        private readonly int _openedUsbEpoch;

        public PathTrackedPipe(string path, string usbDeviceInstanceId)
        {
            _path = path;
            _openedEpoch = BulkPipeLiveness.RemovalEpoch(path);
            _usbDeviceInstanceId = usbDeviceInstanceId;
            _openedUsbEpoch = BulkPipeLiveness.RemovalEpoch(usbDeviceInstanceId);
        }

        public bool IsGone =>
            BulkPipeLiveness.RemovalEpoch(_path) != _openedEpoch
            || (_usbDeviceInstanceId.Length > 0 && BulkPipeLiveness.RemovalEpoch(_usbDeviceInstanceId) != _openedUsbEpoch);
        public bool Write(ReadOnlySpan<byte> data) => true;
        public bool Write(byte pipeId, ReadOnlySpan<byte> data) => true;
        public int Read(Span<byte> buffer, int timeoutMs) => 0;
        public void Dispose() { }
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
            await Task.Delay(50);
        }
        return condition();
    }

    private sealed class SwitchableUsb : IUsbEnumerator
    {
        public volatile bool Present;
        private int _polls;
        public int Polls => Volatile.Read(ref _polls);

        public List<UsbDeviceEntry> Enumerate()
        {
            Interlocked.Increment(ref _polls);
            return Present ? new List<UsbDeviceEntry> { new() { VendorId = FakeDriver.Vid, ProductId = FakeDriver.Pid } } : new();
        }
    }

    private sealed class FakeDriver : IBulkPanelDriver
    {
        public const int Vid = 0x1234;
        public const int Pid = 0x5678;

        public int Disconnects;
        public volatile bool Reboot;
        public Action? Disconnected;

        public bool RebootWanted => Reboot;

        public string HandlerId => "fake-bulk";
        public string Name => "Fake bulk panel";
        public int VendorId => Vid;
        public IReadOnlyList<int> ProductIds { get; } = new[] { Pid };
        public string Surface => "lcd-square";
        public int Fps => 30;
        public byte WritePipeId => 0x01;
        public byte ReadPipeId => 0x81;
        public bool NeedsHidChannel => false;

        public (int Width, int Height)? Connect(IBulkUsbPipe pipe, IHidDevice? hid) => (320, 320);
        public bool SendFrame(IBulkUsbPipe pipe, IHidDevice? hid, ReadOnlySpan<byte> bgra) => true;
        public void Disconnect(IBulkUsbPipe pipe, IHidDevice? hid)
        {
            Interlocked.Increment(ref Disconnects);
            Disconnected?.Invoke();
        }
    }

    private sealed class PipeFactory : IBulkUsbPipeFactory
    {
        public readonly ConcurrentQueue<NullPipe> Opened = new();

        public IBulkUsbPipe? Open(int vendorId, int productId, byte writePipeId, byte readPipeId)
        {
            var pipe = new NullPipe();
            Opened.Enqueue(pipe);
            return pipe;
        }
    }

    private sealed class DenyingPipeFactory : IBulkUsbPipeFactory
    {
        public volatile bool Deny;

        public IBulkUsbPipe? Open(int vendorId, int productId, byte writePipeId, byte readPipeId) =>
            Open(vendorId, productId, writePipeId, readPipeId, out _);

        public IBulkUsbPipe? Open(int vendorId, int productId, byte writePipeId, byte readPipeId, out bool accessDenied)
        {
            accessDenied = Deny;
            return Deny ? null : new NullPipe();
        }
    }

    private sealed class NullPipe : IBulkUsbPipe
    {
        public volatile bool Gone;

        public bool IsGone => Gone;
        public bool Write(ReadOnlySpan<byte> data) => true;
        public bool Write(byte pipeId, ReadOnlySpan<byte> data) => true;
        public int Read(Span<byte> buffer, int timeoutMs) => 0;
        public void Dispose() { }
    }

    private sealed class NoHid : IHidEnumerator
    {
        public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId) => Array.Empty<HidDeviceInfo>();
        public IReadOnlyList<HidDeviceInfo> FindAll() => Array.Empty<HidDeviceInfo>();
        public IHidDevice? Open(string path, bool forInput = false) => null;
    }
}
