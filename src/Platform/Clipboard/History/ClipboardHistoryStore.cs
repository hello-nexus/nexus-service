using System;
using System.Collections.Generic;
using System.Linq;

namespace Nexus.Service.Platform.Clipboard.History;

internal sealed record ClipboardEntry(string Id, ClipboardContent Content, DateTimeOffset CopiedAt);

/// <summary>
/// The in-memory clipboard history: newest first, at most <see cref="MaxItems"/>
/// entries and <see cref="DefaultMaxBytes"/> resident bytes. Nothing here ever
/// touches disk. All members are thread-safe; <see cref="Snapshot"/> returns an
/// immutable copy.
/// </summary>
internal sealed class ClipboardHistoryStore
{
    public const int MaxItems = 10;
    public const long DefaultMaxBytes = 64L * 1024 * 1024;

    private readonly object _lock = new();
    private readonly List<ClipboardEntry> _entries = new();
    private readonly long _maxBytes;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<string> _newId;

    public ClipboardHistoryStore(long maxBytes = DefaultMaxBytes, Func<DateTimeOffset>? clock = null, Func<string>? newId = null)
    {
        _maxBytes = maxBytes;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _newId = newId ?? (() => Guid.NewGuid().ToString("N"));
    }

    public long TotalBytes
    {
        get { lock (_lock) { return _entries.Sum(e => e.Content.ByteSize); } }
    }

    /// <summary>
    /// Adds a capture at the top. A capture equal to an existing entry moves that
    /// entry to the top (keeping its id) instead of adding a duplicate.
    /// </summary>
    public ClipboardEntry Add(ClipboardContent content)
    {
        lock (_lock)
        {
            var existing = _entries.FindIndex(e => e.Content.Key == content.Key);
            var id = existing >= 0 ? _entries[existing].Id : _newId();
            if (existing >= 0)
            {
                _entries.RemoveAt(existing);
            }
            var entry = new ClipboardEntry(id, content, _clock());
            _entries.Insert(0, entry);
            Evict();
            return entry;
        }
    }

    public bool TryGet(string id, out ClipboardEntry entry)
    {
        lock (_lock)
        {
            var found = _entries.FirstOrDefault(e => e.Id == id);
            entry = found!;
            return found is not null;
        }
    }

    /// <summary>Moves an entry to the top with a fresh timestamp. False for an unknown id.</summary>
    public bool Touch(string id)
    {
        lock (_lock)
        {
            var i = _entries.FindIndex(e => e.Id == id);
            if (i < 0)
            {
                return false;
            }
            var entry = _entries[i] with { CopiedAt = _clock() };
            _entries.RemoveAt(i);
            _entries.Insert(0, entry);
            return true;
        }
    }

    public bool Remove(string id)
    {
        lock (_lock) { return _entries.RemoveAll(e => e.Id == id) > 0; }
    }

    public void Clear()
    {
        lock (_lock) { _entries.Clear(); }
    }

    public IReadOnlyList<ClipboardEntry> Snapshot()
    {
        lock (_lock) { return _entries.ToArray(); }
    }

    // The newest entry always survives, even alone over budget.
    private void Evict()
    {
        while (_entries.Count > MaxItems)
        {
            _entries.RemoveAt(_entries.Count - 1);
        }
        long total = _entries.Sum(e => e.Content.ByteSize);
        while (total > _maxBytes && _entries.Count > 1)
        {
            total -= _entries[^1].Content.ByteSize;
            _entries.RemoveAt(_entries.Count - 1);
        }
    }
}
