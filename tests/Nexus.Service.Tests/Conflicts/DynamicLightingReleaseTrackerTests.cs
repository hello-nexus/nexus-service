using Nexus.Service.Conflicts;
using Xunit;

namespace Nexus.Service.Tests.Conflicts;

public class DynamicLightingReleaseTrackerTests
{
    [Fact]
    public void Only_an_on_to_off_change_releases()
    {
        var t = new DynamicLightingReleaseTracker();

        Assert.False(t.Observe(true));
        Assert.False(t.Observe(true));
        Assert.True(t.Observe(false));
        Assert.False(t.Observe(false));
        Assert.False(t.Observe(true));
        Assert.True(t.Observe(false));
    }

    [Fact]
    public void A_first_read_of_off_or_an_unavailable_setting_never_releases()
    {
        var t = new DynamicLightingReleaseTracker();

        Assert.False(t.Observe(false));
        Assert.False(t.Observe(null));
        Assert.False(t.Observe(false));
    }
}

public class DynamicLightingWatchStateTests
{
    [Fact]
    public void A_logoff_of_the_watched_session_ends_the_watch_and_one_of_another_session_does_not()
    {
        var state = new DynamicLightingWatchState();
        Assert.True(state.TryBeginWatch(1));

        Assert.False(state.OnLogoff(2));
        Assert.True(state.OnLogoff(1));
    }

    [Fact]
    public void A_logoff_between_the_reset_and_the_publish_refuses_the_watch()
    {
        var state = new DynamicLightingWatchState();

        Assert.False(state.OnLogoff(1));

        Assert.False(state.TryBeginWatch(1));
        Assert.True(state.TryBeginWatch(2));
    }

    [Fact]
    public void A_logoff_after_the_publish_is_reported_to_the_watch()
    {
        var state = new DynamicLightingWatchState();

        Assert.True(state.TryBeginWatch(1));

        Assert.True(state.OnLogoff(1));
    }

    [Fact]
    public void A_logoff_while_idle_still_refuses_after_a_hive_wake_until_the_next_logon()
    {
        var state = new DynamicLightingWatchState();
        Assert.False(state.OnLogoff(1));

        Assert.False(state.TryBeginWatch(1));
        Assert.Equal(DynamicLightingWatchPlan.WaitSession, DynamicLightingWatchState.Plan(DynamicLightingWatchEnd.Refused, hiveArmed: true));

        state.OnConsoleChanged();
        Assert.True(state.TryBeginWatch(1));
    }

    [Fact]
    public void A_console_change_resolves_again_at_once()
    {
        Assert.Equal(DynamicLightingWatchPlan.Resolve, DynamicLightingWatchState.Plan(DynamicLightingWatchEnd.SessionChanged, hiveArmed: true));
        Assert.Equal(DynamicLightingWatchPlan.Resolve, DynamicLightingWatchState.Plan(DynamicLightingWatchEnd.SessionChanged, hiveArmed: false));
    }

    [Fact]
    public void A_logoff_and_a_connect_signaled_together_leave_the_new_console_session_watchable()
    {
        var state = new DynamicLightingWatchState();
        Assert.True(state.TryBeginWatch(1));

        Assert.True(state.OnLogoff(1));
        state.OnConsoleChanged();
        state.EndWatch();

        Assert.True(state.TryBeginWatch(2));
        Assert.True(state.TryBeginWatch(1));
    }

    [Theory]
    [InlineData(DynamicLightingWatchEnd.Cancelled, true, DynamicLightingWatchPlan.Stop)]
    [InlineData(DynamicLightingWatchEnd.LoggedOff, true, DynamicLightingWatchPlan.WaitSession)]
    [InlineData(DynamicLightingWatchEnd.Failed, true, DynamicLightingWatchPlan.WaitSessionOrHive)]
    [InlineData(DynamicLightingWatchEnd.Failed, false, DynamicLightingWatchPlan.WaitSession)]
    public void Each_ending_picks_its_wait(DynamicLightingWatchEnd end, bool hiveArmed, DynamicLightingWatchPlan expected)
    {
        Assert.Equal(expected, DynamicLightingWatchState.Plan(end, hiveArmed));
    }

    [Theory]
    [InlineData(0x5u, DynamicLightingSessionWake.SessionChanged, true)]  // logon
    [InlineData(0x1u, DynamicLightingSessionWake.SessionChanged, true)]  // console connect
    [InlineData(0x2u, DynamicLightingSessionWake.None, false)]           // console disconnect
    [InlineData(0x7u, DynamicLightingSessionWake.None, false)]           // lock
    [InlineData(0x8u, DynamicLightingSessionWake.None, false)]           // unlock
    public void Only_logon_and_console_connect_clear_the_logoff_latch(uint eventType, DynamicLightingSessionWake wake, bool clears)
    {
        var state = new DynamicLightingWatchState();
        Assert.Equal(DynamicLightingSessionWake.None, state.OnSessionEvent(0x6, 1));

        Assert.Equal(wake, state.OnSessionEvent(eventType, 1));

        Assert.Equal(clears, state.TryBeginWatch(1));
    }

    [Fact]
    public void A_logoff_event_wakes_only_the_watch_of_that_session_and_ignores_an_unknown_session()
    {
        var state = new DynamicLightingWatchState();
        Assert.True(state.TryBeginWatch(1));

        Assert.Equal(DynamicLightingSessionWake.None, state.OnSessionEvent(0x6, -1));
        Assert.Equal(DynamicLightingSessionWake.None, state.OnSessionEvent(0x6, 2));
        Assert.Equal(DynamicLightingSessionWake.LoggedOff, state.OnSessionEvent(0x6, 1));
    }
}
