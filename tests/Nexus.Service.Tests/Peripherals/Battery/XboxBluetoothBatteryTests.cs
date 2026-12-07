using System.Collections.Generic;
using Nexus.Service.Peripherals.Battery;
using Xunit;

namespace Nexus.Service.Tests.Peripherals.Battery;

public class XboxBluetoothBatteryTests
{
    [Theory]
    [InlineData(@"\\?\HID#{00001124-0000-1000-8000-00805f9b34fb}_VID&0002045e_PID&0b13#a&1b2c3d&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}", @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0002045e_PID&0b13\a&1b2c3d&0&0000")]
    [InlineData(@"\\?\USB#VID_045E&PID_0B12#6&2a&0&1#{a5dcbf10-6530-11d2-901f-00c04fb951ed}", @"USB\VID_045E&PID_0B12\6&2a&0&1")]
    [InlineData(@"HID#VID_045E&PID_02FD#7&1#{4d1e55b2}", @"HID\VID_045E&PID_02FD\7&1")]
    public void Interface_path_becomes_an_instance_id(string path, string expected)
    {
        Assert.Equal(expected, XboxBluetoothBattery.InstanceIdFromInterfacePath(path));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a path")]
    public void Unrecognized_path_has_no_instance_id(string? path)
    {
        Assert.Null(XboxBluetoothBattery.InstanceIdFromInterfacePath(path));
    }

    [Theory]
    [InlineData(@"BTHLE\DEV_C83F26112233\7&1&0&C83F26112233", true)]
    [InlineData(@"bthenum\dev_c83f26112233\8&1", true)]
    [InlineData(@"BTHLEDEVICE\{00001812-0000-1000-8000-00805f9b34fb}_DEV_VID&02045e_PID&0b13\9&1", true)]
    [InlineData(@"USB\VID_045E&PID_0B12\6&2a&0&1", false)]
    [InlineData(@"HID\VID_045E&PID_02FD\7&1", false)]
    public void Bluetooth_nodes_are_recognized(string id, bool expected)
    {
        Assert.Equal(expected, XboxBluetoothBattery.IsBluetoothInstanceId(id));
    }

    [Fact]
    public void Battery_on_a_bluetooth_ancestor_is_the_exact_percent()
    {
        var chain = new List<BluetoothBatteryNode>
        {
            new(@"HID\{00001124}_VID&0002045e_PID&0b13\a&1", null),
            new(@"BTHLEDEVICE\{00001812}_DEV_VID&02045e_PID&0b13\9&1", null),
            new(@"BTHLE\DEV_C83F26112233\7&1", 83),
            new(@"USB\VID_0A12&PID_0001\5&1", null),
        };
        Assert.Equal((true, 83, @"BTHLE\DEV_C83F26112233\7&1"), XboxBluetoothBattery.Pick(chain));
    }

    [Fact]
    public void Nearest_battery_wins_and_zero_is_a_real_reading()
    {
        var chain = new List<BluetoothBatteryNode> { new(@"BTHLEDEVICE\x", 0), new(@"BTHLE\DEV_1", 55) };
        Assert.Equal(0, XboxBluetoothBattery.Pick(chain).Percent);
    }

    [Fact]
    public void Bluetooth_link_without_the_property_is_still_bluetooth()
    {
        var chain = new List<BluetoothBatteryNode> { new(@"HID\a", null), new(@"BTHENUM\DEV_1", null) };
        Assert.Equal((true, (int?)null, (string?)null), XboxBluetoothBattery.Pick(chain));
    }

    [Fact]
    public void Wired_controller_is_not_bluetooth_even_with_a_stray_battery_byte()
    {
        var chain = new List<BluetoothBatteryNode> { new(@"USB\VID_045E&PID_0B12\1", null), new(@"USB\ROOT_HUB30\2", 50) };
        Assert.Equal((false, (int?)null, (string?)null), XboxBluetoothBattery.Pick(chain));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    public void Out_of_range_byte_is_ignored(int value)
    {
        var chain = new List<BluetoothBatteryNode> { new(@"BTHLE\DEV_1", value) };
        Assert.Null(XboxBluetoothBattery.Pick(chain).Percent);
    }

    private static BluetoothBatteryCandidate Candidate(string name, bool connected, int battery) => new(@"BTHLE\DEV_" + name, name, connected, battery);

    [Fact]
    public void Sole_connected_xbox_node_is_used_for_one_wireless_controller()
    {
        var list = new List<BluetoothBatteryCandidate> { Candidate("Xbox Wireless Controller", true, 64), Candidate("Xbox Wireless Controller", false, 20), Candidate("Headset", true, 90) };
        Assert.Equal(64, XboxBluetoothBattery.PickSole(list, 1)?.Battery);
    }

    [Fact]
    public void Two_connected_xbox_nodes_are_ambiguous()
    {
        var list = new List<BluetoothBatteryCandidate> { Candidate("Xbox Wireless Controller", true, 64), Candidate("Xbox Elite", true, 30) };
        Assert.Null(XboxBluetoothBattery.PickSole(list, 1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void Fallback_needs_exactly_one_wireless_controller(int wireless)
    {
        var list = new List<BluetoothBatteryCandidate> { Candidate("Xbox Wireless Controller", true, 64) };
        Assert.Null(XboxBluetoothBattery.PickSole(list, wireless));
    }
}
