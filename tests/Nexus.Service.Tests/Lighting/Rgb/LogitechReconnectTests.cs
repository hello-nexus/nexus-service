using Nexus.Service.Devices;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Rgb;

namespace Nexus.Service.Tests.Lighting.Rgb;

public class LogitechReconnectTests
{
    private static UsbDeviceEntry Entry(int vid, int pid, string name) => new() { VendorId = vid, ProductId = pid, Name = name, Serial = "" };

    private static readonly HashSet<int> Catalog = new() { (0x046D << 16) | 0xC33E, (0x1B1C << 16) | 0x0C3F };

    private static HashSet<int> KnownWith(params string[] registeredLocations)
    {
        var ids = new HashSet<int>(Catalog);
        foreach (var location in registeredLocations)
        {
            Assert.True(UsbTopologyFilter.TryParseLocationId(location, out var id));
            ids.Add(id);
        }
        return ids;
    }

    private const string G502Location = @"HID: \\?\hid#vid_046d&pid_c095&mi_02#7&abc";

    [Fact]
    public void Wired_logitech_removal_is_known_through_the_registered_controller_location()
    {
        var before = UsbTopologyFilter.BuildKeys(new[] { Entry(0x046D, 0xC095, "G502 X"), Entry(0x046D, 0xC547, "Receiver") });
        var after = UsbTopologyFilter.BuildKeys(new[] { Entry(0x046D, 0xC547, "Receiver") });
        var removals = UsbTopologyFilter.KnownRgbRemovals(before, after, KnownWith(G502Location), 0x046D);
        Assert.Single(removals);
        Assert.StartsWith("046D:C095", removals[0]);
    }

    [Fact]
    public void Wired_logitech_removal_is_ignored_without_a_registered_controller()
    {
        var before = UsbTopologyFilter.BuildKeys(new[] { Entry(0x046D, 0xC095, "G502 X") });
        var after = UsbTopologyFilter.BuildKeys(Array.Empty<UsbDeviceEntry>());
        Assert.Empty(UsbTopologyFilter.KnownRgbRemovals(before, after, KnownWith(), 0x046D));
    }

    [Theory]
    [InlineData(@"HID: \\?\hid#vid_046d&pid_c095&mi_02", 0x046DC095)]
    [InlineData("HID: VID_046D&PID_C33E", 0x046DC33E)]
    public void Location_ids_parse_from_the_hid_path(string location, int expected)
    {
        Assert.True(UsbTopologyFilter.TryParseLocationId(location, out var id));
        Assert.Equal(expected, id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/dev/hidraw3")]
    [InlineData("VID_046D")]
    public void Location_without_a_vid_pid_token_does_not_parse(string location)
    {
        Assert.False(UsbTopologyFilter.TryParseLocationId(location, out _));
    }

    [Fact]
    public void Other_vendor_and_unknown_logitech_removals_are_ignored()
    {
        var before = UsbTopologyFilter.BuildKeys(new[] { Entry(0x1B1C, 0x0C3F, "iCUE Hub"), Entry(0x046D, 0x0001, "Webcam") });
        var after = UsbTopologyFilter.BuildKeys(Array.Empty<UsbDeviceEntry>());
        Assert.Empty(UsbTopologyFilter.KnownRgbRemovals(before, after, KnownWith(), 0x046D));
    }

    [Fact]
    public void Arrivals_are_not_removals()
    {
        var before = UsbTopologyFilter.BuildKeys(Array.Empty<UsbDeviceEntry>());
        var after = UsbTopologyFilter.BuildKeys(new[] { Entry(0x046D, 0xC095, "G502 X") });
        Assert.Empty(UsbTopologyFilter.KnownRgbRemovals(before, after, KnownWith(), 0x046D));
    }

    [Theory]
    [InlineData(0xC547, true)]
    [InlineData(0xC539, true)]
    [InlineData(0xC54D, true)]
    [InlineData(0xC095, false)]
    [InlineData(0x0A5C, false)]
    public void Receiver_gate_accepts_the_receiver_pid_range(int pid, bool expected)
    {
        var keys = UsbTopologyFilter.BuildKeys(new[] { Entry(0x046D, pid, "dev") });
        Assert.Equal(expected, UsbTopologyFilter.HasLogitechReceiver(keys));
    }

    [Fact]
    public void Receiver_gate_ignores_other_vendors_with_a_receiver_pid()
    {
        var keys = UsbTopologyFilter.BuildKeys(new[] { Entry(0x1B1C, 0xC547, "dev") });
        Assert.False(UsbTopologyFilter.HasLogitechReceiver(keys));
    }

    [Theory]
    [InlineData(0, 100, 0)]
    [InlineData(50, 100, 60)]
    [InlineData(50, 160, 0)]
    [InlineData(50, 300, 0)]
    public void Cooldown_remaining_counts_down_and_floors_at_zero(long lastSeconds, long nowSeconds, long expectedSeconds)
    {
        var remaining = UsbTopologyFilter.CooldownRemaining(lastSeconds * TimeSpan.TicksPerSecond, nowSeconds * TimeSpan.TicksPerSecond, TimeSpan.FromSeconds(110));
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), remaining);
    }
}
