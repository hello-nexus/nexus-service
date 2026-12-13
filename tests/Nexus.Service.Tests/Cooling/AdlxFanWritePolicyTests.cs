using System;
using Nexus.Service.Cooling;
using Xunit;

namespace Nexus.Service.Tests.Cooling;

public sealed class AdlxFanWritePolicyTests
{
    private static readonly AdlxFanCurve.Range SpeedRange = new(15, 100, 1);
    private static readonly AdlxFanCurve.Range TempRange = new(25, 100, 1);
    private const int PointCount = 5;

    [Fact]
    public void Steady_state_unchanged_speed_and_zero_rpm_skips_write()
    {
        var policy = new AdlxFanWritePolicy(driftCheckIntervalMs: 45_000);
        policy.OnTakeOver(initialZeroRpm: false);

        // First write after takeover always writes and verifies readback.
        Assert.Equal(AdlxFanWritePolicy.SteadyAction.Write, policy.DecideSetDuty(40, wantZeroRpm: false, zeroRpmSupported: true, blocked: false, nowMs: 1_000));
        Assert.False(policy.ShouldWriteZeroRpm(wantZeroRpm: false, zeroRpmSupported: true));
        Assert.True(policy.ShouldVerifyReadBack("set", markSubOps: false));

        policy.RecordWriteSucceeded("set", snappedSpeed: 40, pointCount: PointCount, nowMs: 1_000);

        // Subsequent unchanged calls within the drift interval skip completely.
        Assert.Equal(AdlxFanWritePolicy.SteadyAction.Skip, policy.DecideSetDuty(40, wantZeroRpm: false, zeroRpmSupported: true, blocked: false, nowMs: 2_000));
        Assert.Equal(AdlxFanWritePolicy.SteadyAction.Skip, policy.DecideSetDuty(40, wantZeroRpm: false, zeroRpmSupported: true, blocked: false, nowMs: 45_999));
        Assert.False(policy.ShouldVerifyReadBack("set", markSubOps: false));
    }

    [Fact]
    public void Clamped_duties_snapping_to_same_speed_skip_without_writing()
    {
        var policy = new AdlxFanWritePolicy(driftCheckIntervalMs: 45_000);
        policy.OnTakeOver(initialZeroRpm: false);

        var s5 = AdlxFanCurve.Speed(5, SpeedRange);
        var s10 = AdlxFanCurve.Speed(10, SpeedRange);
        var s15 = AdlxFanCurve.Speed(15, SpeedRange);
        Assert.Equal(15, s5);
        Assert.Equal(s5, s10);
        Assert.Equal(s5, s15);

        policy.RecordWriteSucceeded("set", s5, PointCount, nowMs: 1_000);
        Assert.Equal(AdlxFanWritePolicy.SteadyAction.Skip, policy.DecideSetDuty(s10, wantZeroRpm: false, zeroRpmSupported: true, blocked: false, nowMs: 2_000));
        Assert.Equal(AdlxFanWritePolicy.SteadyAction.Skip, policy.DecideSetDuty(s15, wantZeroRpm: false, zeroRpmSupported: true, blocked: false, nowMs: 3_000));
    }

    [Fact]
    public void Speed_change_writes_without_redundant_zero_rpm_or_readback()
    {
        var policy = new AdlxFanWritePolicy(driftCheckIntervalMs: 45_000);
        policy.OnTakeOver(initialZeroRpm: false);
        policy.RecordWriteSucceeded("set", snappedSpeed: 40, pointCount: PointCount, nowMs: 1_000);

        Assert.Equal(AdlxFanWritePolicy.SteadyAction.Write, policy.DecideSetDuty(41, wantZeroRpm: false, zeroRpmSupported: true, blocked: false, nowMs: 2_000));
        Assert.False(policy.ShouldWriteZeroRpm(wantZeroRpm: false, zeroRpmSupported: true));
        Assert.False(policy.ShouldVerifyReadBack("set", markSubOps: false));
    }

    [Fact]
    public void Zero_rpm_only_writes_on_state_change_even_when_snapped_speed_is_same()
    {
        var policy = new AdlxFanWritePolicy(driftCheckIntervalMs: 45_000);
        policy.OnTakeOver(initialZeroRpm: true);

        // Duty 0 -> snappedSpeed 15, wantZero true: Zero RPM is already true so no SetZeroRPMState call needed.
        Assert.Equal(AdlxFanWritePolicy.SteadyAction.Write, policy.DecideSetDuty(15, wantZeroRpm: true, zeroRpmSupported: true, blocked: false, nowMs: 1_000));
        Assert.False(policy.ShouldWriteZeroRpm(wantZeroRpm: true, zeroRpmSupported: true));
        policy.RecordWriteSucceeded("set", snappedSpeed: 15, pointCount: PointCount, nowMs: 1_000);

        // Duty 10 -> snappedSpeed still 15, but wantZero flipped to false: must write AND call SetZeroRPMState(false).
        Assert.Equal(AdlxFanWritePolicy.SteadyAction.Write, policy.DecideSetDuty(15, wantZeroRpm: false, zeroRpmSupported: true, blocked: false, nowMs: 2_000));
        Assert.True(policy.ShouldWriteZeroRpm(wantZeroRpm: false, zeroRpmSupported: true));
        policy.RecordZeroRpmWritten(false);
        policy.RecordWriteSucceeded("set", snappedSpeed: 15, pointCount: PointCount, nowMs: 2_000);

        // Next non-zero duty does not write Zero RPM again.
        Assert.False(policy.ShouldWriteZeroRpm(wantZeroRpm: false, zeroRpmSupported: true));

        // Transition back to 0% triggers Write and SetZeroRPMState(true).
        Assert.Equal(AdlxFanWritePolicy.SteadyAction.Write, policy.DecideSetDuty(15, wantZeroRpm: true, zeroRpmSupported: true, blocked: false, nowMs: 3_000));
        Assert.True(policy.ShouldWriteZeroRpm(wantZeroRpm: true, zeroRpmSupported: true));
    }

    [Fact]
    public void Restore_and_marked_subops_always_verify_readback()
    {
        var policy = new AdlxFanWritePolicy(driftCheckIntervalMs: 45_000);
        policy.OnTakeOver(initialZeroRpm: false);
        policy.RecordWriteSucceeded("set", snappedSpeed: 50, pointCount: PointCount, nowMs: 1_000);

        Assert.False(policy.ShouldVerifyReadBack("set", markSubOps: false));
        Assert.True(policy.ShouldVerifyReadBack("set", markSubOps: true));
        Assert.True(policy.ShouldVerifyReadBack("restore", markSubOps: false));
        Assert.True(policy.ShouldVerifyReadBack("restore-defaults", markSubOps: false));
    }

    [Fact]
    public void Drift_check_runs_after_interval_and_reasserts_after_external_reset()
    {
        var policy = new AdlxFanWritePolicy(driftCheckIntervalMs: 45_000);
        policy.OnTakeOver(initialZeroRpm: false);
        policy.RecordWriteSucceeded("set", snappedSpeed: 55, pointCount: PointCount, nowMs: 1_000);

        // Before 45 s: no drift check due.
        Assert.False(policy.IsDriftCheckDue(blocked: false, nowMs: 45_999));

        // At 45 s: drift check is due.
        Assert.Equal(AdlxFanWritePolicy.SteadyAction.DriftCheck, policy.DecideSetDuty(55, wantZeroRpm: false, zeroRpmSupported: true, blocked: false, nowMs: 46_000));
        Assert.True(policy.IsDriftCheckDue(blocked: false, nowMs: 46_000));

        // Driver still matches our fail-safe curve and Zero RPM: no drift, window advances.
        var expected = AdlxFanCurve.FailSafe(55, SpeedRange, TempRange, PointCount);
        Assert.False(policy.HasDrifted(expected, driverZeroRpm: false, zeroRpmSupported: true, SpeedRange, TempRange));
        policy.RecordDriftCheckOk(nowMs: 46_000);
        Assert.Equal(AdlxFanWritePolicy.SteadyAction.Skip, policy.DecideSetDuty(55, wantZeroRpm: false, zeroRpmSupported: true, blocked: false, nowMs: 47_000));

        // Another 45 s later, simulate Adrenalin resetting the curve behind us.
        Assert.Equal(AdlxFanWritePolicy.SteadyAction.DriftCheck, policy.DecideSetDuty(55, wantZeroRpm: false, zeroRpmSupported: true, blocked: false, nowMs: 91_000));
        var resetCurve = new[] { (15, 30), (32, 50), (49, 63), (66, 76), (100, 85) };
        Assert.True(policy.HasDrifted(resetCurve, driverZeroRpm: true, zeroRpmSupported: true, SpeedRange, TempRange));

        // Invalidating forces both curve and Zero RPM to be re-asserted.
        policy.Invalidate();
        Assert.Equal(AdlxFanWritePolicy.SteadyAction.Write, policy.DecideSetDuty(55, wantZeroRpm: false, zeroRpmSupported: true, blocked: false, nowMs: 91_000));
        Assert.True(policy.ShouldWriteZeroRpm(wantZeroRpm: false, zeroRpmSupported: true));
    }

    [Fact]
    public void Drift_check_detects_zero_rpm_only_reset_even_when_curve_matches()
    {
        var policy = new AdlxFanWritePolicy(driftCheckIntervalMs: 45_000);
        policy.OnTakeOver(initialZeroRpm: false);
        policy.RecordWriteSucceeded("set", snappedSpeed: 15, pointCount: PointCount, nowMs: 1_000);

        var expected = AdlxFanCurve.FailSafe(15, SpeedRange, TempRange, PointCount);
        Assert.True(policy.HasDrifted(expected, driverZeroRpm: true, zeroRpmSupported: true, SpeedRange, TempRange));
        // When Zero RPM is not supported on the card, driverZeroRpm is ignored.
        Assert.False(policy.HasDrifted(expected, driverZeroRpm: true, zeroRpmSupported: false, SpeedRange, TempRange));
    }

    [Fact]
    public void Blocked_fan_and_failed_writes_never_skip()
    {
        var policy = new AdlxFanWritePolicy(driftCheckIntervalMs: 45_000);
        policy.OnTakeOver(initialZeroRpm: false);
        policy.RecordWriteSucceeded("set", snappedSpeed: 50, pointCount: PointCount, nowMs: 1_000);

        // Blocked fan retries even at identical speed.
        Assert.Equal(AdlxFanWritePolicy.SteadyAction.Write, policy.DecideSetDuty(50, wantZeroRpm: false, zeroRpmSupported: true, blocked: true, nowMs: 2_000));

        // Failed curve write clears cached speed so next tick retries.
        policy.RecordCurveFailed();
        Assert.Equal(AdlxFanWritePolicy.SteadyAction.Write, policy.DecideSetDuty(50, wantZeroRpm: false, zeroRpmSupported: true, blocked: false, nowMs: 2_000));
    }

    [Fact]
    public void Release_invalidation_forces_next_SetDuty_within_drift_window_to_reassert_curve_and_zero_rpm()
    {
        var policy = new AdlxFanWritePolicy(driftCheckIntervalMs: 45_000);
        policy.OnTakeOver(initialZeroRpm: true);
        policy.RecordZeroRpmWritten(false);
        policy.RecordWriteSucceeded("set", snappedSpeed: 60, pointCount: PointCount, nowMs: 1_000);

        // Steady-state would skip at t=2_000.
        Assert.Equal(AdlxFanWritePolicy.SteadyAction.Skip, policy.DecideSetDuty(60, wantZeroRpm: false, zeroRpmSupported: true, blocked: false, nowMs: 2_000));

        // Simulate Release restoring the saved curve and then failing WriteZeroRpm: Release invalidates policy up front.
        policy.Invalidate();

        // A SetDuty at the same speed within 45 s must NOT skip and must re-write Zero RPM as well.
        Assert.Equal(AdlxFanWritePolicy.SteadyAction.Write, policy.DecideSetDuty(60, wantZeroRpm: false, zeroRpmSupported: true, blocked: false, nowMs: 3_000));
        Assert.True(policy.ShouldWriteZeroRpm(wantZeroRpm: false, zeroRpmSupported: true));
    }
}
