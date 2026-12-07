using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace Nexus.Service.Monitoring.History.Binary;

/// <summary>Keyed fixed-length-body slot storage shared by RingFile and SegmentedSlotFile.</summary>
internal interface ISlotFile : IDisposable
{
    int BodyLength { get; }

    long PruneFloorSec { get; set; }

    void WriteSlot(long key, ReadOnlySpan<byte> body);

    bool TryReadSlot(long key, Span<byte> body);

    /// <summary>Every readable slot with key in [fromKey, toKey], ascending by key.</summary>
    List<(long Key, byte[] Body)> Enumerate(long fromKey, long toKey);

    void Flush();

    void Clear();
}

/// <summary>
/// Growing, compressed replacement for a preallocated RingFile: data lives in
/// sealed blocks of <c>keysPerBlock</c> consecutive keys, appended to one
/// segment file per <c>blocksPerFile</c> blocks, so disk use follows the data
/// and retention drops whole files once the prune floor passes them.
///
/// <para><b>Layout.</b> <c>&lt;n&gt;.seg</c>: blocks back to back. A block is
/// <c>magic u32 | version u8 | pad u8 | bodyLength u16 | start i64 |
/// payloadLength u32 | segmentTableLength u32 | segment table | payload |
/// crc u32</c>, crc over everything before it. The payload is one segment per
/// <see cref="KeyframeKeys"/> keys; each segment starts from an all-zero
/// previous body (the keyframe), so a read seeks to the segment through the
/// table (varint byte offsets, delta-coded) and decodes forward. Records:
/// varint <c>gap &lt;&lt; 1 | run</c> where gap is the count of absent keys
/// skipped; run=1 is followed by varint <c>count - 1</c> consecutive keys
/// equal to the previous body; run=0 by one zigzag varint per layout field
/// holding the delta from the previous body's field (floats as int32 bits,
/// so lossless). <c>&lt;n&gt;.idx</c>: 24-byte entries <c>start i64 | offset
/// i64 | length i32 | crc u32</c> naming each block's place; a later entry for
/// the same start supersedes an earlier one.</para>
///
/// <para><b>Crash safety.</b> Writes since the last seal live in memory and
/// in <c>journal</c> (<c>key i64 | body | crc u32</c> frames), fsynced on
/// every <see cref="Flush"/>. A block is sealed (appended and fsynced, then
/// indexed) once a newer block has data, after which the journal is rewritten
/// through a temp file and rename. On open, idx entries are checked against
/// the segment's length, blocks past the last entry are recovered or the torn
/// tail truncated, and journal frames replay up to the first bad crc. A block
/// that fails its crc on read is treated as absent.</para>
///
/// <para><b>Concurrency.</b> One writer; readers may call concurrently. All
/// state is guarded by one lock.</para>
/// </summary>
internal sealed class SegmentedSlotFile : ISlotFile
{
    public const int KeyframeKeys = 60;

    private const uint BlockMagic = 0x4B42584E; // "NXBK"
    private const byte BlockVersion = 1;
    private const int BlockHeaderBytes = 4 + 1 + 1 + 2 + 8 + 4 + 4;
    internal const int IdxEntryBytes = 24;
    private const int DecodedCacheBlocks = 3;
    private const string JournalName = "journal";

    private readonly object _gate = new();
    private readonly string _dir;
    private readonly int[] _fieldWidths;
    private readonly int _keysPerBlock;
    private readonly long _keysPerFile;

    private readonly SortedDictionary<long, BlockRef> _index = new();
    private readonly Dictionary<long, Block> _open = new();
    private readonly LinkedList<Block> _cache = new();
    private readonly MemoryStream _pendingJournal = new();
    private FileStream? _journal;
    // Start of the block the latest write landed in: older open blocks are complete, newer ones (a clock that ran ahead) are left open.
    private long _lastWrittenStart = long.MinValue;
    private long _lastDropFloorSec = long.MinValue;
    private long _pruneFloorSec;
    private bool _bulk;
    private bool _disposed;

    public int BodyLength { get; }

    public long PruneFloorSec
    {
        get { lock (_gate) { return _pruneFloorSec; } }
        set { lock (_gate) { _pruneFloorSec = value; } }
    }

    private readonly record struct BlockRef(long FileIndex, long Offset, int Length);

    internal sealed class Block
    {
        public long Start;
        public byte[] Data = Array.Empty<byte>();
        public bool[] Present = Array.Empty<bool>();
        public bool Dirty;
    }

    /// <param name="layout">One char per body field: q (8 bytes), i or f (4), h (2), b (1).</param>
    public SegmentedSlotFile(string dir, int bodyLength, string layout, int keysPerBlock, int blocksPerFile, long initialPruneFloorSec)
    {
        if (keysPerBlock <= 0 || keysPerBlock % KeyframeKeys != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(keysPerBlock), "keysPerBlock must be a positive multiple of KeyframeKeys.");
        }
        _fieldWidths = ParseLayout(layout);
        var sum = 0;
        foreach (var w in _fieldWidths)
        {
            sum += w;
        }
        if (sum != bodyLength)
        {
            throw new ArgumentException($"layout '{layout}' covers {sum} bytes, body is {bodyLength}.", nameof(layout));
        }
        _dir = dir;
        BodyLength = bodyLength;
        _keysPerBlock = keysPerBlock;
        _keysPerFile = (long)keysPerBlock * blocksPerFile;
        _pruneFloorSec = initialPruneFloorSec;
        Directory.CreateDirectory(dir);
        foreach (var tmp in Directory.EnumerateFiles(dir, "*.tmp"))
        {
            File.Delete(tmp);
        }
        LoadIndex();
        ReplayJournal();
    }

    private static int[] ParseLayout(string layout)
    {
        var widths = new int[layout.Length];
        for (var i = 0; i < layout.Length; i++)
        {
            widths[i] = layout[i] switch
            {
                'q' => 8,
                'i' or 'f' => 4,
                'h' => 2,
                'b' => 1,
                _ => throw new ArgumentException($"unknown layout field '{layout[i]}'.", nameof(layout)),
            };
        }
        return widths;
    }

    /// <summary>Total bytes of sealed blocks, journal and index on disk.</summary>
    public long DiskBytes()
    {
        lock (_gate)
        {
            long total = 0;
            foreach (var f in Directory.EnumerateFiles(_dir))
            {
                total += new FileInfo(f).Length;
            }
            return total;
        }
    }

    // ----- writes -----

    public void WriteSlot(long key, ReadOnlySpan<byte> body)
    {
        if (body.Length != BodyLength)
        {
            throw new ArgumentException($"body must be exactly {BodyLength} bytes.", nameof(body));
        }
        lock (_gate)
        {
            if (key < _pruneFloorSec)
            {
                return;
            }
            Put(key, body);
            if (!_bulk)
            {
                Span<byte> head = stackalloc byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(head, key);
                _pendingJournal.Write(head);
                _pendingJournal.Write(body);
                var crc = FrameCrc(head, body);
                Span<byte> tail = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(tail, crc);
                _pendingJournal.Write(tail);
            }
        }
    }

    private void Put(long key, ReadOnlySpan<byte> body)
    {
        var start = BlockStart(key);
        var block = OpenForWrite(start);
        var slot = (int)(key - start);
        body.CopyTo(block.Data.AsSpan(slot * BodyLength, BodyLength));
        block.Present[slot] = true;
        block.Dirty = true;
        _lastWrittenStart = start;
    }

    private Block OpenForWrite(long start)
    {
        if (_open.TryGetValue(start, out var block))
        {
            return block;
        }
        block = TryLoadSealed(start) is { } sealedBlock ? Copy(sealedBlock) : NewBlock(start);
        DropCached(start);
        _open[start] = block;
        return block;
    }

    private Block NewBlock(long start) => new()
    {
        Start = start,
        Data = new byte[_keysPerBlock * BodyLength],
        Present = new bool[_keysPerBlock],
    };

    private static Block Copy(Block b) => new()
    {
        Start = b.Start,
        Data = (byte[])b.Data.Clone(),
        Present = (bool[])b.Present.Clone(),
    };

    /// <summary>Fsyncs the journal, then seals every complete block and drops files below the prune floor.</summary>
    public void Flush()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_pendingJournal.Length > 0)
            {
                var journal = JournalStream();
                journal.Write(_pendingJournal.GetBuffer(), 0, (int)_pendingJournal.Length);
                journal.Flush(flushToDisk: true);
                _pendingJournal.SetLength(0);
            }
            SealComplete(includeNewest: false);
            DropExpiredFiles();
        }
    }

    /// <summary>Seals every open block including the newest; used when a bulk import ends.</summary>
    internal void SealAll()
    {
        lock (_gate)
        {
            SealComplete(includeNewest: true);
        }
    }

    /// <summary>Starts a bulk import (migration): no journal, no per-block fsync, until EndBulk.</summary>
    internal void BeginBulk()
    {
        lock (_gate)
        {
            _bulk = true;
        }
    }

    /// <summary>Seals everything imported, fsyncs every segment and index file once, then resumes normal writes.</summary>
    internal void EndBulk()
    {
        lock (_gate)
        {
            SealComplete(includeNewest: true);
            foreach (var f in Directory.EnumerateFiles(_dir))
            {
                var ext = Path.GetExtension(f);
                if (ext is ".seg" or ".idx")
                {
                    using var fs = new FileStream(f, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
                    fs.Flush(flushToDisk: true);
                }
            }
            _bulk = false;
            RewriteJournal();
        }
    }

    private void SealComplete(bool includeNewest)
    {
        var toSeal = new List<Block>();
        foreach (var block in _open.Values)
        {
            if (includeNewest || block.Start < _lastWrittenStart)
            {
                toSeal.Add(block);
            }
        }
        if (toSeal.Count == 0)
        {
            return;
        }
        toSeal.Sort((a, b) => a.Start.CompareTo(b.Start));
        foreach (var block in toSeal)
        {
            if (block.Dirty && block.Start + _keysPerBlock > _pruneFloorSec)
            {
                AppendBlock(block);
                block.Dirty = false;
                AddCached(block);
            }
            _open.Remove(block.Start);
        }
        if (!_bulk)
        {
            RewriteJournal();
        }
    }

    private void AppendBlock(Block block)
    {
        var encoded = Encode(block);
        var fileIndex = FloorDiv(block.Start, _keysPerFile);
        long offset;
        using (var seg = new FileStream(SegPath(fileIndex), FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite))
        {
            offset = seg.Length;
            seg.Seek(offset, SeekOrigin.Begin);
            seg.Write(encoded);
            seg.Flush(flushToDisk: !_bulk);
        }
        AppendIdxEntry(fileIndex, block.Start, offset, encoded.Length);
        _index[block.Start] = new BlockRef(fileIndex, offset, encoded.Length);
    }

    private void AppendIdxEntry(long fileIndex, long start, long offset, int length)
    {
        Span<byte> entry = stackalloc byte[IdxEntryBytes];
        BinaryPrimitives.WriteInt64LittleEndian(entry, start);
        BinaryPrimitives.WriteInt64LittleEndian(entry[8..], offset);
        BinaryPrimitives.WriteInt32LittleEndian(entry[16..], length);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[20..], Crc32.Compute(entry[..20]));
        using var idx = new FileStream(IdxPath(fileIndex), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        idx.Write(entry);
        idx.Flush(flushToDisk: !_bulk);
    }

    // The journal is replaced through rename so a crash leaves either the old frames or the new ones.
    private void RewriteJournal()
    {
        // The rewrite re-emits every present slot of the open blocks, so queued frames are either covered or belong to sealed blocks.
        _pendingJournal.SetLength(0);
        _journal?.Dispose();
        _journal = null;
        var path = Path.Combine(_dir, JournalName);
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            Span<byte> head = stackalloc byte[8];
            Span<byte> tail = stackalloc byte[4];
            var starts = new List<long>(_open.Keys);
            starts.Sort();
            foreach (var start in starts)
            {
                var block = _open[start];
                for (var i = 0; i < _keysPerBlock; i++)
                {
                    if (!block.Present[i])
                    {
                        continue;
                    }
                    var body = block.Data.AsSpan(i * BodyLength, BodyLength);
                    BinaryPrimitives.WriteInt64LittleEndian(head, start + i);
                    BinaryPrimitives.WriteUInt32LittleEndian(tail, FrameCrc(head, body));
                    fs.Write(head);
                    fs.Write(body);
                    fs.Write(tail);
                }
            }
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    private FileStream JournalStream() =>
        _journal ??= new FileStream(Path.Combine(_dir, JournalName), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);

    private void DropExpiredFiles()
    {
        if (_pruneFloorSec == RingFile.UnwrittenStamp || _pruneFloorSec == _lastDropFloorSec)
        {
            return;
        }
        _lastDropFloorSec = _pruneFloorSec;
        var expiredFiles = new HashSet<long>();
        var expiredStarts = new List<long>();
        foreach (var (start, r) in _index)
        {
            if ((r.FileIndex + 1) * _keysPerFile <= _pruneFloorSec)
            {
                expiredFiles.Add(r.FileIndex);
                expiredStarts.Add(start);
            }
        }
        foreach (var start in expiredStarts)
        {
            _index.Remove(start);
            DropCached(start);
        }
        foreach (var fileIndex in expiredFiles)
        {
            TryDelete(SegPath(fileIndex));
            TryDelete(IdxPath(fileIndex));
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            _journal?.Dispose();
            _journal = null;
            foreach (var f in Directory.EnumerateFiles(_dir))
            {
                if (Path.GetFileName(f) != SlotFiles.ReadyMarker)
                {
                    TryDelete(f);
                }
            }
            _index.Clear();
            _open.Clear();
            _cache.Clear();
            _pendingJournal.SetLength(0);
            _lastWrittenStart = long.MinValue;
            _lastDropFloorSec = long.MinValue;
            _pruneFloorSec = RingFile.UnwrittenStamp;
        }
    }

    // ----- reads -----

    public bool TryReadSlot(long key, Span<byte> body)
    {
        if (body.Length != BodyLength)
        {
            throw new ArgumentException($"body must be exactly {BodyLength} bytes.", nameof(body));
        }
        lock (_gate)
        {
            if (key < _pruneFloorSec)
            {
                return false;
            }
            var start = BlockStart(key);
            var block = _open.TryGetValue(start, out var open) ? open : TryLoadSealed(start);
            var slot = (int)(key - start);
            if (block is null || !block.Present[slot])
            {
                return false;
            }
            block.Data.AsSpan(slot * BodyLength, BodyLength).CopyTo(body);
            return true;
        }
    }

    public List<(long Key, byte[] Body)> Enumerate(long fromKey, long toKey)
    {
        var result = new List<(long Key, byte[] Body)>();
        lock (_gate)
        {
            if (_pruneFloorSec != RingFile.UnwrittenStamp && fromKey < _pruneFloorSec)
            {
                fromKey = _pruneFloorSec;
            }
            if (toKey < fromKey)
            {
                return result;
            }
            // Saturate so a whole-range query (long.MinValue..long.MaxValue) cannot overflow the block arithmetic.
            var firstStart = fromKey <= long.MinValue / 2 ? long.MinValue : BlockStart(fromKey);
            var lastStart = toKey >= long.MaxValue / 2 ? long.MaxValue : BlockStart(toKey);
            var starts = new SortedSet<long>();
            foreach (var start in _index.Keys)
            {
                if (start >= firstStart && start <= lastStart)
                {
                    starts.Add(start);
                }
            }
            foreach (var start in _open.Keys)
            {
                if (start >= firstStart && start <= lastStart)
                {
                    starts.Add(start);
                }
            }
            foreach (var start in starts)
            {
                var block = _open.TryGetValue(start, out var open) ? open : TryLoadSealed(start);
                if (block is null)
                {
                    continue;
                }
                var lo = fromKey <= start ? 0 : (int)(fromKey - start);
                var hi = toKey >= start + _keysPerBlock - 1 ? _keysPerBlock - 1 : (int)(toKey - start);
                for (var i = lo; i <= hi; i++)
                {
                    if (block.Present[i])
                    {
                        result.Add((start + i, block.Data.AsSpan(i * BodyLength, BodyLength).ToArray()));
                    }
                }
            }
        }
        return result;
    }

    private Block? TryLoadSealed(long start)
    {
        for (var node = _cache.First; node is not null; node = node.Next)
        {
            if (node.Value.Start == start)
            {
                _cache.Remove(node);
                _cache.AddFirst(node);
                return node.Value;
            }
        }
        if (!_index.TryGetValue(start, out var r))
        {
            return null;
        }
        var bytes = new byte[r.Length];
        try
        {
            using var seg = new FileStream(SegPath(r.FileIndex), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            seg.Seek(r.Offset, SeekOrigin.Begin);
            seg.ReadExactly(bytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        var block = TryDecode(bytes, start);
        if (block is not null)
        {
            AddCached(block);
        }
        return block;
    }

    private void AddCached(Block block)
    {
        DropCached(block.Start);
        _cache.AddFirst(block);
        while (_cache.Count > DecodedCacheBlocks)
        {
            _cache.RemoveLast();
        }
    }

    private void DropCached(long start)
    {
        for (var node = _cache.First; node is not null; node = node.Next)
        {
            if (node.Value.Start == start)
            {
                _cache.Remove(node);
                return;
            }
        }
    }

    // ----- codec -----

    internal byte[] Encode(Block block)
    {
        var segments = _keysPerBlock / KeyframeKeys;
        var payload = new VarintWriter(BodyLength * 8);
        var table = new VarintWriter(segments * 2);
        var prev = new byte[BodyLength];
        long lastOffset = 0;
        for (var s = 0; s < segments; s++)
        {
            table.WriteUnsigned((ulong)(payload.Length - lastOffset));
            lastOffset = payload.Length;
            Array.Clear(prev);
            var segStart = s * KeyframeKeys;
            var segEnd = segStart + KeyframeKeys;
            var prevSlot = segStart - 1;
            var i = segStart;
            while (i < segEnd)
            {
                if (!block.Present[i])
                {
                    i++;
                    continue;
                }
                var gap = (ulong)(i - prevSlot - 1);
                var body = block.Data.AsSpan(i * BodyLength, BodyLength);
                if (body.SequenceEqual(prev))
                {
                    var run = 1;
                    while (i + run < segEnd && block.Present[i + run]
                        && block.Data.AsSpan((i + run) * BodyLength, BodyLength).SequenceEqual(prev))
                    {
                        run++;
                    }
                    payload.WriteUnsigned(gap << 1 | 1);
                    payload.WriteUnsigned((ulong)(run - 1));
                    prevSlot = i + run - 1;
                    i += run;
                    continue;
                }
                payload.WriteUnsigned(gap << 1);
                var offset = 0;
                foreach (var w in _fieldWidths)
                {
                    var delta = unchecked(ReadField(body, offset, w) - ReadField(prev, offset, w));
                    payload.WriteUnsigned(ZigZag(delta));
                    offset += w;
                }
                body.CopyTo(prev);
                prevSlot = i;
                i++;
            }
        }

        var total = BlockHeaderBytes + table.Length + payload.Length + 4;
        var output = new byte[total];
        var span = output.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span, BlockMagic);
        span[4] = BlockVersion;
        span[5] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(span[6..], (ushort)BodyLength);
        BinaryPrimitives.WriteInt64LittleEndian(span[8..], block.Start);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span[20..], (uint)table.Length);
        table.Written.CopyTo(span[BlockHeaderBytes..]);
        payload.Written.CopyTo(span[(BlockHeaderBytes + table.Length)..]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[(total - 4)..], Crc32.Compute(span[..(total - 4)]));
        return output;
    }

    // Decodes a whole block; null when the bytes fail any structural or crc check.
    internal Block? TryDecode(ReadOnlySpan<byte> bytes, long expectedStart)
    {
        if (!TryReadHeader(bytes, out var start, out var payloadLength, out var tableLength, out var total)
            || start != expectedStart || total != bytes.Length)
        {
            return null;
        }
        var block = NewBlock(start);
        var table = new VarintReader(bytes.Slice(BlockHeaderBytes, tableLength));
        var payload = bytes.Slice(BlockHeaderBytes + tableLength, payloadLength);
        var segments = _keysPerBlock / KeyframeKeys;
        var prev = new byte[BodyLength];
        long segOffset = 0;
        try
        {
            var offsets = new long[segments + 1];
            for (var s = 0; s < segments; s++)
            {
                segOffset += (long)table.ReadUnsigned();
                offsets[s] = segOffset;
            }
            offsets[segments] = payloadLength;
            for (var s = 0; s < segments; s++)
            {
                if (offsets[s] > offsets[s + 1] || offsets[s + 1] > payloadLength)
                {
                    return null;
                }
                var reader = new VarintReader(payload[(int)offsets[s]..(int)offsets[s + 1]]);
                Array.Clear(prev);
                var segStart = s * KeyframeKeys;
                var segEnd = segStart + KeyframeKeys;
                var prevSlot = segStart - 1;
                while (!reader.AtEnd)
                {
                    var head = reader.ReadUnsigned();
                    var slot = prevSlot + 1 + (long)(head >> 1);
                    if ((head & 1) == 1)
                    {
                        var run = (long)reader.ReadUnsigned() + 1;
                        if (slot < segStart || slot + run > segEnd)
                        {
                            return null;
                        }
                        for (var k = 0; k < run; k++)
                        {
                            prev.CopyTo(block.Data, (int)(slot + k) * BodyLength);
                            block.Present[slot + k] = true;
                        }
                        prevSlot = (int)(slot + run - 1);
                        continue;
                    }
                    if (slot < segStart || slot >= segEnd)
                    {
                        return null;
                    }
                    var offset = 0;
                    foreach (var w in _fieldWidths)
                    {
                        var value = unchecked(ReadField(prev, offset, w) + UnZigZag(reader.ReadUnsigned()));
                        WriteField(prev, offset, w, value);
                        offset += w;
                    }
                    prev.CopyTo(block.Data, (int)slot * BodyLength);
                    block.Present[slot] = true;
                    prevSlot = (int)slot;
                }
            }
        }
        catch (FormatException)
        {
            return null;
        }
        return block;
    }

    private bool TryReadHeader(ReadOnlySpan<byte> bytes, out long start, out int payloadLength, out int tableLength, out int total)
    {
        start = 0;
        payloadLength = tableLength = total = 0;
        if (bytes.Length < BlockHeaderBytes + 4
            || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != BlockMagic
            || bytes[4] != BlockVersion
            || BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]) != BodyLength)
        {
            return false;
        }
        start = BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]);
        var p = BinaryPrimitives.ReadUInt32LittleEndian(bytes[16..]);
        var t = BinaryPrimitives.ReadUInt32LittleEndian(bytes[20..]);
        var length = (long)BlockHeaderBytes + p + t + 4;
        if (length > bytes.Length)
        {
            return false;
        }
        payloadLength = (int)p;
        tableLength = (int)t;
        total = (int)length;
        return Crc32.Compute(bytes[..(total - 4)]) == BinaryPrimitives.ReadUInt32LittleEndian(bytes[(total - 4)..]);
    }

    private static long ReadField(ReadOnlySpan<byte> body, int offset, int width) => width switch
    {
        8 => BinaryPrimitives.ReadInt64LittleEndian(body[offset..]),
        4 => BinaryPrimitives.ReadInt32LittleEndian(body[offset..]),
        2 => BinaryPrimitives.ReadInt16LittleEndian(body[offset..]),
        _ => (sbyte)body[offset],
    };

    private static void WriteField(Span<byte> body, int offset, int width, long value)
    {
        switch (width)
        {
            case 8: BinaryPrimitives.WriteInt64LittleEndian(body[offset..], value); break;
            case 4: BinaryPrimitives.WriteInt32LittleEndian(body[offset..], unchecked((int)value)); break;
            case 2: BinaryPrimitives.WriteInt16LittleEndian(body[offset..], unchecked((short)value)); break;
            default: body[offset] = unchecked((byte)value); break;
        }
    }

    private static ulong ZigZag(long v) => unchecked((ulong)((v << 1) ^ (v >> 63)));

    private static long UnZigZag(ulong v) => unchecked((long)(v >> 1) ^ -(long)(v & 1));

    // ----- open-time recovery -----

    private void LoadIndex()
    {
        foreach (var segPath in Directory.EnumerateFiles(_dir, "*.seg"))
        {
            if (!long.TryParse(Path.GetFileNameWithoutExtension(segPath), out var fileIndex))
            {
                continue;
            }
            var segLength = new FileInfo(segPath).Length;
            long validEnd = 0;
            var entries = new List<(long Start, long Offset, int Length)>();
            var idxPath = IdxPath(fileIndex);
            if (File.Exists(idxPath))
            {
                var idxBytes = File.ReadAllBytes(idxPath);
                for (var p = 0; p + IdxEntryBytes <= idxBytes.Length; p += IdxEntryBytes)
                {
                    var e = idxBytes.AsSpan(p, IdxEntryBytes);
                    if (Crc32.Compute(e[..20]) != BinaryPrimitives.ReadUInt32LittleEndian(e[20..]))
                    {
                        break;
                    }
                    var start = BinaryPrimitives.ReadInt64LittleEndian(e);
                    var offset = BinaryPrimitives.ReadInt64LittleEndian(e[8..]);
                    var length = BinaryPrimitives.ReadInt32LittleEndian(e[16..]);
                    if (offset < 0 || length <= 0 || offset + length > segLength)
                    {
                        break;
                    }
                    entries.Add((start, offset, length));
                    validEnd = Math.Max(validEnd, offset + length);
                }
            }
            var recovered = RecoverTail(segPath, validEnd, segLength);
            entries.AddRange(recovered);
            RewriteIdx(idxPath, entries);
            foreach (var (start, offset, length) in entries)
            {
                _index[start] = new BlockRef(fileIndex, offset, length);
            }
            if (entries.Count == 0)
            {
                TryDelete(segPath);
                TryDelete(idxPath);
            }
        }
    }

    // Blocks appended after the last idx entry (crash between the two fsyncs) are kept; anything else past it is a torn write and is cut.
    private List<(long Start, long Offset, int Length)> RecoverTail(string segPath, long validEnd, long segLength)
    {
        var recovered = new List<(long, long, int)>();
        if (validEnd >= segLength)
        {
            return recovered;
        }
        using var seg = new FileStream(segPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        var pos = validEnd;
        var header = new byte[BlockHeaderBytes];
        while (pos + BlockHeaderBytes + 4 <= segLength)
        {
            seg.Seek(pos, SeekOrigin.Begin);
            seg.ReadExactly(header);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != BlockMagic)
            {
                break;
            }
            var length = (long)BlockHeaderBytes + BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16))
                + BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20)) + 4;
            if (pos + length > segLength || length > int.MaxValue)
            {
                break;
            }
            var bytes = new byte[length];
            seg.Seek(pos, SeekOrigin.Begin);
            seg.ReadExactly(bytes);
            if (!TryReadHeader(bytes, out var start, out _, out _, out _))
            {
                break;
            }
            recovered.Add((start, pos, (int)length));
            pos += length;
        }
        if (pos < segLength)
        {
            seg.SetLength(pos);
            seg.Flush(flushToDisk: true);
        }
        return recovered;
    }

    private static void RewriteIdx(string idxPath, List<(long Start, long Offset, int Length)> entries)
    {
        var bytes = new byte[entries.Count * IdxEntryBytes];
        for (var i = 0; i < entries.Count; i++)
        {
            var e = bytes.AsSpan(i * IdxEntryBytes, IdxEntryBytes);
            BinaryPrimitives.WriteInt64LittleEndian(e, entries[i].Start);
            BinaryPrimitives.WriteInt64LittleEndian(e[8..], entries[i].Offset);
            BinaryPrimitives.WriteInt32LittleEndian(e[16..], entries[i].Length);
            BinaryPrimitives.WriteUInt32LittleEndian(e[20..], Crc32.Compute(e[..20]));
        }
        if (File.Exists(idxPath) && File.ReadAllBytes(idxPath).AsSpan().SequenceEqual(bytes))
        {
            return;
        }
        var tmp = idxPath + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, idxPath, overwrite: true);
    }

    private void ReplayJournal()
    {
        var path = Path.Combine(_dir, JournalName);
        if (!File.Exists(path))
        {
            return;
        }
        var bytes = File.ReadAllBytes(path);
        var frame = 8 + BodyLength + 4;
        var pos = 0;
        while (pos + frame <= bytes.Length)
        {
            var head = bytes.AsSpan(pos, 8);
            var body = bytes.AsSpan(pos + 8, BodyLength);
            if (FrameCrc(head, body) != BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 8 + BodyLength)))
            {
                break;
            }
            var key = BinaryPrimitives.ReadInt64LittleEndian(head);
            if (key >= _pruneFloorSec)
            {
                Put(key, body);
            }
            pos += frame;
        }
        if (pos < bytes.Length)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            fs.SetLength(pos);
            fs.Flush(flushToDisk: true);
        }
    }

    private static uint FrameCrc(ReadOnlySpan<byte> head, ReadOnlySpan<byte> body)
    {
        Span<byte> buffer = stackalloc byte[8 + body.Length];
        head.CopyTo(buffer);
        body.CopyTo(buffer[8..]);
        return Crc32.Compute(buffer);
    }

    // ----- helpers -----

    internal long BlockStartOf(long key) => BlockStart(key);

    private long BlockStart(long key) => FloorDiv(key, _keysPerBlock) * _keysPerBlock;

    private static long FloorDiv(long a, long b)
    {
        var q = a / b;
        return (a % b != 0 && (a < 0) != (b < 0)) ? q - 1 : q;
    }

    private string SegPath(long fileIndex) => Path.Combine(_dir, fileIndex + ".seg");

    private string IdxPath(long fileIndex) => Path.Combine(_dir, fileIndex + ".idx");

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            if (_pendingJournal.Length > 0)
            {
                var journal = JournalStream();
                journal.Write(_pendingJournal.GetBuffer(), 0, (int)_pendingJournal.Length);
                journal.Flush(flushToDisk: true);
                _pendingJournal.SetLength(0);
            }
            _journal?.Dispose();
            _journal = null;
            _disposed = true;
        }
    }

    private sealed class VarintWriter(int capacity)
    {
        private byte[] _buffer = new byte[Math.Max(16, capacity)];

        public int Length { get; private set; }

        public ReadOnlySpan<byte> Written => _buffer.AsSpan(0, Length);

        public void WriteUnsigned(ulong value)
        {
            if (Length + 10 > _buffer.Length)
            {
                Array.Resize(ref _buffer, _buffer.Length * 2);
            }
            while (value >= 0x80)
            {
                _buffer[Length++] = (byte)(value | 0x80);
                value >>= 7;
            }
            _buffer[Length++] = (byte)value;
        }
    }

    private ref struct VarintReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _pos;

        public readonly bool AtEnd => _pos >= _data.Length;

        public ulong ReadUnsigned()
        {
            ulong result = 0;
            var shift = 0;
            while (true)
            {
                if (_pos >= _data.Length || shift > 63)
                {
                    throw new FormatException("truncated varint");
                }
                var b = _data[_pos++];
                result |= (ulong)(b & 0x7F) << shift;
                if (b < 0x80)
                {
                    return result;
                }
                shift += 7;
            }
        }
    }
}
