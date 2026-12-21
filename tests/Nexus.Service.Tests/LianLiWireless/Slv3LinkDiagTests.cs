using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Peripherals.LianLiWireless;
using Xunit;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3LinkDiagTests
{
    private const string Key = "811085E566E1";
    private static readonly byte[] Record = new byte[Slv3Protocol.RecordLength];
    private static readonly byte[] Reply = new byte[64];

    private static Slv3LinkDiag Up()
    {
        var d = new Slv3LinkDiag();
        d.OnLinkUp();
        return d;
    }

    private static List<string> Drain(Slv3LinkDiag d)
    {
        var lines = new List<string>();
        d.Drain(lines.Add);
        return lines;
    }

    private static void Poll(Slv3LinkDiag d, long t, bool present)
    {
        d.OnReply(t, Reply, 3, Slv3ReplyKind.Ok, present ? 1 : 0);
        if (present)
        {
            d.OnSeen(Key, t, Record, 4, 8);
        }
        d.EndPoll(t, gotList: true);
    }

    [Fact]
    public void Steady_state_writes_only_one_summary_line_per_chain_per_interval()
    {
        var d = Up();
        for (long t = 0; t <= 95_000; t += 300)
        {
            Poll(d, t, present: true);
        }

        var lines = Drain(d);
        Assert.Equal(3, lines.Count);
        Assert.All(lines, l => Assert.Contains(" SUM " + Key + " ", l));
    }

    [Fact]
    public void Summary_counts_polls_longest_gap_and_gap_thresholds()
    {
        var d = Up();
        Poll(d, 0, true);
        Poll(d, 1_000, true);
        Poll(d, 2_000, false);
        Poll(d, 4_500, true);   // gap 3500: over 2 s
        Poll(d, 5_000, true);
        Poll(d, 5_500, false);
        Poll(d, 16_000, true);  // gap 11000: over 2, 5 and 10 s
        Poll(d, 30_001, true);  // gap 14001 and crosses the summary boundary

        var sum = Assert.Single(Drain(d), l => l.Contains(" SUM "));
        Assert.Contains("polls=6/8", sum);
        Assert.Contains("maxgap=14001ms", sum);
        Assert.Contains("g2=3", sum);
        Assert.Contains("g5=2", sum);
        Assert.Contains("g10=2", sum);
        Assert.Contains("slot=4 ch=8", sum);
    }

    [Fact]
    public void Open_gap_counts_toward_the_summary_maximum()
    {
        var d = Up();
        Poll(d, 0, true);
        for (long t = 1_000; t <= 30_000; t += 1_000)
        {
            Poll(d, t, false);
        }

        var sum = Assert.Single(Drain(d), l => l.Contains(" SUM "));
        Assert.Contains("maxgap=30000ms", sum);
    }

    [Fact]
    public void Dump_fires_after_five_seconds_unseen_and_is_rate_limited_per_chain()
    {
        var d = Up();
        Poll(d, 0, true);
        for (long t = 500; t <= 5_000; t += 500)
        {
            Poll(d, t, false);
        }
        Assert.DoesNotContain(Drain(d), l => l.Contains(" DUMP "));

        Poll(d, 5_500, false);
        var lines = Drain(d);
        var header = Assert.Single(lines, l => l.Contains(" DUMP "));
        Assert.Contains("reason=unseen5s", header);
        Assert.Contains(lines, l => l.Contains(" CH ") && l.Contains("absent"));
        Assert.Contains(lines, l => l.Contains(" RX ") && l.Contains(" ok "));
        Assert.Contains(lines, l => l.Contains(" CHRAW "));
    }

    [Fact]
    public void Dump_fires_when_polls_return_no_list_at_all()
    {
        var d = Up();
        Poll(d, 0, true);
        for (long t = 500; t <= 6_000; t += 500)
        {
            d.EndPoll(t, gotList: false);
        }

        Assert.Single(Drain(d), l => l.Contains(" DUMP ") && l.Contains("reason=stall"));
    }

    [Fact]
    public void Chain_episode_dumps_once_however_long_it_lasts_then_writes_one_end_line()
    {
        var d = Up();
        Poll(d, 0, true);
        var lines = new List<string>();
        for (long t = 500; t <= 300_000; t += 500)
        {
            Poll(d, t, false);
            lines.AddRange(Drain(d).Where(l => !l.Contains(" SUM ")));
        }
        Assert.Single(lines, l => l.Contains(" DUMP "));

        Poll(d, 301_000, true);
        var end = Assert.Single(Drain(d), l => l.Contains(" EPISODE "));
        Assert.Contains("ended=recovered", end);
        Assert.Contains("duration=", end);
    }

    [Fact]
    public void Whole_dongle_stall_is_one_dump_for_all_chains_and_one_end_line()
    {
        var d = Up();
        const string other = "AABBCCDDEEFF";
        d.OnReply(0, Reply, 3, Slv3ReplyKind.Ok, 2);
        d.OnSeen(Key, 0, Record, 4, 8);
        d.OnSeen(other, 0, Record, 5, 9);
        d.EndPoll(0, gotList: true);

        var lines = new List<string>();
        var blindPolls = 0;
        for (long t = 1_000; t <= 40 * 60_000; t += 1_000)
        {
            d.OnReply(t, Reply, 2, Slv3ReplyKind.NoData, 0);
            d.EndPoll(t, gotList: true);
            blindPolls++;
            lines.AddRange(Drain(d).Where(l => !l.Contains(" SUM ")));
        }
        Assert.Single(lines, l => l.Contains(" DUMP "));
        Assert.Contains(lines, l => l.Contains("reason=stall") && l.Contains("chains=2"));
        Assert.Contains(lines, l => l.Contains("chain=" + Key) && l.Contains("unseen="));
        Assert.Contains(lines, l => l.Contains("chain=" + other) && l.Contains("unseen="));

        d.OnReply(2_500_000, Reply, 3, Slv3ReplyKind.Ok, 2);
        d.OnSeen(Key, 2_500_000, Record, 4, 8);
        d.OnSeen(other, 2_500_000, Record, 5, 9);
        d.EndPoll(2_500_000, gotList: true);
        var after = Drain(d).Where(l => !l.Contains(" SUM ")).ToList();
        var end = Assert.Single(after);
        Assert.Contains(" STALL ", end);
        Assert.Contains("ended=recovered", end);
        Assert.Contains("kind=nodata", end);
        Assert.Contains("polls=" + blindPolls, end);
    }

    [Fact]
    public void A_second_stall_after_recovery_gets_its_own_dump()
    {
        var d = Up();
        Poll(d, 0, true);
        var dumps = 0;
        for (var round = 0; round < 2; round++)
        {
            var start = 100_000L * (round + 1);
            for (long t = start; t <= start + 20_000; t += 1_000)
            {
                d.OnReply(t, Reply, 2, Slv3ReplyKind.Timeout, 0);
                d.EndPoll(t, gotList: true);
                dumps += Drain(d).Count(l => l.Contains(" DUMP "));
            }
            Poll(d, start + 30_000, true);
            Drain(d);
        }

        Assert.Equal(2, dumps);
    }

    [Fact]
    public void Drop_inside_a_chain_episode_still_dumps_in_full()
    {
        var d = Up();
        Poll(d, 0, true);
        Poll(d, 6_000, false);
        Drain(d);

        d.OnDropped(Key, 30_000);
        var lines = Drain(d);
        Assert.Single(lines, l => l.Contains(" DUMP ") && l.Contains("reason=drop"));
        Assert.Contains(lines, l => l.Contains(" CHRAW "));
        Assert.Contains(lines, l => l.Contains(" EPISODE ") && l.Contains("ended=drop"));
    }

    [Fact]
    public void Drop_always_dumps_and_reappearance_dumps_once_with_uploads_and_raw_replies()
    {
        var d = Up();
        Poll(d, 0, true);
        Poll(d, 5_500, false); // early dump uses the limiter
        d.OnUpload(Key, 5_000, Slv3UploadKind.Window, false, 480, 17, Slv3UploadReason.TxTimeout);
        Drain(d);

        d.OnDropped(Key, 30_000);
        var dropLines = Drain(d);
        Assert.Contains(dropLines, l => l.Contains(" DUMP ") && l.Contains("reason=drop"));
        Assert.Contains(dropLines, l => l.Contains(" UP ") && l.Contains("FAIL") && l.Contains("window=17") && l.Contains("reason=tx-timeout"));
        Assert.Contains(dropLines, l => l.Contains(" RXRAW "));

        Poll(d, 34_000, true);
        var back = Drain(d);
        Assert.Single(back, l => l.Contains(" DUMP ") && l.Contains("reason=reappeared"));
    }

    [Fact]
    public void Chain_ring_wraps_and_keeps_the_newest_entries()
    {
        var d = Up();
        var total = Slv3LinkDiag.ChainRingSize * 2 + 5;
        for (var i = 0; i < total; i++)
        {
            Poll(d, i * 10L, true);
        }
        d.OnDropped(Key, total * 10L);

        var ch = Drain(d).Single(l => l.Contains(" CH t="));
        Assert.Contains("x" + Slv3LinkDiag.ChainRingSize, ch);
        Assert.Contains($"t={(total - Slv3LinkDiag.ChainRingSize) * 10L - total * 10L}..", ch);
    }

    [Fact]
    public void Reply_ring_wraps_and_upload_ring_keeps_the_newest_entries()
    {
        var d = Up();
        Poll(d, 0, true);
        var total = Slv3LinkDiag.UploadRingSize + 7;
        for (var i = 0; i < total; i++)
        {
            d.OnUpload(Key, i, Slv3UploadKind.Frame, true, 1, -1, Slv3UploadReason.Ok);
        }
        for (var i = 0; i < Slv3LinkDiag.ReplyRingSize + 10; i++)
        {
            d.OnReply(1 + i, Reply, 2, Slv3ReplyKind.Ok, 1);
        }
        d.OnDropped(Key, 300);

        var lines = Drain(d);
        Assert.Equal(Slv3LinkDiag.UploadRingSize, lines.Count(l => l.Contains(" UP ")));
        Assert.Contains(lines, l => l.Contains(" RX ") && l.Contains($"x{Slv3LinkDiag.ReplyRingSize}"));
    }

    [Theory]
    [InlineData(@"USB\VID_05E3&PID_0610\5&2E9D8F&0&2", @"USB\VID_05E3&PID_0610\5&2E9D8F&0&2")]
    public void Generated_instance_ids_are_kept(string id, string expected) =>
        Assert.Equal(expected, Slv3LinkDiag.RedactInstanceId(id));

    [Fact]
    public void Serial_style_instance_ids_are_hashed()
    {
        var redacted = Slv3LinkDiag.RedactInstanceId(@"USB\VID_05E3&PID_0610\ABC123");
        Assert.DoesNotContain("ABC123", redacted);
        Assert.StartsWith(@"USB\VID_05E3&PID_0610\ser#", redacted);
    }

    [Fact]
    public void Usb_changes_log_once_and_resolve_the_parent_on_the_drain()
    {
        var d = new Slv3LinkDiag();
        d.StartWriter(System.IO.Path.GetTempPath() + "nexus-diag-unused-" + Guid.NewGuid().ToString("N"), p => @"USB\VID_1&PID_2\5&1&0&3");
        d.Dispose();
        var tx = new Slv3PortInfo { PortName = "tx-path", Role = Slv3DongleRole.Tx, Serial = "SECRET" };
        var rx = new Slv3PortInfo { PortName = "rx-path", Role = Slv3DongleRole.Rx };
        d.NoteUsb(tx, rx);
        d.NoteUsb(tx, rx);
        Assert.Empty(Drain(d));
        d.OnLinkUp();
        d.NoteUsb(tx, rx);

        var lines = Drain(d);
        var usb = Assert.Single(lines, l => l.Contains(" EVT usb tx="));
        Assert.DoesNotContain("SECRET", usb);
        Assert.Contains(lines, l => l.EndsWith(@"EVT usb-parent USB\VID_1&PID_2\5&1&0&3"));
    }

    [Fact]
    public void Rotation_keeps_the_configured_number_of_older_files_and_drops_the_rest()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nexus-diag-rot-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            for (var i = 1; i <= Slv3LinkDiag.RotatedFiles + 3; i++)
            {
                Slv3LinkDiag.AppendRotating(dir, "gen" + i + new string('x', 20) + "\n", 30);
            }

            var files = System.IO.Directory.GetFiles(dir).Select(System.IO.Path.GetFileName).OrderBy(n => n).ToArray();
            Assert.Equal(Slv3LinkDiag.RotatedFiles + 1, files.Length);
            Assert.All(files, n => Assert.True(Slv3LinkDiag.IsLogFileName(n!)));
            Assert.Contains("gen" + (Slv3LinkDiag.RotatedFiles + 3), System.IO.File.ReadAllText(System.IO.Path.Combine(dir, Slv3LinkDiag.FileName)));
            Assert.Contains("gen" + (Slv3LinkDiag.RotatedFiles + 2), System.IO.File.ReadAllText(System.IO.Path.Combine(dir, Slv3LinkDiag.RotatedFileName(1))));
            Assert.Contains("gen3", System.IO.File.ReadAllText(System.IO.Path.Combine(dir, Slv3LinkDiag.RotatedFileName(Slv3LinkDiag.RotatedFiles))));
        }
        finally
        {
            System.IO.Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_failed_rotation_keeps_the_batch_and_the_next_flush_writes_it()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nexus-diag-retry-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, Slv3LinkDiag.FileName), new string('a', 40));
            // A directory squatting on the first rotated name makes the move fail.
            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(dir, Slv3LinkDiag.RotatedFileName(1)));

            var held = Slv3LinkDiag.TryAppend(dir, "batch1\n", 30);
            Assert.Equal("batch1\n", held);

            System.IO.Directory.Delete(System.IO.Path.Combine(dir, Slv3LinkDiag.RotatedFileName(1)));
            Assert.Equal("", Slv3LinkDiag.TryAppend(dir, held + "batch2\n", 30));
            Assert.Contains("batch1\nbatch2\n", System.IO.File.ReadAllText(System.IO.Path.Combine(dir, Slv3LinkDiag.FileName)));
        }
        finally
        {
            System.IO.Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Retained_history_stays_within_the_bundle_budget()
    {
        Assert.InRange(Slv3LinkDiag.MaxFileBytes * (Slv3LinkDiag.RotatedFiles + 1), 1, Nexus.Service.Diagnostics.SupportBundleBuilder.DefaultLogBudgetBytes);
    }

    [Fact]
    public void Nothing_is_logged_before_the_first_connect_and_lock_events_need_a_live_link()
    {
        var d = new Slv3LinkDiag();
        d.Event("resume");
        d.EventWhileLinked("lock");
        d.OnReply(0, Reply, 3, Slv3ReplyKind.Ok, 0);
        d.EndPoll(0, gotList: true);
        Assert.Empty(Drain(d));

        d.OnLinkUp();
        d.EventWhileLinked("lock");
        Assert.Single(Drain(d), l => l.EndsWith("EVT lock"));
        d.OnLinkDown(1_000);
        d.EventWhileLinked("unlock");
        Assert.DoesNotContain(Drain(d), l => l.EndsWith("EVT unlock"));
    }

    [Fact]
    public void Link_down_closes_the_stall_and_episodes_and_a_returning_chain_dumps_as_reappeared()
    {
        var d = Up();
        Poll(d, 0, true);
        for (long t = 1_000; t <= 20_000; t += 1_000)
        {
            d.OnReply(t, Reply, 2, Slv3ReplyKind.NoData, 0);
            d.EndPoll(t, gotList: true);
        }
        Drain(d);

        d.OnLinkDown(21_000);
        var down = Drain(d);
        var end = Assert.Single(down, l => l.Contains(" STALL "));
        Assert.Contains("ended=disconnect", end);

        // Nothing left to summarize or dump for the gone chain.
        d.OnReply(80_000, Reply, 2, Slv3ReplyKind.NoData, 0);
        d.EndPoll(80_000, gotList: true);
        Assert.Empty(Drain(d));

        Poll(d, 90_000, true);
        Assert.Single(Drain(d), l => l.Contains(" DUMP ") && l.Contains("reason=reappeared"));
    }

    [Fact]
    public void Link_down_ends_a_chain_episode_once()
    {
        var d = Up();
        Poll(d, 0, true);
        Poll(d, 6_000, false);
        Drain(d);

        d.OnLinkDown(10_000);
        d.OnLinkDown(11_000);
        var end = Assert.Single(Drain(d), l => l.Contains(" EPISODE "));
        Assert.Contains("ended=disconnect", end);
    }

    [Fact]
    public void A_stall_does_not_re_dump_or_silently_end_a_chain_that_already_has_its_own_episode()
    {
        var d = Up();
        const string b = "AABBCCDDEEFF";
        void Reply2(long t, Slv3ReplyKind kind, bool seeA, bool seeB)
        {
            d.OnReply(t, Reply, 2, kind, (seeA ? 1 : 0) + (seeB ? 1 : 0));
            if (seeA)
            {
                d.OnSeen(Key, t, Record, 4, 8);
            }
            if (seeB)
            {
                d.OnSeen(b, t, Record, 5, 9);
            }
            d.EndPoll(t, gotList: true);
        }

        Reply2(0, Slv3ReplyKind.Ok, true, true);
        var lines = new List<string>();
        for (long t = 1_000; t <= 7_000; t += 1_000)
        {
            Reply2(t, Slv3ReplyKind.Ok, false, true); // A missing, B fine: A's own dump
            lines.AddRange(Drain(d));
        }
        for (long t = 8_000; t <= 30_000; t += 1_000)
        {
            Reply2(t, Slv3ReplyKind.NoData, false, false); // dongle blind: B crosses the threshold, one stall dump
            lines.AddRange(Drain(d));
        }
        Reply2(31_000, Slv3ReplyKind.Ok, false, true); // B returns: stall ends
        lines.AddRange(Drain(d));
        for (long t = 32_000; t <= 50_000; t += 1_000)
        {
            Reply2(t, Slv3ReplyKind.Ok, false, true);
            lines.AddRange(Drain(d));
        }
        Reply2(51_000, Slv3ReplyKind.Ok, true, true); // A returns
        lines.AddRange(Drain(d));

        Assert.Equal(2, lines.Count(l => l.Contains(" DUMP ")));
        Assert.Single(lines, l => l.Contains(" STALL "));
        var ep = Assert.Single(lines, l => l.Contains(" EPISODE " + Key));
        Assert.Contains("ended=recovered", ep);
        Assert.DoesNotContain(lines, l => l.Contains(" EPISODE " + b));
    }

    [Fact]
    public void A_listed_reply_missing_every_tracked_chain_is_one_stall_not_a_dump_per_chain()
    {
        var d = Up();
        const string b = "AABBCCDDEEFF";
        d.OnReply(0, Reply, 3, Slv3ReplyKind.Ok, 2);
        d.OnSeen(Key, 0, Record, 4, 8);
        d.OnSeen(b, 0, Record, 5, 9);
        d.EndPoll(0, gotList: true);

        var lines = new List<string>();
        for (long t = 1_000; t <= 120_000; t += 1_000)
        {
            d.OnReply(t, Reply, 3, Slv3ReplyKind.Ok, 1); // only a master record is listed
            d.EndPoll(t, gotList: true);
            lines.AddRange(Drain(d));
        }

        var dump = Assert.Single(lines, l => l.Contains(" DUMP "));
        Assert.Contains("reason=stall", dump);
    }

    [Fact]
    public void A_failed_handle_recovery_records_a_nohandle_reply_kind()
    {
        var d = Up();
        Poll(d, 0, true);
        for (long t = 1_000; t <= 7_000; t += 1_000)
        {
            d.OnReply(t, default, 0, Slv3ReplyKind.NoHandle, 0);
            d.EndPoll(t, gotList: false);
        }

        var lines = Drain(d);
        Assert.Contains(lines, l => l.Contains(" DUMP ") && l.Contains("kind=nohandle"));
        Assert.Contains(lines, l => l.Contains(" RX ") && l.Contains(" nohandle "));
    }

    [Fact]
    public void Stall_dump_leaves_out_a_chain_that_already_has_its_own_episode()
    {
        var d = Up();
        const string b = "AABBCCDDEEFF";
        d.OnReply(0, Reply, 3, Slv3ReplyKind.Ok, 2);
        d.OnSeen(Key, 0, Record, 4, 8);
        d.OnSeen(b, 0, Record, 5, 9);
        d.EndPoll(0, gotList: true);
        var lines = new List<string>();
        for (long t = 1_000; t <= 7_000; t += 1_000)
        {
            d.OnReply(t, Reply, 3, Slv3ReplyKind.Ok, 1);
            d.OnSeen(b, t, Record, 5, 9);
            d.EndPoll(t, gotList: true);
        }
        for (long t = 8_000; t <= 20_000; t += 1_000)
        {
            d.OnReply(t, Reply, 2, Slv3ReplyKind.NoData, 0);
            d.EndPoll(t, gotList: true);
        }
        lines.AddRange(Drain(d));

        var stall = Assert.Single(lines, l => l.Contains("reason=stall"));
        Assert.Contains("chains=1", stall);
        Assert.DoesNotContain(lines, l => l.Contains(" D2 chain=" + Key));
    }

    [Fact]
    public void Queued_dumps_are_capped_separately_and_the_drop_is_reported()
    {
        var d = Up();
        Poll(d, 0, true);
        const int total = 3 * Slv3Protocol.MaxSlot;
        for (var i = 0; i < total; i++)
        {
            var key = "A0000000" + i.ToString("X4");
            d.OnSeen(key, 0, Record, 1, 1);
            d.OnDropped(key, 31_000);
        }

        var lines = Drain(d);
        Assert.Equal(2 * Slv3Protocol.MaxSlot, lines.Count(l => l.Contains(" DUMP ")));
        Assert.Single(lines, l => l.Contains("EVT dropped-dumps " + Slv3Protocol.MaxSlot));
    }

    [Fact]
    public void A_full_slot_count_of_chains_reappearing_in_one_poll_all_get_dumps()
    {
        var d = Up();
        var keys = Enumerable.Range(0, Slv3Protocol.MaxSlot).Select(i => "B0000000" + i.ToString("X4")).ToList();
        d.OnReply(0, Reply, 3, Slv3ReplyKind.Ok, keys.Count);
        foreach (var k in keys)
        {
            d.OnSeen(k, 0, Record, 1, 1);
        }
        d.EndPoll(0, gotList: true);
        d.OnLinkDown(1_000);
        Drain(d);

        d.OnReply(5_000, Reply, 3, Slv3ReplyKind.Ok, keys.Count);
        foreach (var k in keys)
        {
            d.OnSeen(k, 5_000, Record, 1, 1);
        }
        d.EndPoll(5_000, gotList: true);

        var lines = Drain(d);
        Assert.Equal(keys.Count, lines.Count(l => l.Contains(" DUMP ") && l.Contains("reason=reappeared")));
        Assert.DoesNotContain(lines, l => l.Contains("dropped-dumps"));
    }

    private static byte[] RecordWith(uint counter, byte rpmHi, byte rpmLo, uint idx)
    {
        var r = new byte[Slv3Protocol.RecordLength];
        r[14] = (byte)(counter >> 24);
        r[15] = (byte)(counter >> 16);
        r[16] = (byte)(counter >> 8);
        r[17] = (byte)counter;
        r[20] = (byte)(idx >> 24);
        r[21] = (byte)(idx >> 16);
        r[22] = (byte)(idx >> 8);
        r[23] = (byte)idx;
        r[28] = rpmHi;
        r[29] = rpmLo;
        return r;
    }

    [Fact]
    public void Describe_record_reads_the_counter_masked_rpm_and_idx()
    {
        var rec = RecordWith(0x0102A0B0, 0xF1, 0x2C, 0x00000000);
        Assert.Equal("cnt=0102A0B0 rpm=300,0,0,0 idx=00000000", Slv3LinkDiag.DescribeRecord(rec));
    }

    [Fact]
    public void Stuck_dumps_are_spaced_per_chain_with_the_first_full_and_the_rest_lean()
    {
        var d = Up();
        var stuck = new List<(string Mac, long StuckMs)> { (Key, 3_000) };
        var lines = new List<string>();
        for (long t = 0; t <= 600_000; t += 1_000)
        {
            d.OnReply(t, Reply, 3, Slv3ReplyKind.Ok, 1);
            d.OnSeen(Key, t, RecordWith((uint)t, 0, 0, 0), 4, 8);
            d.EndPoll(t, gotList: true);
            d.OnStuck(t, stuck);
            lines.AddRange(Drain(d));
        }
        var headers = lines.Where(l => l.Contains(" DUMP ")).ToList();
        // Fast spacing until the episode's dump budget is spent, then slow spacing.
        var expected = Slv3LinkDiag.StuckDumpsFast + (int)((600_000 - (Slv3LinkDiag.StuckDumpsFast - 1) * Slv3LinkDiag.StuckDumpFastMs) / Slv3LinkDiag.StuckDumpSlowMs);
        Assert.Equal(expected, headers.Count);
        Assert.All(headers, h => Assert.Contains("reason=stuck stuckMs=3000 stuckChains=1", h));
        // A full dump at the start and one more once the full-dump spacing has passed.
        Assert.Equal(2, headers.Count(h => !h.EndsWith(" lean")));
        Assert.Equal(headers.Count - 2, headers.Count(h => h.EndsWith(" lean")));
        Assert.All(lines.Where(l => l.Contains(" CHRAW ")), l => Assert.Matches(@"cnt=[0-9A-F]{8} rpm=\d+,\d+,\d+,\d+ idx=[0-9A-F]{8} ", l));
        Assert.Equal(lines.Count(l => l.Contains(" CHRAW ")), lines.Count(l => l.Contains(" CHRAW ") && l.Contains("cnt=")));
    }

    [Fact]
    public void Stuck_dump_spacing_survives_the_chain_leaving_and_re_entering_the_list()
    {
        var d = Up();
        var stuck = new List<(string Mac, long StuckMs)> { (Key, 3_000) };
        Poll(d, 0, true);
        d.OnStuck(0, stuck);
        d.OnStuck(1_000, new List<(string Mac, long StuckMs)>());
        d.OnStuck(2_000, stuck);
        Assert.Single(Drain(d), l => l.Contains(" DUMP "));

        d.OnStuck(4_000, new List<(string Mac, long StuckMs)>());
        d.OnStuck(4_500, stuck);
        Assert.DoesNotContain(Drain(d), l => l.Contains(" DUMP "));

        d.OnStuck(5_000, stuck);
        var again = Assert.Single(Drain(d), l => l.Contains(" DUMP "));
        Assert.EndsWith(" lean", again);
    }

    [Fact]
    public void Stuck_dumps_of_many_chains_share_one_limit()
    {
        const int Hours = 2;
        const long MaxBytesPerDay = 12_000_000;
        var d = Up();
        var stuck = Enumerable.Range(0, 8).Select(i => ($"811085E566{i:X2}", 3_000L)).ToList();
        var reply = new byte[Slv3Protocol.PageLength];
        long bytes = 0;
        var headers = new List<string>();
        for (long t = 0; t < Hours * 3_600_000L; t += 360)
        {
            d.OnReply(t, reply, 3, Slv3ReplyKind.Ok, 8);
            foreach (var (mac, _) in stuck)
            {
                d.OnSeen(mac, t, Record, 4, 8);
                if (t % 1_080 == 0) d.OnUpload(mac, t, Slv3UploadKind.Window, true, 90, t, Slv3UploadReason.Ok);
            }
            d.EndPoll(t, gotList: true);
            d.OnStuck(t, stuck);
            foreach (var l in Drain(d).Where(l => !l.Contains(" SUM ")))
            {
                bytes += l.Length + 1;
                if (l.Contains(" DUMP ")) headers.Add(l);
            }
        }

        Assert.All(headers, h => Assert.Contains("reason=stuck", h));
        Assert.True(headers.Count(h => !h.EndsWith(" lean")) > 1);
        Assert.True(bytes * 24 / Hours < MaxBytesPerDay, $"{bytes * 24 / Hours} bytes a day");
    }
}
