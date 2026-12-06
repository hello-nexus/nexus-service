using System;
using System.IO;
using Nexus.Service.Lifecycle;
using Xunit;

namespace Nexus.Service.Tests.Update;

/// <summary>
/// The shutdown deferral decision and the stop-reporting rule. The SCM control handler, the
/// session metric and the real shutdown are Windows-only and are not exercised here.
/// </summary>
public sealed class OsShutdownGuardTests : IDisposable
{
    private static readonly DateTime Signal = new(2026, 12, 5, 22, 57, 44, DateTimeKind.Utc);
    private static readonly TimeSpan Window = OsShutdownGuard.Window;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"nexus-shutdown-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static OsShutdownRecord RecordAt(long uptimeMs) => new() { UtcTicks = Signal.Ticks, UptimeMs = uptimeMs };

    [Fact]
    public void A_start_seconds_after_the_signal_in_the_same_boot_is_inside_the_shutdown()
    {
        // The customer's timeline: signal at 22:57:44, service started again at 22:58:16 (32 s later).
        var record = RecordAt(uptimeMs: 3_600_000);
        Assert.True(OsShutdownGuard.IsInsideShutdown(record, Signal.AddSeconds(32), 3_600_000 + 32_000, Window));
    }

    [Fact]
    public void No_record_is_not_a_shutdown()
    {
        Assert.False(OsShutdownGuard.IsInsideShutdown(null, Signal, 1_000, Window));
    }

    [Fact]
    public void A_record_older_than_the_window_is_ignored()
    {
        var record = RecordAt(3_600_000);
        var later = Window + TimeSpan.FromSeconds(1);
        Assert.False(OsShutdownGuard.IsInsideShutdown(record, Signal + later, 3_600_000 + (long)later.TotalMilliseconds, Window));
    }

    [Fact]
    public void A_new_boot_is_not_inside_the_old_shutdown()
    {
        // Uptime went backwards: the machine rebooted after the signal.
        var record = RecordAt(3_600_000);
        Assert.False(OsShutdownGuard.IsInsideShutdown(record, Signal.AddSeconds(40), 25_000, Window));
    }

    [Fact]
    public void A_new_boot_with_a_larger_uptime_is_told_apart_by_the_wall_clock_mismatch()
    {
        // Signal at uptime 20 s; 40 s of wall time later a different boot reads 30 s of uptime, so only 10 s of uptime passed.
        var record = RecordAt(20_000);
        Assert.False(OsShutdownGuard.IsInsideShutdown(record, Signal.AddSeconds(60), 30_000, Window));
    }

    [Fact]
    public void A_record_from_the_future_is_ignored()
    {
        var record = RecordAt(3_600_000);
        Assert.False(OsShutdownGuard.IsInsideShutdown(record, Signal.AddSeconds(-5), 3_600_000, Window));
    }

    [Fact]
    public void Record_roundtrips_and_a_fresh_record_defers_the_install()
    {
        Assert.Null(OsShutdownGuard.Read(_dir));
        Assert.False(OsShutdownGuard.IsShuttingDown(_dir, out _));

        OsShutdownGuard.Record(_dir);

        Assert.NotNull(OsShutdownGuard.Read(_dir));
        Assert.True(OsShutdownGuard.IsShuttingDown(_dir, out var reason));
        Assert.Contains("earlier in this boot", reason);
    }

    [Fact]
    public void An_unreadable_record_does_not_defer()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, OsShutdownGuard.FileName), "{broken");
        Assert.Null(OsShutdownGuard.Read(_dir));
        Assert.False(OsShutdownGuard.IsShuttingDown(_dir, out _));
    }

    [Theory]
    [InlineData(0, false, true)]
    [InlineData(1, false, false)]  // a failed run still skips STOPPED so the SCM restarts it
    [InlineData(1, true, true)]    // but never during an OS shutdown: a restart would start it mid-shutdown
    [InlineData(0, true, true)]
    public void ReportsStopped_never_leaves_a_restart_armed_during_an_os_shutdown(int exitCode, bool osShutdown, bool expected)
    {
        Assert.Equal(expected, HostShutdown.ReportsStopped(exitCode, osShutdown));
    }
}
