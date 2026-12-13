namespace Nexus.Service.Fps;

internal readonly record struct EtwRetryDecision(bool Permanent, double BackoffSeconds, int NextStreak);

/// <summary>
/// Pure retry/latch policy for ETW capture failures in <see cref="WindowsFpsProvider"/>.
/// Kept platform-neutral so unit tests cover it on every host OS.
/// </summary>
internal static class EtwRetryPolicy
{
    public const double AccessDeniedBaseBackoffSeconds = 10;
    public const double BackoffCapSeconds = 300;
    public const int StreakCap = 6;
    public const double HealthyRunSeconds = 60;
    public const double FailureBackoffSeconds = 10;
    public const double AccessDeniedLogIntervalSeconds = 900;

    /// <summary>
    /// Decides whether an <see cref="UnauthorizedAccessException"/> starting ETW
    /// permanently latches capture off or backs off exponentially.
    /// When the process lacks elevation, ETW can never start so the latch stays permanent.
    /// When the process IS elevated / LocalSystem, an external blocker (e.g. an anticheat
    /// driver or transient session contention) can cause Access Denied, so capture retries
    /// with capped exponential backoff instead of latching off for the whole run.
    /// </summary>
    public static EtwRetryDecision EvaluateAccessDenied(bool isElevated, int currentStreak)
    {
        if (!isElevated)
            return new EtwRetryDecision(Permanent: true, BackoffSeconds: 0, NextStreak: Math.Max(0, currentStreak));

        var streak = Math.Max(0, currentStreak);
        var backoff = ComputeExponentialBackoff(AccessDeniedBaseBackoffSeconds, streak, BackoffCapSeconds, StreakCap);
        return new EtwRetryDecision(Permanent: false, BackoffSeconds: backoff, NextStreak: Math.Min(streak + 1, StreakCap));
    }

    public static double ComputeExponentialBackoff(
        double baseSeconds,
        int streak,
        double capSeconds = BackoffCapSeconds,
        int streakCap = StreakCap)
    {
        var clamped = Math.Clamp(streak, 0, streakCap);
        return Math.Min(capSeconds, baseSeconds * (1 << clamped));
    }

    /// <summary>
    /// Logs the first access-denied failure immediately, then rate-limits repeated
    /// retries so a long-running blocker does not spam the log at the backoff cap.
    /// </summary>
    public static bool ShouldLogAccessDenied(int streakBeforeFailure, TimeSpan sinceLastLog)
    {
        if (streakBeforeFailure <= 0)
            return true;

        return sinceLastLog.TotalSeconds >= AccessDeniedLogIntervalSeconds;
    }
}
