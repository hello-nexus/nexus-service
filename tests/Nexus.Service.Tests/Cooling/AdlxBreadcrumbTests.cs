using System;
using System.IO;
using Nexus.Service.Cooling;
using Xunit;

namespace Nexus.Service.Tests.Cooling;

[Collection("AdlxGuardStaticState")]
public sealed class AdlxBreadcrumbTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"adlx-crumb-test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        AdlxInitGuard.ResetScopes();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void Round_trip_preserves_last_op_lhm_flag_and_timestamp_after_simulated_crash()
    {
        AdlxBreadcrumb.Configure(_dir);
        var ts = DateTimeOffset.UtcNow.AddSeconds(-7).ToUnixTimeMilliseconds();
        AdlxBreadcrumb.EnterScope("SetDuty", ts - 500);
        AdlxBreadcrumb.SetLhmGpuPollInFlight(true);
        AdlxBreadcrumb.WriteOp("set:SetFanTuningStates", ts);

        // Simulate crash: do NOT call ExitScope(), just unmap as OS would on process exit.
        AdlxBreadcrumb.Reset();

        var snap = AdlxBreadcrumb.TryRead(_dir);
        Assert.NotNull(snap);
        Assert.Equal("set:SetFanTuningStates", snap.Value.Operation);
        Assert.True(snap.Value.LhmGpuPollInFlight);
        Assert.Equal(ts, snap.Value.TimestampUtcMs);
        Assert.True(snap.Value.Active);
    }

    [Fact]
    public void Clean_scope_exit_clears_active_flag()
    {
        AdlxBreadcrumb.Configure(_dir);
        AdlxBreadcrumb.EnterScope("SetDuty");
        AdlxBreadcrumb.WriteOp("set:SetFanTuningStates");
        AdlxBreadcrumb.SetLhmGpuPollInFlight(false);
        AdlxBreadcrumb.ExitScope();
        AdlxBreadcrumb.Reset();

        var snap = AdlxBreadcrumb.TryRead(_dir);
        Assert.NotNull(snap);
        Assert.False(snap.Value.Active);
        Assert.False(snap.Value.LhmGpuPollInFlight);
    }

    [Fact]
    public void Init_guard_surfaces_mmf_breadcrumb_in_diagnostics_across_restarts()
    {
        const string key = "1.5.0.124#9007201353795546";
        AdlxInitGuard.Configure(_dir, key, "b1");
        _ = AdlxInitGuard.Scope("SetDuty");
        AdlxBreadcrumb.SetLhmGpuPollInFlight(false);
        AdlxBreadcrumb.WriteOp("set:SetFanTuningStates");

        // Crash inside steady-state SetDuty (without calling AdlxInitGuard.Mark on disk).
        AdlxInitGuard.ResetScopes();

        // Next start latches and enriches diagnostics from the MMF breadcrumb.
        Assert.Equal(AdlxInitGuard.Latch.ThisBoot, AdlxInitGuard.Latched(_dir, key, "b1"));
        var diag = AdlxInitGuard.CurrentDiagnostics();
        Assert.NotNull(diag);
        Assert.Equal("set:SetFanTuningStates", diag.LastOperation);
        Assert.Equal(false, diag.LhmGpuPollInFlight);
        Assert.NotNull(diag.LastOperationUtc);
        Assert.NotNull(diag.LastOperationAgeMs);
        Assert.InRange(diag.LastOperationAgeMs.Value, 0, 60_000);

        // A second restart on the same boot (mark file already deleted) still reports the persisted breadcrumb.
        AdlxInitGuard.ResetScopes();
        Assert.Equal(AdlxInitGuard.Latch.ThisBoot, AdlxInitGuard.Latched(_dir, key, "b1"));
        var diag2 = AdlxInitGuard.CurrentDiagnostics();
        Assert.NotNull(diag2);
        Assert.Equal("set:SetFanTuningStates", diag2.LastOperation);
        Assert.Equal(false, diag2.LhmGpuPollInFlight);
        Assert.NotNull(diag2.LastOperationUtc);
    }

    [Fact]
    public void Truncates_overlong_op_cleanly_and_rejects_corrupt_header()
    {
        AdlxBreadcrumb.Configure(_dir);
        var longOp = new string('x', 200);
        AdlxBreadcrumb.WriteOp(longOp);
        AdlxBreadcrumb.Reset();

        var snap = AdlxBreadcrumb.TryRead(_dir);
        Assert.NotNull(snap);
        Assert.Equal(128, snap.Value.Operation.Length);

        // Corrupt magic is rejected safely.
        var bad = new byte[256];
        Assert.Null(AdlxBreadcrumb.Parse(bad));
    }

    [Fact]
    public void FormatAge_formats_milliseconds_seconds_minutes_and_hours()
    {
        Assert.Equal("450ms", AdlxBreadcrumb.FormatAge(450));
        Assert.Equal("12s", AdlxBreadcrumb.FormatAge(12_300));
        Assert.Equal("2m05s", AdlxBreadcrumb.FormatAge(125_000));
        Assert.Equal("1h03m", AdlxBreadcrumb.FormatAge(3_780_000));
    }

    [Fact]
    public void Stale_inactive_breadcrumb_does_not_overwrite_crash_op()
    {
        const string key = "1.5.0.124#9007201353795546";
        AdlxInitGuard.Configure(_dir, key, "b1");
        using (AdlxInitGuard.Scope("SetDuty"))
        {
            AdlxBreadcrumb.WriteOp("set:SetFanTuningStates");
        }
        // Scope exited cleanly so MMF Active == 0; now simulate a crash in a later unmapped Arm call.
        AdlxInitGuard.Arm(_dir, key, "b1", "Create");
        AdlxInitGuard.ResetScopes();

        Assert.Equal(AdlxInitGuard.Latch.ThisBoot, AdlxInitGuard.Latched(_dir, key, "b1"));
        var diag = AdlxInitGuard.CurrentDiagnostics();
        Assert.NotNull(diag);
        Assert.Equal("Create", diag.LastOperation);
        Assert.Null(diag.LhmGpuPollInFlight);
        Assert.Null(diag.LastOperationUtc);
    }

    [Fact]
    public void Active_breadcrumb_from_different_boot_does_not_overwrite_crash_op()
    {
        const string key = "1.5.0.124#9007201353795546";
        // Leave an active breadcrumb from an earlier boot b0.
        AdlxBreadcrumb.Configure(_dir, "b0");
        AdlxBreadcrumb.EnterScope("SetDuty");
        AdlxBreadcrumb.WriteOp("set:SetFanTuningStates");
        AdlxBreadcrumb.Reset();

        // Now boot b1 crashes inside Create without re-mapping the breadcrumb.
        AdlxInitGuard.Arm(_dir, key, "b1", "Create");

        Assert.Equal(AdlxInitGuard.Latch.ThisBoot, AdlxInitGuard.Latched(_dir, key, "b1"));
        var diag = AdlxInitGuard.CurrentDiagnostics();
        Assert.NotNull(diag);
        Assert.Equal("Create", diag.LastOperation);
        Assert.Null(diag.LhmGpuPollInFlight);
        Assert.Null(diag.LastOperationUtc);
    }
}
