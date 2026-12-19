using Nexus.Service.Fps;

namespace Nexus.Service.Tests.Fps;

public class EtwRetryPolicyTests
{
    [Fact]
    public void AccessDenied_NotElevated_LatchesPermanently()
    {
        var decision = EtwRetryPolicy.EvaluateAccessDenied(isElevated: false, currentStreak: 0);
        Assert.True(decision.Permanent);
        Assert.Equal(0, decision.BackoffSeconds);
    }

    [Theory]
    [InlineData(0, 10, 1)]
    [InlineData(1, 20, 2)]
    [InlineData(2, 40, 3)]
    [InlineData(3, 80, 4)]
    [InlineData(4, 160, 5)]
    [InlineData(5, 300, 6)]
    [InlineData(6, 300, 6)]
    [InlineData(10, 300, 6)]
    public void AccessDenied_Elevated_BacksOffExponentiallyToCap(int streak, double expectedBackoff, int expectedNextStreak)
    {
        var decision = EtwRetryPolicy.EvaluateAccessDenied(isElevated: true, currentStreak: streak);
        Assert.False(decision.Permanent);
        Assert.Equal(expectedBackoff, decision.BackoffSeconds);
        Assert.Equal(expectedNextStreak, decision.NextStreak);
    }

    [Fact]
    public void AccessDenied_Elevated_NegativeStreakClampedToZero()
    {
        var decision = EtwRetryPolicy.EvaluateAccessDenied(isElevated: true, currentStreak: -3);
        Assert.False(decision.Permanent);
        Assert.Equal(EtwRetryPolicy.AccessDeniedBaseBackoffSeconds, decision.BackoffSeconds);
        Assert.Equal(1, decision.NextStreak);
    }

    [Theory]
    [InlineData(5, 0, 5)]
    [InlineData(5, 1, 10)]
    [InlineData(5, 5, 160)]
    [InlineData(5, 6, 300)]
    [InlineData(5, 20, 300)]
    public void ComputeExponentialBackoff_DoublesAndCaps(double baseSeconds, int streak, double expected)
    {
        Assert.Equal(expected, EtwRetryPolicy.ComputeExponentialBackoff(baseSeconds, streak));
    }

    [Fact]
    public void ShouldLogAccessDenied_LogsFirstFailureImmediatelyAndRateLimitsRetries()
    {
        Assert.True(EtwRetryPolicy.ShouldLogAccessDenied(0, TimeSpan.Zero));
        Assert.False(EtwRetryPolicy.ShouldLogAccessDenied(1, TimeSpan.FromSeconds(10)));
        Assert.False(EtwRetryPolicy.ShouldLogAccessDenied(5, TimeSpan.FromSeconds(300)));
        Assert.False(EtwRetryPolicy.ShouldLogAccessDenied(6, TimeSpan.FromSeconds(EtwRetryPolicy.AccessDeniedLogIntervalSeconds - 1)));
        Assert.True(EtwRetryPolicy.ShouldLogAccessDenied(6, TimeSpan.FromSeconds(EtwRetryPolicy.AccessDeniedLogIntervalSeconds)));
    }
}
