using System;
using Nexus.Service.Peripherals.LianLiWireless;
using Xunit;

namespace Nexus.Service.Tests.LianLiWireless;

public partial class Slv3HubTests
{
    // One window upload per chain every 8 s through a deaf spell, sent the way the hub tags them (Heard, then Gap, then Deaf).
    private static void SendThroughSpell(Slv3Hub hub, ManualClock clock, string mac, int uploads, ref int idx)
    {
        for (var i = 0; i < uploads; i++)
        {
            clock.AdvanceMs(8_000);
            hub.PollTick();
            hub.EvaluateAirCap();
            var hearing = hub.TxThrottled ? Slv3RxHearing.Deaf : Slv3RxHearing.Gap;
            hub.DeviceWatch.NoteSent(mac, (idx++).ToString("X2"), clock.NowMs(), null, hearing: hearing);
        }
    }

    [Fact]
    public void A_long_deaf_spell_does_not_engage_the_air_cap_on_a_healthy_chain()
    {
        var (hub, net, _, rx, _, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);

        // A healthy history: 20 uploads, all echoed.
        for (var i = 0; i < 20; i++)
        {
            clock.AdvanceMs(1_000);
            hub.DeviceWatch.AirCap.NoteUpload(mac, clock.NowMs());
            hub.DeviceWatch.AirCap.NoteEcho(mac, clock.NowMs() + 200);
        }

        rx.BusyReads = true;
        var idx = 0;
        // Spell start: the first upload goes out before TxThrottled flips (tentative), the rest after it (counted nowhere).
        SendThroughSpell(hub, clock, mac, 60, ref idx);
        Assert.True(hub.TxThrottled);
        Assert.False(hub.AirCapEngaged);

        rx.BusyReads = false;
        Assert.True(hub.PollTick());
        Assert.False(hub.AirCapEngaged);
    }

    [Fact]
    public void Uploads_sent_in_the_first_seconds_of_a_spell_are_dropped_when_it_proves_deaf_and_kept_when_it_was_a_short_gap()
    {
        foreach (var deaf in new[] { true, false })
        {
            var (hub, net, _, rx, _, clock) = CreateClockedHubCountingRxOpens();
            net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
            Assert.True(hub.DriveTick());
            var mac = Convert.ToHexString(FanMac);
            for (var i = 0; i < 10; i++)
            {
                hub.DeviceWatch.AirCap.NoteUpload(mac, clock.NowMs());
                hub.DeviceWatch.AirCap.NoteEcho(mac, clock.NowMs());
            }

            rx.BusyReads = true;
            Assert.True(hub.PollTick());
            Assert.False(hub.TxThrottled);
            // 15 unechoed uploads while the spell is still young: with the earlier 10 echoed they would be 10 of 25 and engage.
            for (var i = 0; i < 15; i++)
            {
                hub.DeviceWatch.NoteSent(mac, i.ToString("X2"), clock.NowMs(), null, hearing: Slv3RxHearing.Gap);
            }
            Assert.False(hub.AirCapEngaged);

            if (deaf)
            {
                clock.AdvanceMs(Slv3Hub.RxBusyThrottleAfterMs + 500);
                Assert.True(hub.PollTick());
                hub.EvaluateAirCap();
                rx.BusyReads = false;
                Assert.True(hub.PollTick());
                Assert.False(hub.AirCapEngaged);
            }
            else
            {
                clock.AdvanceMs(1_000);
                rx.BusyReads = false;
                Assert.True(hub.PollTick());
                Assert.True(hub.AirCapEngaged);
            }
        }
    }

    [Fact]
    public void A_chain_with_real_low_echo_while_the_rx_hears_still_engages_across_a_deaf_spell()
    {
        var (hub, net, _, rx, _, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);

        // 12 uploads, 3 echoed, heard.
        for (var i = 0; i < 12; i++)
        {
            clock.AdvanceMs(1_000);
            hub.DeviceWatch.AirCap.NoteUpload(mac, clock.NowMs());
            if (i % 4 == 0)
            {
                hub.DeviceWatch.AirCap.NoteEcho(mac, clock.NowMs() + 200);
            }
        }
        Assert.False(hub.AirCapEngaged);

        rx.BusyReads = true;
        var idx = 0;
        SendThroughSpell(hub, clock, mac, 30, ref idx);
        Assert.False(hub.AirCapEngaged);
        rx.BusyReads = false;
        Assert.True(hub.PollTick());

        // Back to being heard: 10 more unechoed uploads cross 20 with a 15% echo rate.
        for (var i = 0; i < 10; i++)
        {
            clock.AdvanceMs(1_000);
            hub.DeviceWatch.AirCap.NoteUpload(mac, clock.NowMs());
        }
        Assert.True(hub.AirCapEngaged);
    }
}
