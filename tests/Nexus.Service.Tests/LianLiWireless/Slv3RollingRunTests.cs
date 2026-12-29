using Nexus.Service.Lighting;
using Nexus.Service.Peripherals.LianLiWireless;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3RollingRunTests
{
    // Past the first plan steps and their live interlude, every chain plays windows in turn.
    private const int SettleMs = 30_000;

    // Both recorded from a build without any resend of a lost upload. They cover the RGB uploads only (order, tick, payload
    // count, content, spacing within the upload); bind, fan speed and clock sync frames are not compared.
    private const string LossFreeRun = """
33 60 live 5/2 3417AF21
99 61 live 5/2 75C9EDA0
165 62 live 5/2 92A79A09
231 63 live 5/2 40B2DAAB
297 64 live 5/2 3417AF21
363 65 live 5/2 75C9EDA0
429 66 live 5/2 92A79A09
2310 60 window 52/12 5E6F29E1
3498 61 window 48/11 48CD891D
4884 62 window 52/12 7B08E9A9
5907 63 window 48/11 70683DFD
7491 64 window 52/12 D214EF29
8877 65 window 48/11 FC5B7E8D
10659 66 window 52/12 7A5C1D7D
11847 60 window 52/12 928BC0B1
13035 61 window 48/11 DB027435
14223 62 window 52/12 0CC0AE41
15840 63 window 48/11 DAAF7F95
17028 64 window 52/12 E36A1D91
17820 65 window 48/11 B2025A8D
19800 66 window 52/12 FF1E3BD9
20856 60 live 5/2 3417AF21
20922 61 live 5/2 75C9EDA0
20988 62 live 5/2 92A79A09
21054 63 live 5/2 40B2DAAB
21120 64 live 5/2 3417AF21
21186 65 live 5/2 75C9EDA0
21252 66 live 5/2 92A79A09
21318 60 window 52/12 7ED1D425
21879 61 window 48/11 839CD4A5
22473 62 window 52/12 31F218C5
23067 63 window 48/11 601300ED
23694 64 window 52/12 E37B6E4D
24288 65 window 48/11 330B7AB5
24882 66 window 52/12 76A09EA9
25476 60 window 52/12 C89D5B99
26070 61 window 48/11 EFA1CCB5
26664 62 window 52/12 CA849745
27258 63 window 48/11 221E9185
27852 64 window 52/12 86C6DC81
28446 65 window 48/11 C2A55905
29040 66 window 52/12 8C49D871
29634 60 window 52/12 8C25066D
""";

    // Eight chains, one of them playing a stored effect whose speed changes halfway, with receiver list gaps.
    private const string LossFreeGapRun = """
33 67 live 10/4 C0F13343
93 60 live 5/2 3417AF21
165 61 live 5/2 75C9EDA0
231 62 live 5/2 92A79A09
297 63 live 5/2 40B2DAAB
363 64 live 5/2 3417AF21
429 65 live 5/2 75C9EDA0
495 66 live 5/2 92A79A09
2310 60 window 52/12 5E6F29E1
3498 61 window 48/11 48CD891D
4884 62 window 52/12 7B08E9A9
5907 63 window 48/11 70683DFD
7491 64 window 52/12 D214EF29
8877 65 window 48/11 FC5B7E8D
10659 66 window 52/12 7A5C1D7D
11847 60 window 52/12 928BC0B1
13035 61 window 48/11 DB027435
14223 62 window 52/12 0CC0AE41
15840 63 window 48/11 DAAF7F95
17028 64 window 52/12 E36A1D91
17820 65 window 48/11 B2025A8D
19800 66 window 52/12 FF1E3BD9
20064 67 live 10/4 5374C143
20856 60 live 5/2 3417AF21
20922 61 live 5/2 75C9EDA0
20988 62 live 5/2 92A79A09
21054 63 live 5/2 40B2DAAB
21120 64 live 5/2 3417AF21
21186 65 live 5/2 75C9EDA0
21252 66 live 5/2 92A79A09
21318 60 window 52/12 7ED1D425
21879 61 window 48/11 839CD4A5
22473 62 window 52/12 31F218C5
23067 63 window 48/11 601300ED
23694 64 window 52/12 E37B6E4D
24288 65 window 48/11 330B7AB5
24882 66 window 52/12 76A09EA9
25476 60 window 52/12 C89D5B99
26070 61 window 48/11 EFA1CCB5
26664 62 window 52/12 CA849745
27258 63 window 48/11 221E9185
27852 64 window 52/12 86C6DC81
28446 65 window 48/11 C2A55905
29040 66 window 52/12 8C49D871
29634 60 window 52/12 8C25066D
30228 61 window 48/11 E0B5444D
30822 62 window 52/12 CFD642C9
31416 63 window 48/11 6626B6C5
32010 64 window 52/12 60897BA5
32637 65 window 48/11 B960178D
33231 66 window 52/12 D41107ED
33825 60 window 52/12 F193D5F5
34419 61 window 48/11 2D43519D
35013 62 window 52/12 267B6A6D
35607 63 window 48/11 DD2E0E1D
36201 64 window 52/12 9D54A415
36795 65 window 48/11 091D1A25
37389 66 window 52/12 F85EE0F1
37983 60 window 52/12 C5D74B49
38577 61 window 48/11 B4BDD6FD
39171 62 window 52/12 2C7B5939
39765 63 window 48/11 3E6004BD
""";

    [Fact]
    public void A_run_without_losses_sends_the_recorded_uploads_at_the_recorded_ticks()
    {
        using var rig = new Slv3RollingRig();
        rig.Hub.TxBudget.TakeStats();

        rig.Run(SettleMs);

        Assert.Equal(LossFreeRun.ReplaceLineEndings("\n").Trim(), rig.Describe().Trim());
        var stats = rig.Hub.TxBudget.TakeStats();
        Assert.Equal((0, 0), (stats.WaitMaxMs, stats.TimedOut));
    }

    [Fact]
    public void Receiver_gaps_and_a_stored_effect_chain_without_losses_send_the_recorded_uploads()
    {
        using var rig = new Slv3RollingRig(chains: 8, preset: "boomerang") { ListGap = ms => ms % 17_000 > 14_400 };
        rig.Hub.TxBudget.TakeStats();

        rig.Run(20_000);
        rig.Store.Load().Devices.LianLiWireless.Chains.Values.Single().Speed = 4;
        rig.Run(20_000);

        Assert.Equal(LossFreeGapRun.ReplaceLineEndings("\n").Trim(), rig.Describe().Trim());
        var stats = rig.Hub.TxBudget.TakeStats();
        Assert.Equal((0, 0), (stats.WaitMaxMs, stats.TimedOut));
    }

    [Theory]
    [InlineData(2_000)]
    [InlineData(2_600)]
    public void Receiver_gaps_without_losses_never_rescue(int gapMs)
    {
        using var rig = new Slv3RollingRig();
        rig.Run(SettleMs);
        var from = rig.ElapsedMs;
        rig.ListGap = ms => (ms - from) % 17_000 >= 17_000 - gapMs;

        rig.Run(6 * 17_000);

        Assert.Equal(0, rig.Net.Fans.Sum(f => rig.Hub.DeviceWatch.TakeRescueStats(Convert.ToHexString(f.Mac)).Rescues));
    }

    // The largest preset compresses to this many data packets at most.
    [Theory]
    [InlineData(12)]
    [InlineData(25)]
    [InlineData(56)]
    public void A_preset_retried_near_resends_stays_within_the_budget(int packets)
    {
        using var rig = new Slv3RollingRig(chains: 8);
        rig.Run(SettleMs);
        var from = rig.NowMs;
        rig.Lose = (_, window, ms) => window && ms - from < 9_000;
        var preset = new byte[packets * 220 / 120 * 120];
        new Random(3).NextBytes(preset);
        var next = rig.NowMs;
        var sent = 0;
        while (rig.NowMs - from < 12_000)
        {
            rig.Run(Slv3RollingRig.TickMs);
            if (rig.NowMs < next || !rig.Hub.SendRgbAnimation(Convert.ToHexString(rig.Net.Fans[^1].Mac), preset, 40, preset.Length / 120, 53, 100, out _)) continue;
            next = rig.NowMs + 1_500;
            sent++;
        }

        Assert.Contains(rig.Payloads, p => p.Resend);
        Assert.True(sent >= 4, $"only {sent} presets went out");
        Assert.True(rig.PeakPerSecond(aroundResends: true) <= Slv3TxBudget.PayloadsPerSecond, $"the TX got {rig.PeakPerSecond(aroundResends: true)} payloads in a second");
    }

    // Devices off and the blackout (sleep, shutdown, lock) send black; the feature off freezes each chain on the frame it
    // shows. The moments are those where a chain was left behind or waited longest behind resends of its old content.
    [Theory]
    [InlineData("devices", false, 2_115)]
    [InlineData("devices", false, 3_899)]
    [InlineData("devices", true, 5_683)]
    [InlineData("devices", true, 7_021)]
    [InlineData("blackout", false, 2_115)]
    [InlineData("blackout", false, 4_791)]
    [InlineData("blackout", true, 5_683)]
    [InlineData("blackout", true, 7_021)]
    [InlineData("feature", false, 2_115)]
    [InlineData("feature", false, 3_899)]
    [InlineData("feature", true, 3_899)]
    [InlineData("feature", true, 4_568)]
    [InlineData("feature", true, 7_021)]
    public void Lights_off_near_resends_reaches_every_chain_soon_and_within_the_budget(string mode, bool large, int offAtMs)
    {
        using var rig = new Slv3RollingRig(large ? 8 : 7, large: large);
        rig.Run(SettleMs);
        var from = rig.NowMs;
        rig.Lose = (_, window, ms) => window && ms - from < offAtMs;
        rig.Run(offAtMs);
        var off = rig.NowMs;
        Assert.Contains(rig.Payloads, p => p.Resend);

        if (mode == "feature") rig.Store.Load().Features.Lighting = false;
        else if (mode == "devices") rig.Store.Load().Devices.DisabledLightingDevices.AddRange(rig.Engine.Devices.Select(d => d.Id));
        else
        {
            rig.Engine.SetBlackout(true);
            Assert.True(rig.Engine.WaitForBlackout(TimeSpan.FromSeconds(5)));
        }
        rig.Run(8_000);

        foreach (var fan in rig.Net.Fans)
        {
            var mac = Convert.ToHexString(fan.Mac);
            Assert.NotEqual(new byte[4], fan.EffectIndex);
            if (mode == "feature")
            {
                Assert.False(rig.Parts.Last(p => p.Mac == mac).Window, $"{mac} was left playing a window");
                Assert.DoesNotContain(rig.Parts, p => p.Mac == mac && p.Part == 0 && p.Ms > off + LightsOffMaxMs);
            }
            else
            {
                // Black compresses to one data packet, live or as a window.
                Assert.InRange(rig.Parts.First(p => p.Mac == mac && p.Ms >= off && p.Parts <= 2).Ms - off, 0, LightsOffMaxMs);
            }
        }
        Assert.True(rig.PeakPerSecond(aroundResends: true) <= Slv3TxBudget.PayloadsPerSecond);
    }

    // Well inside the time a suspend leaves for the blackout.
    private const int LightsOffMaxMs = 900;

    [Fact]
    public async Task A_rescue_gives_up_its_late_passes_at_the_end_of_its_window()
    {
        using var rig = new Slv3RollingRig();
        rig.Run(SettleMs);
        rig.Advance(2 * Slv3TxBudget.WindowMs);
        var frames = new byte[30 * 40 * 3];
        new Random(7).NextBytes(frames);
        // Leaves room for the first passes only.
        rig.Hub.TxBudget.Reserve(100);
        var from = rig.NowMs;

        var rescue = rig.Start(() => rig.Hub.SendRgbWindowResultAsync(
            Convert.ToHexString(rig.Net.Fans[0].Mac), frames, 40, 30, 53, 100, priority: Slv3UploadPriority.Recovery, maxQueueMs: 800, rescue: true, lateWithinMs: 300));
        while (!rescue.IsCompleted) rig.Advance(Slv3RollingRig.TickMs);

        Assert.Equal(Slv3Hub.WindowUploadResult.Sent, await rescue);
        Assert.InRange(rig.NowMs - from, 200, 300 + 2 * Slv3RollingRig.TickMs);
    }

    [Fact]
    public void A_brief_zero_fan_count_changes_nothing_that_is_sent()
    {
        using var rig = new Slv3RollingRig();
        var chain = rig.Net.Fans[3];

        rig.Run(12_000);
        chain.FanCount = 0;
        rig.Run(5_000);
        chain.FanCount = 3;
        rig.Run(13_000);

        Assert.Equal(LossFreeRun.ReplaceLineEndings("\n").Trim(), rig.Describe().Trim());
    }

    [Fact]
    public void A_lasting_zero_fan_count_or_a_changed_fan_type_takes_the_chain_out()
    {
        using var rig = new Slv3RollingRig(chains: 2);
        var chain = rig.Net.Fans[1];
        int Published() => rig.Hub.State.Fans.Single(f => f.Mac == Convert.ToHexString(chain.Mac)).FanCount;

        chain.FanCount = 0;
        rig.Run((int)Slv3Hub.ZeroFanCountHoldMs - 1_000);
        Assert.Equal(3, Published());
        rig.Run(2_000);
        Assert.Equal(0, Published());
        var from = rig.NowMs;
        rig.Run(10_000);
        Assert.DoesNotContain(rig.Parts, p => p.Ms > from && p.Mac == Convert.ToHexString(chain.Mac));

        chain.FanCount = 3;
        rig.Run(1_000);
        Assert.Equal(3, Published());
        chain.FanCount = 0;
        chain.FansType = 0;
        rig.Run(1_000);
        Assert.Equal(0, Published());
    }

    [Fact]
    public void One_lost_window_is_resent_before_the_chain_reverts()
    {
        using var rig = new Slv3RollingRig();
        rig.Run(SettleMs);
        var lost = new List<string>();
        rig.Lose = (mac, window, _) =>
        {
            if (!window || lost.Count > 0) return false;
            lost.Add(mac);
            return true;
        };

        rig.Run(10_000);

        var victim = Assert.Single(lost);
        Assert.Empty(rig.Reverts);
        Assert.Equal((1, 1, 0, 0, 0), rig.Hub.DeviceWatch.TakeRescueStats(victim));
        var lostAt = rig.Parts.First(p => p.Lost).Ms;
        var next = rig.Parts.First(p => p.Mac == victim && p.Ms > lostAt && p.Window && !p.Lost).Ms;
        Assert.InRange(next - lostAt, Slv3LightingFrameWriter.RescueMinAgeMs, Slv3LightingFrameWriter.RescueMaxAgeMs);
    }

    [Fact]
    public void Every_chain_losing_its_uploads_at_once_stays_within_the_budget()
    {
        using var rig = new Slv3RollingRig();
        rig.Run(SettleMs);
        var from = rig.NowMs;
        // Rescues are lost too, so rescues, revert recoveries, late passes and live frames compete for the air.
        rig.Lose = (_, window, ms) => window && ms - from < 9_000;
        rig.Hub.TxBudget.TakeStats();

        rig.Run(12_000);

        Assert.Equal(7, rig.Parts.Where(p => p.Lost).Select(p => p.Mac).Distinct().Count());
        Assert.NotEmpty(rig.Reverts);
        var rescued = rig.Net.Fans.Sum(f => rig.Hub.DeviceWatch.TakeRescueStats(Convert.ToHexString(f.Mac)).Rescues);
        Assert.True(rescued >= 3, $"only {rescued} rescues");
        var air = rig.Hub.TxBudget.TakeStats().AirMax;
        Assert.True(air <= Slv3TxBudget.PayloadsPerSecond, $"budget saw {air}");
        Assert.True(rig.PeakPerSecond() <= Slv3TxBudget.PayloadsPerSecond, $"the TX got {rig.PeakPerSecond()} payloads in a second");
    }

    [Fact]
    public async Task Seven_rescues_at_the_same_moment_queue_for_the_budget()
    {
        using var rig = new Slv3RollingRig();
        rig.Run(SettleMs);
        rig.Hub.TxBudget.TakeStats();
        var frames = new byte[30 * 40 * 3];
        new Random(7).NextBytes(frames);

        var rescues = Task.WhenAll(rig.Net.Fans.Select(f => rig.Start(() => rig.Hub.SendRgbWindowResultAsync(
            Convert.ToHexString(f.Mac), frames, 40, 30, 53, 100, priority: Slv3UploadPriority.Recovery, maxQueueMs: 800, rescue: true))));
        while (!rescues.IsCompleted) rig.Advance(Slv3RollingRig.TickMs);
        var results = await rescues;

        Assert.Contains(Slv3Hub.WindowUploadResult.Sent, results);
        Assert.Contains(Slv3Hub.WindowUploadResult.NotAdmitted, results);
        Assert.True(rig.Hub.TxBudget.TakeStats().QueuedMax > 1);
        Assert.True(rig.PeakPerSecond() <= Slv3TxBudget.PayloadsPerSecond, $"the TX got {rig.PeakPerSecond()} payloads in a second");
    }
}
