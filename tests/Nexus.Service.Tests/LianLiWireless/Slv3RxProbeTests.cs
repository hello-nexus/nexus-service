using System;
using System.Collections.Generic;
using Nexus.Service.Peripherals.LianLiWireless;
using Xunit;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3RxProbeTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nonsense drain=bogus halfread=abc")]
    public void Parse_NothingUseful_IsOff(string? text)
    {
        var config = Slv3ProbeConfig.Parse(text);
        Assert.False(config.Any);
        Assert.Equal(Slv3ProbeConfig.Off, config);
    }

    [Fact]
    public void Parse_AllTokens()
    {
        var config = Slv3ProbeConfig.Parse("Drain=Hourly, halfread=7;count\nreacquire resetevery=120");
        Assert.Equal(Slv3ProbeDrain.Hourly, config.Drain);
        Assert.Equal(7, config.HalfReadEvery);
        Assert.True(config.Count);
        Assert.True(config.Reacquire);
        Assert.Equal(120, config.ResetEverySec);
    }

    [Theory]
    [InlineData("drain=on", "On")]
    [InlineData("drain=off", "Off")]
    [InlineData("drain=hourly", "Hourly")]
    public void Parse_DrainArms(string text, string expected) =>
        Assert.Equal(expected, Slv3ProbeConfig.Parse(text).Drain.ToString());

    [Fact]
    public void Parse_ClampsAndRejectsNegatives()
    {
        Assert.Equal(Slv3ProbeConfig.MaxHalfReadEvery, Slv3ProbeConfig.Parse("halfread=999999999").HalfReadEvery);
        Assert.Equal(0, Slv3ProbeConfig.Parse("halfread=-5").HalfReadEvery);
        Assert.Equal(Slv3ProbeConfig.MaxResetEverySec, Slv3ProbeConfig.Parse("resetevery=99999").ResetEverySec);
    }

    [Theory]
    [InlineData(0, 5, false)]
    [InlineData(3, 2, false)]
    [InlineData(3, 3, true)]
    [InlineData(3, 6, true)]
    [InlineData(1, 1, true)]
    [InlineData(3, 0, false)]
    public void IsHalfReadPoll_EveryNth(int every, long poll, bool expected) =>
        Assert.Equal(expected, Slv3RxProbe.IsHalfReadPoll(every, poll));

    [Theory]
    [InlineData(true, 0, 0x10, true)]
    [InlineData(true, 0, 0x00, false)]
    [InlineData(true, 64, 0x10, false)]
    [InlineData(false, 0, 0x10, false)]
    public void StopAfterFirstPacket_OnlyNormalFirstPacketOfAHalfReadPoll(bool halfRead, int offset, byte first, bool expected) =>
        Assert.Equal(expected, Slv3RxProbe.StopAfterFirstPacket(halfRead, offset, first));

    [Theory]
    [InlineData("drain=on halfread=4", 3, true)]
    [InlineData("drain=off", 3, false)]
    [InlineData("halfread=4", 3, false)]
    [InlineData("count", 3, null)]
    [InlineData("drain=hourly", 2, true)]
    [InlineData("drain=hourly", 3, false)]
    public void ForcedDrain_ExplicitArmWinsHalfReadImpliesOff(string text, int utcHour, bool? expected) =>
        Assert.Equal(expected, Slv3RxProbe.ForcedDrain(Slv3ProbeConfig.Parse(text), new DateTime(2026, 1, 1, utcHour, 0, 0, DateTimeKind.Utc)));

    [Fact]
    public void Shared_StaysInertWithoutADevToolsSwitch()
    {
        var probe = new Slv3RxProbe(() => null, () => 0, _ => { });
        var plan = probe.PlanPoll(DateTime.UtcNow);
        Assert.False(plan.HalfRead);
        Assert.False(plan.Count);
        Assert.Null(plan.ForcedDrain);
    }

    [Fact]
    public void PlanPoll_HalfReadsEveryNthAndRereadsTheSwitchWithoutARestart()
    {
        var text = "halfread=2";
        long now = 0;
        var lines = new List<string>();
        var probe = new Slv3RxProbe(() => text, () => now, lines.Add);
        var half = new List<bool>();
        for (var i = 0; i < 4; i++)
        {
            half.Add(probe.PlanPoll(DateTime.UtcNow).HalfRead);
        }
        Assert.Equal([false, true, false, true], half);
        text = "";
        now += Slv3RxProbe.RefreshMs;
        Assert.False(probe.PlanPoll(DateTime.UtcNow).HalfRead);
        Assert.Equal(2, lines.FindAll(l => l.StartsWith("[slv3-probe] config")).Count);
    }

    [Fact]
    public void CountLeftovers_LogsCountAndShapeAndStopsAtEmpty()
    {
        var lines = new List<string>();
        var probe = new Slv3RxProbe(() => "count", () => 0, lines.Add);
        var queue = new Queue<byte[]>([Packet(0x10), new byte[64]]);
        var n = probe.CountLeftovers(9, new byte[64], () => queue.TryDequeue(out var p) ? p : null);
        Assert.Equal(2, n);
        var line = Assert.Single(lines);
        Assert.Contains("poll=9", line);
        Assert.Contains("first=zero:", line);
        Assert.Contains("extra=2", line);
        Assert.Contains("next=data:10", line);
    }

    [Fact]
    public void CountLeftovers_CapsAtMaxPackets()
    {
        var probe = new Slv3RxProbe(() => "count", () => 0, _ => { });
        Assert.Equal(Slv3RxProbe.MaxLeftoverPackets, probe.CountLeftovers(1, new byte[64], () => Packet(1)));
    }

    [Fact]
    public void CountLeftovers_EmptyPipeLogsOnlyTheMinuteSummary()
    {
        long now = 0;
        var lines = new List<string>();
        var probe = new Slv3RxProbe(() => "count", () => now, lines.Add);
        Assert.Equal(0, probe.CountLeftovers(1, new byte[64], () => null));
        Assert.Empty(lines);
        now = 60_000;
        probe.CountLeftovers(2, new byte[64], () => null);
        Assert.Contains("zeroPolls=2 withExtra=0", Assert.Single(lines));
    }

    [Fact]
    public void Reacquire_TimesResetToFirstCleanPageOnce()
    {
        long now = 1_000;
        var lines = new List<string>();
        var probe = new Slv3RxProbe(() => "reacquire resetevery=60", () => now, lines.Add);
        Assert.True(probe.ResetDue());
        Assert.False(probe.ResetDue());
        probe.NoteResetStart(now, "x");
        Assert.True(probe.ResetPending);
        Assert.False(probe.ResetDue());
        now += 2_500;
        probe.NoteCleanPage(now, "y");
        probe.NoteCleanPage(now + 1, "y");
        Assert.False(probe.ResetPending);
        Assert.Single(lines, l => l.Contains("first clean page after 2500 ms"));
        now += 60_000;
        Assert.True(probe.ResetDue());
    }

    [Fact]
    public void Reacquire_OffMeansNoTiming()
    {
        var lines = new List<string>();
        var probe = new Slv3RxProbe(() => "count", () => 0, lines.Add);
        probe.NoteResetStart(0, "x");
        Assert.False(probe.ResetPending);
        Assert.False(probe.ResetDue());
    }

    [Fact]
    public void Drain_ForcedArmOverridesTheHourAndLogsProbe()
    {
        var lines = new List<string>();
        var drain = new Slv3RxDrain(lines.Add);
        Assert.False(drain.ShouldDrain(new DateTime(2026, 1, 1, 2, 0, 0, DateTimeKind.Utc), forced: false));
        Assert.Contains("off (probe)", lines[0]);
        Assert.True(drain.ShouldDrain(new DateTime(2026, 1, 1, 3, 0, 0, DateTimeKind.Utc), forced: true));
    }

    private static byte[] Packet(byte first)
    {
        var p = new byte[64];
        p[0] = first;
        return p;
    }
}
