using System;
using System.Collections.Generic;
using System.Threading;

namespace Nexus.Service.Cooling;

/// <summary>
/// Retry, recovery and re-drive bookkeeping for ADLX-driven cards. A card that lost its fan is retried with growing
/// backoff for as long as the process runs; a card that never opened stops after <see cref="MaxColdAttempts"/>.
/// Every member is thread-safe: route, engine and discovery threads all reach it.
/// </summary>
internal sealed class AdlxRecoveryTracker
{
    internal const int MaxColdAttempts = 5;
    internal const int BaseRetryMs = 30_000;
    internal const int MaxRetryMs = 600_000;
    internal const int HealthyMs = 600_000;

    private readonly object _gate = new();
    private readonly Dictionary<string, (int Attempts, long RetryAtMs)> _misses = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _recovering = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _redrive = new(StringComparer.Ordinal);
    private readonly HashSet<string> _forced = new(StringComparer.Ordinal);
    private int _reinit;

    internal static int DelayMs(int attempts) => (int)Math.Min(MaxRetryMs, (long)BaseRetryMs << Math.Clamp(attempts - 1, 0, 5));

    public bool ShouldAttempt(string key, long now)
    {
        lock (_gate)
        {
            var miss = _misses.GetValueOrDefault(key);
            if (now < miss.RetryAtMs) return false;
            return miss.Attempts < MaxColdAttempts || _recovering.ContainsKey(key);
        }
    }

    /// <summary>Counts one open attempt and schedules the next.</summary>
    public void Attempt(string key, long now)
    {
        lock (_gate)
        {
            var attempts = _misses.GetValueOrDefault(key).Attempts + 1;
            _misses[key] = (attempts, now + DelayMs(attempts));
            if (_recovering.TryGetValue(key, out var n)) _recovering[key] = n + 1;
        }
    }

    /// <summary>The card's fan died after being open since <paramref name="openedAtMs"/>; a card that ran healthy gets a fresh budget.</summary>
    public void Died(string key, long openedAtMs, long now)
    {
        lock (_gate)
        {
            _recovering.TryAdd(key, 0);
            _forced.Remove(key);
            if (now - openedAtMs > HealthyMs) _misses.Remove(key);
        }
    }

    /// <summary>ADLX can tune this card's fan but could not be opened, so the Overdrive5 path is no substitute and retries have no cap.</summary>
    public void EnterRecovery(string key)
    {
        lock (_gate) _recovering.TryAdd(key, 0);
    }

    public bool IsRecovering(string key)
    {
        lock (_gate) return _recovering.ContainsKey(key);
    }

    /// <summary>Open attempts made so far while recovering; 0 when the card is not recovering.</summary>
    public int RecoveryAttempts(string key)
    {
        lock (_gate) return _recovering.GetValueOrDefault(key);
    }

    /// <summary>True once per recovery episode, after <paramref name="afterAttempts"/> failed attempts: the card may force a full ADLX reinit that also reopens other cards. A new death, an open or a resume reinit starts a new episode.</summary>
    public bool TryForceReinit(string key, int afterAttempts)
    {
        lock (_gate)
        {
            if (_recovering.GetValueOrDefault(key) < afterAttempts) return false;
            return _forced.Add(key);
        }
    }

    /// <summary>Attempts the recovery took, once; null when the card was not recovering.</summary>
    public int? Opened(string key)
    {
        lock (_gate)
        {
            _forced.Remove(key);
            return _recovering.Remove(key, out var attempts) ? attempts : null;
        }
    }

    /// <summary>Records the duty the card should return to when its fan reopens; the latest request wins.</summary>
    public void NoteDuty(string key, int duty)
    {
        lock (_gate) _redrive[key] = duty;
    }

    /// <summary>A hand-back to the driver: nothing is left to retake.</summary>
    public void ClearDuty(string key)
    {
        lock (_gate) _redrive.Remove(key);
    }

    /// <summary>The recorded duty, consumed; null unless a channel of the card is still under software control and none is leased to a calibration.</summary>
    public int? TakeRedrive(string key, bool softwareControlled, bool leased)
    {
        lock (_gate)
        {
            if (!_redrive.Remove(key, out var duty)) return null;
            return softwareControlled && !leased ? duty : null;
        }
    }

    public void RequestReinit()
    {
        lock (_gate) _forced.Clear();
        Volatile.Write(ref _reinit, 1);
    }

    public bool TakeReinit() => Interlocked.Exchange(ref _reinit, 0) == 1;
}
