using System;
using System.Linq;

namespace Nexus.Service.Cooling;

/// <summary>
/// Deduplicates steady-state ADLX fan writes, gates Zero RPM transitions and post-write
/// curve verification, and schedules periodic drift checks so an external driver or Adrenalin
/// reset cannot leave the fan stale.
/// </summary>
internal sealed class AdlxFanWritePolicy
{
    /// <summary>
    /// Interval between read-only drift checks while steady-state SetDuty writes are skipped.
    /// 45 s replaces up to ~2,610 COM calls (45 ticks x 58 calls) with a single 22-23 call readback
    /// (>99% reduction, zero driver writes unless drift is detected) while catching any external
    /// reset within 45 s even on a fixed manual duty.
    /// </summary>
    internal const long DriftCheckIntervalMs = 45_000;

    internal enum SteadyAction { Write, Skip, DriftCheck }

    private readonly long _driftCheckIntervalMs;
    private int? _appliedSpeed;
    private bool? _appliedZeroRpm;
    private int _appliedPointCount;
    private bool _setVerified;
    private long _lastConfirmedAtMs;

    internal AdlxFanWritePolicy(long driftCheckIntervalMs = DriftCheckIntervalMs)
    {
        _driftCheckIntervalMs = Math.Max(1, driftCheckIntervalMs);
    }

    internal int? AppliedSpeed => _appliedSpeed;
    internal bool? AppliedZeroRpm => _appliedZeroRpm;

    internal void OnTakeOver(bool? initialZeroRpm)
    {
        _appliedSpeed = null;
        _appliedZeroRpm = initialZeroRpm;
        _appliedPointCount = 0;
        _setVerified = false;
        _lastConfirmedAtMs = 0;
    }

    internal void Reset()
    {
        _appliedSpeed = null;
        _appliedZeroRpm = null;
        _appliedPointCount = 0;
        _setVerified = false;
        _lastConfirmedAtMs = 0;
    }

    internal void Invalidate()
    {
        _appliedSpeed = null;
        _appliedZeroRpm = null;
        _appliedPointCount = 0;
    }

    internal SteadyAction DecideSetDuty(int snappedSpeed, bool wantZeroRpm, bool zeroRpmSupported, bool blocked, long nowMs)
    {
        if (blocked || _appliedSpeed != snappedSpeed)
        {
            return SteadyAction.Write;
        }
        if (zeroRpmSupported && _appliedZeroRpm != wantZeroRpm)
        {
            return SteadyAction.Write;
        }
        if (nowMs - _lastConfirmedAtMs >= _driftCheckIntervalMs)
        {
            return SteadyAction.DriftCheck;
        }
        return SteadyAction.Skip;
    }

    internal bool IsDriftCheckDue(bool blocked, long nowMs) =>
        !blocked && _appliedSpeed is not null && nowMs - _lastConfirmedAtMs >= _driftCheckIntervalMs;

    internal bool ShouldWriteZeroRpm(bool wantZeroRpm, bool zeroRpmSupported) =>
        zeroRpmSupported && _appliedZeroRpm != wantZeroRpm;

    internal bool ShouldVerifyReadBack(string op, bool markSubOps) =>
        markSubOps || !string.Equals(op, "set", StringComparison.Ordinal) || !_setVerified;

    internal bool HasDrifted(
        (int Speed, int Temp)[]? driverCurve,
        bool? driverZeroRpm,
        bool zeroRpmSupported,
        AdlxFanCurve.Range speedRange,
        AdlxFanCurve.Range tempRange)
    {
        if (_appliedSpeed is not int speed || _appliedPointCount <= 0)
        {
            return true;
        }
        if (driverCurve is null || driverCurve.Length != _appliedPointCount)
        {
            return true;
        }
        var expected = AdlxFanCurve.FailSafe(speed, speedRange, tempRange, _appliedPointCount);
        if (!driverCurve.SequenceEqual(expected))
        {
            return true;
        }
        if (zeroRpmSupported && _appliedZeroRpm is bool expectedZero && driverZeroRpm is bool actualZero && actualZero != expectedZero)
        {
            return true;
        }
        return false;
    }

    internal void RecordDriftCheckOk(long nowMs) => _lastConfirmedAtMs = nowMs;

    internal void RecordZeroRpmWritten(bool on) => _appliedZeroRpm = on;

    internal void RecordZeroRpmFailed() => _appliedZeroRpm = null;

    internal void RecordWriteSucceeded(string op, int snappedSpeed, int pointCount, long nowMs)
    {
        if (!string.Equals(op, "set", StringComparison.Ordinal))
        {
            return;
        }
        _appliedSpeed = snappedSpeed;
        _appliedPointCount = pointCount;
        _setVerified = true;
        _lastConfirmedAtMs = nowMs;
    }

    internal void RecordCurveFailed()
    {
        _appliedSpeed = null;
        _appliedPointCount = 0;
    }
}
