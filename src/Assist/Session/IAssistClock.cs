using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Assist.Session;

/// <summary>
/// Monotonic and wall-clock time source for Nexus Assist session timers and deadlines.
/// All security-critical deadlines (offer TTL, lease expiry, session ceiling, idle timeout,
/// liveness probes, reconnect window) use monotonic time (Spec Sections 2.2, 4, 5.3, 7.2, 7.3).
/// </summary>
public interface IAssistClock
{
    /// <summary>Monotonic elapsed milliseconds since service start (or arbitrary fixed epoch).</summary>
    ulong MonotonicNowMs { get; }

    /// <summary>Monotonic elapsed whole seconds (MonotonicNowMs / 1000).</summary>
    long MonotonicNowSeconds { get; }

    /// <summary>Current UTC Unix timestamp in whole seconds (used for pre-network directory checks and audit).</summary>
    long UtcNowUnixSeconds { get; }

    /// <summary>Current UTC Unix timestamp in milliseconds (used for audit entries).</summary>
    ulong UtcNowUnixMs { get; }

    /// <summary>Waits for the specified monotonic duration (cancellable).</summary>
    Task DelayAsync(TimeSpan delay, CancellationToken ct);
}

public sealed class SystemAssistClock : IAssistClock
{
    public static readonly SystemAssistClock Instance = new();
    private static readonly long StartTimestamp = Stopwatch.GetTimestamp();

    public ulong MonotonicNowMs
    {
        get
        {
            var elapsed = Stopwatch.GetElapsedTime(StartTimestamp);
            return elapsed.TotalMilliseconds <= 0 ? 0UL : (ulong)elapsed.TotalMilliseconds;
        }
    }

    public long MonotonicNowSeconds => (long)(MonotonicNowMs / 1000UL);

    public long UtcNowUnixSeconds => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public ulong UtcNowUnixMs
    {
        get
        {
            var ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return ms <= 0 ? 0UL : (ulong)ms;
        }
    }

    public Task DelayAsync(TimeSpan delay, CancellationToken ct) =>
        delay <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(delay, ct);
}
