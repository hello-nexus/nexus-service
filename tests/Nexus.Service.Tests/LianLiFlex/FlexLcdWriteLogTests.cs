using Nexus.Service.Peripherals.LianLiFlex;
using Xunit;

namespace Nexus.Service.Tests.LianLiFlex;

public class FlexLcdWriteLogTests
{
    private static readonly FlexLcdWriteFailure Timeout = new("PushJpg", 0x01, 995, 512, 40_960, 3004, WaitExpired: true);

    private long _now = 1_000;

    private FlexLcdWriteLog Log() => new(() => _now);

    [Fact]
    public void FirstFailure_IsLoggedInFull()
    {
        Assert.Equal(
            "[lianli-flex] screen S1 write failed: cmd=PushJpg pipe=0x01 win32=995 sent=512/40960 elapsed=3004ms wait_expired=yes",
            Log().Failed("S1", Timeout));
    }

    [Fact]
    public void RepeatedFailures_LogOncePerMinute_WithTheWithheldCount()
    {
        var log = Log();
        log.Failed("S1", Timeout);
        for (var i = 0; i < 59; i++)
        {
            _now += 1000;
            Assert.Null(log.Failed("S1", Timeout));
        }
        _now += 1000;
        Assert.EndsWith(" suppressed=59", log.Failed("S1", Timeout));
    }

    [Fact]
    public void Recovery_IsLoggedOnce_WithTheFailedCount()
    {
        var log = Log();
        Assert.Null(log.Succeeded("S1"));
        log.Failed("S1", Timeout);
        log.Failed("S1", Timeout);
        Assert.Equal("[lianli-flex] screen S1 writes succeed again after 2 failed", log.Succeeded("S1"));
        Assert.Null(log.Succeeded("S1"));
    }

    [Fact]
    public void AlternatingFailureAndSuccess_StaysWithinOnePairPerMinute()
    {
        var log = Log();
        var lines = 0;
        for (var i = 0; i < 120; i++)
        {
            lines += log.Failed("S1", Timeout) is null ? 0 : 1;
            lines += log.Succeeded("S1") is null ? 0 : 1;
            _now += 1000;
        }
        Assert.Equal(4, lines);
    }

    [Fact]
    public void Screens_AreLimitedSeparately()
    {
        var log = Log();
        log.Failed("S1", Timeout);
        Assert.NotNull(log.Failed("S2", Timeout));
        Assert.Null(log.Succeeded("S3"));
    }
}
