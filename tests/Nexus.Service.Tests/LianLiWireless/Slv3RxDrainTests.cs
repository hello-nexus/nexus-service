using System;
using System.Collections.Generic;
using Nexus.Service.Peripherals.LianLiWireless;
using Xunit;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3RxDrainTests
{
    private const int PagePackets = 7;

    // A device pipe holding the packets of one reply; ReadLikeTransport mirrors RfRead's early stop on a leading 00 packet.
    private sealed class Pipe
    {
        public readonly Queue<byte[]> Packets = new();

        public static Pipe FullPage(bool zeroLedFirst = false)
        {
            var pipe = new Pipe();
            for (var i = 0; i < PagePackets; i++)
            {
                pipe.Packets.Enqueue(Packet(i == 0 && zeroLedFirst ? (byte)0 : (byte)0x10));
            }
            return pipe;
        }

        public static byte[] Packet(byte first)
        {
            var p = new byte[64];
            p[0] = first;
            p[1] = 1;
            return p;
        }

        public bool TryReadStale() => Packets.TryDequeue(out _);

        // RfRead: a first packet opening with 0 is returned alone, otherwise every packet is consumed.
        public void ReadLikeTransport()
        {
            if (Packets.Count == 0)
            {
                return;
            }
            var first = Packets.Dequeue();
            if (first[0] == 0)
            {
                return;
            }
            while (Packets.Count > 0)
            {
                Packets.Dequeue();
            }
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(6, 6)]
    [InlineData(16, 16)]
    [InlineData(40, 16)]
    public void Drain_reads_leftover_packets_up_to_the_cap(int queued, int expected)
    {
        var pipe = new Pipe();
        for (var i = 0; i < queued; i++)
        {
            pipe.Packets.Enqueue(Pipe.Packet(0x10));
        }
        Assert.Equal(expected, new Slv3RxDrain(_ => { }).Drain(pipe.TryReadStale));
    }

    [Fact]
    public void Full_page_read_leaves_nothing_to_drain()
    {
        var pipe = Pipe.FullPage();
        pipe.ReadLikeTransport();
        Assert.Equal(0, new Slv3RxDrain(_ => { }).Drain(pipe.TryReadStale));
    }

    [Fact]
    public void Mid_page_first_packet_leaves_the_rest_of_the_page_to_drain()
    {
        // The read starts on a continuation packet (leading 00) and stops, so the remaining packets stay queued.
        var pipe = Pipe.FullPage(zeroLedFirst: true);
        pipe.ReadLikeTransport();
        Assert.Equal(PagePackets - 1, new Slv3RxDrain(_ => { }).Drain(pipe.TryReadStale));
    }

    [Fact]
    public void All_zero_single_packet_reply_leaves_nothing_to_drain()
    {
        var pipe = new Pipe();
        pipe.Packets.Enqueue(Pipe.Packet(0));
        pipe.ReadLikeTransport();
        Assert.Equal(0, new Slv3RxDrain(_ => { }).Drain(pipe.TryReadStale));
    }

    [Fact]
    public void Hour_flip_flushes_the_counters_of_the_arm_that_ended()
    {
        var lines = new List<string>();
        var drain = new Slv3RxDrain(lines.Add);
        var t = new DateTime(2026, 12, 7, 4, 59, 0, DateTimeKind.Utc);
        drain.ShouldDrain(t);
        drain.NotePoll(1_000, 3, true);
        drain.NotePoll(2_000, 0, true);

        drain.ShouldDrain(t.AddMinutes(1));
        drain.NotePoll(3_000, 0, false);
        drain.NotePoll(63_000, 0, false);

        Assert.Equal(4, lines.Count);
        Assert.Contains("on polls=2 withLeftovers=1 drainedPackets=3", lines[1]);
        Assert.Equal("[slv3-rx-drain] off (hour ab)", lines[2]);
        Assert.Contains("off polls=2 withLeftovers=0", lines[3]);
    }

    [Fact]
    public void A_failed_drain_timeout_is_logged_at_most_once_a_minute_and_counted_apart()
    {
        var lines = new List<string>();
        var drain = new Slv3RxDrain(lines.Add);
        drain.NoteDrainFailed(1_000, 5);
        drain.NoteDrainFailed(2_000, 5);
        Assert.Single(lines);
        drain.NoteDrainFailed(62_000, 5);
        Assert.Equal(2, lines.Count);

        drain.NotePoll(63_000, 0, true);
        drain.NotePoll(130_000, 0, true);
        Assert.Contains(lines, l => l.Contains("undrained=3"));
    }

    [Fact]
    public void Minute_line_counts_polls_polls_with_leftovers_and_packets()
    {
        var lines = new List<string>();
        var drain = new Slv3RxDrain(lines.Add);
        drain.NotePoll(1_000, 0, true);
        drain.NotePoll(2_000, 5, true);
        drain.NotePoll(3_000, 2, true);
        Assert.Empty(lines);

        drain.NotePoll(61_000, 0, true);

        var line = Assert.Single(lines);
        Assert.Contains("polls=4 withLeftovers=2 drainedPackets=7", line);
    }

    [Fact]
    public void Minute_line_resets_counters()
    {
        var lines = new List<string>();
        var drain = new Slv3RxDrain(lines.Add);
        drain.NotePoll(0, 3, true);
        drain.NotePoll(60_000, 0, true);
        drain.NotePoll(120_000, 0, true);

        Assert.Equal(2, lines.Count);
        Assert.Contains("polls=1 withLeftovers=0 drainedPackets=0", lines[1]);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(13, false)]
    [InlineData(22, true)]
    [InlineData(23, false)]
    public void Drain_is_on_during_even_utc_hours(int hour, bool expected)
    {
        Assert.Equal(expected, Slv3RxDrain.IsEnabledAt(new DateTime(2026, 12, 7, hour, 30, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void Switch_logs_at_start_and_at_each_hour_flip_only()
    {
        var lines = new List<string>();
        var drain = new Slv3RxDrain(lines.Add);
        var t = new DateTime(2026, 12, 7, 4, 59, 0, DateTimeKind.Utc);

        Assert.True(drain.ShouldDrain(t));
        Assert.True(drain.ShouldDrain(t.AddSeconds(30)));
        Assert.False(drain.ShouldDrain(t.AddMinutes(1)));
        Assert.False(drain.ShouldDrain(t.AddMinutes(30)));
        Assert.True(drain.ShouldDrain(t.AddMinutes(61)));

        Assert.Equal(
            new[] { "[slv3-rx-drain] on (hour ab)", "[slv3-rx-drain] off (hour ab)", "[slv3-rx-drain] on (hour ab)" },
            lines);
    }

    [Fact]
    public void A_period_with_only_failures_is_flushed_at_the_hour_flip()
    {
        var lines = new List<string>();
        var drain = new Slv3RxDrain(lines.Add);
        var t = new DateTime(2026, 12, 7, 4, 59, 0, DateTimeKind.Utc);
        drain.ShouldDrain(t);
        drain.NoteDrainFailed(1_000, 5);
        drain.ShouldDrain(t.AddMinutes(1));

        Assert.Contains(lines, l => l.Contains("on polls=0") && l.Contains("undrained=1"));
    }
}
