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
    public void Splits_window_payloads_from_the_rest_for_the_health_line()
    {
        var ledger = new Slv3AirLedger();
        ledger.Add(0, 30, upload: true);
        ledger.Add(10, 5);
        var stats = ledger.TakeStats(10);
        Assert.Equal(35, stats.Total);
        Assert.Equal(30, stats.Upload);
        Assert.Equal(0, ledger.TakeStats(20).Total);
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
    private static async Task<(int Peak, int Over, long WaitMaxMs, int Sent, int LateDone, int Uploads)> RunRoundsAsync(int chains, int leds, int spacingMs, int rounds, bool enforce = true)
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
        hub.EnforcePeakAir = enforce;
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
        var (hub, clock, macs) = CreateAirHub(chains);
        var stepped = new SteppedClock(hub, clock);
        var start = stepped.Now;
        var uploads = new List<Task<Slv3Hub.WindowUploadResult>>();
        for (var i = 0; i < chains * 2; i++)
        {
            var mac = macs[i % chains];
            var frames = RandomWindow(PeakAirChainLeds, 30, i);
            stepped.At(start + i * spacingMs, () => uploads.Add(stepped.Start(() => hub.SendRgbWindowResultAsync(mac, frames, PeakAirChainLeds, 30, 53, 100))));
        }
        await stepped.RunToAsync(start + chains * 2 * spacingMs);
        await stepped.RunUntilIdleAsync(120_000);
        var stats = hub.TakeAirStats();
        Assert.All(await Task.WhenAll(uploads), r => Assert.Equal(Slv3Hub.WindowUploadResult.Sent, r));
        Assert.True(stats.Peak <= Slv3Hub.PeakAirPerSecond, $"peak {stats.Peak}");
        Assert.True(stats.AdmittedPeak <= Slv3Hub.UploadAirBudget, $"admitted peak {stats.AdmittedPeak}");
        Assert.Equal(0, stats.Over);
        Assert.Equal(chains * 2, macs.Sum(m => hub.TakeLatePassCounts(m).Done));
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
    [Fact]
    public async Task Without_admission_the_same_rounds_go_over_the_limit()
    {
        var run = await RunRoundsAsync(5, PeakAirChainLeds, 950, rounds: 2, enforce: false);
        Assert.True(run.Peak > Slv3Hub.PeakAirPerSecond, $"peak {run.Peak}");
    }

    [Fact]
    public async Task Late_passes_count_when_they_are_written_not_when_they_are_reserved()
    {
        var (hub, net, tx, _, _, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);
        var frames = new byte[30 * 40 * 3];
        new Random(7).NextBytes(frames);
        var lateGap = new TaskCompletionSource();
        hub.DelayAsync = async ms =>
        {
            if (ms == Slv3Hub.WindowLateGapMs)
            {
                await lateGap.Task;
            }
            clock.AdvanceMs(ms);
        };
        tx.SentFrames.Clear();
        hub.TakeAirStats();
        var baseline = hub.RecentAirSends();
        var upload = Task.Run(() => hub.SendRgbWindowResultAsync(mac, frames, 40, 30, 53, 100));
        var spins = 0;
        // The burst is written under one lock, so any count above the baseline is the whole of it.
        while (hub.RecentAirSends() == baseline && spins++ < 2000)
        {
            await Task.Delay(1);
        }
        var parts = tx.SentFrames.FindAll(f => f.Length >= 24 && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfRgbSync);
        var packets = parts[0][23];
        var burst = 8 + 2 * (packets - 1);
        // The late passes are still waiting for their gap: only the burst is on the air.
        Assert.Equal(baseline + burst, hub.RecentAirSends());
        lateGap.SetResult();
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await upload);
        Assert.Equal(baseline + burst + 2 * (packets - 1), hub.TakeAirStats().Peak);
    }

    [Fact]
    public async Task An_admitted_upload_keeps_its_whole_cost_reserved_so_a_later_upload_cannot_take_its_room()
    {
        var (hub, net, _, _, _, clock) = CreateClockedHubCountingRxOpens();
        var macs = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            var mac = new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, (byte)(0x60 + i) };
            net.Fans.Add(new SimulatedFan { Mac = mac, MasterMac = net.MasterMac, RxType = 3 });
            macs.Add(Convert.ToHexString(mac));
        }
        Assert.True(hub.DriveTick());
        hub.DelayAsync = async ms =>
        {
            lock (clock) clock.AdvanceMs(ms);
            await Task.Yield();
        };
        // Two windows that cannot share one second: each costs well over half of what an upload may.
        var big = new byte[30 * 75 * 3];
        new Random(7).NextBytes(big);
        var small = new byte[30 * 40 * 3];
        new Random(8).NextBytes(small);
        hub.TakeAirStats();
        var baseline = hub.RecentAirSends();
        var first = Task.Run(() => hub.SendRgbWindowResultAsync(macs[0], big, 75, 30, 53, 100));
        var spins = 0;
        while (hub.RecentAirSends() == baseline && spins++ < 2000)
        {
            await Task.Delay(1);
        }
        var second = Task.Run(() => hub.SendRgbWindowResultAsync(macs[1], small, 40, 30, 53, 100));
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await first);
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await second);
        Assert.Equal((1, 0), hub.TakeLatePassCounts(macs[0]));
        Assert.Equal((1, 0), hub.TakeLatePassCounts(macs[1]));
        var stats = hub.TakeAirStats();
        Assert.True(stats.Peak <= Slv3Hub.PeakAirPerSecond, $"peak {stats.Peak}");
        Assert.Equal(0, stats.Over);
    }

    [Fact]
    public async Task Admission_is_first_come_first_served()
    {
        var (hub, _, _, _, _, clock) = CreateClockedHubCountingRxOpens();
        hub.EnforcePeakAir = true;
        hub.DelayAsync = async ms =>
        {
            lock (clock) clock.AdvanceMs(ms);
            await Task.Yield();
        };
        var order = new List<int>();
        var tasks = new List<Task>();
        for (var i = 0; i < 4; i++)
        {
            var n = i;
            tasks.Add(Task.Run(async () =>
            {
                var ticket = await hub.AwaitAirAsync(150, 0);
                Assert.NotNull(ticket);
                lock (order) order.Add(n);
                hub.ReleaseAir(ticket);
            }));
            // Each request queues behind the previous before the next is made.
            await Task.Delay(20);
        }
        await Task.WhenAll(tasks);
        Assert.Equal(new[] { 0, 1, 2, 3 }, order);
    }

    [Fact]
    public async Task A_forced_resend_is_admitted_like_any_upload_and_counted()
    {
        var (hub, net, _, _, _, clock) = CreateClockedHubCountingRxOpens();
        hub.EnforcePeakAir = true;
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        hub.DelayAsync = ms =>
        {
            lock (clock) clock.AdvanceMs(ms);
            return Task.CompletedTask;
        };
        var mac = Convert.ToHexString(FanMac);
        var frames = new byte[30 * 75 * 3];
        new Random(7).NextBytes(frames);
        hub.TakeAirStats();
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await hub.SendRgbWindowResultAsync(mac, frames, 75, 30, 53, 100));
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await hub.SendRgbWindowResultAsync(mac, frames, 75, 30, 53, 100, priorityLatePasses: true));
        var stats = hub.TakeAirStats();
        Assert.Equal(1, stats.Forced);
        Assert.Equal(0, stats.Over);
        Assert.True(stats.Peak <= Slv3Hub.PeakAirPerSecond, $"peak {stats.Peak}");
    }

    [Fact]
    public void A_clock_read_counts_as_air_traffic()
    {
        var (hub, net, _, _, _, _) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var before = hub.RecentAirSends();
        hub.TryReadRfClock(out _, out _);
        Assert.True(hub.RecentAirSends() > before);
    }
    [Fact]
    public async Task A_lone_chain_is_not_queued_but_its_late_passes_still_wait_for_the_air_to_drain()
    {
        var (hub, net, _, _, _, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        hub.EnforcePeakAir = false;
        hub.DelayAsync = async ms =>
        {
            lock (clock) clock.AdvanceMs(ms);
            await Task.Yield();
        };
        var mac = Convert.ToHexString(FanMac);
        // A burst that fits the limit next to late passes that do not.
        var frames = new byte[30 * 120 * 3];
        new Random(7).NextBytes(frames);
        hub.TakeAirStats();
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await hub.SendRgbWindowResultAsync(mac, frames, 120, 30, 53, 100));
        var stats = hub.TakeAirStats();
        Assert.Equal((1, 0), hub.TakeLatePassCounts(mac));
        Assert.True(stats.Peak <= Slv3Hub.PeakAirPerSecond, $"peak {stats.Peak}");
        // Not queued, and nothing went over the limit.
        Assert.Equal(0, stats.Over);
        Assert.Equal(0, stats.Forced);
    }

    [Theory]
    [InlineData(1100)]
    [InlineData(700)]
    public async Task A_lone_chains_overage_count_matches_what_actually_went_over_the_limit(int spacingMs)
    {
        var run = await RunRoundsAsync(1, 60, spacingMs, rounds: 6, enforce: false);
        Assert.Equal(run.Uploads, run.Sent);
        // Late passes that wait are not overage: the count is nonzero only when a window really held more than the limit.
        Assert.Equal(run.Peak > Slv3Hub.PeakAirPerSecond, run.Over > 0);
        if (spacingMs >= 1100)
        {
            Assert.Equal(0, run.Over);
        }
    }

    [Fact]
    public async Task A_waiter_is_admitted_as_soon_as_the_reservation_ahead_of_it_is_dropped()
    {
        var (hub, _, _, _, _, _) = CreateClockedHubCountingRxOpens();
        hub.EnforcePeakAir = true;
        // The clock stands still, so only the release can open the way (the step-count timeout is 1.5 s of real waits).
        var first = await hub.AwaitAirAsync(150, 0);
        var second = hub.AwaitAirAsync(100, 0);
        await Task.Delay(100);
        Assert.False(second.IsCompleted);
        hub.ReleaseAir(first);
        var done = await Task.WhenAny(second, Task.Delay(1000));
        Assert.Same(second, done);
        Assert.Equal(0, hub.TakeAirStats().Over);
    }

    [Fact]
    public async Task Admission_never_goes_ahead_over_the_limit_before_the_stuck_guard()
    {
        var (hub, _, _, _, _, clock) = CreateClockedHubCountingRxOpens();
        hub.EnforcePeakAir = true;
        hub.DelayAsync = async ms =>
        {
            lock (clock) clock.AdvanceMs(ms);
            await Task.Yield();
        };
        var startMs = clock.NowMs();
        // The first ticket is never written or released, so the second can only be let through by the guard.
        await hub.AwaitAirAsync(150, 0);
        await hub.AwaitAirAsync(150, 0);
        Assert.True(clock.NowMs() - startMs >= Slv3Hub.AirStuckGuardMs, $"went ahead after {clock.NowMs() - startMs} ms");
    }
}
