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
}
