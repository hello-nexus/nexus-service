using System;
using System.Collections.Generic;

namespace Nexus.Service.Profiles.Sessions;

/// <summary>
/// Per-account nested-Administrators answers with a TTL. A failed lookup keeps serving the last known answer
/// and is not retried until the TTL passes, so an off-network box does not retry on every rebuild. Not
/// thread-safe: one background builder owns it.
/// </summary>
public sealed class NestedAdminResolver
{
    private readonly Func<string, string, bool?> _lookup;
    private readonly long _ttlMs;
    private readonly Func<long> _nowMs;
    private readonly Dictionary<string, (bool? Result, long At)> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="lookup">Whether the account (SID, name) is an administrator through nested groups, or null when it cannot be resolved.</param>
    /// <param name="nowMs">Monotonic milliseconds; wall-clock steps must not move it.</param>
    public NestedAdminResolver(Func<string, string, bool?> lookup, TimeSpan ttl, Func<long>? nowMs = null)
    {
        _lookup = lookup;
        _ttlMs = (long)ttl.TotalMilliseconds;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
    }

    /// <summary>Cached answers only, never a lookup.</summary>
    public Dictionary<string, bool> Known(IEnumerable<string> accountSids)
    {
        var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var sid in accountSids)
        {
            if (_cache.TryGetValue(sid, out var entry) && entry.Result is { } known)
            {
                result[sid] = known;
            }
        }
        return result;
    }

    /// <summary>The known nested answer per account SID; an account never resolved is absent.</summary>
    public Dictionary<string, bool> Resolve(IEnumerable<(string Sid, string Name)> accounts)
    {
        var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var (sid, name) in accounts)
        {
            var now = _nowMs();
            var seen = _cache.TryGetValue(sid, out var entry);
            if (!seen || now - entry.At >= _ttlMs)
            {
                bool? answer = null;
                try { answer = _lookup(sid, name); }
                catch { /* unresolved, handled below */ }
                entry = (answer ?? entry.Result, now);
                _cache[sid] = entry;
            }
            if (entry.Result is { } known)
            {
                result[sid] = known;
            }
        }
        return result;
    }
}
