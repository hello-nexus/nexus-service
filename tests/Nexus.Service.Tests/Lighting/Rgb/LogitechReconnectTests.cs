using Nexus.Service.Devices;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Rgb;

namespace Nexus.Service.Tests.Lighting.Rgb;

public class LogitechReconnectTests
{
    private static UsbDeviceEntry Entry(int vid, int pid, string name) => new() { VendorId = vid, ProductId = pid, Name = name, Serial = "" };

    private static readonly HashSet<int> Known = new()
    {
        (0x046D << 16) | 0xC095,
        (0x046D << 16) | 0xC547,
        (0x1B1C << 16) | 0x0C3F,
    };

    [Fact]
    public void Wired_logitech_removal_is_a_known_removal()
    {
        var before = UsbTopologyFilter.BuildKeys(new[] { Entry(0x046D, 0xC095, "G502 X"), Entry(0x046D, 0xC547, "Receiver") });
        var after = UsbTopologyFilter.BuildKeys(new[] { Entry(0x046D, 0xC547, "Receiver") });
        var removals = UsbTopologyFilter.KnownRgbRemovals(before, after, Known, 0x046D);
        Assert.Single(removals);
        Assert.StartsWith("046D:C095", removals[0]);
    }

    [Fact]
    public void Other_vendor_and_unknown_logitech_removals_are_ignored()
    {
        var before = UsbTopologyFilter.BuildKeys(new[] { Entry(0x1B1C, 0x0C3F, "iCUE Hub"), Entry(0x046D, 0x0001, "Webcam") });
        var after = UsbTopologyFilter.BuildKeys(Array.Empty<UsbDeviceEntry>());
        Assert.Empty(UsbTopologyFilter.KnownRgbRemovals(before, after, Known, 0x046D));
    }

    [Fact]
    public void Arrivals_are_not_removals()
    {
        var before = UsbTopologyFilter.BuildKeys(Array.Empty<UsbDeviceEntry>());
        var after = UsbTopologyFilter.BuildKeys(new[] { Entry(0x046D, 0xC095, "G502 X") });
        Assert.Empty(UsbTopologyFilter.KnownRgbRemovals(before, after, Known, 0x046D));
    }

    [Theory]
    [InlineData("Logitech", "", true)]
    [InlineData("", @"HID: \\?\hid#vid_046d&pid_c547", true)]
    [InlineData("", "HID: VID_046D&PID_C547", true)]
    [InlineData("Corsair", "HID: VID_1B1C&PID_0C3F", false)]
    public void Logitech_devices_are_recognised(string vendor, string location, bool expected)
    {
        var dev = new RgbDevice { Vendor = vendor, Location = location };
        Assert.Equal(expected, LogitechDirectModeClaim.IsLogitech(dev));
    }

    [Fact]
    public async Task Reissue_sends_one_set_per_delay_while_listed()
    {
        var fake = new CountingController();
        var sent = await LogitechDirectModeClaim.ReissueAsync(fake, new RgbDevice { Address = 7 }, () => true, new[] { TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero });
        Assert.Equal(3, sent);
        Assert.Equal(3, fake.Sets);
    }

    [Fact]
    public async Task Reissue_stops_once_the_controller_is_gone()
    {
        var fake = new CountingController();
        var calls = 0;
        var sent = await LogitechDirectModeClaim.ReissueAsync(fake, new RgbDevice { Address = 7 }, () => ++calls < 2, new[] { TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero });
        Assert.Equal(1, sent);
    }

    private sealed class CountingController : IRgbController
    {
        public int Sets;
        public bool IsConnected => true;
        public event Action? DeviceListChanged { add { } remove { } }
        public event Action<bool>? DetectionStateChanged { add { } remove { } }
        public event Action? DetectionProgress { add { } remove { } }
        public event Action<int, uint, uint>? WriteRejected { add { } remove { } }
        public Task<IReadOnlyList<int>> GetControllerAddressesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<int>>(Array.Empty<int>());
        public Task<bool> RescanAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> SetSettingsAsync(string key, string valueJson, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> TryConnectAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task<IReadOnlyList<RgbDevice>> GetDevicesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RgbDevice>>(Array.Empty<RgbDevice>());
        public Task SetDirectModeAsync(RgbDevice device, CancellationToken ct = default) { Sets++; return Task.CompletedTask; }
        public Task PushFrameAsync(int address, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOffAsync(int address, int ledCount, CancellationToken ct = default) => Task.CompletedTask;
        public Task PushZoneFrameAsync(int address, int zoneIndex, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResizeZoneAsync(int address, int zoneIndex, int newSize, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
