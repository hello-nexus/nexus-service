using System;
using System.Collections.Generic;
using Nexus.Service.Peripherals.BulkPanels;
using Xunit;

namespace Nexus.Service.Tests.BulkPanels;

public class ZMatricesTouchTests
{
    internal static byte[] V1(byte track, TouchPhase phase, ushort x, ushort y) => new byte[]
    {
        0xAE, track, (byte)phase, 0x02, 0x1C, 0x04, 0x60, (byte)(x >> 8), (byte)x, (byte)(y >> 8), (byte)y,
    };

    private static byte[] V2(byte track, TouchPhase phase, ushort x, ushort y, bool corrupt = false)
    {
        var p = new byte[] { 0xAE, 0x5A, 0x02, (byte)phase, track, 0, 0x02, 0x1C, 0x04, 0x60, (byte)(x >> 8), (byte)x, (byte)(y >> 8), (byte)y, 0, 0 };
        byte xor = 0;
        for (int i = 0; i < 15; i++)
        {
            xor ^= p[i];
        }
        p[15] = corrupt ? (byte)(xor ^ 1) : xor;
        return p;
    }

    [Fact]
    public void Parses_both_layouts_between_status_tokens()
    {
        var parser = new ZMatricesTouchParser();
        var reports = new List<ZMatricesTouchReport>();

        parser.Feed("IDL"u8, reports);
        parser.Feed(V1(0, TouchPhase.Down, 100, 200), reports);
        parser.Feed(V2(1, TouchPhase.Move, 300, 400), reports);

        Assert.Equal(new[]
        {
            new ZMatricesTouchReport(0, TouchPhase.Down, 100, 200, 540, 1120),
            new ZMatricesTouchReport(1, TouchPhase.Move, 300, 400, 540, 1120),
        }, reports);
    }

    [Fact]
    public void A_packet_split_across_reads_is_reassembled()
    {
        var parser = new ZMatricesTouchParser();
        var reports = new List<ZMatricesTouchReport>();
        var packet = V2(0, TouchPhase.Up, 5, 6);

        parser.Feed(packet.AsSpan(0, 7), reports);
        Assert.Empty(reports);
        parser.Feed(packet.AsSpan(7), reports);

        Assert.Equal(new ZMatricesTouchReport(0, TouchPhase.Up, 5, 6, 540, 1120), Assert.Single(reports));
    }

    [Fact]
    public void A_v2_packet_with_a_bad_checksum_is_dropped()
    {
        var parser = new ZMatricesTouchParser();
        var reports = new List<ZMatricesTouchReport>();

        parser.Feed(V2(0, TouchPhase.Down, 5, 6, corrupt: true), reports);

        Assert.Empty(reports);
    }

    [Fact]
    public void Portrait_glass_coordinates_turn_onto_the_landscape_frame()
    {
        Assert.True(ZMatricesTouchParser.TryMapToFrame(new ZMatricesTouchReport(0, TouchPhase.Down, 0, 0, 540, 1120), 1120, 540, out int x, out int y));
        Assert.Equal((0, 539), (x, y));
        Assert.True(ZMatricesTouchParser.TryMapToFrame(new ZMatricesTouchReport(0, TouchPhase.Down, 539, 1119, 540, 1120), 1120, 540, out x, out y));
        Assert.Equal((1119, 0), (x, y));
        Assert.False(ZMatricesTouchParser.TryMapToFrame(new ZMatricesTouchReport(0, TouchPhase.Down, 540, 10, 540, 1120), 1120, 540, out _, out _));
    }

    // Captured off a MAX E87: its glass is shorter than the span it declares, so X is scaled.
    private static readonly byte[] MaxE87Down = Convert.FromHexString("AE5A0202004701E00500004F04C701DA");
    private static readonly byte[] MaxE87Up = Convert.FromHexString("AE5A0201001801E00500FFFFFFFF000B");

    [Fact]
    public void A_max_e87_report_declares_its_span_and_scales_onto_its_frame()
    {
        var parser = new ZMatricesTouchParser();
        var reports = new List<ZMatricesTouchReport>();

        parser.Feed(MaxE87Down, reports);
        parser.Feed(MaxE87Up, reports);

        Assert.Equal(2, reports.Count);
        Assert.Equal(new ZMatricesTouchReport(0, TouchPhase.Down, 79, 1223, 480, 1280), reports[0]);
        Assert.True(ZMatricesTouchParser.TryMapToFrame(reports[0], 1280, 440, out int x, out int y));
        Assert.Equal((1223, 367), (x, y));
        Assert.Equal(TouchPhase.Up, reports[1].Phase);
        Assert.False(ZMatricesTouchParser.TryMapToFrame(reports[1], 1280, 440, out _, out _));
    }

    [Fact]
    public void The_max_e87_span_edges_reach_the_frame_edges()
    {
        Assert.True(ZMatricesTouchParser.TryMapToFrame(new ZMatricesTouchReport(0, TouchPhase.Move, 479, 1279, 480, 1280), 1280, 440, out int x, out int y));
        Assert.Equal((1279, 0), (x, y));
        Assert.True(ZMatricesTouchParser.TryMapToFrame(new ZMatricesTouchReport(0, TouchPhase.Move, 0, 0, 480, 1280), 1280, 440, out x, out y));
        Assert.Equal((0, 439), (x, y));
        Assert.False(ZMatricesTouchParser.TryMapToFrame(new ZMatricesTouchReport(0, TouchPhase.Move, 480, 0, 480, 1280), 1280, 440, out _, out _));
    }

    // Captured off an LMK100 before it was flashed to firmware 1.0.3 (both firmwares report bcdDevice 1003), streamed at a
    // half turn, tapped at each corner as its user sees it: the v2 layout with version byte 03.
    private static readonly byte[] Lmk100TopLeftDown = Convert.FromHexString("AE5A0302000401E00500005004D30597");
    private static readonly byte[] Lmk100TopLeftUp = Convert.FromHexString("AE5A030100BE01E00500005004D3042F");
    private static readonly byte[] Lmk100TopRightDown = Convert.FromHexString("AE5A030200BF01E00500002C002605A1");
    private static readonly byte[] Lmk100BottomRightDown = Convert.FromHexString("AE5A0302001A01E0050001B60032058B");
    private static readonly byte[] Lmk100BottomLeftDown = Convert.FromHexString("AE5A0302004601E0050001CC04C90552");

    [Fact]
    public void An_lmk100_v3_report_parses_like_v2_and_keeps_its_up_position()
    {
        var parser = new ZMatricesTouchParser();
        var reports = new List<ZMatricesTouchReport>();

        parser.Feed(Lmk100TopLeftDown, reports);
        parser.Feed(Lmk100TopLeftUp, reports);

        Assert.Equal(new[]
        {
            new ZMatricesTouchReport(0, TouchPhase.Down, 80, 1235, 480, 1280),
            new ZMatricesTouchReport(0, TouchPhase.Up, 80, 1235, 480, 1280),
        }, reports);
    }

    [Fact]
    public void Lmk100_corner_taps_land_in_the_matching_corners_through_a_half_turn()
    {
        var parser = new ZMatricesTouchParser();
        var output = new List<PanelTouchReport>();

        foreach (var packet in new[] { Lmk100TopLeftDown, Lmk100TopRightDown, Lmk100BottomRightDown, Lmk100BottomLeftDown })
        {
            parser.Decode(packet, 1280, 440, output);
        }

        Assert.All(output, r => Assert.True(r.Mapped));
        var onContent = output.ConvertAll(r => Nexus.Service.Peripherals.PixelFormats.BgraOrientation.MapToSource(
            r.X, r.Y, 1280, 440, 180, mirror: false));
        Assert.Equal(new[] { (44, 73), (1241, 40), (1229, 401), (54, 421) }, onContent);
    }

    [Fact]
    public void Lmk100_taps_on_firmware_1_0_3_land_where_they_were_tapped_at_rotation_0()
    {
        // Captured off an LMK100 on firmware 1.0.3 streamed at rotation 0: top-left, top-right, bottom-right, bottom-left, center.
        var taps = new[]
        {
            "AE5A030200BE01E00500018B00340110", "AE5A030200D401E0050001B804C601BF", "AE5A030200EF01E00500002F04CB011F",
            "AE5A0302000E01E00500003C00170135", "AE5A0302002701E0050000E0026901BC",
        };
        var parser = new ZMatricesTouchParser();
        var output = new List<PanelTouchReport>();

        foreach (var tap in taps)
        {
            parser.Decode(Convert.FromHexString(tap), 1280, 440, output);
        }

        Assert.Equal(taps.Length, output.Count);
        Assert.All(output, r => Assert.True(r.Mapped));
        var onContent = output.ConvertAll(r => Nexus.Service.Peripherals.PixelFormats.BgraOrientation.MapToSource(
            r.X, r.Y, 1280, 440, Nexus.Service.Panel.PanelRotation.DefaultFor(new() { Family = ZMatricesModel.Lmk100.HandlerId, Surface = "lcd-wide", CssWidth = 1280, CssHeight = 440 }), mirror: false));
        Assert.Equal(new[] { (52, 77), (1222, 36), (1227, 396), (23, 384), (617, 234) }, onContent);
    }

    [Fact]
    public void An_unknown_v2_family_version_is_dropped()
    {
        var parser = new ZMatricesTouchParser();
        var reports = new List<ZMatricesTouchReport>();
        var packet = (byte[])Lmk100TopLeftDown.Clone();
        packet[2] = 0x04;
        byte xor = 0;
        for (int i = 0; i < 15; i++)
        {
            xor ^= packet[i];
        }
        packet[15] = xor;

        parser.Feed(packet, reports);

        Assert.Empty(reports);
    }

    [Fact]
    public void Contacts_follow_down_move_up()
    {
        var tracker = new TouchContactTracker();
        var output = new List<TouchContactTracker.Injection>();

        tracker.Apply(0, TouchPhase.Move, 10, 10, mapped: true, output);
        tracker.Apply(0, TouchPhase.Move, 10, 10, mapped: true, output);
        tracker.Apply(0, TouchPhase.Move, 12, 10, mapped: true, output);
        tracker.Apply(0, TouchPhase.Up, 0, 0, mapped: false, output);
        tracker.Apply(0, TouchPhase.Up, 0, 0, mapped: false, output);

        Assert.Equal(new[]
        {
            new TouchContactTracker.Injection(1, TouchPhase.Down, 10, 10),
            new TouchContactTracker.Injection(1, TouchPhase.Move, 12, 10),
            new TouchContactTracker.Injection(1, TouchPhase.Up, 12, 10),
        }, output);
    }

    [Fact]
    public void A_second_down_releases_the_stale_contact_first()
    {
        var tracker = new TouchContactTracker();
        var output = new List<TouchContactTracker.Injection>();

        tracker.Apply(2, TouchPhase.Down, 1, 1, mapped: true, output);
        tracker.Apply(2, TouchPhase.Down, 5, 5, mapped: true, output);
        tracker.ReleaseAll(output);

        Assert.Equal(new[]
        {
            new TouchContactTracker.Injection(3, TouchPhase.Down, 1, 1),
            new TouchContactTracker.Injection(3, TouchPhase.Up, 1, 1),
            new TouchContactTracker.Injection(3, TouchPhase.Down, 5, 5),
            new TouchContactTracker.Injection(3, TouchPhase.Up, 5, 5),
        }, output);
    }
}
