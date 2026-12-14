using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Activity.Storage;
using Nexus.Service.Conflicts;
using Nexus.Service.Monitoring.History;

namespace Nexus.Service.Scan;

/// <summary>Reads devices, games and usage recency for the scan from the stores Nexus already keeps.</summary>
public sealed class ScanFactsSource : IScanFactsSource
{
    public const int RecentDays = 30;
    private const int MaxApps = 2000;

    private readonly Func<IReadOnlyList<string>> _detectedDevices;
    private readonly Func<IReadOnlyList<string>> _gameStores;
    private readonly IScreenTimeStore? _screenTime;
    private readonly IAppUsageHistoryStore? _apps;
    private readonly Func<int> _retentionDays;

    public ScanFactsSource(
        Func<IReadOnlyList<string>> detectedDevices, Func<IReadOnlyList<string>> gameStores, IScreenTimeStore? screenTime, IAppUsageHistoryStore? apps,
        Func<int>? retentionDays = null)
    {
        _retentionDays = retentionDays ?? (() => MetricsHistory.RetentionDays);
        _detectedDevices = detectedDevices;
        _gameStores = gameStores;
        _screenTime = screenTime;
        _apps = apps;
    }

    public ScanFacts Read(long nowUtcMs)
    {
        var stores = _gameStores();
        return new ScanFacts
        {
            Vendors = Vendors(_detectedDevices()),
            GameStores = new HashSet<string>(stores.Where(s => !string.IsNullOrEmpty(s)), StringComparer.OrdinalIgnoreCase),
            GameCount = stores.Count,
            Foreground = ReadForeground(nowUtcMs),
            Seen = ReadSeen(nowUtcMs),
        };
    }

    /// <summary>Every vendor the conflict catalog names, present when a detected device mentions it; Nexus controls the ones it has a handler for.</summary>
    public static List<ScanHardwareVendor> Vendors(IReadOnlyList<string> detected)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var def in ConflictAppCatalog.All)
        {
            foreach (var v in def.Vendors.Concat(def.Signers))
            {
                if (v.Length >= 3)
                {
                    names.Add(v);
                }
            }
        }
        return names
            .Select(v =>
            {
                var present = detected.Any(d => d.Contains(v, StringComparison.OrdinalIgnoreCase));
                return new ScanHardwareVendor(v, present, present);
            })
            .ToList();
    }

    private Dictionary<string, ScanUseStat> ReadForeground(long nowMs)
    {
        var result = new Dictionary<string, ScanUseStat>(StringComparer.OrdinalIgnoreCase);
        if (_screenTime is null)
        {
            return result;
        }
        var from = nowMs - (long)TimeSpan.FromDays(RecentDays).TotalMilliseconds;
        var days = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in _screenTime.QuerySessions(from, nowMs))
        {
            var day = row.StartedUtcMs / 86_400_000;
            if (!days.TryGetValue(row.AppName, out var set))
            {
                set = new HashSet<long>();
                days[row.AppName] = set;
            }
            set.Add(day);
            result.TryGetValue(row.AppName, out var cur);
            result[row.AppName] = new ScanUseStat(Math.Max(cur.LastMs, row.EndedUtcMs), 0);
        }
        foreach (var (name, set) in days)
        {
            result[name] = result[name] with { Days30 = set.Count };
        }
        return result;
    }

    /// <summary>
    /// The history keeps only the heaviest apps per sample, so an app absent from it is unknown rather than unused. For apps
    /// it did record, the newest window that holds them is read in full (except the last two days, which count as just now)
    /// to get the real last-seen time instead of the window's edge.
    /// </summary>
    private Dictionary<string, ScanUseStat> ReadSeen(long nowMs)
    {
        var result = new Dictionary<string, ScanUseStat>(StringComparer.OrdinalIgnoreCase);
        if (_apps is null)
        {
            return result;
        }
        var nowSec = nowMs / 1000;
        var newest = new Dictionary<string, (long From, long To)>(StringComparer.OrdinalIgnoreCase);
        var days = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void Scan(long from, long to, bool countDay)
        {
            foreach (var app in _apps.QueryTopApps("memory", from, to, MaxApps))
            {
                newest.TryAdd(app.Name, (from, to));
                if (countDay)
                {
                    days[app.Name] = days.GetValueOrDefault(app.Name) + 1;
                }
            }
        }
        for (var day = 0; day < RecentDays; day++)
        {
            var to = nowSec - (day * 86_400L);
            Scan(to - 86_400, to, countDay: true);
        }
        var weeks = Math.Max(0, (_retentionDays() - RecentDays) / 7);
        for (var week = 0; week < weeks; week++)
        {
            var to = nowSec - (RecentDays * 86_400L) - (week * 7 * 86_400L);
            Scan(to - (7 * 86_400L), to, countDay: false);
        }

        var recentCutoff = nowSec - (2 * 86_400L);
        foreach (var group in newest.GroupBy(kv => kv.Value))
        {
            var names = group.Select(kv => kv.Key).ToList();
            if (group.Key.To > recentCutoff)
            {
                foreach (var name in names)
                {
                    result[name] = new ScanUseStat(nowMs, days.GetValueOrDefault(name));
                }
                continue;
            }
            var series = _apps.QueryAppSeriesBatch("memory", names, group.Key.From, group.Key.To);
            foreach (var name in names)
            {
                var last = series.TryGetValue(name, out var points)
                    ? points.Where(p => p.Value is > 0).Select(p => p.TsSec).DefaultIfEmpty(group.Key.To).Max()
                    : group.Key.To;
                result[name] = new ScanUseStat(last * 1000, days.GetValueOrDefault(name));
            }
        }
        return result;
    }
}
