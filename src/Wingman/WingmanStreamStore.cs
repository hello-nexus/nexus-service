using System;
using System.Collections.Generic;
using System.IO;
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
            var items = Load();
            items.Add(exchange);
            if (items.Count > MaxExchanges)
            {
                items.RemoveRange(0, items.Count - MaxExchanges);
            }
            Save(items);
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

    public List<WingmanExchange> Recent(int count) => Page(count, null).Exchanges;

    public void Clear()
    {
        lock (_lock)
        {
            _items = new List<WingmanExchange>();
            try
            {
                if (File.Exists(_path))
                {
                    File.Delete(_path);
                }
            }
            catch (IOException)
            {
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
        catch (Exception ex) when (ex is IOException or JsonException)
        {
        }
        return _items ??= new List<WingmanExchange>();
    }

    private void Save(List<WingmanExchange> items)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        AtomicJsonFile.Write(_path, JsonSerializer.SerializeToUtf8Bytes(items, PersistenceJsonContext.Default.ListWingmanExchange));
    }
}
