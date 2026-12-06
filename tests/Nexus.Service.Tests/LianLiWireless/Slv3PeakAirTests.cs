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
    public void Outside_traffic_and_live_pushes_are_counted_apart_from_admitted_uploads_with_their_own_peak()
    {
        var ledger = new Slv3AirLedger();
        ledger.Add(0, 50, upload: true, admitted: true);
        // Live pushes are uploads that were not admitted; control traffic is neither.
        ledger.Add(100, 6, upload: true);
        ledger.Add(200, 4);
        Assert.Equal(6, ledger.LiveRecent(200));
        var stats = ledger.TakeStats(200);
        Assert.Equal(60, stats.Peak);
        Assert.Equal(50, stats.AdmittedPeak);
        Assert.Equal(10, stats.OutsidePeak);
        // The peak restarts from what the window still holds, so it reports the busiest window of the period and then goes quiet.
        Assert.Equal(10, ledger.TakeStats(5_000).OutsidePeak);
        Assert.Equal(0, ledger.TakeStats(6_000).OutsidePeak);
    }
}

public partial class Slv3HubTests
{
    private const int PeakAirChainLeds = 80;

    // Chains start an upload every spacing ms of fake time, as the writer's round does, one upload per start, on a clock only the test moves.
    private static async Task<(int Peak, int Over, long WaitMaxMs, int Sent, int LateDone, int Uploads)> RunRoundsAsync(int chains, int leds, int spacingMs, int rounds, bool enforce = true)
    {
        var (hub, clock, macs) = CreateAirHub(chains);
        hub.EnforcePeakAir = enforce;
        var stepped = new SteppedClock(hub, clock);
        var start = stepped.Now;
        var total = chains * rounds;
        var uploads = new List<Task<Slv3Hub.WindowUploadResult>>();
        for (var i = 0; i < total; i++)
        {
            var mac = macs[i % chains];
            var frames = RandomWindow(leds, 30, i);
            stepped.At(start + i * spacingMs, () => uploads.Add(stepped.Start(() => hub.SendRgbWindowResultAsync(mac, frames, leds, 30, 53, 100))));
        }
        await stepped.RunToAsync(start + total * spacingMs);
        await stepped.RunUntilIdleAsync(120_000);
        var stats = hub.TakeAirStats();
        var results = await Task.WhenAll(uploads);
        var lateDone = macs.Sum(m => hub.TakeLatePassCounts(m).Done);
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
        var run = await RunRoundsAsync(5, PeakAirChainLeds, 300, rounds: 2, enforce: false);
        Assert.True(run.Peak > Slv3Hub.PeakAirPerSecond, $"peak {run.Peak}");
    }

    [Fact]
    public async Task Late_passes_count_when_they_are_written_not_when_they_are_reserved()
    {
        var (hub, clock, macs) = CreateAirHub(1);
        var stepped = new SteppedClock(hub, clock);
        var frames = RandomWindow(40, 30, 7);
        var baseline = hub.RecentAirSends();
        var upload = stepped.Start(() => hub.SendRgbWindowResultAsync(macs[0], frames, 40, 30, 53, 100));
        // Everything runs until the upload waits for its first late-pass gap: only the burst is on the air.
        await stepped.SettleAsync();
        var packets = (hub.WindowCompressedBytes(macs[0]) + 219) / 220;
        var burst = 8 + 2 * packets;
        Assert.Equal(baseline + burst, hub.RecentAirSends());
        await stepped.RunUntilIdleAsync(10_000);
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await upload);
        Assert.Equal(baseline + burst + 2 * packets, hub.TakeAirStats().Peak);
    }

    [Fact]
    public async Task An_admitted_upload_keeps_its_whole_cost_reserved_so_a_later_upload_cannot_take_its_room()
    {
        var (hub, clock, macs) = CreateAirHub(2);
        var stepped = new SteppedClock(hub, clock);
        // Two windows that cannot share one window: each costs well over half of what an upload may.
        var big = RandomWindow(75, 30, 7);
        var small = RandomWindow(40, 30, 8);
        var first = stepped.Start(() => hub.SendRgbWindowResultAsync(macs[0], big, 75, 30, 53, 100));
        await stepped.SettleAsync();
        var second = stepped.Start(() => hub.SendRgbWindowResultAsync(macs[1], small, 40, 30, 53, 100));
        await stepped.SettleAsync();
        // The first is admitted with its late passes still to write; the second waits for room.
        Assert.Equal(1, hub.AirQueued());
        await stepped.RunUntilIdleAsync(60_000);
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await first);
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await second);
        Assert.Equal((1, 0), hub.TakeLatePassCounts(macs[0]));
        Assert.Equal((1, 0), hub.TakeLatePassCounts(macs[1]));
        var stats = hub.TakeAirStats();
        Assert.True(stats.Peak <= Slv3Hub.UploadAirBudget, $"peak {stats.Peak}");
        Assert.Equal(0, stats.Over);
    }

    [Fact]
    public async Task Admission_is_first_come_first_served()
    {
        var (hub, clock, _) = CreateAirHub(1);
        var stepped = new SteppedClock(hub, clock);
        var order = new List<int>();
        var tasks = new List<Task<int>>();
        for (var i = 0; i < 4; i++)
        {
            var n = i;
            tasks.Add(stepped.Start(async () =>
            {
                var ticket = await hub.AwaitAirAsync(150, 0);
                Assert.NotNull(ticket);
                lock (order) order.Add(n);
                hub.ReleaseAir(ticket);
                return n;
            }));
            // Each request is queued (or admitted) before the next is made.
            await stepped.SettleAsync();
        }
        await stepped.RunUntilIdleAsync(60_000);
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
        var (hub, clock, _) = CreateAirHub(1);
        var stepped = new SteppedClock(hub, clock);
        var first = await hub.AwaitAirAsync(150, 0);
        var second = stepped.Start(() => hub.AwaitAirAsync(100, 0));
        await stepped.SettleAsync();
        Assert.Equal(1, hub.AirQueued());
        // Time passes and nothing opens the way: the reservation ahead of it is still unwritten.
        await stepped.RunToAsync(stepped.Now + 5_000);
        Assert.False(second.IsCompleted);
        hub.ReleaseAir(first);
        await stepped.RunToAsync(stepped.Now + 100);
        Assert.NotNull(await second);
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
