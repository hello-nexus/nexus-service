using Nexus.Service.Lifecycle;
using Xunit;

namespace Nexus.Service.Tests.Lifecycle;

public class HelperSpawnProbeTests
{
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public void Only_a_session_with_no_nexus_process_before_or_after_is_retried_early(bool existedBefore, bool appeared, bool retry)
    {
        Assert.Equal(retry, HelperSpawnProbe.ShouldFastRetry(existedBefore, appeared));
    }
}
