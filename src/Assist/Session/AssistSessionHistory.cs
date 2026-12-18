using System.Text.Json;
using System.Text.Json.Serialization;
using Nexus.Service.Persistence;

namespace Nexus.Service.Assist.Session;

public sealed record AssistHistoryEntry(
    [property: JsonPropertyName("startedAtUtcMs")] long StartedAtUtcMs,
    [property: JsonPropertyName("durationSeconds")] long DurationSeconds,
    [property: JsonPropertyName("repDisplayName")] string RepDisplayName);

[JsonSerializable(typeof(Dictionary<string, List<AssistHistoryEntry>>))]
internal sealed partial class AssistHistoryJsonContext : JsonSerializerContext
{
}

/// <summary>Past Remote Assist sessions per OS user (start, duration, rep name), newest first; nexus-api keeps the session record.</summary>
public sealed class AssistSessionHistory
{
    public const int MaxEntriesPerUser = 20;

    private readonly object _gate = new();
    private readonly string _dir;
    private readonly string _path;
    private readonly Action<string> _log;

    public AssistSessionHistory(string? dataRoot = null, Action<string>? log = null)
    {
        var root = string.IsNullOrWhiteSpace(dataRoot) ? NexusDataPaths.NexusRoot() : Path.GetFullPath(dataRoot);
        _dir = Path.Combine(root, "assist");
        _path = Path.Combine(_dir, "history.json");
        _log = log ?? (msg => Console.Error.WriteLine(msg));
    }

    public IReadOnlyList<AssistHistoryEntry> Get(string userId)
    {
        lock (_gate)
        {
            return Load().TryGetValue(userId, out var list) ? list : [];
        }
    }

    public void Add(string userId, AssistHistoryEntry entry)
    {
        lock (_gate)
        {
            try
            {
                var all = Load();
                if (!all.TryGetValue(userId, out var list))
                    all[userId] = list = [];
                list.Insert(0, entry);
                if (list.Count > MaxEntriesPerUser)
                    list.RemoveRange(MaxEntriesPerUser, list.Count - MaxEntriesPerUser);
                Save(all);
            }
            catch (Exception ex)
            {
                _log($"[assist-history] Could not save the session list: {ex.GetType().Name}");
            }
        }
    }

    /// <summary>Deletes the signed audit receipts earlier builds kept under assist/audit.</summary>
    public void DeleteLegacyAuditData()
    {
        var legacy = Path.Combine(_dir, "audit");
        try
        {
            if (Directory.Exists(legacy))
                Directory.Delete(legacy, recursive: true);
        }
        catch (Exception ex)
        {
            _log($"[assist-history] Could not delete the old audit folder: {ex.GetType().Name}");
        }
    }

    private Dictionary<string, List<AssistHistoryEntry>> Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var bytes = File.ReadAllBytes(_path);
                return JsonSerializer.Deserialize(bytes, AssistHistoryJsonContext.Default.DictionaryStringListAssistHistoryEntry)
                    ?? new(StringComparer.Ordinal);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _log($"[assist-history] Could not read the session list, starting a new one: {ex.GetType().Name}");
        }
        return new(StringComparer.Ordinal);
    }

    private void Save(Dictionary<string, List<AssistHistoryEntry>> all)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(_dir);
            NexusDataPaths.CreateRestrictedDirectory(_dir, failClosed: true);
        }
        else
        {
            const UnixFileMode dirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(_dir, dirMode);
            File.SetUnixFileMode(_dir, dirMode);
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(all, AssistHistoryJsonContext.Default.DictionaryStringListAssistHistoryEntry);
        NexusDataPaths.CreateRestricted(AtomicJsonFile.TempPathFor(_path), failClosed: true);
        AtomicJsonFile.Write(_path, bytes, keepBackup: false, flushToDisk: true, restrictToOwner: true);
    }
}
