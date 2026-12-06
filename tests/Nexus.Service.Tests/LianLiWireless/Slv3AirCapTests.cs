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

    // Time moves only when the test moves it: work started through Start blocks on fake delays, and the clock steps once every started task is blocked or done.
    private sealed class SteppedClock
    {
        private readonly ManualClock _clock;
        private readonly List<(long At, TaskCompletionSource Tcs)> _pending = new();
        private readonly List<(long At, Action Run)> _scheduled = new();
        private int _active;

        public SteppedClock(Slv3Hub hub, ManualClock clock)
        {
            _clock = clock;
            hub.DelayAsync = DelayAsync;
        }

        public long Now
        {
            get
            {
                lock (_clock) return _clock.NowMs();
            }
        }

        private Task DelayAsync(int ms)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_pending) _pending.Add((Now + ms, tcs));
            return tcs.Task;
        }

        public Task<T> Start<T>(Func<Task<T>> work)
        {
            Interlocked.Increment(ref _active);
            return Task.Run(async () =>
            {
                try
                {
                    return await work();
                }
                finally
                {
                    Interlocked.Decrement(ref _active);
                }
            });
        }

        public void At(long at, Action run) => _scheduled.Add((at, run));

        public async Task SettleAsync()
        {
            for (var spins = 0; spins < 400_000; spins++)
            {
                lock (_pending)
                {
                    if (Volatile.Read(ref _active) == _pending.Count)
                    {
                        return;
                    }
                }
                if (spins % 20 == 19)
                {
                    await Task.Delay(1);
                }
                else
                {
                    await Task.Yield();
                }
            }
            throw new TimeoutException("started work neither finished nor blocked on a delay");
        }

        /// <summary>Runs the clock to <paramref name="until"/>, firing scheduled actions and waking delays in time order.</summary>
        public async Task RunToAsync(long until)
        {
            while (true)
            {
                await SettleAsync();
                long next;
                lock (_pending)
                {
                    next = _pending.Count > 0 ? _pending.Min(p => p.At) : long.MaxValue;
                }
                if (_scheduled.Count > 0)
                {
                    next = Math.Min(next, _scheduled.Min(s => s.At));
                }
                if (next > until)
                {
                    lock (_clock) _clock.AdvanceMs(until - _clock.NowMs());
                    return;
                }
                lock (_clock) _clock.AdvanceMs(Math.Max(next - _clock.NowMs(), 0));
                var now = Now;
                foreach (var due in _scheduled.Where(s => s.At <= now).OrderBy(s => s.At).ToList())
                {
                    _scheduled.Remove(due);
                    due.Run();
                }
                List<TaskCompletionSource> wake;
                lock (_pending)
                {
                    wake = _pending.Where(p => p.At <= now).Select(p => p.Tcs).ToList();
                    _pending.RemoveAll(p => p.At <= now);
                }
                foreach (var tcs in wake)
                {
                    tcs.SetResult();
                }
            }
        }

        /// <summary>Runs until every started task is done, or fails after <paramref name="limit"/> of fake time.</summary>
        public async Task RunUntilIdleAsync(long limit)
        {
            var end = Now + limit;
            while (Volatile.Read(ref _active) > 0)
            {
                await RunToAsync(Math.Min(Now + 50, end));
                Assert.True(Now < end || Volatile.Read(ref _active) == 0, "work did not finish in time");
            }
        }
    }

    private static (Slv3Hub Hub, ManualClock Clock, List<string> Macs) CreateAirHub(int chains)
    {
        var (hub, net, tx, _, _, clock) = CreateClockedHubCountingRxOpens();
        var macs = new List<string>();
        for (var i = 0; i < chains; i++)
        {
            var mac = new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, (byte)(0x60 + i) };
            net.Fans.Add(new SimulatedFan { Mac = mac, MasterMac = net.MasterMac, RxType = 3 });
            macs.Add(Convert.ToHexString(mac));
        }
        Assert.True(hub.DriveTick());
        hub.EnforcePeakAir = true;
        // Each payload takes a couple of ms to hand to the TX, so an upload's writes span real time (its first frame advances the clock; later frames of the same payload do not).
        tx.OnSend = frame =>
        {
            if (frame.Length > 1 && frame[0] == Slv3Protocol.UsbSendRf && frame[1] == 0)
            {
                lock (clock) clock.AdvanceMs(2);
            }
        };
        // A few uploads first: the hub takes the pace of writes from measured uploads and only trusts it from the third on.
        hub.DelayAsync = ms =>
        {
            lock (clock) clock.AdvanceMs(ms);
            return Task.CompletedTask;
        };
        var warm = RandomWindow(40, 30, 99);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(Slv3Hub.WindowUploadResult.Sent, hub.SendRgbWindowResultAsync(macs[0], warm, 40, 30, 53, 100).GetAwaiter().GetResult());
        }
        lock (clock) clock.AdvanceMs(2 * Slv3AirLedger.WindowMs);
        hub.TakeAirStats();
        hub.TakeLatePassCounts(macs[0]);
        return (hub, clock, macs);
    }

    // A window at the packet limit: close to the whole upload budget.
    private static byte[] LimitWindow(int seed) => RandomWindow(132, 21, seed);

    [Fact]
    public async Task The_planned_round_for_the_overload_bundle_with_a_stacked_resend_cluster_stays_inside_the_budget_and_no_planned_window_runs_out()
    {
        var (hub, clock, macs) = CreateAirHub(BundleChainLeds.Length);
        var stepped = new SteppedClock(hub, clock);
        var writer = CreateWriterFor(hub);
        var plan = Slv3LightingFrameWriter.WindowPlan(BundleChainLeds.Length, BundleChainLeds.Sum(), capped: true, BundleChainLeds);
        Assert.True(plan.Feasible);
        Assert.Equal(5, plan.Stretch);
        var spacing = (long)(plan.CycleMs / BundleChainLeds.Length);
        var cycle = (long)plan.CycleMs;
        var start = stepped.Now;
        var full = BundleChainLeds.Select((leds, i) => RandomWindow(leds, Slv3LightingFrameWriter.LongWindowFrames, 70 + i)).ToArray();

        var forcedOutstanding = new HashSet<int>();
        var planned = new List<Task<(int Chain, long RequestedMs, long DoneMs, Slv3Hub.WindowUploadResult Result)>>();
        var forced = new List<Task<(int Chain, long RequestedMs, long DoneMs, Slv3Hub.WindowUploadResult Result)>>();
        Task<(int Chain, long RequestedMs, long DoneMs, Slv3Hub.WindowUploadResult Result)> Begin(int chain, bool isForced)
        {
            var requested = stepped.Now;
            return stepped.Start(async () =>
            {
                var st = new Slv3LightingFrameWriter.ChainRolling { UploadPriority = isForced };
                await writer.UploadWindowAsync(macs[chain], st, full[chain], BundleChainLeds[chain], 1000, 1, 53 * 6, windowId: chain, frames: Slv3LightingFrameWriter.LongWindowFrames);
                if (isForced)
                {
                    lock (forcedOutstanding) forcedOutstanding.Remove(chain);
                }
                return (chain, requested, stepped.Now, st.UploadResult);
            });
        }

        const int Cycles = 12;
        for (var c = 0; c < Cycles; c++)
        {
            for (var chain = 0; chain < BundleChainLeds.Length; chain++)
            {
                var thisChain = chain;
                stepped.At(start + c * cycle + chain * spacing, () =>
                {
                    // A chain with a forced upload outstanding has its window replaced by it: that upload is its turn.
                    lock (forcedOutstanding)
                    {
                        if (forcedOutstanding.Contains(thisChain))
                        {
                            return;
                        }
                    }
                    planned.Add(Begin(thisChain, false));
                });
            }
        }
        // Four chains revert together once their planned uploads of cycle 4 are done, on top of the round.
        var clusterAt = start + 3 * cycle + 4 * spacing + 50;
        stepped.At(clusterAt, () =>
        {
            for (var chain = 0; chain < 4; chain++)
            {
                lock (forcedOutstanding) forcedOutstanding.Add(chain);
                forced.Add(Begin(chain, true));
            }
        });

        await stepped.RunToAsync(start + Cycles * cycle);
        await stepped.RunUntilIdleAsync(60_000);
        var stats = hub.TakeAirStats();
        var plannedDone = await Task.WhenAll(planned);
        var forcedDone = await Task.WhenAll(forced);

        Assert.All(plannedDone.Concat(forcedDone), r => Assert.Equal(Slv3Hub.WindowUploadResult.Sent, r.Result));
        // Upload traffic never exceeds the budget in any window, late passes included, and nothing else was on the air.
        Assert.True(hub.WindowPayloadMs >= 1.5);
        Assert.True(stats.AdmittedPeak <= Slv3Hub.UploadAirBudget, $"admitted peak {stats.AdmittedPeak}");
        Assert.True(stats.Peak <= Slv3Hub.UploadAirBudget, $"peak {stats.Peak}");
        Assert.Equal(0, stats.Over);
        Assert.Equal(4, stats.Forced);
        // Every planned window outlasts its replacement: the round plus the wait and the upload fit inside it with the plan margin.
        var worst = plannedDone.Max(r => r.DoneMs - r.RequestedMs);
        Assert.True(Slv3LightingFrameWriter.WindowMarginMs(plan.Stretch, plan.Frames, plan.CycleMs, worst) >= 1000, $"worst planned upload {worst} ms");
        // The forced uploads took the spare slots, all inside a few cycles.
        Assert.All(forcedDone, r => Assert.True(r.DoneMs - clusterAt <= 6 * cycle, $"forced upload took {r.DoneMs - clusterAt} ms"));
        Assert.True(stats.ForcedWaitMaxMs > 0);
    }

    [Fact]
    public async Task Six_uploads_queued_at_once_are_admitted_one_burst_per_window()
    {
        var (hub, clock, macs) = CreateAirHub(6);
        var stepped = new SteppedClock(hub, clock);
        var uploads = macs.Select((mac, i) => stepped.Start(() => hub.SendRgbWindowResultAsync(mac, LimitWindow(10 + i), 132, 21, 53, 100))).ToList();
        await stepped.SettleAsync();
        // One is admitted and writing; the other five queue for room.
        Assert.Equal(5, hub.AirQueued());
        var begin = stepped.Now;
        await stepped.RunUntilIdleAsync(60_000);
        // About one window between neighbours, so six uploads take about five windows plus one write span.
        Assert.True(hub.WindowPayloadMs >= 1.5);
        Assert.True(stepped.Now - begin <= 5 * 1_100 + 500, $"took {stepped.Now - begin} ms");
        var stats = hub.TakeAirStats();
        Assert.All(await Task.WhenAll(uploads), r => Assert.Equal(Slv3Hub.WindowUploadResult.Sent, r));
        Assert.True(stats.AdmittedPeak <= Slv3Hub.UploadAirBudget, $"admitted peak {stats.AdmittedPeak}");
        Assert.Equal(0, stats.Over);
        foreach (var mac in macs)
        {
            Assert.Equal((1, 0), hub.TakeLatePassCounts(mac));
        }
    }

    [Fact]
    public async Task A_planned_upload_arriving_later_goes_before_a_forced_one_that_is_already_waiting()
    {
        var (hub, clock, macs) = CreateAirHub(3);
        var stepped = new SteppedClock(hub, clock);
        var holder = stepped.Start(() => hub.SendRgbWindowResultAsync(macs[0], LimitWindow(1), 132, 21, 53, 100));
        await stepped.SettleAsync();
        var forced = stepped.Start(async () =>
        {
            await hub.SendRgbWindowResultAsync(macs[1], LimitWindow(2), 132, 21, 53, 100, priorityLatePasses: true);
            return stepped.Now;
        });
        await stepped.SettleAsync();
        Assert.Equal(1, hub.AirQueued());
        var planned = stepped.Start(async () =>
        {
            await hub.SendRgbWindowResultAsync(macs[2], LimitWindow(3), 132, 21, 53, 100);
            return stepped.Now;
        });
        await stepped.SettleAsync();
        Assert.Equal(2, hub.AirQueued());
        await stepped.RunUntilIdleAsync(60_000);
        Assert.True(await planned < await forced, "the planned upload finished first");
        var stats = hub.TakeAirStats();
        Assert.True(stats.AdmittedPeak <= Slv3Hub.UploadAirBudget);
        Assert.True(stats.ForcedWaitMaxMs >= stats.WaitMaxMs - 1);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(25)]
    public async Task Outside_traffic_does_not_starve_uploads_and_adds_only_its_own_amount_to_the_peak(int outsidePerSecond)
    {
        var (hub, clock, macs) = CreateAirHub(3);
        var stepped = new SteppedClock(hub, clock);
        var interval = 1000 / outsidePerSecond;
        void Outside()
        {
            hub.TryReadRfClock(out _, out _);
            stepped.At(stepped.Now + interval, Outside);
        }
        stepped.At(stepped.Now + interval, Outside);
        var begin = stepped.Now;
        var uploads = macs.Select((mac, i) => stepped.Start(() => hub.SendRgbWindowResultAsync(mac, LimitWindow(20 + i), 132, 21, 53, 100))).ToList();
        await stepped.SettleAsync();
        while (uploads.Any(u => !u.IsCompleted))
        {
            await stepped.RunToAsync(stepped.Now + 50);
            Assert.True(stepped.Now - begin < 20_000, "uploads were starved");
        }
        var stats = hub.TakeAirStats();
        Assert.All(await Task.WhenAll(uploads), r => Assert.Equal(Slv3Hub.WindowUploadResult.Sent, r));
        // The writes span real time, and still three uploads follow each other about one window apart, not one window plus the write span.
        Assert.True(hub.WindowPayloadMs >= 1.5);
        Assert.True(stepped.Now - begin <= 2 * 1_100 + 500, $"took {stepped.Now - begin} ms");
        Assert.True(stats.AdmittedPeak <= Slv3Hub.UploadAirBudget, $"admitted peak {stats.AdmittedPeak}");
        // The window is inclusive of both ends, so it can hold one more outside payload than the rate.
        var outsideInWindow = (int)Math.Ceiling(1000.0 / interval) + 1;
        Assert.True(stats.Peak <= Slv3Hub.UploadAirBudget + outsideInWindow, $"peak {stats.Peak}");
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
        var reachedGap = new TaskCompletionSource();
        hub.DelayAsync = async ms =>
        {
            if (ms == Slv3Hub.WindowLateGapMs)
            {
                reachedGap.TrySetResult();
                await lateGap.Task;
            }
            lock (clock) clock.AdvanceMs(ms);
        };
        var big = RandomWindow(132, 29, 3);
        var inFlight = Task.Run(() => hub.SendRgbWindowResultAsync(mac, big, 132, 29, 53, 100));
        // The burst is written; the upload now waits for its late-pass gap.
        await reachedGap.Task;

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

    [Fact]
    public void A_burst_that_lands_earlier_than_modelled_cannot_share_a_window_the_admission_check_kept_it_out_of()
    {
        // Payloads already written, then an unwritten burst planned just past one window later (plus the allowance).
        var plannedAt = Slv3AirLedger.WindowMs + Slv3Hub.AirJitterMs;
        var asPoints = new List<(double Lo, double Hi, int Count)> { (0, 0, 80), (plannedAt, plannedAt, 86) };
        // Taken at its planned time alone it looks safe, which is the gap a one-sided allowance leaves.
        Assert.True(Slv3AirSchedule.Fits(asPoints, Slv3Hub.UploadAirBudget));
        // Allowed to land the jitter allowance earlier or later, the burst can share a window with the first, and the check refuses it.
        var asIntervals = new List<(double Lo, double Hi, int Count)>
        {
            (0, 0, 80),
            (plannedAt - Slv3Hub.AirJitterMs, plannedAt + Slv3Hub.AirJitterMs, 86),
        };
        Assert.False(Slv3AirSchedule.Fits(asIntervals, Slv3Hub.UploadAirBudget));
        // A burst planned a whole allowance further out stays admissible.
        var later = new List<(double Lo, double Hi, int Count)>
        {
            (0, 0, 80),
            (plannedAt + 1, plannedAt + 1 + 2 * Slv3Hub.AirJitterMs, 86),
        };
        Assert.True(Slv3AirSchedule.Fits(later, Slv3Hub.UploadAirBudget));
    }

    [Fact]
    public async Task One_stalled_write_does_not_move_the_pace_admission_and_the_plan_use()
    {
        var (hub, net, tx, _, _, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);
        var stall = false;
        tx.OnSend = frame =>
        {
            if (frame.Length > 1 && frame[0] == Slv3Protocol.UsbSendRf && frame[1] == 0)
            {
                lock (clock) clock.AdvanceMs(stall ? 500 : 2);
                stall = false;
            }
        };
        hub.DelayAsync = ms =>
        {
            lock (clock) clock.AdvanceMs(ms);
            return Task.CompletedTask;
        };
        var frames = RandomWindow(40, 30, 5);
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await hub.SendRgbWindowResultAsync(mac, frames, 40, 30, 53, 100));
        }
        Assert.InRange(hub.WindowPayloadMs, 1.9, 2.1);
        // A write that took half a second adds several ms per payload to that upload's average, but not to the pace.
        stall = true;
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await hub.SendRgbWindowResultAsync(mac, frames, 40, 30, 53, 100));
        Assert.InRange(hub.WindowPayloadMs, 1.9, 2.1);
    }

    [Fact]
    public async Task The_first_capped_upload_waits_for_an_uncapped_one_still_in_flight_and_its_payloads_count_in_the_window()
    {
        var (hub, clock, macs) = CreateAirHub(2);
        hub.EnforcePeakAir = false;
        var stepped = new SteppedClock(hub, clock);
        var frames = LimitWindow(1);
        var uncapped = stepped.Start(() => hub.SendRgbWindowResultAsync(macs[0], frames, 132, 21, 53, 100));
        // The uncapped upload has written its burst and waits for its late-pass gap.
        await stepped.SettleAsync();
        hub.EnforcePeakAir = true;
        var capped = stepped.Start(() => hub.SendRgbWindowResultAsync(macs[1], LimitWindow(2), 132, 21, 53, 100));
        await stepped.SettleAsync();
        Assert.Equal(1, hub.AirQueued());
        await stepped.RunUntilIdleAsync(60_000);
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await uncapped);
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await capped);
        var stats = hub.TakeAirStats();
        // The uncapped upload's burst and late passes and the capped upload together never put more than an upload's budget in one window.
        Assert.True(stats.AdmittedPeak <= Slv3Hub.UploadAirBudget, $"admitted peak {stats.AdmittedPeak}");
        Assert.Equal(0, stats.Over);
    }

    private static Nexus.Service.Peripherals.Hyte.Np50.RgbColor[] LiveFrame(int leds)
    {
        var frame = new Nexus.Service.Peripherals.Hyte.Np50.RgbColor[leds];
        for (var i = 0; i < leds; i++)
        {
            frame[i] = new Nexus.Service.Peripherals.Hyte.Np50.RgbColor((byte)i, (byte)(i * 3), 7);
        }
        return frame;
    }

    [Fact]
    public void Live_pushes_go_freely_while_the_air_has_room_and_without_the_cap_they_all_go()
    {
        var (hub, clock, macs) = CreateAirHub(1);
        var leds = LiveFrame(132);
        hub.EnforcePeakAir = false;
        for (var i = 0; i < 4; i++)
        {
            Assert.True(hub.SendRgbFrame(macs[0], leds, 100, 53, out _));
            lock (clock) clock.AdvanceMs(50);
        }
        hub.EnforcePeakAir = true;
        // Nothing else is on the air: pushes keep going at the writer's pace, not one per window.
        for (var i = 0; i < 6; i++)
        {
            Assert.True(hub.SendRgbFrame(macs[0], leds, 100, 53, out _));
            lock (clock) clock.AdvanceMs(100);
        }
    }

    [Fact]
    public async Task A_live_push_never_pushes_an_uploads_window_over_the_bound_and_goes_in_the_room_the_uploads_leave()
    {
        var (hub, clock, macs) = CreateAirHub(2);
        var stepped = new SteppedClock(hub, clock);
        var leds = LiveFrame(132);
        var upload = stepped.Start(() => hub.SendRgbWindowResultAsync(macs[0], LimitWindow(5), 132, 21, 53, 100));
        await stepped.SettleAsync();
        // The upload holds nearly the whole budget of the window it is in: a push does not go, and does not wait either.
        Assert.False(hub.SendRgbFrame(macs[1], leds, 100, 53, out _));
        await stepped.RunUntilIdleAsync(10_000);
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await upload);
        // A window later there is room again.
        await stepped.RunToAsync(stepped.Now + 2 * Slv3AirLedger.WindowMs);
        Assert.True(hub.SendRgbFrame(macs[1], leds, 100, 53, out _));
        var stats = hub.TakeAirStats();
        Assert.True(stats.AdmittedPeak <= Slv3Hub.UploadAirBudget, $"admitted peak {stats.AdmittedPeak}");
    }

    [Fact]
    public async Task Live_pushes_tried_every_so_often_beside_the_planned_round_stay_inside_the_bound_and_are_not_starved()
    {
        var (hub, clock, macs) = CreateAirHub(BundleChainLeds.Length);
        var stepped = new SteppedClock(hub, clock);
        var writer = CreateWriterFor(hub);
        var plan = Slv3LightingFrameWriter.WindowPlan(BundleChainLeds.Length, BundleChainLeds.Sum(), capped: true, BundleChainLeds, hub.WindowPayloadMs);
        var spacing = (long)(plan.CycleMs / BundleChainLeds.Length);
        var cycle = (long)plan.CycleMs;
        var start = stepped.Now;
        var full = BundleChainLeds.Select((l, i) => RandomWindow(l, Slv3LightingFrameWriter.LongWindowFrames, 40 + i)).ToArray();
        const int Cycles = 3;
        var uploads = new List<Task<Slv3Hub.WindowUploadResult>>();
        for (var c = 0; c < Cycles; c++)
        {
            for (var chain = 0; chain < BundleChainLeds.Length; chain++)
            {
                var thisChain = chain;
                stepped.At(start + c * cycle + chain * spacing, () => uploads.Add(stepped.Start(async () =>
                {
                    var st = new Slv3LightingFrameWriter.ChainRolling();
                    await writer.UploadWindowAsync(macs[thisChain], st, full[thisChain], BundleChainLeds[thisChain], 1000, 1, 53 * 6, windowId: thisChain, frames: Slv3LightingFrameWriter.LongWindowFrames);
                    return st.UploadResult;
                })));
            }
        }
        // A chain stuck on live frames: the writer keeps trying one at a steady pace.
        var leds = LiveFrame(132);
        var tried = 0;
        var went = 0;
        void TryLive()
        {
            tried++;
            if (hub.SendRgbFrame(macs[0], leds, 100, 53, out _))
            {
                went++;
            }
            stepped.At(stepped.Now + 250, TryLive);
        }
        stepped.At(start + 250, TryLive);
        await stepped.RunToAsync(start + Cycles * cycle);
        await stepped.RunUntilIdleAsync(60_000);
        var stats = hub.TakeAirStats();
        Assert.All(await Task.WhenAll(uploads), r => Assert.Equal(Slv3Hub.WindowUploadResult.Sent, r));
        // Live payloads count with the uploads' in the window admission paces, and the two together never went over the budget.
        Assert.True(stats.AdmittedPeak <= Slv3Hub.UploadAirBudget, $"admitted peak {stats.AdmittedPeak}");
        Assert.Equal(0, stats.Over);
        // The spare slot and the gaps between uploads leave room: pushes go, though far from every try, and no upload was starved by them.
        Assert.True(went > 0, "no live push went");
        Assert.True(went < tried);
        Console.WriteLine($"live pushes: {went} of {tried} tries over {Cycles} cycles of {cycle} ms");
    }

    [Fact]
    public async Task A_capped_waiter_is_not_stranded_when_the_cap_turns_off_under_it_and_the_chain_keeps_uploading()
    {
        var (hub, clock, macs) = CreateAirHub(2);
        var stepped = new SteppedClock(hub, clock);
        var first = stepped.Start(() => hub.SendRgbWindowResultAsync(macs[0], LimitWindow(1), 132, 21, 53, 100));
        await stepped.SettleAsync();
        var waiting = stepped.Start(() => hub.SendRgbWindowResultAsync(macs[1], LimitWindow(2), 132, 21, 53, 100));
        await stepped.SettleAsync();
        Assert.Equal(1, hub.AirQueued());
        // The plan turns the cap off (it can no longer fit): the waiter leaves admission and goes out uncapped, promptly.
        hub.EnforcePeakAir = false;
        await stepped.RunToAsync(stepped.Now + 3_000);
        Assert.True(waiting.IsCompleted, "the waiter was not released");
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await waiting);
        Assert.Equal(0, hub.AirQueued());
        await stepped.RunUntilIdleAsync(10_000);
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await first);
        Assert.Equal(0, hub.UncappedWindowUploads);
        // The chain keeps uploading, and once the cap is back on the next upload is admitted fresh.
        var uncappedAgain = stepped.Start(() => hub.SendRgbWindowResultAsync(macs[1], LimitWindow(3), 132, 21, 53, 100));
        await stepped.RunUntilIdleAsync(10_000);
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await uncappedAgain);
        hub.EnforcePeakAir = true;
        var after = stepped.Start(() => hub.SendRgbWindowResultAsync(macs[1], LimitWindow(4), 132, 21, 53, 100));
        await stepped.RunUntilIdleAsync(10_000);
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await after);
        Assert.Equal(0, hub.UncappedWindowUploads);
    }

    [Fact]
    public async Task An_uncapped_upload_is_counted_from_the_cap_decision_so_a_flip_mid_burst_cannot_let_a_capped_one_land_on_it()
    {
        var (hub, net, tx, _, _, clock) = CreateClockedHubCountingRxOpens();
        var macs = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            var mac = new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, (byte)(0x60 + i) };
            net.Fans.Add(new SimulatedFan { Mac = mac, MasterMac = net.MasterMac, RxType = 3 });
            macs.Add(Convert.ToHexString(mac));
        }
        Assert.True(hub.DriveTick());
        hub.TakeAirStats();
        var stepped = new SteppedClock(hub, clock);
        var flipped = false;
        // The cap flips on in the middle of the first upload's burst, after it decided it was uncapped.
        tx.OnSend = frame =>
        {
            if (!flipped && frame.Length > 5 && frame[0] == Slv3Protocol.UsbSendRf && frame[5] == Slv3Protocol.RfRgbSync)
            {
                flipped = true;
                hub.EnforcePeakAir = true;
            }
            if (frame.Length > 1 && frame[0] == Slv3Protocol.UsbSendRf && frame[1] == 0)
            {
                lock (clock) clock.AdvanceMs(2);
            }
        };
        var uncapped = stepped.Start(() => hub.SendRgbWindowResultAsync(macs[0], LimitWindow(1), 132, 21, 53, 100));
        await stepped.SettleAsync();
        Assert.True(flipped);
        Assert.Equal(1, hub.UncappedWindowUploads);
        var capped = stepped.Start(() => hub.SendRgbWindowResultAsync(macs[1], LimitWindow(2), 132, 21, 53, 100));
        await stepped.SettleAsync();
        Assert.Equal(1, hub.AirQueued());
        await stepped.RunUntilIdleAsync(60_000);
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await uncapped);
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await capped);
        var stats = hub.TakeAirStats();
        Assert.True(stats.AdmittedPeak <= Slv3Hub.UploadAirBudget, $"admitted peak {stats.AdmittedPeak}");
        Assert.Equal(0, hub.UncappedWindowUploads);
    }

    [Fact]
    public async Task An_uncapped_upload_that_ends_early_is_not_left_counted()
    {
        var (hub, _, _, _, _, _) = CreateClockedHubCountingRxOpens();
        hub.EnforcePeakAir = false;
        // A chain the hub does not know: the upload ends before any air traffic.
        Assert.Equal(Slv3Hub.WindowUploadResult.Failed, await hub.SendRgbWindowResultAsync("0000000000FF", LimitWindow(1), 132, 21, 53, 100));
        Assert.Equal(0, hub.UncappedWindowUploads);
    }

    [Fact]
    public async Task A_slow_first_upload_does_not_set_the_pace_until_enough_uploads_were_measured()
    {
        var (hub, net, tx, _, _, clock) = CreateClockedHubCountingRxOpens();
        net.Fans.Add(new SimulatedFan { Mac = FanMac, MasterMac = net.MasterMac, RxType = 3 });
        Assert.True(hub.DriveTick());
        var mac = Convert.ToHexString(FanMac);
        var cold = true;
        tx.OnSend = frame =>
        {
            if (frame.Length > 1 && frame[0] == Slv3Protocol.UsbSendRf && frame[1] == 0)
            {
                lock (clock) clock.AdvanceMs(cold ? 20 : 2);
            }
        };
        hub.DelayAsync = ms =>
        {
            lock (clock) clock.AdvanceMs(ms);
            return Task.CompletedTask;
        };
        var frames = RandomWindow(40, 30, 5);
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await hub.SendRgbWindowResultAsync(mac, frames, 40, 30, 53, 100));
        cold = false;
        Assert.Equal(0, hub.WindowPayloadMs);
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await hub.SendRgbWindowResultAsync(mac, frames, 40, 30, 53, 100));
        Assert.Equal(0, hub.WindowPayloadMs);
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await hub.SendRgbWindowResultAsync(mac, frames, 40, 30, 53, 100));
        // Three measured: the median is the steady pace, not the cold one.
        Assert.InRange(hub.WindowPayloadMs, 1.9, 2.1);
    }

    [Fact]
    public async Task A_forced_upload_that_waited_a_full_cycle_takes_the_next_planned_turn_even_under_a_steady_stream_of_planned_ones()
    {
        var (hub, clock, macs) = CreateAirHub(3);
        hub.AirCycleMs = 3_000;
        var stepped = new SteppedClock(hub, clock);
        var start = stepped.Now;
        var holder = stepped.Start(() => hub.SendRgbWindowResultAsync(macs[0], LimitWindow(1), 132, 21, 53, 100));
        await stepped.SettleAsync();
        var forced = stepped.Start(async () =>
        {
            await hub.SendRgbWindowResultAsync(macs[1], LimitWindow(2), 132, 21, 53, 100, priorityLatePasses: true);
            return stepped.Now - start;
        });
        await stepped.SettleAsync();
        Assert.Equal(1, hub.AirQueued());
        // Planned uploads keep arriving faster than they are served.
        var plannedDone = new List<long>();
        const int Planned = 24;
        for (var i = 0; i < Planned; i++)
        {
            var seed = 10 + i;
            stepped.At(start + 100 + i * 600, () => stepped.Start(async () =>
            {
                await hub.SendRgbWindowResultAsync(macs[2], LimitWindow(seed), 132, 21, 53, 100);
                lock (plannedDone) plannedDone.Add(stepped.Now - start);
                return 0;
            }));
        }
        await stepped.RunToAsync(start + 100 + Planned * 600);
        await stepped.RunUntilIdleAsync(120_000);
        await holder;
        var forcedDoneMs = await forced;
        // It waited its cycle, then took the next planned turn: about a cycle plus a few uploads, not behind the whole stream.
        Assert.True(forcedDoneMs <= 3_000 + 4 * 1_105 + 1_000, $"forced upload done after {forcedDoneMs} ms");
        Assert.True(plannedDone.Count(d => d > forcedDoneMs) >= 5, "planned uploads after it");
        var stats = hub.TakeAirStats();
        Assert.True(stats.AdmittedPeak <= Slv3Hub.UploadAirBudget, $"admitted peak {stats.AdmittedPeak}");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(10)]
    [InlineData(40)]
    public void Pair_spacing_is_the_least_that_fits_at_any_pace(double payloadMs)
    {
        var burst = Slv3Hub.WindowHeaderRepeats + Slv3Hub.WindowDataPasses * Slv3Hub.MaxWindowDataPackets;
        var owed = Slv3Hub.WindowLatePasses * Slv3Hub.MaxWindowDataPackets;
        var spacing = Slv3AirSchedule.PairSpacingMs(burst, owed, payloadMs, Slv3Hub.WindowLatePasses, Slv3Hub.WindowLateGapMs, Slv3Hub.UploadAirBudget, Slv3Hub.AirJitterMs);
        bool FitsAt(double at)
        {
            var items = new List<(double Lo, double Hi, int Count)>();
            for (var k = 0; k < burst + owed; k++)
            {
                var offset = Slv3AirSchedule.OffsetMs(k, burst, owed, payloadMs, Slv3Hub.WindowLatePasses, Slv3Hub.WindowLateGapMs);
                items.Add((offset - Slv3Hub.AirJitterMs, offset + Slv3Hub.AirJitterMs, 1));
                items.Add((at + offset - Slv3Hub.AirJitterMs, at + offset + Slv3Hub.AirJitterMs, 1));
            }
            return Slv3AirSchedule.Fits(items, Slv3Hub.UploadAirBudget);
        }
        Assert.True(spacing < Slv3AirSchedule.Unfit);
        Assert.True(FitsAt(spacing));
        if (spacing > 10)
        {
            Assert.False(FitsAt(spacing - 10));
        }
    }
}
