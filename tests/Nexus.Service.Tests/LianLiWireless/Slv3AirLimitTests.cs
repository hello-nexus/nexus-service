using Nexus.Service.Peripherals.LianLiWireless;

namespace Nexus.Service.Tests.LianLiWireless;

/// <summary>The lighting payloads really written stay within the limit in every second, with no lost upload anywhere.</summary>
public class Slv3AirLimitTests
{
    [Fact]
    public void Large_stored_effects_on_seven_chains_wait_for_room_and_all_play()
    {
        using var rig = new Slv3RollingRig(7, preset: "twinkle", presets: 7);
        rig.Run(20_000);
        AssertAllPlayedWithinTheLimit(rig, 0);

        var changedAt = rig.NowMs;
        rig.Payloads.Clear();
        rig.Parts.Clear();
        foreach (var chain in rig.Store.Load().Devices.LianLiWireless.Chains.Values) chain.Speed = chain.Speed == 4 ? 3 : 4;
        rig.Run(10_000);
        AssertAllPlayedWithinTheLimit(rig, changedAt);
        // 7 effects of 76 payloads, two to a second.
        Assert.InRange(rig.Parts.Where(p => p.Parts > 20).Max(p => p.Ms) - changedAt, 3_000, 5_000);
    }

    private static void AssertAllPlayedWithinTheLimit(Slv3RollingRig rig, long fromMs)
    {
        Assert.InRange(rig.LightingPeakPerSecond(), 76, Slv3TxBudget.PayloadsPerSecond);
        Assert.Equal(7, rig.Parts.Where(p => p.Ms >= fromMs && !p.Window && p.Parts > 20).Select(p => p.Mac).Distinct().Count());
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    public void Late_copies_written_after_they_are_counted_stay_within_the_limit(int chains)
    {
        using var rig = new Slv3RollingRig(chains, large: true);

        rig.Run(45_000);

        Assert.InRange(rig.LightingPeakPerSecond(), 100, Slv3TxBudget.PayloadsPerSecond);
        Assert.Empty(rig.Reverts);
        Assert.Equal(chains, rig.Parts.Where(p => p.Window).Select(p => p.Mac).Distinct().Count());
    }

    /// <summary>The payload counts and hashes come from the code before stored effects and late copies waited for room.</summary>
    [Theory]
    [InlineData(2, 3244, "621E6DDD")]
    [InlineData(4, 3256, "6055DAEF")]
    [InlineData(6, 2940, "D6E3CEB5")]
    [InlineData(0, 3265, "E12E2978")]
    public void Lighting_within_the_limit_goes_out_unchanged_when_control_frames_bring_the_total_over_it(int chains, int payloads, string hash)
    {
        using var rig = chains == 0 ? new Slv3RollingRig(strimer: true, cableLit: 980) : new Slv3RollingRig(chains, large: true, noise: 23);

        rig.Run(25_000);

        Assert.InRange(rig.LightingPeakPerSecond(), 172, Slv3TxBudget.PayloadsPerSecond);
        Assert.InRange(rig.PeakPerSecond(), Slv3TxBudget.PayloadsPerSecond + 1, 188);
        Assert.Equal((payloads, hash), (rig.Payloads.Count, rig.TrafficHash()));
    }
}
