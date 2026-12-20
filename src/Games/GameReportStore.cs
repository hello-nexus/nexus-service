using System.Text.Json;
using Nexus.Service.Platform;
using Nexus.Service.Serialization;

namespace Nexus.Service.Games;

/// <summary>One JSON file per game run report; the newest <see cref="MaxReports"/> are kept. Thread-safe.</summary>
public sealed class GameReportStore
{
    public const int MaxReports = 200;
    private const string Extension = ".json";

    private readonly string _dir;
    private readonly object _gate = new();
    // Newest first; built from the files on first use.
    private List<GameReportSummary>? _index;

    public GameReportStore(string dir)
    {
        _dir = dir;
    }

    public void Save(GameReport report)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(_dir);
            var path = PathFor(report.Id);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(report, AppJsonContext.Default.GameReport));
            File.Move(tmp, path, overwrite: true);
            var index = IndexLocked();
            index.RemoveAll(r => r.Id == report.Id);
            index.Insert(0, Summary(report));
            index.Sort((a, b) => b.StartedUtcMs.CompareTo(a.StartedUtcMs));
            while (index.Count > MaxReports)
            {
                TryDelete(PathFor(index[^1].Id));
                index.RemoveAt(index.Count - 1);
            }
        }
    }

    public List<GameReportSummary> List()
    {
        lock (_gate) return new List<GameReportSummary>(IndexLocked());
    }

    public GameReport? Get(string id)
    {
        if (!IsValidId(id)) return null;
        lock (_gate)
        {
            try { return JsonSerializer.Deserialize(File.ReadAllBytes(PathFor(id)), AppJsonContext.Default.GameReport); }
            catch { return null; }
        }
    }

    public bool Delete(string id)
    {
        if (!IsValidId(id)) return false;
        lock (_gate)
        {
            var removed = IndexLocked().RemoveAll(r => r.Id == id) > 0;
            TryDelete(PathFor(id));
            return removed;
        }
    }

    public int DeleteAll()
    {
        lock (_gate)
        {
            var index = IndexLocked();
            var n = index.Count;
            foreach (var r in index) TryDelete(PathFor(r.Id));
            index.Clear();
            return n;
        }
    }

    private List<GameReportSummary> IndexLocked()
    {
        if (_index is not null) return _index;
        var index = new List<GameReportSummary>();
        if (Directory.Exists(_dir))
        {
            foreach (var path in Directory.EnumerateFiles(_dir, "*" + Extension))
            {
                try
                {
                    if (JsonSerializer.Deserialize(File.ReadAllBytes(path), AppJsonContext.Default.GameReport) is { } r && IsValidId(r.Id))
                        index.Add(Summary(r));
                }
                catch (Exception ex)
                {
                    ServiceLog.Warn($"[game-reports] skipped unreadable {ServiceLog.Redactable("path", Path.GetFileName(path))}: {ServiceLog.RedactableException(ex)}");
                }
            }
        }
        index.Sort((a, b) => b.StartedUtcMs.CompareTo(a.StartedUtcMs));
        _index = index;
        return index;
    }

    private static GameReportSummary Summary(GameReport r) => new()
    {
        Id = r.Id, GameKey = r.GameKey, GameName = r.GameName, Store = r.Store,
        StartedUtcMs = r.StartedUtcMs, EndedUtcMs = r.EndedUtcMs, FocusedSec = r.FocusedSec,
        AvgFps = r.AvgFps, Low1Fps = r.Low1Fps, MaxCpuTemp = r.MaxCpuTemp, MaxGpuTemp = r.MaxGpuTemp,
    };

    // Ids are minted as Guid "N" strings; anything else never reaches the file system.
    internal static bool IsValidId(string id) => Guid.TryParseExact(id, "N", out _);

    private string PathFor(string id) => Path.Combine(_dir, id + Extension);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) { ServiceLog.Warn($"[game-reports] delete failed: {ServiceLog.RedactableException(ex)}"); }
    }
}
