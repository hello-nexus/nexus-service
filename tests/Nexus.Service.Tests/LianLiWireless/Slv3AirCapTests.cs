using Nexus.Service.Lighting.Engine;
using Nexus.Service.Persistence;
using Nexus.Service.Lighting;
using Nexus.Service.Peripherals.LianLiWireless;
using Xunit;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3AirCapTriggerTests
{
    private const long Minute = 60_000;

    // Feeds one chain's signals at a steady rate: uploads per minute, the share echoed and reverts per minute (evenly spread, so the runs do not depend on chance).
    private static void Run(Slv3AirCapTrigger trigger, string mac, ref long now, int minutes, int uploadsPerMin, double echoRate, double revertsPerMin, Random rng)
    {
        var echoDebt = 0.0;
        var revertDebt = 0.0;
        for (var m = 0; m < minutes; m++)
        {
            for (var u = 0; u < uploadsPerMin; u++)
            {
                trigger.NoteUpload(mac, now);
                echoDebt += echoRate;
                if (echoDebt >= 1)
                {
                    echoDebt -= 1;
                    trigger.NoteEcho(mac, now + 500);
                }
                revertDebt += revertsPerMin / uploadsPerMin;
                if (revertDebt >= 1)
                {
                    revertDebt -= 1;
                    trigger.NoteRevert(mac, now + 3000);
                }
                now += Minute / uploadsPerMin;
            }
        }
    }

    [Fact]
    public void The_weak_chain_of_the_overload_bundle_engages_and_the_healthy_chains_alone_never_do()
    {
        var lines = new List<string>();
        var trigger = new Slv3AirCapTrigger { Log = lines.Add };
        var rng = new Random(11);
        // Echo and revert rates of the bundle's chains: four healthy and one weak.
        var chains = new (string Mac, double Echo, double Reverts)[]
        {
            ("0A8A", 0.67, 0.38), ("2DEE", 0.73, 0.10), ("2F86", 0.67, 0.08), ("A1C1", 0.72, 0.18),
        };
        foreach (var (mac, echo, reverts) in chains)
        {
            var now = 0L;
            Run(trigger, mac, ref now, 120, 7, echo, reverts, rng);
        }
        Assert.False(trigger.AnyEngaged);
        Assert.True(lines.Count == 0, string.Join("|", lines));

        var weak = 0L;
        Run(trigger, "8110", ref weak, 30, 7, 0.29, 0.9, rng);
        Assert.True(trigger.AnyEngaged);
        Assert.Equal(new[] { "8110" }, trigger.EngagedChains);
        var line = Assert.Single(lines);
        Assert.Contains("chain 8110 engaged", line);
        Assert.Contains("window uploads echoed", line);
    }

    [Fact]
    public void A_chain_that_keeps_reverting_engages_even_when_its_echo_rate_looks_fine()
    {
        var trigger = new Slv3AirCapTrigger { Log = _ => { } };
        var now = 0L;
        Run(trigger, "8110", ref now, 12, 7, 0.9, 2.0, new Random(3));
        Assert.True(trigger.AnyEngaged);
    }

    private static Slv3AirCapTrigger EngagedTrigger(List<string> lines, out long now)
    {
        var trigger = new Slv3AirCapTrigger { Log = lines.Add };
        now = 0L;
        Run(trigger, "8110", ref now, 12, 7, 0.29, 0.9, new Random(5));
        Assert.True(trigger.AnyEngaged);
        return trigger;
    }

    [Fact]
    public void It_does_not_release_on_half_a_healthy_span()
    {
        var trigger = EngagedTrigger([], out var now);
        Run(trigger, "8110", ref now, 5, 7, 0.75, 0.1, new Random(5));
        Assert.True(trigger.AnyEngaged);
    }

    [Fact]
    public void It_does_not_release_inside_the_band_between_the_two_echo_lines()
    {
        var trigger = EngagedTrigger([], out var now);
        Run(trigger, "8110", ref now, 25, 7, 0.55, 0.1, new Random(5));
        Assert.True(trigger.AnyEngaged);
    }

    [Fact]
    public void It_releases_after_a_sustained_healthy_span_with_one_line()
    {
        var lines = new List<string>();
        var trigger = EngagedTrigger(lines, out var now);
        Run(trigger, "8110", ref now, 14, 7, 0.75, 0.1, new Random(5));
        Assert.False(trigger.AnyEngaged);
        Assert.True(lines.Count == 2, string.Join("|", lines));
        Assert.Contains("released", lines[1]);
    }

    [Fact]
    public void A_flapping_chain_does_not_flap_the_cap()
    {
        var lines = new List<string>();
        var trigger = new Slv3AirCapTrigger { Log = lines.Add };
        var rng = new Random(9);
        var now = 0L;
        Run(trigger, "8110", ref now, 12, 7, 0.29, 0.9, rng);
        for (var i = 0; i < 6; i++)
        {
            Run(trigger, "8110", ref now, 3, 7, 0.75, 0.1, rng);
            Run(trigger, "8110", ref now, 5, 7, 0.40, 0.9, rng);
        }
        Assert.True(trigger.AnyEngaged);
        Assert.Single(lines);
    }

    [Fact]
    public void A_removed_chain_no_longer_holds_the_cap()
    {
        var trigger = new Slv3AirCapTrigger { Log = _ => { } };
        var now = 0L;
        Run(trigger, "8110", ref now, 12, 7, 0.29, 0.9, new Random(2));
        Assert.True(trigger.AnyEngaged);
        trigger.Remove("8110");
        Assert.False(trigger.AnyEngaged);
    }

    [Theory]
    [InlineData(2, 220, 15)]
    [InlineData(4, 440, 10)]
    public void With_no_chain_engaged_the_plan_and_frame_rate_are_main_s(int chains, int leds, int fps)
    {
        var trigger = new Slv3AirCapTrigger { Log = _ => { } };
        var rng = new Random(4);
        for (var i = 0; i < chains; i++)
        {
            var now = 0L;
            Run(trigger, $"C{i}", ref now, 120, 7, 0.7, 0.2, rng);
        }
        Assert.False(trigger.AnyEngaged);
        var plan = Slv3LightingFrameWriter.WindowPlan(chains, leds, trigger.AnyEngaged);
        Assert.Equal(fps, 30 / plan.Stretch);
        // The schedule is exactly what the plan before the cap computed: first passes only against the old fixed budget.
        var airMs = (8.0 * chains + 0.47 * 2 * leds) * 1000 / 100;
        Assert.Equal(Math.Max(Math.Max(450, airMs), 150.0 * chains), plan.CycleMs, 3);
    }

    [Fact]
    public void Bursty_echo_loss_around_a_healthy_average_does_not_engage_but_a_bursty_weak_chain_does()
    {
        var healthy = new Slv3AirCapTrigger { Log = _ => { } };
        var now = 0L;
        // Outages spread over a healthy chain's average.
        for (var cycle = 0; cycle < 40; cycle++)
        {
            Run(healthy, "0A8A", ref now, 1, 7, 0.0, 0.2, new Random(1));
            Run(healthy, "0A8A", ref now, 2, 7, 1.0, 0.2, new Random(1));
        }
        Assert.False(healthy.AnyEngaged);

        var weak = new Slv3AirCapTrigger { Log = _ => { } };
        now = 0L;
        // A mostly-dead stretch inside every span.
        for (var cycle = 0; cycle < 6; cycle++)
        {
            Run(weak, "8110", ref now, 7, 7, 0.0, 0.5, new Random(1));
            Run(weak, "8110", ref now, 3, 7, 1.0, 0.5, new Random(1));
        }
        Assert.True(weak.AnyEngaged);
    }

    [Fact]
    public void A_chain_that_went_live_while_engaged_is_released_on_the_clock_after_a_full_span_and_not_before()
    {
        var lines = new List<string>();
        var trigger = EngagedTrigger(lines, out var now);
        // No window upload follows: only the clock can decide.
        trigger.Tick(now + Slv3AirCapTrigger.SpanMs / 2);
        Assert.True(trigger.AnyEngaged);
        trigger.Tick(now + Slv3AirCapTrigger.SpanMs + 5_000);
        Assert.False(trigger.AnyEngaged);
        Assert.Contains("nothing left to cap", lines[^1]);
    }

    [Fact]
    public void A_chain_whose_windows_are_refused_under_the_cap_stays_engaged_instead_of_cycling()
    {
        var lines = new List<string>();
        var trigger = EngagedTrigger(lines, out var now);
        // The chain streams live because its window does not fit the packet limit: the writer reports it every retry.
        for (var t = 0L; t < 3 * Slv3AirCapTrigger.SpanMs; t += 10_000)
        {
            trigger.NoteOversize("8110", now + t);
            trigger.Tick(now + t);
        }
        Assert.True(trigger.AnyEngaged);
        // Engaged once, and the held release is logged once.
        Assert.Equal(2, lines.Count);
        Assert.Contains("stays engaged", lines[1]);
        // Once its windows fit again it is judged like any chain.
        var later = now + 3 * Slv3AirCapTrigger.SpanMs;
        trigger.Tick(later + Slv3AirCapTrigger.SpanMs + 1_000);
        Assert.False(trigger.AnyEngaged);
    }

    [Fact]
    public void An_engaged_chain_that_never_returned_after_a_link_reset_is_released_with_its_own_reason()
    {
        var lines = new List<string>();
        var trigger = EngagedTrigger(lines, out var now);
        trigger.Reset(now);
        trigger.Tick(now + Slv3AirCapTrigger.SpanMs + 1_000);
        Assert.False(trigger.AnyEngaged);
        Assert.Contains("not seen since the link reset", lines[^1]);
    }

    [Fact]
    public void A_link_reset_keeps_engagement_and_restarts_the_clean_span_and_a_dropped_chain_logs_its_release()
    {
        var lines = new List<string>();
        var trigger = EngagedTrigger(lines, out var now);
        trigger.Reset(now);
        Assert.True(trigger.AnyEngaged);
        // The clean span counts from the reset.
        trigger.Tick(now + Slv3AirCapTrigger.SpanMs / 2);
        Assert.True(trigger.AnyEngaged);
        Assert.Single(lines);
        trigger.Remove("8110");
        Assert.False(trigger.AnyEngaged);
        Assert.Contains("chain dropped", lines[^1]);
    }
}

public partial class Slv3HubTests
{
    // The overload bundle's chains: four of one size and one larger.
    private static readonly int[] BundleChainLeds = { 132, 132, 132, 132, 174 };

    private static byte[] RandomWindow(int leds, int frames, int seed)
    {
        var buf = new byte[leds * frames * 3];
        new Random(seed).NextBytes(buf);
        return buf;
    }

    private static Slv3LightingFrameWriter CreateWriterFor(Slv3Hub hub, Func<long>? ticks = null)
    {
        var store = new InMemoryConfigStore();
        var identify = new Np50IdentifyTracker();
        var provider = new Slv3LightingDeviceProvider(hub, store, identify);
        return new Slv3LightingFrameWriter(new LightingEngine(), hub, store, identify, provider, ticks ?? (() => 0));
    }

    // The bundle's chains uploading through the writer's ladder under the cap, with clusters of forced re-uploads and the given payloads a second of traffic outside the uploads.
    private static async Task<(List<(Slv3Hub.WindowUploadResult Result, long TookMs, int Packets, int Divisor)> Results, Slv3AirLedger.Stats Stats, (int Stretch, double CycleMs, int Frames, bool Feasible) Plan, List<string> Macs, Slv3Hub Hub)> ReplayBundleAsync(int backgroundPerSecond)
    {
        var (hub, net, _, _, _, clock) = CreateClockedHubCountingRxOpens();
        var macs = new List<string>();
        for (var i = 0; i < BundleChainLeds.Length; i++)
        {
            var mac = new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, (byte)(0x60 + i) };
            net.Fans.Add(new SimulatedFan { Mac = mac, MasterMac = net.MasterMac, RxType = 3 });
            macs.Add(Convert.ToHexString(mac));
        }
        Assert.True(hub.DriveTick());
        hub.EnforcePeakAir = true;
        var nextBackgroundMs = clock.NowMs();
        // Traffic outside the uploads, written as the clock moves so it is spread over time whoever advances it. Caller holds the clock.
        void InjectBackground()
        {
            var now = clock.NowMs();
            while (nextBackgroundMs <= now)
            {
                hub.TryReadRfClock(out _, out _);
                nextBackgroundMs += 1000 / backgroundPerSecond;
            }
        }
        hub.DelayAsync = async ms =>
        {
            lock (clock)
            {
                clock.AdvanceMs(ms);
                InjectBackground();
            }
            await Task.Yield();
        };
        var writer = CreateWriterFor(hub);
        var plan = Slv3LightingFrameWriter.WindowPlan(BundleChainLeds.Length, BundleChainLeds.Sum(), capped: true, BundleChainLeds);
        Assert.True(plan.Feasible);
        var requestSpacingMs = (int)(plan.CycleMs / BundleChainLeds.Length);
        hub.TakeAirStats();

        // The real ladder: a full long window shortened by the divisor until the size cap and the packet limit pass.
        async Task<(Slv3Hub.WindowUploadResult Result, long TookMs, int Packets, int Divisor)> UploadAsync(int chain, bool forced, int seed)
        {
            var leds = BundleChainLeds[chain];
            var full = RandomWindow(leds, Slv3LightingFrameWriter.LongWindowFrames, seed);
            var st = new Slv3LightingFrameWriter.ChainRolling { UploadPriority = forced };
            long startMs;
            lock (clock) startMs = clock.NowMs();
            await writer.UploadWindowAsync(macs[chain], st, full, leds, 1000, 1, 53 * 6, windowId: seed, frames: Slv3LightingFrameWriter.LongWindowFrames);
            long endMs;
            lock (clock) endMs = clock.NowMs();
            var packets = (hub.WindowCompressedBytes(macs[chain]) + 219) / 220;
            return (st.UploadResult, endMs - startMs, packets, st.UploadDivisor);
        }

        var uploads = new List<Task<(Slv3Hub.WindowUploadResult Result, long TookMs, int Packets, int Divisor)>>();
        var rounds = 8;
        for (var i = 0; i < BundleChainLeds.Length * rounds; i++)
        {
            var chain = i % BundleChainLeds.Length;
            var round = i / BundleChainLeds.Length;
            // Clusters of chains reverting together, as in the bundle.
            var forced = (round == 3 && chain < 3) || (round == 6 && chain < 4);
            var seed = i * 10;
            uploads.Add(Task.Run(() => UploadAsync(chain, forced, seed)));
            long startMs;
            lock (clock) startMs = clock.NowMs();
            while (true)
            {
                lock (clock)
                {
                    var now = clock.NowMs();
                    if (now - startMs >= requestSpacingMs)
                    {
                        break;
                    }
                    // Fine steps keep the clock slow against the real time compression takes, so upload times do not depend on machine load.
                    clock.AdvanceMs(10);
                    InjectBackground();
                }
                await Task.Delay(1);
            }
        }
        var results = (await Task.WhenAll(uploads)).ToList();
        return (results, hub.TakeAirStats(), plan, macs, hub);
    }

    [Fact]
    public async Task The_overload_bundle_replayed_through_the_writers_ladder_with_clustered_resends_never_exceeds_the_limit_or_times_out()
    {
        var (results, stats, plan, macs, hub) = await ReplayBundleAsync(backgroundPerSecond: 6);
        Assert.All(results, r => Assert.Equal(Slv3Hub.WindowUploadResult.Sent, r.Result));
        Assert.All(results, r => Assert.True(r.Packets <= Slv3Hub.MaxWindowDataPackets, $"{r.Packets} data packets at divisor {r.Divisor}"));
        Assert.Equal(7, stats.Forced);
        Assert.True(stats.Peak <= Slv3Hub.PeakAirPerSecond, $"peak {stats.Peak}");
        Assert.Equal(0, stats.Over);
        // Admission is paced by the round, so it never ran into its wait limit even behind the clustered resends.
        Assert.True(stats.WaitMaxMs < 1_500, $"longest admission wait {stats.WaitMaxMs} ms");
        var longest = results.Max(r => r.TookMs);
        Assert.True(Slv3LightingFrameWriter.WindowMarginMs(plan.Stretch, plan.Frames, plan.CycleMs, longest) >= 1000, $"longest upload {longest} ms");
        foreach (var mac in macs)
        {
            Assert.Equal(0, hub.TakeLatePassCounts(mac).Skipped);
        }
    }

    [Fact]
    public async Task Under_traffic_above_the_headroom_admission_hits_its_limit_but_every_wait_stays_bounded()
    {
        // More traffic outside the uploads than the headroom holds: no upload finds the room it asks for, so each goes ahead at its limit.
        var (results, stats, _, _, _) = await ReplayBundleAsync(backgroundPerSecond: 25);
        Assert.All(results, r => Assert.Equal(Slv3Hub.WindowUploadResult.Sent, r.Result));
        Assert.True(stats.Over > 0);
        var longestWait = Slv3Hub.AirQueueMaxMs + BundleChainLeds.Length * Slv3Hub.AirOverSpacingMaxMs;
        Assert.True(stats.WaitMaxMs <= longestWait, $"longest admission wait {stats.WaitMaxMs} ms");
        var longest = results.Max(r => r.TookMs);
        Assert.True(longest <= longestWait + 2_000, $"longest upload {longest} ms");
    }

    [Fact]
    public async Task Waiters_queued_behind_each_other_under_overload_are_let_through_by_the_total_limit_within_a_bound()
    {
        var (hub, _, _, _, _, clock) = CreateClockedHubCountingRxOpens();
        hub.EnforcePeakAir = true;
        // The clock does not move until every waiter is queued, so they all start waiting together.
        var allQueued = new TaskCompletionSource();
        hub.DelayAsync = async ms =>
        {
            await allQueued.Task;
            lock (clock) clock.AdvanceMs(ms);
            await Task.Yield();
        };
        const int Waiters = 6;
        long enqueuedMs;
        lock (clock) enqueuedMs = clock.NowMs();
        var tasks = new List<Task<long>>();
        for (var i = 0; i < Waiters; i++)
        {
            // Tickets are never written or released, so each holds its reservation and the next can only be let through by a limit.
            tasks.Add(Task.Run(async () =>
            {
                await hub.AwaitAirAsync(150, 0);
                lock (clock) return clock.NowMs() - enqueuedMs;
            }));
            await Task.Delay(20);
        }
        for (var spins = 0; hub.AirGateState().Queued < Waiters - 2 && spins < 2000; spins++)
        {
            await Task.Delay(1);
        }
        allQueued.SetResult();
        var waits = await Task.WhenAll(tasks);
        // The waiters that stacked past the total limit were let through by it, each spaced behind the one before.
        Assert.True(hub.AirQueueTimeouts > 0, $"timeouts {hub.AirQueueTimeouts} waits {string.Join(',', waits)}");
        Assert.All(waits, w => Assert.True(w <= Slv3Hub.AirQueueMaxMs + Waiters * Slv3Hub.AirOverSpacingMaxMs, $"waited {w} ms"));
    }

    [Fact]
    public async Task A_waiter_behind_two_forced_uploads_at_the_largest_size_is_admitted_inside_the_limit_not_over_it()
    {
        var (hub, net, _, _, _, clock) = CreateClockedHubCountingRxOpens();
        var macs = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            var mac = new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, (byte)(0x60 + i) };
            net.Fans.Add(new SimulatedFan { Mac = mac, MasterMac = net.MasterMac, RxType = 3 });
            macs.Add(Convert.ToHexString(mac));
        }
        Assert.True(hub.DriveTick());
        hub.EnforcePeakAir = true;
        hub.DelayAsync = async ms =>
        {
            lock (clock) clock.AdvanceMs(ms);
            await Task.Yield();
        };
        hub.TakeAirStats();
        // Windows at the packet limit: each upload costs close to the whole budget.
        var windows = Enumerable.Range(0, 4).Select(i => RandomWindow(132, 21, 40 + i)).ToArray();
        Task<Slv3Hub.WindowUploadResult> Start(int chain, bool forced) =>
            Task.Run(() => hub.SendRgbWindowResultAsync(macs[chain], windows[chain], 132, 21, 53, 100, priorityLatePasses: forced));
        async Task UntilAsync(Func<bool> condition)
        {
            for (var spins = 0; !condition() && spins < 2000; spins++)
            {
                lock (clock) clock.AdvanceMs(5);
                await Task.Delay(1);
            }
        }
        // The holder is admitted at once; a forced upload becomes the head and waits; an ordinary one queues and a second forced one passes it.
        var holder = Start(0, false);
        await UntilAsync(() => hub.RecentAirSends() > 100);
        var firstForced = Start(1, true);
        await UntilAsync(() => hub.AirGateState().Held);
        var ordinary = Start(2, false);
        await UntilAsync(() => hub.AirGateState().Queued == 1);
        var secondForced = Start(3, true);
        await UntilAsync(() => hub.AirGateState().Queued == 2);
        // Traffic outside the uploads while they wait.
        var results = await Task.WhenAll(holder, firstForced, ordinary, secondForced);
        var stats = hub.TakeAirStats();
        Assert.All(results, r => Assert.Equal(Slv3Hub.WindowUploadResult.Sent, r));
        Assert.True(stats.Peak <= Slv3Hub.PeakAirPerSecond, $"peak {stats.Peak}");
        Assert.Equal(0, stats.Over);
        Assert.Equal(0, hub.AirQueueTimeouts);
    }

    [Fact]
    public async Task A_stream_of_forced_waiters_cannot_pass_an_ordinary_one_indefinitely()
    {
        var (hub, _, _, _, _, _) = CreateClockedHubCountingRxOpens();
        hub.EnforcePeakAir = true;
        var held = await hub.AwaitAirAsync(100, 60);
        var order = new List<string>();
        var tickets = new List<Slv3Hub.AirTicket?>();
        Task Wait(string name, bool priority) => Task.Run(async () =>
        {
            var ticket = await hub.AwaitAirAsync(100, 60, priority);
            lock (order)
            {
                order.Add(name);
                tickets.Add(ticket);
            }
        });
        async Task UntilAsync(Func<bool> condition)
        {
            for (var spins = 0; !condition() && spins < 2000; spins++)
            {
                await Task.Delay(1);
            }
            Assert.True(condition());
        }
        var all = new List<Task>();
        // The first waiter holds the gate; an ordinary one queues, then a stream of forced ones.
        all.Add(Wait("head", false));
        await UntilAsync(() => hub.AirGateState().Held);
        all.Add(Wait("ordinary", false));
        await UntilAsync(() => hub.AirGateState().Queued == 1);
        for (var i = 1; i <= 5; i++)
        {
            all.Add(Wait($"forced{i}", true));
            await UntilAsync(() => hub.AirGateState().Queued == i + 1);
        }
        hub.ReleaseAir(held);
        for (var i = 0; i < 7; i++)
        {
            await UntilAsync(() =>
            {
                lock (order) return order.Count > i;
            });
            hub.ReleaseAir(tickets[i]);
        }
        await Task.WhenAll(all);
        // Two forced waiters pass it, then it goes, then the rest.
        Assert.Equal(new[] { "head", "forced1", "forced2", "ordinary", "forced3", "forced4", "forced5" }, order);
    }

    [Fact]
    public async Task A_window_over_the_packet_limit_is_refused_only_while_the_cap_applies()
    {
        var (hub, net, _, _, _, _) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);
        var big = RandomWindow(132, 29, 1);
        hub.EnforcePeakAir = true;
        Assert.Equal(Slv3Hub.WindowUploadResult.OverPacketLimit, await hub.SendRgbWindowResultAsync(mac, big, 132, 29, 53, 100));
        hub.EnforcePeakAir = false;
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await hub.SendRgbWindowResultAsync(mac, big, 132, 29, 53, 100));
    }

    [Fact]
    public async Task A_forced_upload_jumps_the_admission_queue_but_still_waits_for_room()
    {
        var (hub, _, _, _, _, _) = CreateClockedHubCountingRxOpens();
        hub.EnforcePeakAir = true;
        // The clock stands still, so only the release opens the way.
        var held = await hub.AwaitAirAsync(100, 60);
        var order = new List<string>();
        var tickets = new List<Slv3Hub.AirTicket?>();
        Task Wait(string name, bool priority) => Task.Run(async () =>
        {
            var ticket = await hub.AwaitAirAsync(100, 60, priority);
            lock (order)
            {
                order.Add(name);
                tickets.Add(ticket);
            }
        });
        async Task UntilAsync(Func<bool> condition)
        {
            for (var spins = 0; !condition() && spins < 2000; spins++)
            {
                await Task.Delay(1);
            }
            Assert.True(condition());
        }
        // The first ordinary waiter holds the gate; the second queues behind it, and the forced one goes ahead of the second.
        var first = Wait("ordinary1", false);
        await UntilAsync(() => hub.AirGateState().Held);
        var second = Wait("ordinary2", false);
        await UntilAsync(() => hub.AirGateState().Queued == 1);
        var forced = Wait("forced", true);
        await UntilAsync(() => hub.AirGateState().Queued == 2);
        Assert.Empty(order);
        hub.ReleaseAir(held);
        for (var i = 0; i < 3; i++)
        {
            await UntilAsync(() =>
            {
                lock (order) return order.Count > i;
            });
            hub.ReleaseAir(tickets[i]);
        }
        await Task.WhenAll(first, second, forced);
        Assert.Equal(new[] { "ordinary1", "forced", "ordinary2" }, order);
    }

    [Theory]
    [InlineData(Slv3Hub.WindowUploadResult.OverPacketLimit, true)]
    [InlineData(Slv3Hub.WindowUploadResult.TooLarge, false)]
    public void Only_a_window_the_packet_limit_refuses_holds_the_cap_engaged(Slv3Hub.WindowUploadResult result, bool holds)
    {
        var (hub, net, _, _, _, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);
        var writer = CreateWriterFor(hub);
        for (var i = 0; i < Slv3AirCapTrigger.EngageReverts; i++)
        {
            long t;
            lock (clock) t = clock.AdvanceReturning(1000);
            hub.DeviceWatch.NoteReported(mac, "04080436", t, _ => { });
            hub.DeviceWatch.NoteReported(mac, "00000000", t + 1, _ => { });
        }
        Assert.True(hub.AirCapEngaged);

        // The upload ended refused; the writer reports it to the trigger only when the cap's own limit refused it.
        // It retries as the writer does, every few seconds, for a full span.
        for (var elapsed = 0L; elapsed <= Slv3AirCapTrigger.SpanMs + 1_000; elapsed += 10_000)
        {
            var st = new Slv3LightingFrameWriter.ChainRolling { Upload = Task.FromResult(false), UploadResult = result };
            writer.CollectUpload(mac, st);
            lock (clock) clock.AdvanceMs(10_000);
            hub.EvaluateAirCap();
        }
        Assert.Equal(holds, hub.AirCapEngaged);
    }

    [Fact]
    public async Task The_air_cap_follows_the_chains_own_signals_through_the_trigger_the_plan_and_the_hub_and_an_upload_in_flight_finishes_either_way()
    {
        var (hub, net, _, _, _, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);
        var writer = CreateWriterFor(hub);
        writer.NotePlanned(110);
        writer.NotePlanned(110);

        // No chain engaged: the plan before the cap, nothing enforced.
        writer.ApplyWindowPlan(clock.NowMs());
        Assert.False(hub.EnforcePeakAir);
        Assert.Equal(2, writer.PlanStretch);

        // An upload that began uncapped is held in its late-pass gap while the cap engages under it.
        var lateGap = new TaskCompletionSource();
        hub.DelayAsync = async ms =>
        {
            if (ms == Slv3Hub.WindowLateGapMs)
            {
                await lateGap.Task;
            }
            lock (clock) clock.AdvanceMs(ms);
        };
        var big = RandomWindow(132, 29, 3);
        var baseline = hub.RecentAirSends();
        var inFlight = Task.Run(() => hub.SendRgbWindowResultAsync(mac, big, 132, 29, 53, 100));
        for (var spins = 0; hub.RecentAirSends() == baseline && spins < 2000; spins++)
        {
            await Task.Delay(1);
        }

        // The chain reverts over and over: echo/revert signals reach the trigger through the device watch.
        for (var i = 0; i < Slv3AirCapTrigger.EngageReverts; i++)
        {
            long t;
            lock (clock) t = clock.AdvanceReturning(1000);
            hub.DeviceWatch.NoteReported(mac, "04080436", t, _ => { });
            hub.DeviceWatch.NoteReported(mac, "00000000", t + 1, _ => { });
        }
        Assert.True(hub.AirCapEngaged);
        writer.ApplyWindowPlan(clock.NowMs());
        Assert.True(hub.EnforcePeakAir);
        Assert.Equal(3, writer.PlanStretch);

        lateGap.SetResult();
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await inFlight);
        Assert.Equal((1, 0), hub.TakeLatePassCounts(mac));

        // A capped upload now holds the packet limit.
        Assert.Equal(Slv3Hub.WindowUploadResult.OverPacketLimit, await hub.SendRgbWindowResultAsync(mac, big, 132, 29, 53, 100));

        // Healthy echoes for a full span release it, and the plan and the hub follow at once.
        hub.DelayAsync = ms =>
        {
            lock (clock) clock.AdvanceMs(ms);
            return Task.CompletedTask;
        };
        for (var i = 0; i < 12 * 7 && hub.AirCapEngaged; i++)
        {
            long t;
            lock (clock) t = clock.AdvanceReturning(60_000 / 7);
            var idx = $"0408{i:X4}";
            hub.DeviceWatch.NoteSent(mac, idx, t);
            hub.DeviceWatch.NoteReported(mac, idx, t + 400, _ => { });
        }
        Assert.False(hub.AirCapEngaged);
        writer.ApplyWindowPlan(clock.NowMs());
        Assert.False(hub.EnforcePeakAir);
        Assert.Equal(2, writer.PlanStretch);
    }

    [Fact]
    public async Task With_no_chain_engaged_the_late_pass_check_counts_what_it_counted_before_the_cap_and_books_at_decision()
    {
        var (hub, net, _, _, _, _) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);
        hub.DelayAsync = _ => Task.CompletedTask;
        var frames = RandomWindow(60, 30, 5);
        var before = hub.UncappedAirRecent();
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await hub.SendRgbWindowResultAsync(mac, frames, 60, 30, 53, 100));
        var packets = (hub.WindowCompressedBytes(mac) + 219) / 220;
        // Headers, both first passes and both late passes (booked when decided).
        Assert.Equal(before + Slv3Hub.WindowUploadAirCost(packets), hub.UncappedAirRecent());
        // Control traffic reaches the ledger but not the meter the late-pass check reads.
        var ledger = hub.RecentAirSends();
        for (var i = 0; i < 5; i++)
        {
            hub.TryReadRfClock(out _, out _);
        }
        Assert.True(hub.RecentAirSends() > ledger);
        Assert.Equal(before + Slv3Hub.WindowUploadAirCost(packets), hub.UncappedAirRecent());
    }
}
