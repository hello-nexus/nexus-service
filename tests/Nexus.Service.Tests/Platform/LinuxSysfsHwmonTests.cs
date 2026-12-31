using Nexus.Service.Cooling;
using Nexus.Service.Platform.Linux;
using Xunit;

namespace Nexus.Service.Tests.Platform;

public class LinuxSysfsHwmonTests
{
    [Fact]
    public void A_hwmon_chip_with_fans_on_a_matching_usb_hid_device_is_found()
    {
        using var sys = new FakeSysfs();
        Assert.False(LinuxSysfs.HwmonFansBoundToUsb(0x1E71, new[] { 0x2019 }, sys.Root));

        sys.Hwmon("hwmon2", "nct6798", "nct6775.656", fans: true);
        sys.Hwmon("hwmon3", "nzxtsmart2", "0003:1E71:2019.0005", fans: false);
        Assert.False(LinuxSysfs.HwmonFansBoundToUsb(0x1E71, new[] { 0x2019 }, sys.Root));

        sys.Hwmon("hwmon4", "nzxtsmart2", "0003:1E71:2019.0006", fans: true);
        Assert.True(LinuxSysfs.HwmonFansBoundToUsb(0x1E71, new[] { 0x2011, 0x2019 }, sys.Root));
        Assert.False(LinuxSysfs.HwmonFansBoundToUsb(0x1E71, new[] { 0x2011 }, sys.Root));
        Assert.False(LinuxSysfs.HwmonFansBoundToUsb(0x1B1C, new[] { 0x2019 }, sys.Root));
    }

    [Fact]
    public void The_nzxt_fan_controller_reads_as_listed_once_its_kernel_driver_lists_fans()
    {
        using var sys = new FakeSysfs();
        Assert.False(NzxtFanControllerCoolingProvider.ListedByHwmon(sys.Root));

        sys.Hwmon("hwmon4", "nzxtsmart2", "0003:1E71:201F.0002", fans: true);
        Assert.True(NzxtFanControllerCoolingProvider.ListedByHwmon(sys.Root));
    }

    [Fact]
    public void A_missing_tree_or_a_non_hidraw_address_reads_as_not_listed()
    {
        Assert.False(LinuxSysfs.HwmonFansBoundToUsb(0x1E71, new[] { 0x2019 }, "/nonexistent-sysfs"));
        Assert.False(LinuxSysfs.HwmonFansBoundToHidraw("/dev/hidraw0", "/nonexistent-sysfs"));
        Assert.False(LinuxSysfs.HwmonFansBoundToHidraw("usb:1-2", "/nonexistent-sysfs"));
    }
}
