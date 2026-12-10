using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Nexus.Service.Monitoring.History.Binary;

/// <summary>
/// What every SegmentedSlotFile of one store shares: one write-ahead journal
/// (one fsync per commit) and one byte-bounded cache of decoded blocks.
/// </summary>
internal sealed class SlotStoreContext(string rootDir, long cacheBytes, string journalName = SlotJournal.FileName) : IDisposable
{
    public SlotJournal Journal { get; } = new(rootDir, journalName);

    public DecodedBlockCache Cache { get; } = new(cacheBytes);

    /// <summary>Decoded-block budget, sized so a zoom cycle from the narrowest to the widest raw window stays resident without eviction.</summary>
    public const long DefaultCacheBytes = 16L * 1024 * 1024;

    public void Dispose() => Journal.Dispose();
}

/// <summary>
/// One journal for every file of a store. Frame: <c>fileHash u64 | key i64 |
/// bodyLength u16 | body | crc u32</c>, crc over everything before it. Files
/// buffer their own frames; <see cref="Commit"/> appends all of them and
/// fsyncs once, or, after any file sealed a block, rewrites the journal from
/// the files' open blocks through a temp file and rename. On open, frames
/// replay up to the first bad crc and wait for their file to register.
/// Lock order: journal gate, then file gate; a file never takes the journal
/// gate while holding its own.
/// </summary>
internal sealed class SlotJournal : IDisposable
{
    internal const string FileName = "history.journal";
    internal const int FrameOverheadBytes = 8 + 8 + 2 + 4;

    private readonly object _gate = new();
    private readonly string _rootDir;
    private readonly string _path;
    private readonly List<SegmentedSlotFile> _files = new();
    private readonly Dictionary<ulong, List<RecoveredFrame>> _recovered = new();
    private byte[] _recoveredBytes = Array.Empty<byte>();
    private byte[] _scratch = new byte[64 * 1024];
    private FileStream? _stream;
    private volatile bool _rewriteNeeded;
    private bool _commitFailed;
    private bool _disposed;

    private readonly record struct RecoveredFrame(long Key, int BodyOffset, int BodyLength, int FrameOffset, int FrameLength);

    public SlotJournal(string rootDir, string fileName = FileName)
    {
        _rootDir = rootDir;
        Directory.CreateDirectory(rootDir);
        _path = Path.Combine(rootDir, fileName);
        LoadRecovered();
    }

    /// <summary>Stable id of a file directory, relative to the journal root.</summary>
    internal ulong HashOf(string fileDir)
    {
        var rel = Path.GetRelativePath(_rootDir, fileDir).Replace('\\', '/');
        var h = 14695981039346656037UL;
        foreach (var c in rel)
        {
            h = (h ^ c) * 1099511628211UL;
        }
        return h;
    }

    internal void RequestRewrite() => _rewriteNeeded = true;

    /// <summary>Adds the file and hands it the frames recovered for it.</summary>
    internal void Register(SegmentedSlotFile file)
    {
        lock (_gate)
        {
            _files.Add(file);
            if (_recovered.Remove(file.JournalHash, out var frames))
            {
                foreach (var f in frames)
                {
                    // A frame written for another body size cannot belong to this file's layout.
                    if (f.BodyLength == file.BodyLength)
                    {
                        file.ReplayFrame(f.Key, _recoveredBytes.AsSpan(f.BodyOffset, f.BodyLength));
                    }
                }
            }
            ReleaseRecoveredWhenEmpty();
        }
    }

    /// <summary>Removes the file; its frames leave the journal at the next rewrite.</summary>
    internal void Detach(SegmentedSlotFile file)
    {
        lock (_gate)
        {
            if (_files.Remove(file))
            {
                _rewriteNeeded = true;
            }
        }
    }

    /// <summary>Drops recovered frames no file claimed (series deleted before a crash).</summary>
    public void DiscardUnclaimed()
    {
        lock (_gate)
        {
            if (_recovered.Count > 0)
            {
                _recovered.Clear();
                _rewriteNeeded = true;
            }
            ReleaseRecoveredWhenEmpty();
        }
    }

    private void ReleaseRecoveredWhenEmpty()
    {
        if (_recovered.Count == 0)
        {
            _recoveredBytes = Array.Empty<byte>();
        }
    }

    /// <summary>Test hook: runs before each durability barrier and can throw to simulate a failed write.</summary>
    internal Action? FaultBeforeSyncForTests { get; set; }

    /// <summary>Makes every frame written so far durable with one fsync. Frames stay queued in their files until the write is durable, and a failure forces the next commit to rewrite the whole journal.</summary>
    public void Commit()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            try
            {
                if (_rewriteNeeded)
                {
                    // Cleared first so a seal racing the rewrite re-requests one; a failure sets it again below.
                    _rewriteNeeded = false;
                    Rewrite();
                    _commitFailed = false;
                    return;
                }
                var length = 0;
                var covered = new int[_files.Count];
                for (var i = 0; i < _files.Count; i++)
                {
                    covered[i] = _files[i].CopyPending(ref _scratch, ref length);
                }
                if (length == 0)
                {
                    return;
                }
                var stream = _stream ??= new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, bufferSize: 1);
                stream.Write(_scratch, 0, length);
                FaultBeforeSyncForTests?.Invoke();
                JournalSync.Flush(stream);
                for (var i = 0; i < _files.Count; i++)
                {
                    _files[i].DropPending(covered[i]);
                }
                _commitFailed = false;
            }
            catch
            {
                // A failed append can leave a torn frame that hides every later one; the next commit rebuilds the file from the open blocks, so the queues are redundant and dropped to stay bounded while commits keep failing.
                _stream?.Dispose();
                _stream = null;
                _rewriteNeeded = true;
                _commitFailed = true;
                for (var i = 0; i < _files.Count; i++)
                {
                    _files[i].DropPending(int.MaxValue);
                }
                throw;
            }
        }
    }

    // A rename keeps either the old frames or the new ones; the rewrite re-emits every open block, so queued frames are covered.
    private void Rewrite()
    {
        _stream?.Dispose();
        _stream = null;
        var tmp = _path + ".tmp";
        var covered = new int[_files.Count];
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 1))
        {
            var length = 0;
            for (var i = 0; i < _files.Count; i++)
            {
                covered[i] = _files[i].EmitOpenFrames(ref _scratch, ref length);
                if (length >= 1 << 20)
                {
                    fs.Write(_scratch, 0, length);
                    length = 0;
                }
            }
            foreach (var frames in _recovered.Values)
            {
                foreach (var f in frames)
                {
                    EnsureCapacity(ref _scratch, length, f.FrameLength);
                    _recoveredBytes.AsSpan(f.FrameOffset, f.FrameLength).CopyTo(_scratch.AsSpan(length));
                    length += f.FrameLength;
                }
            }
            fs.Write(_scratch, 0, length);
            FaultBeforeSyncForTests?.Invoke();
            // The renamed file replaces the only copy of the open blocks, so it gets the full barrier (F_FULLFSYNC on macOS).
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, _path, overwrite: true);
        for (var i = 0; i < _files.Count; i++)
        {
            _files[i].DropPending(covered[i]);
        }
    }

    internal static void EnsureCapacity(ref byte[] buffer, int used, int extra)
    {
        if (used + extra > buffer.Length)
        {
            Array.Resize(ref buffer, Math.Max(buffer.Length * 2, used + extra));
        }
    }

    internal static void WriteFrame(ref byte[] buffer, ref int length, ulong hash, long key, ReadOnlySpan<byte> body)
    {
        EnsureCapacity(ref buffer, length, FrameOverheadBytes + body.Length);
        var frame = buffer.AsSpan(length);
        BinaryPrimitives.WriteUInt64LittleEndian(frame, hash);
        BinaryPrimitives.WriteInt64LittleEndian(frame[8..], key);
        BinaryPrimitives.WriteUInt16LittleEndian(frame[16..], (ushort)body.Length);
        body.CopyTo(frame[18..]);
        var end = 18 + body.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(frame[end..], Crc32.Compute(frame[..end]));
        length += end + 4;
    }

    private void LoadRecovered()
    {
        if (!File.Exists(_path))
        {
            return;
        }
        var bytes = File.ReadAllBytes(_path);
        var pos = 0;
        while (pos + FrameOverheadBytes <= bytes.Length)
        {
            var bodyLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(pos + 16));
            var end = pos + 18 + bodyLength;
            if (end + 4 > bytes.Length
                || Crc32.Compute(bytes.AsSpan(pos, end - pos)) != BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(end)))
            {
                break;
            }
            var hash = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(pos));
            if (!_recovered.TryGetValue(hash, out var list))
            {
                _recovered[hash] = list = new List<RecoveredFrame>();
            }
            list.Add(new RecoveredFrame(BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(pos + 8)), pos + 18, bodyLength, pos, end + 4 - pos));
            pos = end + 4;
        }
        _recoveredBytes = bytes;
        if (pos < bytes.Length)
        {
            using var fs = new FileStream(_path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            fs.SetLength(pos);
            fs.Flush(flushToDisk: true);
        }
    }

    /// <summary>Forgets every frame and deletes the journal file (a standalone file's Clear).</summary>
    internal void Reset()
    {
        lock (_gate)
        {
            _stream?.Dispose();
            _stream = null;
            _recovered.Clear();
            _rewriteNeeded = false;
            File.Delete(_path);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            // Detached files must not trigger a rewrite that empties the journal; a failed commit with files still attached keeps its rewrite, since an append would land behind a torn frame.
            if (!_commitFailed || _files.Count == 0)
            {
                _rewriteNeeded = false;
            }
        }
        Commit();
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _stream?.Dispose();
            _stream = null;
        }
    }
}

/// <summary>LRU of decoded sealed blocks across every file of a store, bounded by bytes.</summary>
internal sealed class DecodedBlockCache(long maxBytes)
{
    private readonly object _gate = new();
    private readonly Dictionary<(object Owner, long Start), LinkedListNode<Entry>> _map = new();
    private readonly LinkedList<Entry> _lru = new();
    private long _bytes;

    private readonly record struct Entry(object Owner, SegmentedSlotFile.Block Block, long Cost);

    public bool TryGet(object owner, long start, out SegmentedSlotFile.Block? block)
    {
        lock (_gate)
        {
            if (_map.TryGetValue((owner, start), out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                block = node.Value.Block;
                return true;
            }
        }
        block = null;
        return false;
    }

    public void Add(object owner, SegmentedSlotFile.Block block)
    {
        var cost = block.Data.Length + block.Present.Length;
        lock (_gate)
        {
            RemoveLocked(owner, block.Start);
            if (cost > maxBytes)
            {
                return;
            }
            _map[(owner, block.Start)] = _lru.AddFirst(new Entry(owner, block, cost));
            _bytes += cost;
            while (_bytes > maxBytes && _lru.Last is { } last)
            {
                RemoveLocked(last.Value.Owner, last.Value.Block.Start);
            }
        }
    }

    public void Remove(object owner, long start)
    {
        lock (_gate)
        {
            RemoveLocked(owner, start);
        }
    }

    public void RemoveOwner(object owner)
    {
        lock (_gate)
        {
            for (var node = _lru.First; node is not null;)
            {
                var next = node.Next;
                if (ReferenceEquals(node.Value.Owner, owner))
                {
                    RemoveLocked(owner, node.Value.Block.Start);
                }
                node = next;
            }
        }
    }

    private void RemoveLocked(object owner, long start)
    {
        if (_map.Remove((owner, start), out var node))
        {
            _lru.Remove(node);
            _bytes -= node.Value.Cost;
        }
    }
}

/// <summary>Journal durability barrier: macOS uses plain fsync, the level the mmap rings' msync gave; FileStream.Flush(true) there issues F_FULLFSYNC, several times the cost.</summary>
internal static partial class JournalSync
{
    public static void Flush(FileStream stream)
    {
        if (OperatingSystem.IsMacOS() && TryFsync(stream))
        {
            return;
        }
        stream.Flush(flushToDisk: true);
    }

    private static bool TryFsync(FileStream stream)
    {
        try
        {
            return Fsync(stream.SafeFileHandle) == 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [LibraryImport("libc", EntryPoint = "fsync")]
    private static partial int Fsync(SafeFileHandle fd);
}
