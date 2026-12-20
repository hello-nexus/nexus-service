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

    [Theory]
    // Stream Vision 87AD:70DB, non-composite: opened through the generic USB device interface SetupDi reports in lower case.
    [InlineData(@"\\?\usb#vid_87ad&pid_70db#253009181993a504#{a5dcbf10-6530-11d2-901f-00c04fb951ed}", "")]
    // Same device opened through a WinUSB interface GUID: only its parent USB instance id can match the removal.
    [InlineData(@"\\?\usb#vid_87ad&pid_70db#253009181993a504#{dee824ef-729b-4a0e-9c14-b7117d33a817}", @"USB\VID_87AD&PID_70DB\253009181993A504")]
    public void A_half_second_removal_and_arrival_from_a_resume_log_marks_the_open_pipe_gone(string openedPath, string usbInstanceId)
    {
        const string removalLink = @"\\?\USB#VID_87AD&PID_70DB#253009181993a504#{a5dcbf10-6530-11d2-901f-00c04fb951ed}";
        var pathEpoch = BulkPipeLiveness.RemovalEpoch(openedPath);
        var usbEpoch = BulkPipeLiveness.RemovalEpoch(usbInstanceId);
        Assert.False(BulkPipeLiveness.IsPipeGone(openedPath, pathEpoch, usbInstanceId, usbEpoch, "", 0, _ => (true, 0)));

        BulkPipeLiveness.ObserveUsbRemoval(removalLink);

        // The arrival 0.5 s later registers nothing, so the device being back does not clear the removal.
        Assert.True(BulkPipeLiveness.IsPipeGone(openedPath, pathEpoch, usbInstanceId, usbEpoch, "", 0, _ => (true, 0)));
    }

    [Fact]
    public async Task Frame_writes_that_keep_failing_end_the_session_and_reopen_while_presence_never_misses()
    {
        var clock = new TestClock();
        var usb = new SwitchableUsb { Present = true };
        var driver = new FakeDriver();
        var hub = new BulkPanelHub(driver, clock.Read);
        var pipes = new PipeFactory();
        var worker = NewWorker(usb, hub, driver, pipes);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await Eventually(() => hub.IsConnected));
            Assert.True(pipes.Opened.TryPeek(out var first));
            first!.FailWrites = true;

            FailFor(hub, clock, BulkPanelHub.FailingWritesReopenMs - 1);
            var pollsBefore = usb.Polls;
            Assert.True(await Eventually(() => usb.Polls >= pollsBefore + 3));
            Assert.Single(pipes.Opened);

            clock.Advance(1);
            Assert.False(hub.SendFrame(Frame, 320, 320));
            Assert.True(await Eventually(() => pipes.Opened.Count == 2 && hub.IsConnected));
            Assert.Equal(1, driver.Disconnects);
            Assert.False(hub.WritesFailing);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_healthy_or_intermittently_failing_stream_keeps_its_session()
    {
        var clock = new TestClock();
        var usb = new SwitchableUsb { Present = true };
        var driver = new FakeDriver();
        var hub = new BulkPanelHub(driver, clock.Read);
        var pipes = new PipeFactory();
        var worker = NewWorker(usb, hub, driver, pipes);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await Eventually(() => hub.IsConnected));
            Assert.True(pipes.Opened.TryPeek(out var pipe));

            for (int i = 0; i < 4 * BulkPanelHub.FailedWritesToReopen; i++)
            {
                pipe!.FailWrites = i % 2 == 0;
                hub.SendFrame(Frame, 320, 320);
                clock.Advance(BulkPanelHub.RecentFailureMs / 2);
            }
            pipe!.FailWrites = false;
            Assert.True(hub.SendFrame(Frame, 320, 320));
            clock.Advance(10 * BulkPanelHub.FailingWritesReopenMs);

            await AssertSessionHolds(usb, hub, pipes, driver);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_burst_of_failed_writes_followed_by_silence_keeps_the_session()
    {
        var clock = new TestClock();
        var usb = new SwitchableUsb { Present = true };
        var driver = new FakeDriver();
        var hub = new BulkPanelHub(driver, clock.Read);
        var pipes = new PipeFactory();
        var worker = NewWorker(usb, hub, driver, pipes);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await Eventually(() => hub.IsConnected));
            Assert.True(pipes.Opened.TryPeek(out var pipe));
            pipe!.FailWrites = true;

            // A resume burst, then no pushes: a panel with no keepalive, or one whose display a monitor owns.
            for (int i = 0; i < 2 * BulkPanelHub.FailedWritesToReopen; i++)
            {
                hub.SendFrame(Frame, 320, 320);
            }
            clock.Advance(BulkPanelHub.RecentFailureMs + 1);
            Assert.False(hub.WritesFailing);

            // One failure long after the burst starts a new run rather than completing the old one.
            Assert.False(hub.SendFrame(Frame, 320, 320));
            Assert.False(hub.WritesFailing);

            await AssertSessionHolds(usb, hub, pipes, driver);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_driver_refusing_frames_while_its_pipe_transfers_succeed_keeps_the_session()
    {
        var clock = new TestClock();
        var usb = new SwitchableUsb { Present = true };
        var driver = new FakeDriver { RefuseFrames = true };
        var hub = new BulkPanelHub(driver, clock.Read);
        var pipes = new PipeFactory();
        var worker = NewWorker(usb, hub, driver, pipes);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await Eventually(() => hub.IsConnected));
            FailFor(hub, clock, 3 * BulkPanelHub.FailingWritesReopenMs);
            Assert.False(hub.WritesFailing);

            await AssertSessionHolds(usb, hub, pipes, driver);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_driver_that_opts_out_is_never_reopened_for_failing_writes()
    {
        var clock = new TestClock();
        var usb = new SwitchableUsb { Present = true };
        var driver = new FakeDriver { OptOut = true };
        var hub = new BulkPanelHub(driver, clock.Read);
        var pipes = new PipeFactory();
        var worker = NewWorker(usb, hub, driver, pipes);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await Eventually(() => hub.IsConnected));
            Assert.True(pipes.Opened.TryPeek(out var pipe));
            pipe!.FailWrites = true;
            FailFor(hub, clock, 3 * BulkPanelHub.FailingWritesReopenMs);
            Assert.False(hub.WritesFailing);

            await AssertSessionHolds(usb, hub, pipes, driver);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void The_HydroShift2_drivers_opt_out_of_failing_write_reopens()
    {
        Assert.False(((IBulkPanelDriver)new HydroShift2LcdDriver()).ReopenOnFailingWrites);
        Assert.False(((IBulkPanelDriver)new HydroShift2CurveLcdDriver()).ReopenOnFailingWrites);
        Assert.True(((IBulkPanelDriver)new FakeDriver()).ReopenOnFailingWrites);
    }

    [Fact]
    public async Task Back_to_back_failing_sessions_back_off_and_a_successful_push_resets_the_streak()
    {
        const int baseMs = 600;
        var clock = new TestClock();
        var usb = new SwitchableUsb { Present = true };
        var driver = new FakeDriver();
        var hub = new BulkPanelHub(driver, clock.Read);
        var pipes = new PipeFactory { FailNewPipes = true };
        var waits = new ConcurrentQueue<int>();
        var worker = new BulkPanelConnectionWorker(
            new NoHid(), pipes, hub, new DeviceControlGate(Claimed(driver)), new HardwarePresence(usb),
            connectPollMs: 100, presencePollMs: 50, failingReopenBaseMs: baseMs, failingReopenCapMs: 10 * baseMs,
            backoffWait: RecordWait(waits), usbRemovals: () => 0);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await Eventually(() => hub.IsConnected));

            // The first failing session reopens with no backoff.
            FailFor(hub, clock, BulkPanelHub.FailingWritesReopenMs);
            Assert.True(await Eventually(() => pipes.Opened.Count == 2 && hub.IsConnected));
            Assert.Empty(waits);

            // The second waits out the base delay in presence-scan steps before opening again.
            FailFor(hub, clock, BulkPanelHub.FailingWritesReopenMs);
            Assert.True(await Eventually(() => pipes.Opened.Count == 3 && hub.IsConnected));
            Assert.Equal(baseMs, Sum(waits));
            Assert.All(waits, ms => Assert.Equal(50, ms));

            // The third doubles it.
            FailFor(hub, clock, BulkPanelHub.FailingWritesReopenMs);
            Assert.True(await Eventually(() => pipes.Opened.Count == 4 && hub.IsConnected));
            Assert.Equal(3 * baseMs, Sum(waits));

            // A push that goes through ends the streak, so the next failing session reopens with no backoff.
            foreach (var p in pipes.Opened) p.FailWrites = false;
            Assert.True(hub.SendFrame(Frame, 320, 320));
            var pollsBefore = usb.Polls;
            Assert.True(await Eventually(() => usb.Polls >= pollsBefore + 3));
            foreach (var p in pipes.Opened) p.FailWrites = true;
            FailFor(hub, clock, BulkPanelHub.FailingWritesReopenMs);
            Assert.True(await Eventually(() => pipes.Opened.Count == 5 && hub.IsConnected));
            Assert.Equal(3 * baseMs, Sum(waits));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    // Ends at the 3rd step: the panel's own removal epoch moved, so the streak restarts.
    [InlineData("own-removal", 3, true)]
    // Ends at the 4th step after two missed scans in a row: the panel left the bus, so the streak restarts.
    [InlineData("unplug", 4, true)]
    // Ends at the 3rd step on another device's removal, but this panel is still broken, so the streak holds.
    [InlineData("unrelated-removal", 3, false)]
    // One missed scan neither ends the wait nor restarts the streak.
    [InlineData("one-miss", BackoffMs / 50, false)]
    // The panel's own removal landing while the hub releases it still ends the wait at the 1st step.
    [InlineData("own-removal-during-detach", 1, true)]
    public async Task A_usb_change_during_the_backoff_ends_it_and_only_the_panels_own_change_resets_the_streak(
        string change, int expectedSteps, bool streakResets)
    {
        var link = $@"\\?\usb#vid_1234&pid_5678#backoff-{Guid.NewGuid():N}#{{a5dcbf10-6530-11d2-901f-00c04fb951ed}}";
        var clock = new TestClock();
        var usb = new SwitchableUsb { Present = true };
        int removals = 0;
        var driver = new FakeDriver();
        if (change == "own-removal-during-detach")
        {
            driver.OnDisconnect = () =>
            {
                // Only the second session's release, the one followed by a backoff.
                if (Volatile.Read(ref driver.Disconnects) == 2)
                {
                    BulkPipeLiveness.ObserveUsbRemoval(link);
                    Interlocked.Increment(ref removals);
                }
            };
        }
        var hub = new BulkPanelHub(driver, clock.Read);
        var pipes = new PipeFactory { FailNewPipes = true, RemovalKey = link };
        var waits = new ConcurrentQueue<int>();
        var worker = new BulkPanelConnectionWorker(
            new NoHid(), pipes, hub, new DeviceControlGate(Claimed(driver)), new HardwarePresence(usb),
            connectPollMs: 100, presencePollMs: 50, failingReopenBaseMs: BackoffMs, failingReopenCapMs: BackoffMs,
            backoffWait: (ms, ct) =>
            {
                switch (change, waits.Count)
                {
                    case ("own-removal", 2):
                        BulkPipeLiveness.ObserveUsbRemoval(link.ToUpperInvariant());
                        Interlocked.Increment(ref removals);
                        break;
                    case ("unrelated-removal", 2):
                        Interlocked.Increment(ref removals);
                        break;
                    case ("unplug", 2):
                    case ("one-miss", 2):
                        usb.Present = false;
                        break;
                    case ("one-miss", 3):
                        usb.Present = true;
                        break;
                }
                waits.Enqueue(ms);
                return Task.CompletedTask;
            },
            usbRemovals: () => Volatile.Read(ref removals));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await Eventually(() => hub.IsConnected));
            FailFor(hub, clock, BulkPanelHub.FailingWritesReopenMs);
            Assert.True(await Eventually(() => pipes.Opened.Count == 2 && hub.IsConnected));
            FailFor(hub, clock, BulkPanelHub.FailingWritesReopenMs);

            Assert.True(await Eventually(() => waits.Count == expectedSteps));
            if (change == "unplug")
            {
                // Two more presence scans put the backoff's own checks behind us before the panel returns.
                var pollsBefore = usb.Polls;
                Assert.True(await Eventually(() => usb.Polls >= pollsBefore + 2));
                usb.Present = true;
            }
            Assert.True(await Eventually(() => pipes.Opened.Count == 3 && hub.IsConnected));
            Assert.Equal(expectedSteps, waits.Count);

            // The next failing session reopens at once after a reset, and backs off again when the streak held.
            FailFor(hub, clock, BulkPanelHub.FailingWritesReopenMs);
            Assert.True(await Eventually(() => pipes.Opened.Count == 4 && hub.IsConnected));
            if (streakResets)
            {
                Assert.Equal(expectedSteps, waits.Count);
            }
            else
            {
                Assert.True(waits.Count > expectedSteps);
            }
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private const int BackoffMs = 60_000;

    [Fact]
    public void A_stale_pipe_whose_pushes_each_take_two_transfer_timeouts_still_trips()
    {
        var clock = new TestClock();
        var driver = new FakeDriver { OnSend = () => clock.Advance(2L * BulkPipeLiveness.TransferTimeoutMs) };
        var hub = new BulkPanelHub(driver, clock.Read);
        Assert.True(hub.Attach(new NullPipe { FailWrites = true }, null));

        for (int i = 0; i < BulkPanelHub.FailedWritesToReopen - 1; i++)
        {
            Assert.False(hub.SendFrame(Frame));
            Assert.False(hub.WritesFailing);
            // Lock contention or a keepalive delays the next push by most of another timeout.
            clock.Advance(BulkPipeLiveness.TransferTimeoutMs);
        }
        Assert.False(hub.SendFrame(Frame));
        Assert.True(hub.WritesFailing);
    }

    private static Func<int, CancellationToken, Task> RecordWait(ConcurrentQueue<int> waits) => (ms, ct) =>
    {
        waits.Enqueue(ms);
        return Task.CompletedTask;
    };

    private static int Sum(ConcurrentQueue<int> waits)
    {
        var total = 0;
        foreach (var ms in waits) total += ms;
        return total;
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(2, 5_000)]
    [InlineData(3, 10_000)]
    [InlineData(4, 20_000)]
    [InlineData(8, 300_000)]
    [InlineData(1_000, 300_000)]
    public void The_failing_reopen_backoff_doubles_from_the_second_reopen_up_to_the_cap(int reopens, int expectedMs)
    {
        Assert.Equal(expectedMs, BulkPanelConnectionWorker.FailingReopenDelayMs(reopens, 5_000, 300_000));
    }

    [Fact]
    public void A_failing_run_needs_both_the_time_and_the_count_to_trip()
    {
        var clock = new TestClock();
        var hub = new BulkPanelHub(new FakeDriver(), clock.Read);
        Assert.True(hub.Attach(new NullPipe { FailWrites = true }, null));

        hub.SendFrame(Frame);
        clock.Advance(BulkPanelHub.RecentFailureMs);
        hub.SendFrame(Frame);
        clock.Advance(BulkPanelHub.RecentFailureMs);
        Assert.False(hub.WritesFailing);

        hub.Detach();
        Assert.False(hub.WritesFailing);
        Assert.True(hub.Attach(new NullPipe { FailWrites = true }, null));
        for (int i = 0; i < 2 * BulkPanelHub.FailedWritesToReopen; i++)
        {
            hub.SendFrame(Frame);
        }
        clock.Advance(BulkPanelHub.FailingWritesReopenMs - 1);
        hub.SendFrame(Frame);
        Assert.False(hub.WritesFailing);
        clock.Advance(1);
        Assert.True(hub.WritesFailing);
        clock.Advance(BulkPanelHub.RecentFailureMs + 1);
        Assert.False(hub.WritesFailing);
    }

    [Theory]
    [InlineData(0, "no OS error recorded")]
    [InlineData(121, "timed out")]
    [InlineData(31, "error 31")]
    public void A_write_error_reads_as_a_timeout_or_an_error_in_the_log(int code, string text)
    {
        Assert.Equal(text, BulkPipeLiveness.DescribeWriteError(code));
    }

    private static readonly byte[] Frame = new byte[320 * 320 * 4];

    /// <summary>Pushes two frames every half recent-failure gap until <paramref name="spanMs"/> has passed on the clock.</summary>
    private static void FailFor(BulkPanelHub hub, TestClock clock, long spanMs)
    {
        long elapsed = 0;
        while (true)
        {
            hub.SendFrame(Frame, 320, 320);
            hub.SendFrame(Frame, 320, 320);
            if (elapsed >= spanMs)
            {
                return;
            }
            var step = Math.Min(BulkPanelHub.RecentFailureMs / 2, spanMs - elapsed);
            clock.Advance(step);
            elapsed += step;
        }
    }

    private static async Task AssertSessionHolds(SwitchableUsb usb, BulkPanelHub hub, PipeFactory pipes, FakeDriver driver)
    {
        var pollsBefore = usb.Polls;
        Assert.True(await Eventually(() => usb.Polls >= pollsBefore + 3));
        Assert.Single(pipes.Opened);
        Assert.Equal(1, hub.AttachGeneration);
        Assert.Equal(0, driver.Disconnects);
    }

    private static InMemoryConfigStore Claimed(FakeDriver driver)
    {
        var store = new InMemoryConfigStore();
        store.Update(s => s.Devices.NexusControlEnabled.Add(driver.HandlerId));
        return store;
    }

    private static BulkPanelConnectionWorker NewWorker(SwitchableUsb usb, BulkPanelHub hub, FakeDriver driver, PipeFactory pipes) =>
        new(new NoHid(), pipes, hub, new DeviceControlGate(Claimed(driver)), new HardwarePresence(usb),
            connectPollMs: 100, presencePollMs: 50);

    private sealed class TestClock
    {
        private long _now;
        public long Read() => Interlocked.Read(ref _now);
        public void Advance(long ms) => Interlocked.Add(ref _now, ms);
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

    private static async Task<bool> Eventually(Func<bool> condition, int timeoutMs = 10_000)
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
        public volatile bool RefuseFrames;
        public bool OptOut;
        public Action? OnSend;
        public Action? OnDisconnect;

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
        public bool SendFrame(IBulkUsbPipe pipe, IHidDevice? hid, ReadOnlySpan<byte> bgra)
        {
            OnSend?.Invoke();
            return pipe.Write(bgra) && !RefuseFrames;
        }
        public bool ReopenOnFailingWrites => !OptOut;
        public void Disconnect(IBulkUsbPipe pipe, IHidDevice? hid)
        {
            Interlocked.Increment(ref Disconnects);
            OnDisconnect?.Invoke();
        }
    }

    private sealed class PipeFactory : IBulkUsbPipeFactory
    {
        public readonly ConcurrentQueue<NullPipe> Opened = new();
        public volatile bool FailNewPipes;
        public string RemovalKey = "";

        public IBulkUsbPipe? Open(int vendorId, int productId, byte writePipeId, byte readPipeId)
        {
            var pipe = new NullPipe
            {
                FailWrites = FailNewPipes,
                RemovalKeys = RemovalKey.Length > 0 ? new[] { RemovalKey } : Array.Empty<string>(),
            };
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
        public volatile bool FailWrites;
        private int _writeFailures;

        public bool IsGone => Gone;
        public IReadOnlyList<string> RemovalKeys { get; init; } = Array.Empty<string>();
        public int WriteFailures => Volatile.Read(ref _writeFailures);
        public bool Write(ReadOnlySpan<byte> data) => Write(0x01, data);
        public bool Write(byte pipeId, ReadOnlySpan<byte> data)
        {
            if (FailWrites)
            {
                Interlocked.Increment(ref _writeFailures);
                return false;
            }
            return true;
        }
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
