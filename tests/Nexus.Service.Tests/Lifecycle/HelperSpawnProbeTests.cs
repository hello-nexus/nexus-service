using Nexus.Service.Lifecycle;
using Xunit;

namespace Nexus.Service.Tests.Lifecycle;

public class HelperSpawnProbeTests
{
    [Theory]
    [InlineData(false, false, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, false, true, false)]
    public void Only_a_session_with_no_nexus_process_is_retried_early_and_never_on_the_last_attempt(
        bool existedBefore, bool appeared, bool lastAttempt, bool retry)
    {
        Assert.Equal(retry, HelperSpawnProbe.ShouldFastRetry(existedBefore, appeared, lastAttempt));
    }
}
