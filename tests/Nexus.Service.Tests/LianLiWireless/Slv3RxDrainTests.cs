using System;
using System.Collections.Generic;
using Nexus.Service.Peripherals.LianLiWireless;
using Xunit;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3RxDrainTests
{
    // A device pipe holding leftover packets.
    private sealed class Pipe
    {
        public readonly Queue<byte[]> Packets = new();

        public static byte[] Packet(byte first)
        {
            var p = new byte[64];
            p[0] = first;
            p[1] = 1;
            return p;
        }

        public bool TryReadStale() => Packets.TryDequeue(out _);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(6, 6)]
    [InlineData(21, 21)]
    [InlineData(40, 21)]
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
    public void A_failed_drain_timeout_is_logged_at_most_once_a_minute_and_counted_apart()
    {
        var lines = new List<string>();
        var drain = new Slv3RxDrain(lines.Add);
        drain.NoteDrainFailed(1_000, 5);
        drain.NoteDrainFailed(2_000, 5);
        Assert.Single(lines);
        drain.NotePoll(30_000, 0);
        drain.NoteDrainFailed(62_000, 5);

        Assert.Equal(
            new[]
            {
                "[slv3-rx-drain] could not set the rx read timeout (5), undrained polls in the current period: 1",
                "[slv3-rx-drain] could not set the rx read timeout (5), undrained polls in the current period: 3",
                "[slv3-rx-drain] polls=1 withLeftovers=0 drainedPackets=0 undrained=3 in 61000 ms",
            },
            lines);
    }

    [Fact]
    public void Minute_line_counts_polls_polls_with_leftovers_and_packets()
    {
        var lines = new List<string>();
        var drain = new Slv3RxDrain(lines.Add);
        drain.NotePoll(1_000, 0);
        drain.NotePoll(2_000, 5);
        drain.NotePoll(3_000, 2);
        Assert.Empty(lines);

        drain.NotePoll(61_000, 0);

        Assert.Equal("[slv3-rx-drain] polls=4 withLeftovers=2 drainedPackets=7 undrained=0 in 60000 ms", Assert.Single(lines));
    }

    [Fact]
    public void Minute_line_resets_counters()
    {
        var lines = new List<string>();
        var drain = new Slv3RxDrain(lines.Add);
        drain.NotePoll(0, 3);
        drain.NotePoll(60_000, 0);
        drain.NotePoll(70_000, 1);
        drain.NotePoll(120_000, 0);

        Assert.Equal(2, lines.Count);
        Assert.Equal("[slv3-rx-drain] polls=2 withLeftovers=1 drainedPackets=1 undrained=0 in 60000 ms", lines[1]);
    }

    [Fact]
    public void A_clean_minute_logs_nothing()
    {
        var lines = new List<string>();
        var drain = new Slv3RxDrain(lines.Add);
        for (var t = 0L; t <= 180_000; t += 500)
        {
            drain.NotePoll(t, 0);
        }
        Assert.Empty(lines);
    }
}
