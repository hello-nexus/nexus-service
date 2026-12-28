using System.Collections.Generic;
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
    public void FailuresReportedByARecovery_AreNotCountedAgain()
    {
        var log = Log();
        for (var i = 0; i < 6; i++)
        {
            log.Failed("S1", Timeout);
        }
        Assert.EndsWith(" after 6 failed", log.Succeeded("S1"));

        _now += 30_000;
        for (var i = 0; i < 3; i++)
        {
            Assert.Null(log.Failed("S1", Timeout));
        }
        _now += 30_000;
        Assert.EndsWith(" suppressed=3", log.Failed("S1", Timeout));
        Assert.EndsWith(" after 1 failed", log.Succeeded("S1"));

        _now += 60_000;
        Assert.EndsWith(" wait_expired=yes", log.Failed("S1", Timeout));
    }

    [Fact]
    public void AlternatingFailureAndSuccess_StaysWithinOnePairPerMinute()
    {
        var log = Log();
        var lines = new List<string>();
        for (var i = 0; i < 120; i++)
        {
            if (log.Failed("S1", Timeout) is { } failed)
            {
                lines.Add(failed);
            }
            if (log.Succeeded("S1") is { } recovered)
            {
                lines.Add(recovered);
            }
            _now += 1000;
        }
        Assert.Collection(lines,
            l => Assert.EndsWith(" wait_expired=yes", l),
            l => Assert.EndsWith(" after 1 failed", l),
            l => Assert.EndsWith(" suppressed=59", l),
            l => Assert.EndsWith(" after 1 failed", l));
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
