using Nexus.Service.Lighting.Rgb;
using Xunit;

namespace Nexus.Service.Tests.Lighting.Rgb;

public class OpenRgbLoaderFailureTrackerTests
{
    private static readonly int InvalidImageFormat = unchecked((int)0xC000007B);
    private static readonly int DllNotFound = unchecked((int)0xC0000135);

    [Theory]
    [InlineData(0xC000007Bu, "STATUS_INVALID_IMAGE_FORMAT")]
    [InlineData(0xC0000135u, "STATUS_DLL_NOT_FOUND")]
    [InlineData(0xC0000139u, "STATUS_ENTRYPOINT_NOT_FOUND")]
    [InlineData(0xC0000142u, "STATUS_DLL_INIT_FAILED")]
    public void LoaderStatusesAreNamed(uint code, string expected)
    {
        Assert.True(OpenRgbLoaderFailureTracker.IsLoaderFailure(unchecked((int)code), out var name));
        Assert.Equal(expected, name);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-1)]
    [InlineData(137)]
    public void OrdinaryExitsAreNotLoaderFailures(int code)
    {
        Assert.False(OpenRgbLoaderFailureTracker.IsLoaderFailure(code, out _));
    }

    [Fact]
    public void GivesUpAfterConsecutiveLoaderFailures()
    {
        var t = new OpenRgbLoaderFailureTracker(engaged: true);
        for (var i = 1; i < OpenRgbLoaderFailureTracker.MaxConsecutive; i++)
        {
            Assert.False(t.RecordExit(InvalidImageFormat));
            Assert.False(t.GivenUp);
        }

        Assert.True(t.RecordExit(InvalidImageFormat));
        Assert.True(t.GivenUp);
    }

    [Fact]
    public void FirstFailureOfARunIsFlaggedOnce()
    {
        var t = new OpenRgbLoaderFailureTracker(engaged: true);
        t.RecordExit(DllNotFound);
        Assert.True(t.IsFirstInRun);
        t.RecordExit(DllNotFound);
        Assert.False(t.IsFirstInRun);
    }

    [Fact]
    public void OrdinaryExitBreaksTheRun()
    {
        var t = new OpenRgbLoaderFailureTracker(engaged: true);
        t.RecordExit(InvalidImageFormat);
        t.RecordExit(InvalidImageFormat);
        Assert.False(t.RecordExit(1));
        Assert.False(t.RecordExit(InvalidImageFormat));
        Assert.False(t.GivenUp);
    }

    [Fact]
    public void ResetReArmsRespawning()
    {
        var t = new OpenRgbLoaderFailureTracker(engaged: true);
        for (var i = 0; i < OpenRgbLoaderFailureTracker.MaxConsecutive; i++)
        {
            t.RecordExit(InvalidImageFormat);
        }
        Assert.True(t.GivenUp);

        t.Reset();

        Assert.False(t.GivenUp);
        Assert.False(t.RecordExit(InvalidImageFormat));
    }

    [Fact]
    public void DisengagedTrackerNeverGivesUp()
    {
        var t = new OpenRgbLoaderFailureTracker(engaged: false);
        for (var i = 0; i < 10; i++)
        {
            Assert.False(t.RecordExit(InvalidImageFormat));
        }
        Assert.False(t.GivenUp);
    }
}
