using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Games;
using Nexus.Service.Monitoring.History;

namespace Nexus.Service.Scan;

/// <summary>Per process name averages from the app history: CPU percent and memory MB over seven days, and the same during recent games.</summary>
public sealed record ScanUsage(
    IReadOnlyDictionary<string, double> CpuAvg7d,
    IReadOnlyDictionary<string, double> MemAvg7d,
    IReadOnlyDictionary<string, double> InGameCpu,
    IReadOnlyDictionary<string, double> InGameMem)
{
    public static readonly ScanUsage Empty = new(
        new Dictionary<string, double>(), new Dictionary<string, double>(), new Dictionary<string, double>(), new Dictionary<string, double>());
}

public interface IScanUsageSource
{
    ScanUsage Read(long nowUtcMs);
}

public sealed class HistoryScanUsageSource : IScanUsageSource
{
    public const int WindowDays = 7;
    public const int MaxGames = 8;
    public const int MinGameSeconds = 60;
    private const int MaxApps = 2000;

    private readonly IAppUsageHistoryStore _apps;
    private readonly GameReportStore? _games;

    public HistoryScanUsageSource(IAppUsageHistoryStore apps, GameReportStore? games = null)
    {
        _apps = apps;
        _games = games;
    }

    public ScanUsage Read(long nowUtcMs)
    {
        var to = nowUtcMs / 1000;
        var from = to - (long)TimeSpan.FromDays(WindowDays).TotalSeconds;
        var cpu = Averages("cpu", from, to);
        var mem = Averages("memory", from, to);

        var gameCpu = new Dictionary<string, (double Sum, double Weight)>(StringComparer.OrdinalIgnoreCase);
        var gameMem = new Dictionary<string, (double Sum, double Weight)>(StringComparer.OrdinalIgnoreCase);
        var windows = _games?.List()
            .Where(r => r.EndedUtcMs > r.StartedUtcMs && (r.EndedUtcMs - r.StartedUtcMs) / 1000 >= MinGameSeconds && r.EndedUtcMs / 1000 >= from)
            .Take(MaxGames)
            .ToList() ?? new List<GameReportSummary>();
        foreach (var report in windows)
        {
            var start = report.StartedUtcMs / 1000;
            var end = report.EndedUtcMs / 1000;
            var weight = end - start;
            Accumulate(gameCpu, _apps.QueryTopApps("cpu", start, end, MaxApps), weight);
            Accumulate(gameMem, _apps.QueryTopApps("memory", start, end, MaxApps), weight);
        }
        return new ScanUsage(cpu, mem, Weighted(gameCpu), Weighted(gameMem));
    }

    private Dictionary<string, double> Averages(string metric, long from, long to) =>
        _apps.QueryTopApps(metric, from, to, MaxApps)
            .GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(a => a.Avg), StringComparer.OrdinalIgnoreCase);

    private static void Accumulate(Dictionary<string, (double Sum, double Weight)> into, IReadOnlyList<AppWindowStat> stats, double weight)
    {
        foreach (var s in stats)
        {
            into.TryGetValue(s.Name, out var cur);
            into[s.Name] = (cur.Sum + (s.Avg * weight), cur.Weight + weight);
        }
    }

    private static Dictionary<string, double> Weighted(Dictionary<string, (double Sum, double Weight)> sums) =>
        sums.Where(kv => kv.Value.Weight > 0).ToDictionary(kv => kv.Key, kv => kv.Value.Sum / kv.Value.Weight, StringComparer.OrdinalIgnoreCase);
}
