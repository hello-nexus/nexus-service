using System.Text;
using Nexus.Service.Peripherals.LianLiWireless;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3RollingRunTests
{
    // Past the first plan steps and their live interlude, every chain plays windows in turn.
    private const int SettleMs = 30_000;

    // One line per upload: virtual ms, chain, kind, payloads sent, payloads per pass, content hash without the effect index.
    private static string Describe(Slv3RollingRig rig)
    {
        var sb = new StringBuilder();
        foreach (var upload in rig.Parts.GroupBy(p => (p.Mac, p.Index, p.Window)))
        {
            var hash = 2166136261u;
            foreach (var p in upload) hash = unchecked((hash ^ (uint)p.DataHash ^ (uint)p.Part) * 16777619u);
            var first = upload.First();
            sb.Append(first.Ms - Slv3RollingRig.StartMs).Append(' ').Append(first.Mac[^2..]).Append(first.Window ? " window " : " live ")
                .Append(upload.Count()).Append('/').Append(first.Parts).Append(' ').Append(hash.ToString("X8")).Append('\n');
        }
        return sb.ToString();
    }

    // Recorded from the writer and hub without any resend of a lost upload.
    private const string LossFreeRun = """
33 60 live 5/2 1BDAC5FD
66 61 live 5/2 56E24174
99 62 live 5/2 CE32F3E5
132 63 live 5/2 EDD7F2CF
165 64 live 5/2 1BDAC5FD
198 65 live 5/2 56E24174
231 66 live 5/2 CE32F3E5
2310 60 window 52/12 3A999485
3498 61 window 48/11 E0AE5CD5
4884 62 window 52/12 8888137D
5907 63 window 48/11 F204ECBD
7491 64 window 52/12 051A887D
8877 65 window 48/11 79AEE7F5
10659 66 window 52/12 CE586BA9
11847 60 window 52/12 4B3DDF3D
13035 61 window 48/11 4D5F35B5
14223 62 window 52/12 DCAA3E65
15840 63 window 48/11 9D5C3AE5
17028 64 window 52/12 C5FED99D
17820 65 window 48/11 AA3BA925
19800 66 window 52/12 00FB9B3D
20757 60 live 5/2 1BDAC5FD
20790 61 live 5/2 56E24174
20823 62 live 5/2 CE32F3E5
20856 63 live 5/2 EDD7F2CF
20889 64 live 5/2 1BDAC5FD
20922 65 live 5/2 56E24174
20955 66 live 5/2 CE32F3E5
21285 60 window 52/12 3138A5E9
21879 61 window 48/11 A27DDB05
22473 62 window 52/12 563F2949
23067 63 window 48/11 6CAD6EFD
23694 64 window 52/12 424957B9
24288 65 window 48/11 1FEEBCF5
24882 66 window 52/12 F829603D
25476 60 window 52/12 5574F48D
26070 61 window 48/11 DB531CC5
26664 62 window 52/12 69870BF9
27258 63 window 48/11 556E556D
27852 64 window 52/12 531B9A45
28446 65 window 48/11 113FBA1D
29040 66 window 52/12 AB4DFDA5
29634 60 window 52/12 09C30A89
""";

    [Fact]
    public async Task A_run_without_losses_sends_the_recorded_uploads_at_the_recorded_ticks()
    {
        using var rig = new Slv3RollingRig();
        rig.Hub.TxBudget.TakeStats();

        await rig.Run(SettleMs);

        Assert.Equal(LossFreeRun.ReplaceLineEndings("\n").Trim(), Describe(rig).Trim());
        var stats = rig.Hub.TxBudget.TakeStats();
        Assert.Equal((0, 0), (stats.WaitMaxMs, stats.TimedOut));
    }

    [Fact]
    public async Task A_brief_zero_fan_count_changes_nothing_that_is_sent()
    {
        using var rig = new Slv3RollingRig();
        var chain = rig.Net.Fans[3];

        await rig.Run(12_000);
        chain.FanCount = 0;
        await rig.Run(5_000);
        chain.FanCount = 3;
        await rig.Run(13_000);

        Assert.Equal(LossFreeRun.ReplaceLineEndings("\n").Trim(), Describe(rig).Trim());
    }

    [Fact]
    public async Task A_lasting_zero_fan_count_or_a_changed_fan_type_takes_the_chain_out()
    {
        using var rig = new Slv3RollingRig(chains: 2);
        var chain = rig.Net.Fans[1];
        int Published() => rig.Hub.State.Fans.Single(f => f.Mac == Convert.ToHexString(chain.Mac)).FanCount;

        chain.FanCount = 0;
        await rig.Run((int)Slv3Hub.ZeroFanCountHoldMs - 1_000);
        Assert.Equal(3, Published());
        await rig.Run(2_000);
        Assert.Equal(0, Published());
        var from = rig.NowMs;
        await rig.Run(10_000);
        Assert.DoesNotContain(rig.Parts, p => p.Ms > from && p.Mac == Convert.ToHexString(chain.Mac));

        chain.FanCount = 3;
        await rig.Run(1_000);
        Assert.Equal(3, Published());
        chain.FanCount = 0;
        chain.FansType = 0;
        await rig.Run(1_000);
        Assert.Equal(0, Published());
    }

    [Fact]
    public async Task One_lost_window_is_resent_before_the_chain_reverts()
    {
        using var rig = new Slv3RollingRig();
        await rig.Run(SettleMs);
        var lost = new List<string>();
        rig.Lose = (mac, window, _) =>
        {
            if (!window || lost.Count > 0) return false;
            lost.Add(mac);
            return true;
        };

        await rig.Run(10_000);

        var victim = Assert.Single(lost);
        Assert.Empty(rig.Reverts);
        Assert.Equal((1, 1, 0, 0), rig.Hub.DeviceWatch.TakeRescueStats(victim));
        var lostAt = rig.Parts.First(p => p.Lost).Ms;
        var next = rig.Parts.First(p => p.Mac == victim && p.Ms > lostAt && p.Window).Ms;
        Assert.InRange(next - lostAt, 1_500, 1_500 + 2 * Slv3RollingRig.TickMs);
    }

    [Fact]
    public async Task Every_chain_losing_its_uploads_at_once_stays_within_the_budget()
    {
        using var rig = new Slv3RollingRig();
        await rig.Run(SettleMs);
        var from = rig.NowMs;
        // Rescues are lost too, so rescues, revert recoveries, late passes and live frames compete for the air.
        rig.Lose = (_, window, ms) => window && ms - from < 9_000;
        rig.Hub.TxBudget.TakeStats();

        await rig.Run(12_000, speed: 1);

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
        await rig.Run(SettleMs);
        rig.Hub.TxBudget.TakeStats();
        var frames = new byte[30 * 40 * 3];
        new Random(7).NextBytes(frames);

        var rescues = Task.WhenAll(rig.Net.Fans.Select(f => Task.Run(() => rig.Hub.SendRgbWindowResultAsync(
            Convert.ToHexString(f.Mac), frames, 40, 30, 53, 100, priority: Slv3UploadPriority.Recovery, maxQueueMs: 800, rescue: true))));
        while (!rescues.IsCompleted) await rig.Idle();
        var results = await rescues;

        Assert.Contains(Slv3Hub.WindowUploadResult.Sent, results);
        Assert.Contains(Slv3Hub.WindowUploadResult.NotAdmitted, results);
        Assert.True(rig.Hub.TxBudget.TakeStats().QueuedMax > 1);
        Assert.True(rig.PeakPerSecond() <= Slv3TxBudget.PayloadsPerSecond, $"the TX got {rig.PeakPerSecond()} payloads in a second");
    }
}
