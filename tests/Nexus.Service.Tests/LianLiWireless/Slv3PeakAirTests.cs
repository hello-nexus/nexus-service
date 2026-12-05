using System.Diagnostics;
using Nexus.Service.Peripherals.LianLiWireless;
using Xunit;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3AirLedgerTests
{
    [Fact]
    public void Counts_a_sliding_second_and_tracks_the_exact_peak()
    {
        var ledger = new Slv3AirLedger();
        ledger.Add(0, 100);
        ledger.Add(500, 60);
        Assert.Equal(160, ledger.Recent(500));
        Assert.Equal(60, ledger.Recent(1_200));
        Assert.Equal(160, ledger.TakeStats(1_200).Peak);
        // The peak restarts from what the window still holds.
        Assert.Equal(60, ledger.TakeStats(1_200).Peak);
    }

    [Fact]
    public void Wait_is_the_time_until_enough_old_entries_age_out()
    {
        var ledger = new Slv3AirLedger();
        ledger.Add(0, 100);
        ledger.Add(300, 60);
        Assert.Equal(0, ledger.WaitMs(300, 20, 180));
        // 50 more needs the first entry gone: it leaves after 1000 ms.
        Assert.Equal(701, ledger.WaitMs(300, 50, 180));
        // A burst above the limit waits for an empty window.
        Assert.Equal(1_001, ledger.WaitMs(300, 200, 180));
    }
}

public partial class Slv3HubTests
{
    private const int PeakAirChainLeds = 80;

    // Chains start an upload every spacing ms of hub time, as the writer's round does, on a clock that runs faster than real time.
    private static async Task<(int Peak, int Over, long WaitMaxMs, int Sent, int LateDone, int Uploads)> RunRoundsAsync(int chains, int leds, int spacingMs, int rounds)
    {
        var (hub, net, _, _, _, clock) = CreateClockedHubCountingRxOpens();
        var macs = new List<string>();
        for (var i = 0; i < chains; i++)
        {
            var mac = new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, (byte)(0x60 + i) };
            net.Fans.Add(new SimulatedFan { Mac = mac, MasterMac = net.MasterMac, RxType = 3 });
            macs.Add(Convert.ToHexString(mac));
        }
        Assert.True(hub.DriveTick());
        var frames = new byte[30 * leds * 3];
        new Random(7).NextBytes(frames);
        // Hub waits advance the simulated clock themselves, so the run does not depend on real time or machine load.
        hub.DelayAsync = async ms =>
        {
            lock (clock) clock.AdvanceMs(ms);
            await Task.Yield();
        };
        hub.TakeAirStats();
        var tasks = new List<Task<Slv3Hub.WindowUploadResult>>();
        var total = chains * rounds;
        for (var i = 0; i < total; i++)
        {
            var mac = macs[i % chains];
            tasks.Add(Task.Run(() => hub.SendRgbWindowResultAsync(mac, frames, leds, 30, 53, 100)));
            // The next chain starts spacingMs of hub time later, whatever the waits did to the clock meanwhile.
            long startMs;
            lock (clock) startMs = clock.NowMs();
            while (true)
            {
                lock (clock)
                {
                    if (clock.NowMs() - startMs >= spacingMs)
                    {
                        break;
                    }
                    clock.AdvanceMs(10);
                }
                await Task.Delay(1);
            }
        }
        var all = Task.WhenAll(tasks);
        var results = await all;
        var stats = hub.TakeAirStats();
        var counts = macs.Select(m => hub.TakeLatePassCounts(m)).ToList();
        var lateDone = counts.Sum(c => c.Done);
        return (stats.Peak, stats.Over, stats.WaitMaxMs, results.Count(r => r == Slv3Hub.WindowUploadResult.Sent), lateDone, total);
    }

    [Theory]
    [InlineData(5, 950)]
    [InlineData(8, 950)]
    public async Task Rolling_uploads_of_many_chains_stay_under_the_peak_limit_and_every_upload_lands_with_its_late_passes(int chains, int spacingMs)
    {
        var run = await RunRoundsAsync(chains, PeakAirChainLeds, spacingMs, rounds: 2);
        Assert.True(run.Peak <= Slv3Hub.PeakAirPerSecond, $"peak {run.Peak}");
        Assert.Equal(0, run.Over);
        Assert.Equal(run.Uploads, run.Sent);
        Assert.Equal(run.Uploads, run.LateDone);
        // Admission never ran into its wait limit, so no upload was held past the point where its window would end.
        Assert.True(run.WaitMaxMs < 1_500, $"longest wait {run.WaitMaxMs} ms");
    }

    [Fact]
    public async Task Uploads_started_faster_than_the_limit_carries_wait_in_turn_and_never_drop_work()
    {
        var run = await RunRoundsAsync(chains: 4, PeakAirChainLeds, spacingMs: 200, rounds: 1);
        Assert.Equal(run.Uploads, run.Sent);
        Assert.Equal(run.Uploads, run.LateDone);
        Assert.True(run.WaitMaxMs > 0);
    }

    [Fact]
    public async Task A_plain_animation_upload_does_not_wait_for_room_but_still_counts()
    {
        var (hub, net, _, _, _, _) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);
        var frames = new byte[30 * 40 * 3];
        new Random(7).NextBytes(frames);
        hub.TakeAirStats();
        // The clock stands still: a window upload would queue behind the first, an animation upload goes straight out.
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await hub.SendRgbWindowResultAsync(mac, frames, 40, 30, 53, 100));
        var before = hub.RecentAirSends();
        Assert.True(hub.SendRgbAnimation(mac, frames, 40, 30, 53, 100, out _));
        Assert.True(hub.RecentAirSends() > before);
    }
}
