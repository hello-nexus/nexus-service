using Nexus.Service.Conflicts;
using Nexus.Service.Models.Conflicts;
using Nexus.Service.Lighting.Rgb;
using Xunit;

namespace Nexus.Service.Tests.Lighting.Rgb;

public class LampArrayContextTests
{
    [Fact]
    public void Names_the_running_vendor_app_and_the_windows_setting()
    {
        var line = LampArrayContext.Format(new WindowsDynamicLightingState { Available = true, Enabled = false },
            new[] { "explorer", "iGameCenter", "iGameCenter.Service", "GameBar" });

        Assert.Equal("LampArray context: windows dynamic lighting available=True enabled=False, iGame Center running (iGameCenter, iGameCenter.Service)", line);
    }

    [Fact]
    public void Says_when_the_vendor_app_is_not_running()
    {
        Assert.EndsWith("iGame Center not running", LampArrayContext.Format(new WindowsDynamicLightingState(), new[] { "explorer" }));
    }
}
