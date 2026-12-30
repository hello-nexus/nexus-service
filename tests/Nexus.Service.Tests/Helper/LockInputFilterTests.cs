using Nexus.Service.Helper;
using Xunit;

namespace Nexus.Service.Tests.Helper;

/// <summary>The second argument is the poll's time, the tick the input's own time.</summary>
public class LockInputFilterTests
{
    private const long ArmAt = 10_000_000;

    private static uint TickAt(long ms) => unchecked((uint)ms);

    private static LockInputFilter Armed(long armAt = ArmAt)
    {
        var filter = new LockInputFilter();
        filter.Arm(TickAt(armAt - 50), armAt);
        return filter;
    }

    [Fact]
    public void Input_inside_the_grace_seen_by_the_first_poll_past_it_is_ignored()
    {
        var filter = Armed();

        Assert.False(filter.ShouldReport(TickAt(ArmAt + 300), ArmAt + 500));
        Assert.False(filter.ShouldReport(TickAt(ArmAt + 300), ArmAt + 750));
    }

    [Fact]
    public void Input_late_in_the_grace_seen_by_a_late_poll_is_ignored()
    {
        var filter = Armed();

        Assert.False(filter.ShouldReport(TickAt(ArmAt + 280), ArmAt + 528));
    }

    [Fact]
    public void Input_after_the_grace_is_reported()
    {
        var filter = Armed();

        Assert.True(filter.ShouldReport(TickAt(ArmAt + 600), ArmAt + 750));
    }

    [Fact]
    public void The_grace_ends_at_its_length_measured_on_the_input()
    {
        var filter = Armed();

        Assert.False(filter.ShouldReport(TickAt(ArmAt + LockInputFilter.ArmGraceMs - 1), ArmAt + 750));
        Assert.True(filter.ShouldReport(TickAt(ArmAt + LockInputFilter.ArmGraceMs), ArmAt + 1000));
    }

    [Fact]
    public void A_touch_after_the_grace_is_reported_once_then_throttled()
    {
        var filter = Armed();

        Assert.True(filter.ShouldReport(TickAt(ArmAt + 1000), ArmAt + 1000));
        Assert.False(filter.ShouldReport(TickAt(ArmAt + 1000), ArmAt + 1250));
        Assert.False(filter.ShouldReport(TickAt(ArmAt + 1200), ArmAt + 1250));
        Assert.False(filter.ShouldReport(TickAt(ArmAt + 1700), ArmAt + 1750));
        Assert.True(filter.ShouldReport(TickAt(ArmAt + 2100), ArmAt + 2250));
    }

    [Fact]
    public void The_baseline_tick_is_never_reported()
    {
        var filter = Armed();

        Assert.False(filter.ShouldReport(TickAt(ArmAt - 50), ArmAt + 5000));
    }

    [Fact]
    public void The_grace_holds_across_the_32_bit_tick_wrap()
    {
        var armAt = (1L << 32) * 3 - 200;
        var filter = Armed(armAt);

        Assert.False(filter.ShouldReport(TickAt(armAt + 300), armAt + 500));
        Assert.True(filter.ShouldReport(TickAt(armAt + 700), armAt + 750));
    }

    [Fact]
    public void Input_from_before_the_arm_after_a_failed_baseline_read_is_ignored_inside_the_grace()
    {
        var filter = new LockInputFilter();
        filter.Arm(TickAt(ArmAt - 60_000), ArmAt - 60_000);
        filter.Arm(baselineTick: null, ArmAt);

        Assert.False(filter.ShouldReport(TickAt(ArmAt - 100), ArmAt));
        Assert.False(filter.ShouldReport(TickAt(ArmAt - 100), ArmAt + 250));
        Assert.True(filter.ShouldReport(TickAt(ArmAt + 700), ArmAt + 750));
    }
}
