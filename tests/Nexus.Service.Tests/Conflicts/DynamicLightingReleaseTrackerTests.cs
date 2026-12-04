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

public class DynamicLightingWatchRulesTests
{
    [Theory]
    [InlineData(1u, 1u, true)]
    [InlineData(1u, 2u, false)]
    public void A_logoff_ends_the_watch_only_for_the_watched_session(uint watched, uint loggedOff, bool ends)
    {
        Assert.Equal(ends, DynamicLightingWatchRules.LogoffEndsWatch(watched, loggedOff));
    }

    [Fact]
    public void No_watched_session_is_ended_by_no_logoff()
    {
        Assert.False(DynamicLightingWatchRules.LogoffEndsWatch(null, 1u));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public void Hive_changes_wake_the_wait_only_when_armed_and_no_console_logoff_is_pending(bool armed, bool afterLogoff, bool waits)
    {
        Assert.Equal(waits, DynamicLightingWatchRules.WaitsOnHives(armed, afterLogoff));
    }
}
