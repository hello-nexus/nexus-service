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
        // Echo rates and revert rates of the five chains over the two hours: 0A8A, 2DEE, 2F86, A1C1 healthy and 8110 weak.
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
        // The schedule is exactly what the plan before the cap computed: first passes over half of 200 per second.
        var airMs = (8.0 * chains + 0.47 * 2 * leds) * 1000 / 100;
        Assert.Equal(Math.Max(Math.Max(450, airMs), 150.0 * chains), plan.CycleMs, 3);
    }
}

public partial class Slv3HubTests
{
    // One chain of the overload bundle: its window sizes before the packet limit (data packets at full length), 4 x 132 LEDs and 1 x 174.
    private static readonly (int Leds, int Packets)[] BundleChains = { (132, 49), (132, 52), (132, 55), (132, 57), (174, 57) };

    private static byte[] RandomWindow(int leds, int frames, int seed)
    {
        var buf = new byte[leds * frames * 3];
        new Random(seed).NextBytes(buf);
        return buf;
    }

    [Fact]
    public async Task The_overload_bundle_replayed_under_the_cap_never_exceeds_the_limit_never_times_out_and_windows_do_not_run_out()
    {
        var (hub, net, _, _, _, clock) = CreateClockedHubCountingRxOpens();
        var macs = new List<string>();
        for (var i = 0; i < BundleChains.Length; i++)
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
        var leds = BundleChains.Sum(c => c.Leds);
        var plan = Slv3LightingFrameWriter.WindowPlan(BundleChains.Length, leds, capped: true);
        Assert.True(plan.Feasible);
        var requestSpacingMs = (int)(plan.CycleMs / BundleChains.Length);
        hub.TakeAirStats();

        // The writer's divisor ladder: shorten the window until it passes the firmware size cap and the packet limit.
        async Task<(Slv3Hub.WindowUploadResult Result, long TookMs, int Packets)> UploadAsync(int chain, bool forced, int seed)
        {
            var (chainLeds, packets) = BundleChains[chain];
            long startMs;
            lock (clock) startMs = clock.NowMs();
            var frames = (int)Math.Round(packets * 220.0 / (chainLeds * 3));
            var result = Slv3Hub.WindowUploadResult.TooLarge;
            var used = 0;
            for (var d = 1; d <= 6 && result == Slv3Hub.WindowUploadResult.TooLarge; d++)
            {
                var f = frames / d;
                used = f * chainLeds * 3 / 220;
                result = await hub.SendRgbWindowResultAsync(macs[chain], RandomWindow(chainLeds, f, seed + d), chainLeds, f, 53, 100, priorityLatePasses: forced);
            }
            long endMs;
            lock (clock) endMs = clock.NowMs();
            return (result, endMs - startMs, used);
        }

        var uploads = new List<Task<(Slv3Hub.WindowUploadResult Result, long TookMs, int Packets)>>();
        var totalUploads = BundleChains.Length * 12;
        var nextBackgroundMs = clock.NowMs();
        for (var i = 0; i < totalUploads; i++)
        {
            var chain = i % BundleChains.Length;
            var forced = i % 9 == 4;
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
                    // About 6 payloads a second of traffic outside the uploads.
                    while (nextBackgroundMs <= now)
                    {
                        hub.TryReadRfClock(out _, out _);
                        nextBackgroundMs += 1000 / 6;
                    }
                    clock.AdvanceMs(25);
                }
                await Task.Delay(1);
            }
        }
        var results = await Task.WhenAll(uploads);
        var stats = hub.TakeAirStats();

        Assert.All(results, r => Assert.Equal(Slv3Hub.WindowUploadResult.Sent, r.Result));
        Assert.All(results, r => Assert.True(r.Packets <= Slv3Hub.MaxWindowDataPackets, $"{r.Packets} data packets"));
        Assert.True(stats.Forced > 0);
        Assert.True(stats.Peak <= Slv3Hub.PeakAirPerSecond, $"peak {stats.Peak}");
        Assert.Equal(0, stats.Over);
        // No admission ran into its wait limit.
        Assert.True(stats.WaitMaxMs < 1_500, $"longest admission wait {stats.WaitMaxMs} ms");
        // Every upload finished inside the time the plan allows, so each window outlasts its replacement by the plan margin.
        var slot = Slv3LightingFrameWriter.CappedSlotMs(Slv3Hub.MaxWindowDataPackets);
        var longest = results.Max(r => r.TookMs);
        Assert.True(Slv3LightingFrameWriter.WindowMarginMs(plan.Stretch, plan.Frames, plan.CycleMs, longest) >= 1000, $"longest upload {longest} ms, plan assumes {200 + slot:F0} ms");
        foreach (var mac in macs)
        {
            Assert.Equal(0, hub.TakeLatePassCounts(mac).Skipped);
        }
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
        Assert.Equal(Slv3Hub.WindowUploadResult.TooLarge, await hub.SendRgbWindowResultAsync(mac, big, 132, 29, 53, 100));
        hub.EnforcePeakAir = false;
        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await hub.SendRgbWindowResultAsync(mac, big, 132, 29, 53, 100));
    }

    [Fact]
    public async Task A_forced_upload_jumps_the_admission_queue_but_still_waits_for_room()
    {
        var (hub, _, _, _, _, _) = CreateClockedHubCountingRxOpens();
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
        // The first ordinary waiter holds the gate; the second queues behind it, and the forced one goes ahead of the second.
        var first = Wait("ordinary1", false);
        await Task.Delay(50);
        var second = Wait("ordinary2", false);
        await Task.Delay(50);
        var forced = Wait("forced", true);
        await Task.Delay(50);
        Assert.Empty(order);
        hub.ReleaseAir(held);
        for (var i = 0; i < 3; i++)
        {
            var spins = 0;
            while (true)
            {
                lock (order)
                {
                    if (order.Count > i)
                    {
                        break;
                    }
                }
                Assert.True(spins++ < 2000, "waiter not admitted");
                await Task.Delay(5);
            }
            hub.ReleaseAir(tickets[i]);
        }
        await Task.WhenAll(first, second, forced);
        Assert.Equal(new[] { "ordinary1", "forced", "ordinary2" }, order);
    }
}
