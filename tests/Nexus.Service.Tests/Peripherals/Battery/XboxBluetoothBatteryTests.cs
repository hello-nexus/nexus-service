using System;
using System.Collections.Generic;
using System.Linq;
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

    private static readonly XboxPad PadAWgi = new("aaaa0001", 0x0B13, Guid.Empty);
    private static readonly XboxPad PadBWgi = new("bbbb0002", 0x0B13, Guid.Empty);
    private static readonly BluetoothBatteryNode PadANode = new(@"BTHLE\DEV_A\1", PadA, 77);
    private static readonly BluetoothBatteryNode PadBNode = new(@"BTHLE\DEV_B\1", PadB, 23);

    private static List<XboxBatteryRow> Assign(XboxAssignState state, XboxPad[] pads, XboxHidNode[] hid, params BluetoothBatteryNode[] nodes)
        => XboxBluetoothBattery.Assign(pads, hid, nodes, state);

    [Fact]
    public void One_pad_of_a_model_takes_its_container_percent()
    {
        var rows = Assign(new(), new[] { PadAWgi }, new[] { PadAHid }, PadANode, Node(@"BTHENUM\DEV_H\1", Headset, 12));
        var row = Assert.Single(rows);
        Assert.Equal(77, row.Match!.Value.Node.Percent);
        Assert.Equal("bluetooth-container-pid", row.Match.Value.Source);
        Assert.Equal("aaaa0001", row.PadKey);
        Assert.Equal(0x0B13, row.ProductId);
    }

    [Fact]
    public void One_pad_without_a_bluetooth_battery_keeps_its_own_report()
    {
        var row = Assert.Single(Assign(new(), new[] { PadAWgi }, new[] { PadAHid }, Node(@"BTHENUM\DEV_H\1", Headset, 12)));
        Assert.Null(row.Match);
        Assert.Equal("aaaa0001", row.PadKey);
        Assert.Equal("aaaa0001", row.Id);
    }

    [Fact]
    public void Two_pads_of_one_model_each_get_their_own_percent_and_never_the_shared_report()
    {
        var rows = Assign(new(), new[] { PadAWgi, PadBWgi }, new[] { PadAHid, PadBHid }, PadANode, PadBNode);
        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { 23, 77 }, rows.Select(r => r.Match!.Value.Node.Percent).OrderBy(p => p));
        Assert.All(rows, r => Assert.Null(r.PadKey));
        Assert.NotEqual(rows[0].Id, rows[1].Id);
    }

    [Fact]
    public void A_pad_keeps_its_row_id_when_a_second_pad_connects_leaves_and_returns()
    {
        var known = new XboxAssignState();
        var alone = Assert.Single(Assign(known, new[] { PadAWgi }, new[] { PadAHid }, PadANode));

        // B connects before its battery is read: A keeps its row and pad, B gets none yet.
        var joining = Assign(known, new[] { PadAWgi, PadBWgi }, new[] { PadAHid, PadBHid }, PadANode);
        var a = Assert.Single(joining);
        Assert.Equal(alone.Id, a.Id);
        Assert.Equal("aaaa0001", a.PadKey);

        var both = Assign(known, new[] { PadAWgi, PadBWgi }, new[] { PadAHid, PadBHid }, PadANode, PadBNode);
        Assert.Equal(2, both.Count);
        var a2 = both.Single(r => r.Match!.Value.Node.ContainerId == PadA);
        var b2 = both.Single(r => r.Match!.Value.Node.ContainerId == PadB);
        Assert.Equal((alone.Id, "aaaa0001", 77), (a2.Id, a2.PadKey, a2.Match!.Value.Node.Percent));
        Assert.Equal(("bbbb0002", 23), (b2.PadKey, b2.Match!.Value.Node.Percent));

        var afterLeave = Assert.Single(Assign(known, new[] { PadAWgi }, new[] { PadAHid }, PadANode));
        Assert.Equal(alone.Id, afterLeave.Id);

        var back = Assign(known, new[] { PadAWgi, PadBWgi }, new[] { PadAHid, PadBHid }, PadANode, PadBNode);
        Assert.Equal(new[] { a2.Id, b2.Id }.OrderBy(i => i), back.Select(r => r.Id).OrderBy(i => i));
    }

    [Fact]
    public void Row_ids_of_two_unknown_pads_stay_the_same_when_one_leaves()
    {
        var known = new XboxAssignState();
        var both = Assign(known, new[] { PadAWgi, PadBWgi }, new[] { PadAHid, PadBHid }, PadANode, PadBNode);
        var bId = both.Single(r => r.Match!.Value.Node.ContainerId == PadB).Id;
        var bAlone = Assert.Single(Assign(known, new[] { PadBWgi }, new[] { PadBHid }, PadBNode));
        Assert.Equal(bId, bAlone.Id);
    }

    [Fact]
    public void Both_pads_leaving_publishes_nothing()
    {
        Assert.Empty(Assign(new(), Array.Empty<XboxPad>(), Array.Empty<XboxHidNode>(), PadANode));
    }

    [Fact]
    public void Two_pads_of_one_model_without_bluetooth_keep_their_own_reports()
    {
        var rows = Assign(new(), new[] { PadAWgi, PadBWgi }, Array.Empty<XboxHidNode>());
        Assert.Equal(new[] { "aaaa0001", "bbbb0002" }, rows.Select(r => r.Id).OrderBy(i => i));
        Assert.All(rows, r => Assert.Null(r.Match));
    }

    [Fact]
    public void A_pad_whose_own_container_is_known_matches_directly()
    {
        var direct = new XboxPad("aaaa0001", 0x0B13, PadA);
        var rows = Assign(new(), new[] { direct, PadBWgi }, new[] { PadAHid, PadBHid }, PadANode, PadBNode);
        Assert.Equal(2, rows.Count);
        Assert.Equal(("aaaa0001", 77, "bluetooth-container"), (rows[0].PadKey, rows[0].Match!.Value.Node.Percent, rows[0].Match!.Value.Source));
        Assert.Equal(("bbbb0002", 23), (rows[1].PadKey, rows[1].Match!.Value.Node.Percent));
    }

    [Fact]
    public void A_pad_seen_before_its_bluetooth_battery_keeps_its_first_row_id()
    {
        var state = new XboxAssignState();
        var early = Assert.Single(Assign(state, new[] { PadAWgi }, new[] { PadAHid }));
        var later = Assert.Single(Assign(state, new[] { PadAWgi }, new[] { PadAHid }, PadANode));
        Assert.Equal(77, later.Match!.Value.Node.Percent);
        Assert.Equal(early.Id, later.Id);
        var withB = Assign(state, new[] { PadAWgi, PadBWgi }, new[] { PadAHid, PadBHid }, PadANode, PadBNode);
        Assert.Equal(early.Id, withB.Single(r => r.Match!.Value.Node.ContainerId == PadA).Id);
    }

    [Fact]
    public void A_wired_pad_keeps_its_own_report_beside_a_bluetooth_pad_of_the_same_model()
    {
        var wired = new XboxPad("cccc0003", 0x0B13, Guid.Empty, Wired: true);
        var rows = Assign(new(), new[] { wired, PadBWgi }, new[] { PadBHid }, PadBNode);
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.PadKey == "cccc0003" && r.Match is null && r.Id == "cccc0003");
        Assert.Contains(rows, r => r.PadKey == "bbbb0002" && r.Match!.Value.Node.Percent == 23);
    }

    [Fact]
    public void A_headset_container_or_other_model_is_not_a_pad_match()
    {
        Assert.Null(Assert.Single(Assign(new(), new[] { PadAWgi }, new[] { PadAHid }, Node(@"BTHENUM\DEV_H\1", Headset, 12))).Match);
        var other = new XboxPad("cccc0003", 0x0B12, Guid.Empty);
        Assert.Null(Assert.Single(Assign(new(), new[] { other }, new[] { PadAHid }, PadANode)).Match);
    }

    [Fact]
    public void A_usb_pad_of_the_same_model_without_a_bluetooth_container_does_not_block_the_match()
    {
        var usbHid = new XboxHidNode(@"HID\VID_045E&PID_0B13\7&1", Guid.Parse("44444444-4444-4444-4444-444444444444"));
        Assert.Equal(77, Assert.Single(Assign(new(), new[] { PadAWgi }, new[] { PadAHid, usbHid }, PadANode)).Match!.Value.Node.Percent);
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
