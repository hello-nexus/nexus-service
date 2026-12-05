using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Nexus.Service.Profiles.Sessions;

/// <summary>
/// Bounded, cached nested-Administrators lookups for the account picker. The lookup callback may block on a
/// domain controller, so accounts run in parallel under one time budget; an answer that misses the budget keeps
/// running and fills the cache for the next listing. Failures are cached too, so an off-network box does not
/// retry on every refresh.
/// </summary>
public sealed class NestedAdminLookup
{
    private readonly Func<string, bool?> _lookup;
    private readonly TimeSpan _ttl;
    private readonly Func<DateTime> _now;
    private readonly ConcurrentDictionary<string, (bool? Result, DateTime At)> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="lookup">Returns whether the account is an administrator through nested groups, or null when it cannot be resolved.</param>
    public NestedAdminLookup(Func<string, bool?> lookup, TimeSpan ttl, Func<DateTime>? now = null)
    {
        _lookup = lookup;
        _ttl = ttl;
        _now = now ?? (() => DateTime.UtcNow);
    }

    /// <summary>The nested answer per account SID; an account with no fresh answer (pending, failed, timed out) is absent.</summary>
    public IReadOnlyDictionary<string, bool> Resolve(IEnumerable<string> accountSids, TimeSpan budget)
    {
        var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var pending = new List<Task>();
        foreach (var sid in accountSids)
        {
            if (_cache.TryGetValue(sid, out var hit) && _now() - hit.At < _ttl)
            {
                if (hit.Result is { } known)
                {
                    result[sid] = known;
                }
                continue;
            }
            if (_inFlight.TryAdd(sid, 0))
            {
                pending.Add(Task.Run(() => Run(sid)));
            }
        }

        if (pending.Count > 0)
        {
            Task.WaitAll(pending.ToArray(), budget);
            foreach (var sid in accountSids)
            {
                if (!result.ContainsKey(sid) && _cache.TryGetValue(sid, out var hit) && hit.Result is { } known && _now() - hit.At < _ttl)
                {
                    result[sid] = known;
                }
            }
        }
        return result;
    }

    private void Run(string sid)
    {
        bool? answer = null;
        try { answer = _lookup(sid); }
        catch { /* a failed lookup is cached as unresolved */ }
        finally
        {
            _cache[sid] = (answer, _now());
            _inFlight.TryRemove(sid, out _);
        }
    }
}
