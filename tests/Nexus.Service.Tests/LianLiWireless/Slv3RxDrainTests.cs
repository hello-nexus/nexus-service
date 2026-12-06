using System;
using System.Collections.Generic;
using Nexus.Service.Peripherals.LianLiWireless;
using Xunit;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3RxDrainTests
{
    // Feeds a fixed packet queue to Drain: true while a packet remains, like a ReadPipe that returns data.
    private static int DrainQueue(Slv3RxDrain drain, int queued)
    {
        var left = queued;
        return drain.Drain(() => left-- > 0);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(6, 6)]
    [InlineData(16, 16)]
    [InlineData(40, 16)]
    public void Drain_reads_leftover_packets_up_to_the_cap(int queued, int expected)
    {
        Assert.Equal(expected, DrainQueue(new Slv3RxDrain(_ => { }), queued));
    }

    [Fact]
    public void Full_page_read_leaves_nothing_to_drain()
    {
        Assert.Equal(0, DrainQueue(new Slv3RxDrain(_ => { }), 0));
    }

    [Fact]
    public void Mid_page_first_packet_leaves_the_page_tail()
    {
        // A read that stopped on page packet 1 leaves packets 2..6 queued.
        Assert.Equal(5, DrainQueue(new Slv3RxDrain(_ => { }), 5));
    }

    [Fact]
    public void All_zero_single_packet_reply_leaves_nothing()
    {
        Assert.Equal(0, DrainQueue(new Slv3RxDrain(_ => { }), 0));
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
}
