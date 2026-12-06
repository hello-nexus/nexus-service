using System;
using System.Threading.Tasks;
using Nexus.Service.Peripherals.LianLiWireless;
using Xunit;

namespace Nexus.Service.Tests.LianLiWireless;

public partial class Slv3HubTests
{
    private static byte[] WindowFrames() => new byte[30 * 40 * 3];

    // Sends a real window upload through the hub, which tags it by the RX state it sees.
    private static async Task UploadAsync(Slv3Hub hub, string mac, int seed)
    {
        var frames = WindowFrames();
        new Random(seed).NextBytes(frames);
        await hub.SendRgbWindowAsync(mac, frames, 40, 30, 53, 100);
    }

    [Fact]
    public async Task A_long_deaf_spell_does_not_engage_the_air_cap_on_a_healthy_chain()
    {
        var (hub, net, _, rx, _, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);

        // A healthy history: every upload echoed.
        for (var i = 0; i < 20; i++)
        {
            clock.AdvanceMs(1_000);
            hub.DeviceWatch.AirCap.NoteUpload(mac, clock.NowMs());
            hub.DeviceWatch.AirCap.NoteEcho(mac, clock.NowMs() + 200);
        }

        rx.BusyReads = true;
        // The first uploads go out before TxThrottled flips (held), the rest after it (counted nowhere).
        for (var i = 0; i < 60; i++)
        {
            clock.AdvanceMs(1_000);
            hub.PollTick();
            hub.EvaluateAirCap();
            await UploadAsync(hub, mac, i);
        }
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
            // History just under the minimum, mostly unechoed.
            for (var i = 0; i < Slv3AirCapTrigger.MinUploads - 6; i++)
            {
                hub.DeviceWatch.AirCap.NoteUpload(mac, clock.NowMs());
                if (i < 3)
                {
                    hub.DeviceWatch.AirCap.NoteEcho(mac, clock.NowMs());
                }
            }

            rx.BusyReads = true;
            Assert.True(hub.PollTick());
            Assert.False(hub.TxThrottled);
            // Unechoed uploads while the spell is still young (as many as the sent ring holds): counted at once they would reach the minimum and engage.
            for (var i = 0; i < 6; i++)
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
    public async Task A_chain_with_real_low_echo_while_the_rx_hears_still_engages_across_a_deaf_spell()
    {
        var (hub, net, _, rx, _, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);

        // Few echoed while heard.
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
        for (var i = 0; i < 30; i++)
        {
            clock.AdvanceMs(1_000);
            hub.PollTick();
            hub.EvaluateAirCap();
            await UploadAsync(hub, mac, i);
        }
        Assert.False(hub.AirCapEngaged);
        rx.BusyReads = false;
        Assert.True(hub.PollTick());

        // Back to being heard: more unechoed uploads cross the minimum with a low echo rate.
        for (var i = 0; i < 10; i++)
        {
            clock.AdvanceMs(1_000);
            hub.DeviceWatch.AirCap.NoteUpload(mac, clock.NowMs());
        }
        Assert.True(hub.AirCapEngaged);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_echo_of_an_upload_that_was_not_counted_does_not_count_either(bool tentativeThenDropped)
    {
        var hearing = tentativeThenDropped ? Slv3RxHearing.Gap : Slv3RxHearing.Deaf;
        var watch = new Slv3DeviceWatch();
        var mac = "AABBCC";
        var now = 0L;
        // Just below the minimum uploads, with a low echo rate.
        for (var i = 0; i < Slv3AirCapTrigger.MinUploads - 1; i++)
        {
            watch.NoteSent(mac, $"{i:X2}", now += 1_000, null);
            if (i < 8)
            {
                watch.NoteReported(mac, $"{i:X2}", now += 10, _ => { });
            }
        }
        watch.NoteSent(mac, "EE", now += 1_000, null, hearing: hearing);
        if (hearing == Slv3RxHearing.Gap)
        {
            watch.ResolveTentative(deaf: true, now);
        }
        // The first list after the spell reports the latest index.
        watch.NoteReported(mac, "EE", now += 1_000, _ => { });
        watch.NoteSent(mac, "FF", now += 1_000, null);

        Assert.True(watch.AirCap.AnyEngaged);
    }

    [Fact]
    public void A_tentative_upload_resolved_as_a_short_gap_counts_its_echo()
    {
        var watch = new Slv3DeviceWatch();
        var mac = "AABBCC";
        var now = 0L;
        for (var i = 0; i < Slv3AirCapTrigger.MinUploads - 1; i++)
        {
            watch.NoteSent(mac, $"{i:X2}", now += 1_000, null);
            if (i < 9)
            {
                watch.NoteReported(mac, $"{i:X2}", now += 10, _ => { });
            }
        }
        watch.NoteSent(mac, "EE", now += 1_000, null, hearing: Slv3RxHearing.Gap);
        watch.ResolveTentative(deaf: false, now);
        watch.NoteReported(mac, "EE", now += 1_000, _ => { });
        watch.NoteSent(mac, "FF", now += 1_000, null);

        Assert.False(watch.AirCap.AnyEngaged);
    }
}
