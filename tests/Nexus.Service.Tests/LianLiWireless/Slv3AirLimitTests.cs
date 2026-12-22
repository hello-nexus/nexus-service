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
}
