using System;
using System.Collections.Generic;
using Nexus.Service.Peripherals.Battery;
using Xunit;

namespace Nexus.Service.Tests.Peripherals.Battery;

public class XboxBluetoothBatteryTests
{
    private static readonly Guid PadA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid PadB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Headset = Guid.Parse("33333333-3333-3333-3333-333333333333");

    [Theory]
    [InlineData(@"\\?\HID#{00001124-0000-1000-8000-00805f9b34fb}_VID&0002045e_PID&0b13#a&1b2c3d&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}", @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0002045e_PID&0b13\a&1b2c3d&0&0000")]
    [InlineData(@"\\?\USB#VID_045E&PID_0B12#6&2a&0&1#{a5dcbf10-6530-11d2-901f-00c04fb951ed}", @"USB\VID_045E&PID_0B12\6&2a&0&1")]
    public void Interface_path_becomes_an_instance_id(string path, string expected)
    {
        Assert.Equal(expected, XboxBluetoothBattery.InstanceIdFromInterfacePath(path));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("opaque-token-0123456789")]
    public void Opaque_id_has_no_instance_id(string? path)
    {
        Assert.Null(XboxBluetoothBattery.InstanceIdFromInterfacePath(path));
    }

    [Theory]
    [InlineData(@"HID\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002045E_PID&0B13\A&1&0&0000", true, 0x0B13)]
    [InlineData(@"HID\{00001812-0000-1000-8000-00805f9b34fb}_VID&02045e_PID&0b22\9&1", true, 0x0B22)]
    [InlineData(@"HID\VID_045E&PID_02FD\7&1", true, 0x02FD)]
    [InlineData(@"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&000246C3_PID&0B13\a&1", false, 0)]
    [InlineData(@"HID\VID_046D&PID_C52B&MI_00\7&1", false, 0)]
    [InlineData(@"HID\ACPI0000\1", false, 0)]
    public void Microsoft_product_id_parses_in_both_spellings(string id, bool expected, int pid)
    {
        Assert.Equal(expected, XboxBluetoothBattery.TryParseMicrosoftProductId(id, out var parsed));
        Assert.Equal(pid, parsed);
    }

    [Theory]
    [InlineData(0x3u, new byte[] { 83 }, 83)]
    [InlineData(0x3u, new byte[] { 0 }, 0)]
    [InlineData(0x3u, new byte[] { 101 }, null)]
    [InlineData(0x7u, new byte[] { 64, 0, 0, 0 }, 64)]
    [InlineData(0x7u, new byte[] { 200, 1, 0, 0 }, null)]
    [InlineData(0x12u, new byte[] { 50, 0 }, null)]
    [InlineData(0x3u, new byte[0], null)]
    public void Property_value_decodes_only_known_integer_types_in_range(uint type, byte[] data, int? expected)
    {
        Assert.Equal(expected, XboxBluetoothBattery.DecodePercent(type, data));
    }

    private static BluetoothBatteryNode Node(string id, Guid container, int percent) => new(id, container, percent);

    [Fact]
    public void Container_match_takes_the_bluetooth_node_of_that_container_only()
    {
        var nodes = new List<BluetoothBatteryNode>
        {
            Node(@"BTHLE\DEV_AAAAAAAAAAAA\1", PadA, 83),
            Node(@"BTHENUM\DEV_BBBBBBBBBBBB\1", Headset, 12),
        };
        var match = XboxBluetoothBattery.MatchContainer(PadA, nodes);
        Assert.Equal(83, match!.Value.Node.Percent);
        Assert.Equal("bluetooth-container", match.Value.Source);
        Assert.Null(XboxBluetoothBattery.MatchContainer(PadB, nodes));
        Assert.Null(XboxBluetoothBattery.MatchContainer(Guid.Empty, nodes));
    }

    [Fact]
    public void Container_with_two_disagreeing_nodes_is_no_match_and_agreeing_nodes_are_fine()
    {
        var disagree = new List<BluetoothBatteryNode> { Node(@"BTHLE\DEV_A\1", PadA, 40), Node(@"BTHENUM\DEV_A\1", PadA, 41) };
        Assert.Null(XboxBluetoothBattery.MatchContainer(PadA, disagree));
        var agree = new List<BluetoothBatteryNode> { Node(@"BTHLE\DEV_A\1", PadA, 40), Node(@"BTHENUM\DEV_A\1", PadA, 40) };
        Assert.Equal(40, XboxBluetoothBattery.MatchContainer(PadA, agree)!.Value.Node.Percent);
    }

    [Fact]
    public void Non_bluetooth_node_never_matches_even_with_the_same_container()
    {
        var nodes = new List<BluetoothBatteryNode> { Node(@"USB\VID_045E&PID_0B12\1", PadA, 70) };
        Assert.Null(XboxBluetoothBattery.MatchContainer(PadA, nodes));
    }

    private static readonly XboxHidNode PadAHid = new(@"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0002045e_PID&0b13\a&1", PadA);
    private static readonly XboxHidNode PadBHid = new(@"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0002045e_PID&0b13\b&1", PadB);

    [Fact]
    public void Product_match_needs_one_controller_of_the_model_and_one_container()
    {
        var nodes = new List<BluetoothBatteryNode> { Node(@"BTHLE\DEV_A\1", PadA, 83), Node(@"BTHENUM\DEV_H\1", Headset, 12) };
        var match = XboxBluetoothBattery.MatchProduct(0x0B13, 1, new[] { PadAHid }, nodes);
        Assert.Equal(83, match!.Value.Node.Percent);
        Assert.Equal("bluetooth-container-pid", match.Value.Source);
    }

    [Fact]
    public void Two_pads_of_one_model_are_never_guessed()
    {
        var nodes = new List<BluetoothBatteryNode> { Node(@"BTHLE\DEV_A\1", PadA, 83), Node(@"BTHLE\DEV_B\1", PadB, 20) };
        Assert.Null(XboxBluetoothBattery.MatchProduct(0x0B13, 2, new[] { PadAHid, PadBHid }, nodes));
        Assert.Null(XboxBluetoothBattery.MatchProduct(0x0B13, 1, new[] { PadAHid, PadBHid }, nodes));
    }

    [Fact]
    public void A_headset_container_or_other_model_is_not_a_pad_match()
    {
        var nodes = new List<BluetoothBatteryNode> { Node(@"BTHENUM\DEV_H\1", Headset, 12) };
        Assert.Null(XboxBluetoothBattery.MatchProduct(0x0B13, 1, new[] { PadAHid }, nodes));
        var padNodes = new List<BluetoothBatteryNode> { Node(@"BTHLE\DEV_A\1", PadA, 83) };
        Assert.Null(XboxBluetoothBattery.MatchProduct(0x0B12, 1, new[] { PadAHid }, padNodes));
    }

    [Fact]
    public void A_usb_pad_of_the_same_model_without_a_bluetooth_container_does_not_block_the_match()
    {
        var usbHid = new XboxHidNode(@"HID\VID_045E&PID_0B13\7&1", Guid.Parse("44444444-4444-4444-4444-444444444444"));
        var nodes = new List<BluetoothBatteryNode> { Node(@"BTHLE\DEV_A\1", PadA, 83) };
        Assert.Equal(83, XboxBluetoothBattery.MatchProduct(0x0B13, 1, new[] { PadAHid, usbHid }, nodes)!.Value.Node.Percent);
    }

    [Theory]
    [InlineData(@"BTHLE\DEV_C83F26112233\7&1&0&C83F26112233", @"BTHLE\DEV_********2233\7&1&0&********2233")]
    [InlineData(@"BTHENUM\DEV_C83F26112233\8&1&0&BLUETOOTHDEVICE_C83F26112233", @"BTHENUM\DEV_********2233\8&1&0&BLUETOOTHDEVICE_********2233")]
    [InlineData(@"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0002045e_PID&0b13\a&1", @"HID\{00001124-0000-1000-8000-00805f9b34fb}_VID&0002045e_PID&0b13\a&1")]
    public void Address_is_masked_everywhere_in_the_log(string id, string expected)
    {
        var masked = XboxBluetoothBattery.MaskAddress(id);
        Assert.Equal(expected, masked);
        Assert.DoesNotContain("C83F2611", masked);
    }

    [Fact]
    public void Live_container_match_needs_a_present_hid_node()
    {
        var nodes = new List<BluetoothBatteryNode> { Node(@"BTHLE\DEV_A\1", PadA, 83) };
        Assert.Equal(83, XboxBluetoothBattery.MatchLiveContainer(PadA, new[] { PadAHid }, nodes)!.Value.Node.Percent);
        Assert.Null(XboxBluetoothBattery.MatchLiveContainer(PadA, new[] { PadBHid }, nodes));
        Assert.Null(XboxBluetoothBattery.MatchLiveContainer(PadA, new List<XboxHidNode>(), nodes));
    }
}
