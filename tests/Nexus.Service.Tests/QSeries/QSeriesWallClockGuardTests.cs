using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Nexus.Service.Tests.QSeries;

/// <summary>Source guard: elapsed time comes from the monotonic clock, and each wall read is listed so adding one is deliberate.</summary>
public class QSeriesWallClockGuardTests
{
    private static string SrcDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "QSeries")))
        {
            dir = dir.Parent;
        }
        return Path.Combine(dir!.FullName, "src");
    }

    private static readonly string[] WatcherFiles =
    [
        "QSeries/QSeriesPortWatcher.cs",
        "QSeries/QSeriesRecoveryPolicy.cs",
        "QSeries/RebootRequestQueue.cs",
        "QSeries/QshellEpisodeTracker.cs",
        "Panel/PanelTunnelMonitor.cs",
    ];

    private static readonly string[] OtherTimerFiles =
    [
        "Panel/OverlaySupervisor.cs",
        "Panel/LinuxDesktopWallpaperProvider.cs",
    ];

    private static List<string> Offenders(IEnumerable<string> files, string forbidden)
    {
        var src = SrcDir();
        return files
            .Where(f => File.ReadAllText(Path.Combine(src, f)).Contains(forbidden, StringComparison.Ordinal))
            .ToList();
    }

    [Theory]
    [InlineData("DateTime.UtcNow")]
    [InlineData("DateTimeOffset.UtcNow")]
    [InlineData("DateTime.Now")]
    public void No_elapsed_timer_reads_the_wall_clock_directly(string forbidden)
    {
        Assert.Empty(Offenders(WatcherFiles.Concat(OtherTimerFiles), forbidden));
    }

    [Theory]
    [InlineData("Environment.TickCount")]
    [InlineData("Stopwatch.GetTimestamp")]
    public void The_watcher_files_read_no_clock_that_stops_in_suspend(string forbidden)
    {
        Assert.Empty(Offenders(WatcherFiles, forbidden));
    }

    [Fact]
    public void The_watcher_reads_wall_time_only_at_the_listed_places()
    {
        var lines = File.ReadAllLines(Path.Combine(SrcDir(), "QSeries/QSeriesPortWatcher.cs"))
            .Where(l => l.Contains("GetUtcNow()", StringComparison.Ordinal))
            .Select(l => l.Trim())
            .ToList();

        var expected = new[]
        {
            // The step detector compares it with the monotonic clock.
            "var offset = _clock.GetUtcNow().UtcTicks - MonotonicNow().Ticks;",
            // A persisted record stamp.
            "PromotedAt: _clock.GetUtcNow());",
            // Dev diagnostics labels.
            "sb.Append(\"host-utc \").Append(_clock.GetUtcNow().ToString(\"O\")).Append(\" reason=\").Append(reason).Append('\\n');",
            "$\"qseries-home-diag-{_clock.GetUtcNow():yyyyMMdd-HHmmss}-{device.Serial}-{reason}.txt\");",
            // The time pushed to the panel and its readback.
            "var setAt = _clock.GetUtcNow();",
            "readback, _clock.GetUtcNow().ToUnixTimeSeconds(), ClockSyncToleranceSeconds, out var driftSeconds);",
            // The legacy fallback age of a record stamped by the registry in wall time.
            "return lastSeen is long ms ? _clock.GetUtcNow() - DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;",
        };
        Assert.Equal(expected.OrderBy(x => x), lines.OrderBy(x => x));
    }
}
