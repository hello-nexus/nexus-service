using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Nexus.Service.Monitoring.History.Binary;

/// <summary>One per-app reading in on-disk integer form (see AppUsageStore's fixed-width entry layouts).</summary>
internal readonly record struct AppTickEntry(ushort LocalId, ushort GpuIndex, long Value, int Vram);

/// <summary>
/// Compressed per-app day segment: the file starts with <see cref="Magic"/>,
/// then records <c>varint bodyLength | body | crc u32 over body</c>. Body:
/// <c>flags u8 (bit0 = keyframe) | ts (keyframe: i64, else zigzag varint
/// delta from the previous record) | varint count | entries</c>. An entry is
/// <c>zigzag localId delta from the previous entry in the record | [varint
/// gpuIndex] | zigzag value delta | [zigzag vram delta]</c>, the value deltas
/// taken against the last value of the same (app, gpu) since the latest
/// keyframe, or 0. A keyframe starts every <see cref="KeyframeTicks"/>
/// records and after any writer restart, so a reader decodes forward from the
/// file start and a torn tail only loses records after the last good crc.
/// </summary>
internal static class AppTickCodec
{
    /// <summary>"NXAPPZ01" little-endian; never a plausible legacy tick timestamp.</summary>
    public const ulong Magic = 0x3130_5A50_5041_584E;

    public const int MagicBytes = 8;

    /// <summary>Records between keyframes; bounds how far a reader decodes forward to resync.</summary>
    public const int KeyframeTicks = 12;

    public static bool HasMagic(ReadOnlySpan<byte> file) =>
        file.Length >= MagicBytes && BinaryPrimitives.ReadUInt64LittleEndian(file) == Magic;

    public static void WriteMagic(Span<byte> dest) => BinaryPrimitives.WriteUInt64LittleEndian(dest, Magic);

    /// <summary>Per-segment delta state shared by the encoder and decoder.</summary>
    public sealed class State
    {
        private readonly Dictionary<int, (long Value, int Vram)> _prev = new();
        private long _prevTs;
        private int _sinceKey = int.MaxValue;

        /// <summary>Makes the next record a keyframe (writer restart or truncated tail).</summary>
        public void ForceKeyframe() => _sinceKey = int.MaxValue;

        public void Encode(List<byte> output, bool hasGpu, bool hasVram, long ts, IReadOnlyList<AppTickEntry> entries)
        {
            var body = new List<byte>(16 + entries.Count * 4);
            var key = _sinceKey >= KeyframeTicks - 1;
            if (key)
            {
                _prev.Clear();
                _sinceKey = 0;
                body.Add(1);
                Span<byte> tsBytes = stackalloc byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(tsBytes, ts);
                foreach (var b in tsBytes)
                {
                    body.Add(b);
                }
            }
            else
            {
                _sinceKey++;
                body.Add(0);
                WriteVarint(body, ZigZag(ts - _prevTs));
            }
            _prevTs = ts;
            WriteVarint(body, (ulong)entries.Count);
            var lastLocal = 0;
            foreach (var e in entries)
            {
                WriteVarint(body, ZigZag(e.LocalId - lastLocal));
                lastLocal = e.LocalId;
                var gpu = hasGpu ? e.GpuIndex : (ushort)0;
                if (hasGpu)
                {
                    WriteVarint(body, gpu);
                }
                var slot = e.LocalId << 16 | gpu;
                var prev = _prev.TryGetValue(slot, out var p) ? p : default;
                WriteVarint(body, ZigZag(unchecked(e.Value - prev.Value)));
                if (hasVram)
                {
                    WriteVarint(body, ZigZag((long)e.Vram - prev.Vram));
                }
                _prev[slot] = (e.Value, e.Vram);
            }

            WriteVarint(output, (ulong)body.Count);
            output.AddRange(body);
            Span<byte> crc = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(crc, Crc32.Compute(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(body)));
            foreach (var b in crc)
            {
                output.Add(b);
            }
        }

        /// <summary>Decodes the record at <paramref name="pos"/>; false on a torn or corrupt record, after which the state is spent and the caller stops decoding.</summary>
        public bool TryDecode(ReadOnlySpan<byte> file, ref int pos, bool hasGpu, bool hasVram, out long ts, List<AppTickEntry> entries)
        {
            ts = 0;
            entries.Clear();
            var p = pos;
            if (!TryReadVarint(file, ref p, out var bodyLength) || file.Length - p < 4
                || bodyLength == 0 || bodyLength > (ulong)(file.Length - p - 4))
            {
                return false;
            }
            var body = file.Slice(p, (int)bodyLength);
            if (Crc32.Compute(body) != BinaryPrimitives.ReadUInt32LittleEndian(file[(p + (int)bodyLength)..]))
            {
                return false;
            }
            var b = 0;
            var key = (body[b++] & 1) == 1;
            if (key)
            {
                if (body.Length < 9)
                {
                    return false;
                }
                _prev.Clear();
                ts = BinaryPrimitives.ReadInt64LittleEndian(body[b..]);
                b += 8;
            }
            else
            {
                if (!TryReadVarint(body, ref b, out var dts))
                {
                    return false;
                }
                ts = _prevTs + UnZigZag(dts);
            }
            if (!TryReadVarint(body, ref b, out var count))
            {
                return false;
            }
            var lastLocal = 0L;
            for (ulong i = 0; i < count; i++)
            {
                if (!TryReadVarint(body, ref b, out var dl))
                {
                    return false;
                }
                lastLocal += UnZigZag(dl);
                ulong gpu = 0;
                if (hasGpu && !TryReadVarint(body, ref b, out gpu))
                {
                    return false;
                }
                if (lastLocal is < 0 or > ushort.MaxValue || gpu > ushort.MaxValue)
                {
                    return false;
                }
                var slot = (int)lastLocal << 16 | (int)gpu;
                var prev = _prev.TryGetValue(slot, out var pv) ? pv : default;
                if (!TryReadVarint(body, ref b, out var dv))
                {
                    return false;
                }
                var value = unchecked(prev.Value + UnZigZag(dv));
                var vram = 0;
                if (hasVram)
                {
                    if (!TryReadVarint(body, ref b, out var dvr))
                    {
                        return false;
                    }
                    vram = unchecked((int)(prev.Vram + UnZigZag(dvr)));
                }
                _prev[slot] = (value, vram);
                entries.Add(new AppTickEntry((ushort)lastLocal, (ushort)gpu, value, vram));
            }
            _prevTs = ts;
            pos = p + (int)bodyLength + 4;
            return true;
        }
    }

    private static void WriteVarint(List<byte> dest, ulong value)
    {
        while (value >= 0x80)
        {
            dest.Add((byte)(value | 0x80));
            value >>= 7;
        }
        dest.Add((byte)value);
    }

    private static bool TryReadVarint(ReadOnlySpan<byte> src, ref int pos, out ulong value)
    {
        value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            if (pos >= src.Length)
            {
                return false;
            }
            var b = src[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80)
            {
                return true;
            }
        }
        return false;
    }

    private static ulong ZigZag(long v) => unchecked((ulong)((v << 1) ^ (v >> 63)));

    private static long UnZigZag(ulong v) => unchecked((long)(v >> 1) ^ -(long)(v & 1));
}
