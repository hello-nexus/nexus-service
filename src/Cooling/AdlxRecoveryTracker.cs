using System;
using System.Collections.Generic;

namespace Nexus.Service.Cooling;

/// <summary>
/// Retry and recovery bookkeeping for ADLX-driven cards. A card that lost its fan is retried with growing
/// backoff for as long as the process runs; a card that never opened stops after <see cref="MaxColdAttempts"/>.
/// Callers hold the provider's discovery lock.
/// </summary>
internal sealed class AdlxRecoveryTracker
{
    internal const int MaxColdAttempts = 5;
    internal const int BaseRetryMs = 30_000;
    internal const int MaxRetryMs = 600_000;
    internal const int HealthyMs = 600_000;

    private readonly Dictionary<string, (int Attempts, long RetryAtMs)> _misses = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _recovering = new(StringComparer.Ordinal);
    private volatile bool _reinit;

    internal static int DelayMs(int attempts) => (int)Math.Min(MaxRetryMs, (long)BaseRetryMs << Math.Clamp(attempts - 1, 0, 5));

    public bool ShouldAttempt(string key, long now)
    {
        var miss = _misses.GetValueOrDefault(key);
        if (now < miss.RetryAtMs) return false;
        return miss.Attempts < MaxColdAttempts || _recovering.ContainsKey(key);
    }

    /// <summary>Counts one open attempt and schedules the next.</summary>
    public void Attempt(string key, long now)
    {
        var attempts = _misses.GetValueOrDefault(key).Attempts + 1;
        _misses[key] = (attempts, now + DelayMs(attempts));
        if (_recovering.TryGetValue(key, out var n)) _recovering[key] = n + 1;
    }

    /// <summary>The card's fan died after being open since <paramref name="openedAtMs"/>; a card that ran healthy gets a fresh budget.</summary>
    public void Died(string key, long openedAtMs, long now)
    {
        _recovering[key] = 0;
        if (now - openedAtMs > HealthyMs) _misses.Remove(key);
    }

    public bool IsRecovering(string key) => _recovering.ContainsKey(key);

    /// <summary>Attempts the recovery took, once; null when the card was not recovering.</summary>
    public int? Opened(string key)
    {
        if (!_recovering.Remove(key, out var attempts)) return null;
        return attempts;
    }

    public void RequestReinit() => _reinit = true;

    public bool TakeReinit()
    {
        var was = _reinit;
        _reinit = false;
        return was;
    }
}
