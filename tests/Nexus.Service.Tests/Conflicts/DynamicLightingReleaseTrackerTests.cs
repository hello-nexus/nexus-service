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
