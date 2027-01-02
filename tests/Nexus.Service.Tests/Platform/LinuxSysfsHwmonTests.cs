using System.Linq;
using Nexus.Service.Cooling;
using Nexus.Service.Peripherals.Nzxt;
using Nexus.Service.Platform.Linux;
using Xunit;

namespace Nexus.Service.Tests.Platform;

public class LinuxSysfsHwmonTests
{
    [Fact]
    public void Only_hwmon_chips_with_fan_inputs_name_their_hid_device()
    {
        using var sys = new FakeSysfs();
        Assert.Empty(LinuxSysfs.HidDevicesWithHwmonFans(sys.Root));

        sys.Hwmon("hwmon2", "nct6798", "nct6775.656", fans: true);
        sys.Hwmon("hwmon3", "nzxtsmart2", "0003:1E71:2019.0005", fans: false);
        sys.Hwmon("hwmon4", "nzxtsmart2", "0003:1E71:2019.0006", fans: true);

        Assert.Equal(new[] { "0003:1E71:2019.0006", "nct6775.656" }, LinuxSysfs.HidDevicesWithHwmonFans(sys.Root).OrderBy(s => s));
    }

    [Fact]
    public void A_usb_hid_device_matches_by_vendor_and_product()
    {
        var bound = new[] { "nct6775.656", "0003:1E71:2019.0006" };

        Assert.True(LinuxSysfs.AnyUsbHid(bound, 0x1E71, new[] { 0x2011, 0x2019 }));
        Assert.False(LinuxSysfs.AnyUsbHid(bound, 0x1E71, new[] { 0x2011 }));
        Assert.False(LinuxSysfs.AnyUsbHid(bound, 0x1B1C, new[] { 0x2019 }));
    }

    [Fact]
    public void The_nzxt_fan_controller_reads_as_listed_once_its_kernel_driver_lists_fans_and_rereads_only_after_the_cache_window()
    {
        using var sys = new FakeSysfs();
        long now = 0;
        var provider = new NzxtFanControllerCoolingProvider(new NzxtFanControllerHub()) { NowMs = () => now };
        Assert.False(provider.ListedByHwmon(sys.Root));

        sys.Hwmon("hwmon4", "nzxtsmart2", "0003:1E71:201F.0002", fans: true);
        now += NzxtFanControllerCoolingProvider.HwmonCheckMs - 1;
        Assert.False(provider.ListedByHwmon(sys.Root));
        now += 1;
        Assert.True(provider.ListedByHwmon(sys.Root));
    }

    [Fact]
    public void A_missing_tree_or_a_non_hidraw_address_reads_as_not_listed()
    {
        Assert.Empty(LinuxSysfs.HidDevicesWithHwmonFans("/nonexistent-sysfs"));
        Assert.Null(LinuxSysfs.HidDeviceOfHidraw("/dev/hidraw0", "/nonexistent-sysfs"));
        Assert.Null(LinuxSysfs.HidDeviceOfHidraw("usb:1-2", "/nonexistent-sysfs"));
    }
}
