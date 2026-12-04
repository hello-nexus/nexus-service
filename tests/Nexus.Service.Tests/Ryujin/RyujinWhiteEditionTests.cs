using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Cooling;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Devices.Handlers;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.Ryujin;
using Nexus.Service.Tests.Integration;
using Xunit;

namespace Nexus.Service.Tests.Ryujin;

public class RyujinWhiteEditionTests
{
    [Theory]
    [InlineData(0x1BCB, true, "ROG Ryujin III Extreme")]
    [InlineData(0x1ADA, true, "ROG Ryujin III White Edition")]
    [InlineData(0x1AA2, false, "ROG Ryujin III Extreme")]
    [InlineData(0x0000, false, "ROG Ryujin III Extreme")]
    public void Only_the_extreme_and_white_edition_ids_belong_to_this_driver(int pid, bool supported, string model)
    {
        Assert.Equal(supported, RyujinCoolingProtocol.IsSupportedProduct(pid));
        Assert.Equal(model, RyujinCoolingProtocol.ModelName(pid));
    }

    [Fact]
    public void The_streaming_driver_id_is_never_claimed()
    {
        Assert.DoesNotContain(0x1AA2, RyujinCoolingProtocol.ProductIds);
    }

    [Fact]
    public void The_handler_lists_both_ids_and_sees_either_connected()
    {
        var handler = new RyujinExtremeHandler(new RyujinCoolingHub(), new HardwarePresence(new OnlyPidUsb(0x1BCB)));
        Assert.Contains(handler.Identifiers, i => i.ProductId == 0x1ADA);
        Assert.Contains(handler.Identifiers, i => i.ProductId == 0x1BCB);
        Assert.Equal("asus-ryujin-extreme", handler.Id);
        Assert.True(handler.IsConnected(new List<UsbDeviceEntry> { new() { VendorId = 0x0B05, ProductId = 0x1ADA } }));
        Assert.False(handler.IsConnected(new List<UsbDeviceEntry> { new() { VendorId = 0x0B05, ProductId = 0x1AA2 } }));
    }

    [Fact]
    public void Names_follow_the_model_on_the_bus_before_any_connection_check_has_run()
    {
        // The device list reads Name before it calls IsConnected, and the startup dump is the first list built.
        var hub = new RyujinCoolingHub();
        Assert.Equal("ASUS ROG Ryujin III Extreme", new RyujinExtremeHandler(hub, new HardwarePresence(new OnlyPidUsb(0x1BCB))).Name);
        Assert.Equal("ASUS ROG Ryujin III White Edition", new RyujinExtremeHandler(hub, new HardwarePresence(new OnlyPidUsb(0x1ADA))).Name);
        Assert.Equal("ASUS ROG Ryujin III Extreme", new RyujinExtremeHandler(hub, new HardwarePresence(new OnlyPidUsb(0x1BCB, 0x1ADA))).Name);
        hub.Attach(new RyujinDeviceFake(), RyujinCoolingProtocol.ProductIdWhite);
        Assert.Equal("ASUS ROG Ryujin III White Edition", new RyujinExtremeHandler(hub, new HardwarePresence(new OnlyPidUsb(0x1BCB))).Name);
        hub.Detach();
    }

    [Fact]
    public void The_device_list_names_a_white_edition_on_its_first_build()
    {
        var presence = new HardwarePresence(new OnlyPidUsb(0x1ADA));
        var handler = new RyujinExtremeHandler(new RyujinCoolingHub(), presence);
        var manager = new DeviceManager(new[] { (IDeviceHandler)handler }, new OnlyPidUsb(0x1ADA), new Nexus.Service.Plugins.PluginProviderRegistry(), new DeviceControlGate(new InMemoryConfigStore()));

        var row = Assert.Single(manager.GetAll());

        Assert.Equal("ASUS ROG Ryujin III White Edition", row.Name);
        Assert.True(row.Connected);
    }

    [Fact]
    public void The_handler_reports_the_firmware_the_cooler_gave()
    {
        var hub = new RyujinCoolingHub();
        var handler = new RyujinExtremeHandler(hub, new HardwarePresence(new OnlyPidUsb(0x1ADA)));
        Assert.Equal("", handler.GetFirmwareVersion());
        hub.SetFirmware("AURJ2-S750-0108");
        Assert.Equal("AURJ2-S750-0108", handler.GetFirmwareVersion());
        hub.Attach(new RyujinDeviceFake(), 0x1ADA);
        Assert.Equal("", handler.GetFirmwareVersion());
        hub.Detach();
    }

    [Fact]
    public async Task A_white_edition_alone_on_the_bus_attaches_with_its_own_product_id()
    {
        var fake = new RyujinDeviceFake();
        var store = new InMemoryConfigStore();
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var worker = new RyujinCoolingWorker(
            new OnlyPidEnumerator(fake, 0x1ADA), hub, new RyujinCoolingProvider(hub), gate,
            new HardwarePresence(new OnlyPidUsb(0x1ADA)), store, new StubSensorProvider());
        gate.SetEnabled("asus-ryujin-extreme", true);
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.IsConnected, 10000));
            Assert.Equal(0x1ADA, hub.ProductId);
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            hub.Detach();
        }
    }

    [Fact]
    public async Task Control_off_leaves_a_white_edition_untouched()
    {
        var fake = new RyujinDeviceFake();
        var store = new InMemoryConfigStore();
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var worker = new RyujinCoolingWorker(
            new OnlyPidEnumerator(fake, 0x1ADA), hub, new RyujinCoolingProvider(hub), gate,
            new HardwarePresence(new OnlyPidUsb(0x1ADA)), store, new StubSensorProvider());
        await worker.StartAsync(CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => worker.GateChecks >= 1, 8000));
        await worker.StopAsync(CancellationToken.None);
        Assert.False(hub.IsConnected);
        Assert.Empty(fake.Writes.ToArray());
    }

    private sealed class OnlyPidUsb : IUsbEnumerator
    {
        private readonly int[] _pids;

        public OnlyPidUsb(params int[] pids)
        {
            _pids = pids;
        }

        public List<UsbDeviceEntry> Enumerate() => _pids.Select(pid => new UsbDeviceEntry { VendorId = 0x0B05, ProductId = pid }).ToList();
    }

    private sealed class OnlyPidEnumerator : IHidEnumerator
    {
        private readonly IHidDevice _device;
        private readonly int _pid;

        public OnlyPidEnumerator(IHidDevice device, int pid)
        {
            _device = device;
            _pid = pid;
        }

        public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId) => productId != _pid
            ? new List<HidDeviceInfo>()
            : new[] { new HidDeviceInfo { VendorId = vendorId, ProductId = productId, Path = "fake", InputReportByteLength = 65, OutputReportByteLength = 65 } };

        public IReadOnlyList<HidDeviceInfo> FindAll() => Find(0x0B05, _pid);

        public IHidDevice? Open(string path, bool forInput = false) => _device;
    }
}
