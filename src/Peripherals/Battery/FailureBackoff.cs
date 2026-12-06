namespace Nexus.Service.Peripherals.Battery;

/// <summary>
/// Spaces out retries after a handle that will not open, write or read, so a dead or contested device is not hammered
/// all day. Each consecutive failure waits longer; after <see cref="MaxFailures"/> the reader gives up until it is
/// reset (the device re-enumerates, or the Settings switch is toggled). Any success clears the count.
/// </summary>
public sealed class FailureBackoff
{
    public const int MaxFailures = 5;

    private static readonly long[] DelaysMs = { 30_000, 60_000, 120_000, 300_000 };

    private int _failures;
    private long _nextMs;

    public int Failures => _failures;

    /// <summary>True once the failures ran out the retries; nothing is attempted until <see cref="Reset"/>.</summary>
    public bool Stopped => _failures >= MaxFailures;

    /// <summary>Earliest time of the next attempt.</summary>
    public long NextAttemptMs => _nextMs;

    public bool Due(long nowMs) => !Stopped && nowMs >= _nextMs;

    /// <summary>Counts one failure and schedules the next attempt. Returns true when this failure ended the retries.</summary>
    public bool RecordFailure(long nowMs)
    {
        _failures++;
        if (Stopped)
        {
            return true;
        }
        _nextMs = nowMs + DelaysMs[System.Math.Min(_failures - 1, DelaysMs.Length - 1)];
        return false;
    }

    public void RecordSuccess()
    {
        _failures = 0;
        _nextMs = 0;
    }

    public void Reset() => RecordSuccess();
}
