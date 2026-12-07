using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;

namespace Nexus.Service.Wingman;

/// <summary>
/// Wingman's single persistent stream: one JSON file under the machine data
/// root, loaded once and rewritten atomically on every change. Bounded to
/// <see cref="MaxExchanges"/>; the oldest fall off first.
/// </summary>
public sealed class WingmanStreamStore
{
    public const int MaxExchanges = 500;

    private readonly string _path;
    private readonly object _lock = new();
    private List<WingmanExchange>? _items;
    private bool _readFailed;
    private bool _closed;

    public WingmanStreamStore()
        : this(Path.Combine(NexusDataPaths.NexusRoot(), "wingman", "stream.json"))
    {
    }

    public WingmanStreamStore(string path)
    {
        _path = path;
    }

    public void Append(WingmanExchange exchange)
    {
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }
            var items = Load();
            items.Add(exchange);
            if (items.Count > MaxExchanges)
            {
                items.RemoveRange(0, items.Count - MaxExchanges);
            }
            Save(items);
        }
    }

    /// <summary>Adds exchanges this stream does not hold yet (by id), keeps the whole list in time order and
    /// saves once, so a bulk move is one write instead of one per exchange.</summary>
    public void MergeMany(IEnumerable<WingmanExchange> incoming)
    {
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }
            var items = Load();
            var known = items.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
            var added = incoming.Where(e => known.Add(e.Id)).ToList();
            if (added.Count == 0)
            {
                return;
            }
            items.AddRange(added);
            var ordered = items.OrderBy(e => e.Ts).ToList();
            items.Clear();
            items.AddRange(ordered);
            if (items.Count > MaxExchanges)
            {
                items.RemoveRange(0, items.Count - MaxExchanges);
            }
            Save(items);
        }
    }

    /// <summary>Empties the stream and refuses every later write, for a session whose widget is gone: an
    /// append that raced the delete cannot bring the file back.</summary>
    public void Close()
    {
        lock (_lock)
        {
            Clear();
            _closed = true;
        }
    }

    /// <summary>A page of up to <paramref name="limit"/> exchanges ending just before
    /// <paramref name="beforeId"/> (or at the newest when null), oldest first.</summary>
    public (List<WingmanExchange> Exchanges, bool HasMore) Page(int limit, string? beforeId)
    {
        limit = Math.Clamp(limit, 1, MaxExchanges);
        lock (_lock)
        {
            var items = Load();
            var end = items.Count;
            if (!string.IsNullOrEmpty(beforeId))
            {
                var idx = items.FindIndex(e => e.Id == beforeId);
                end = idx < 0 ? 0 : idx;
            }
            var start = Math.Max(0, end - limit);
            return (items.GetRange(start, end - start), start > 0);
        }
    }

    public WingmanExchange? Find(string id)
    {
        lock (_lock)
        {
            return Load().FirstOrDefault(e => e.Id == id);
        }
    }

    public List<WingmanExchange> Recent(int count) => Page(count, null).Exchanges;

    public void Clear()
    {
        lock (_lock)
        {
            _items = new List<WingmanExchange>();
            _readFailed = false;
            foreach (var file in new[] { _path, AtomicJsonFile.BackupPathFor(_path) })
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log($"cannot delete {file}: {ex.Message}");
                }
            }
        }
    }

    private List<WingmanExchange> Load()
    {
        if (_items is not null)
        {
            return _items;
        }
        try
        {
            if (File.Exists(_path))
            {
                _items = JsonSerializer.Deserialize(File.ReadAllBytes(_path), PersistenceJsonContext.Default.ListWingmanExchange);
            }
        }
        catch (JsonException)
        {
            MoveCorruptFileAside();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable is not the same as empty: keep memory-only so a later save cannot overwrite history.
            _readFailed = true;
            Log($"cannot read {_path}: {ex.Message}");
        }
        return _items ??= new List<WingmanExchange>();
    }

    private void MoveCorruptFileAside()
    {
        try
        {
            File.Move(_path, _path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _readFailed = true;
            Log($"cannot move corrupt {_path} aside: {ex.Message}");
        }
    }

    /// <summary>Persistence is best effort: the change Wingman made already happened, so a
    /// failed write is logged and the exchange stays in memory instead of failing the request.</summary>
    private void Save(List<WingmanExchange> items)
    {
        if (_readFailed)
        {
            return;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            AtomicJsonFile.Write(_path, JsonSerializer.SerializeToUtf8Bytes(items, PersistenceJsonContext.Default.ListWingmanExchange), keepBackup: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"cannot save {_path}: {ex.Message}");
        }
    }

    private static void Log(string message) => Nexus.Service.Platform.ServiceLog.Warn("[wingman] " + message);
}
