using System;

namespace Nexus.Service.Common;

/// <summary>Host clock for elapsed-time decisions: the timestamp counts suspended time and ignores a wall-clock step, and the wall clock is for real wall time only.</summary>
internal sealed class HostClock : TimeProvider
{
    internal static readonly HostClock Instance = new(BootClock.NowNanoseconds);

    private const long NanosecondsPerSecond = 1_000_000_000L;

    private readonly Func<long> _bootNanoseconds;

    /// <summary>Test seam: the boot-relative nanosecond source.</summary>
    internal HostClock(Func<long> bootNanoseconds) => _bootNanoseconds = bootNanoseconds;

    public override long TimestampFrequency => NanosecondsPerSecond;

    public override long GetTimestamp() => _bootNanoseconds();

    /// <summary>Monotonic reading as a <see cref="TimeSpan"/> since boot.</summary>
    internal static TimeSpan MonotonicNow(TimeProvider clock) => clock.GetElapsedTime(0, clock.GetTimestamp());

    /// <summary>Monotonic reading in whole milliseconds since boot.</summary>
    internal static long MonotonicMs(TimeProvider clock) => (long)MonotonicNow(clock).TotalMilliseconds;
}
