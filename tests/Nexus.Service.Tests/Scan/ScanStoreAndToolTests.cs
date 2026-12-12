using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Games;
using Nexus.Service.Mcp.Tools;
using Nexus.Service.Monitoring.History;
using Nexus.Service.Scan;
using Xunit;

namespace Nexus.Service.Tests.Scan;

public sealed class ScanStoreAndToolTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-scan-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Store_round_trips_items_marks_changes_and_startup_records_through_the_persistence_context()
    {
        var path = Path.Combine(_dir, "f.json");
        new ScanFindingsStore(path).Update(f =>
        {
            ScanMerge.ApplyScan(f, new[] { new ScanItem { Key = "a|a", Name = "A", Ai = new ScanAi { What = "w", Category = "bloat" } } }, 5);
            ScanMerge.SetMark(f, "a|a", "known", "n", 6);
            f.Startup.Add(new ScanStartupRecord { Key = "a|a", Entries = { new ScanStartupRecordEntry { Kind = "service", Id = "S", PreviousStart = 2, PreviousDelayed = true } } });
        });

        var loaded = new ScanFindingsStore(path).Read(f => f);

        Assert.Equal("bloat", loaded.Items.Single().Ai!.Category);
        Assert.Equal("n", loaded.Marks.Single().Note);
        Assert.Equal(2, loaded.Startup.Single().Entries.Single().PreviousStart);
        Assert.Single(loaded.Changes);
    }

    [Fact]
    public void Store_starts_empty_when_the_file_is_corrupt()
    {
        var path = Path.Combine(_dir, "f.json");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(path, "{ not json");

        Assert.Empty(new ScanFindingsStore(path).Read(f => f.Items));
    }

    [Fact]
    public async Task Tool_lists_flagged_first_filters_by_query_and_omits_paths()
    {
        var platform = ScanFixtures.SamplePlatform();
        var service = ScanFixtures.NewService(platform, new ScanFindingsStore(Path.Combine(_dir, "t.json")));
        service.Start();
        await service.Current!;
        var tool = new GetScanFindingsTool(service);

        var all = JsonSerializer.Deserialize<JsonElement>((await tool.ExecuteAsync(null, CancellationToken.None)).Text);
        var items = all.GetProperty("items");
        Assert.True(items[0].GetProperty("flagged").GetBoolean());
        Assert.True(all.GetProperty("flagged").GetInt32() > 0);
        Assert.DoesNotContain(@"C:\", all.GetRawText(), StringComparison.OrdinalIgnoreCase);

        using var args = JsonDocument.Parse("""{"query":"nzxt","limit":5}""");
        var filtered = JsonSerializer.Deserialize<JsonElement>((await tool.ExecuteAsync(args.RootElement, CancellationToken.None)).Text);
        Assert.Equal("NZXT CAM 4.76.9", filtered.GetProperty("items")[0].GetProperty("name").GetString());

        Assert.True(tool.ReadOnly);
        Assert.Equal("get_scan_findings", tool.Name);
        Assert.Contains("get_scan_findings", Nexus.Service.Wingman.WingmanToolScope.Names);
    }

    [Fact]
    public async Task Tool_says_when_no_scan_has_run()
    {
        var service = ScanFixtures.NewService(ScanFixtures.SamplePlatform(), new ScanFindingsStore(Path.Combine(_dir, "n.json")));
        var result = JsonSerializer.Deserialize<JsonElement>((await new GetScanFindingsTool(service).ExecuteAsync(null, CancellationToken.None)).Text);

        Assert.Contains("No scan", result.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    private sealed class WindowedApps : IAppUsageHistoryStore
    {
        public void Append(System.Collections.Generic.IReadOnlyList<AppUsageTick> ticks, long? pruneCutoffSec)
        {
        }

        public System.Collections.Generic.IReadOnlyList<AppWindowStat> QueryTopApps(string metric, long fromSec, long toSec, int maxApps)
        {
            var span = toSec - fromSec;
            var value = span > 86_400 ? 1.0 : span;
            return new[] { new AppWindowStat("game", value, value), new AppWindowStat("other", 2, 2) };
        }

        public System.Collections.Generic.IReadOnlyList<AppRawPoint> QueryAppSeries(string metric, string appName, long fromSec, long toSec) => Array.Empty<AppRawPoint>();

        public System.Collections.Generic.IReadOnlyList<long> QuerySampledTicks(string metric, long fromSec, long toSec) => Array.Empty<long>();

        public long? QueryFirstSeen(string appName) => null;
    }

    [Fact]
    public void Usage_source_averages_the_week_and_weights_in_game_windows_by_duration()
    {
        var reports = new GameReportStore(Path.Combine(_dir, "reports"));
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        reports.Save(new GameReport { Id = Guid.NewGuid().ToString("N"), GameName = "g", StartedUtcMs = now - 7_200_000, EndedUtcMs = now - 7_200_000 + 100_000 });
        reports.Save(new GameReport { Id = Guid.NewGuid().ToString("N"), GameName = "g", StartedUtcMs = now - 3_600_000, EndedUtcMs = now - 3_600_000 + 300_000 });
        reports.Save(new GameReport { Id = Guid.NewGuid().ToString("N"), GameName = "short", StartedUtcMs = now - 1_000_000, EndedUtcMs = now - 1_000_000 + 10_000 });

        var usage = new HistoryScanUsageSource(new WindowedApps(), reports).Read(now);

        Assert.Equal(1.0, usage.CpuAvg7d["game"]);
        Assert.Equal(2.0, usage.MemAvg7d["other"]);
        Assert.Equal((100 * 100.0 + 300 * 300.0) / 400.0, usage.InGameCpu["game"], 3);
    }
}
