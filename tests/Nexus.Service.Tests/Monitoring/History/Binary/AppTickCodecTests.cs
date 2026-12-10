using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Monitoring.History.Binary;
using Xunit;

namespace Nexus.Service.Tests.Monitoring.History.Binary;

public class AppTickCodecTests
{
    private static byte[] Header()
    {
        var h = new byte[AppTickCodec.MagicBytes];
        AppTickCodec.WriteMagic(h);
        return h;
    }

    private static List<(long Ts, List<AppTickEntry> Entries)> DecodeAll(byte[] file, bool gpu, bool vram, out int endPos)
    {
        var state = new AppTickCodec.State();
        var result = new List<(long, List<AppTickEntry>)>();
        var pos = AppTickCodec.MagicBytes;
        var entries = new List<AppTickEntry>();
        while (state.TryDecode(file, ref pos, gpu, vram, out var ts, entries))
        {
            result.Add((ts, entries.ToList()));
        }
        endPos = pos;
        return result;
    }

    private static List<AppTickEntry> TickEntries(int tick, bool gpu, bool vram)
    {
        var list = new List<AppTickEntry>();
        for (var i = 0; i < 4; i++)
        {
            var local = (ushort)(1 + i * 3);
            var g = gpu ? (ushort)(i % 2) : (ushort)0;
            var value = (long)(50 + i * 10 + (tick % 5) - (tick % 2 == 0 ? 7 : 0));
            list.Add(new AppTickEntry(local, g, value, vram ? 1000 + i * 100 - tick * 13 : 0));
        }
        return list;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RoundTrip_AcrossKeyframes(bool gpu, bool vram)
    {
        var state = new AppTickCodec.State();
        var bytes = new List<byte>(Header());
        var expected = new List<(long, List<AppTickEntry>)>();
        for (var t = 0; t < AppTickCodec.KeyframeTicks * 3 + 5; t++)
        {
            var e = TickEntries(t, gpu, vram);
            var ts = 1_700_000_000L + t * 5;
            state.Encode(bytes, gpu, vram, ts, e);
            expected.Add((ts, e));
        }

        var decoded = DecodeAll(bytes.ToArray(), gpu, vram, out var end);

        Assert.Equal(bytes.Count, end);
        Assert.Equal(expected.Count, decoded.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].Item1, decoded[i].Ts);
            Assert.Equal(expected[i].Item2, decoded[i].Entries);
        }
    }

    [Fact]
    public void WithoutGpu_GpuIndexDecodesAsZero_AndWithoutVram_VramDecodesAsZero()
    {
        var state = new AppTickCodec.State();
        var bytes = new List<byte>(Header());
        state.Encode(bytes, false, false, 100, new[] { new AppTickEntry(5, 3, 42, 777) });

        var decoded = DecodeAll(bytes.ToArray(), false, false, out _);

        Assert.Equal(new AppTickEntry(5, 0, 42, 0), Assert.Single(decoded).Entries.Single());
    }

    [Fact]
    public void NegativeDeltas_ValuesVramAndTimestamps_RoundTrip()
    {
        var state = new AppTickCodec.State();
        var bytes = new List<byte>(Header());
        state.Encode(bytes, true, true, 1_000, new[] { new AppTickEntry(10, 1, 900, 5000), new AppTickEntry(4, 1, -30, -1) });
        state.Encode(bytes, true, true, 990, new[] { new AppTickEntry(10, 1, 100, 100), new AppTickEntry(4, 1, long.MinValue / 2, int.MinValue) });
        state.Encode(bytes, true, true, 995, new[] { new AppTickEntry(10, 1, long.MaxValue / 2, int.MaxValue) });

        var decoded = DecodeAll(bytes.ToArray(), true, true, out _);

        Assert.Equal(new long[] { 1_000, 990, 995 }, decoded.Select(d => d.Ts));
        Assert.Equal(new AppTickEntry(4, 1, long.MinValue / 2, int.MinValue), decoded[1].Entries[1]);
        Assert.Equal(new AppTickEntry(10, 1, long.MaxValue / 2, int.MaxValue), decoded[2].Entries.Single());
        Assert.Equal(new AppTickEntry(4, 1, -30, -1), decoded[0].Entries[1]);
    }

    [Fact]
    public void EmptyRecord_RoundTrips()
    {
        var state = new AppTickCodec.State();
        var bytes = new List<byte>(Header());
        state.Encode(bytes, false, false, 55, Array.Empty<AppTickEntry>());
        state.Encode(bytes, false, false, 60, new[] { new AppTickEntry(1, 0, 5, 0) });

        var decoded = DecodeAll(bytes.ToArray(), false, false, out _);

        Assert.Empty(decoded[0].Entries);
        Assert.Equal(60, decoded[1].Ts);
    }

    [Fact]
    public void ForceKeyframeMidStream_StillDecodesFromTheFileStart()
    {
        var state = new AppTickCodec.State();
        var bytes = new List<byte>(Header());
        var expected = new List<(long, List<AppTickEntry>)>();
        for (var t = 0; t < 20; t++)
        {
            if (t == 7)
            {
                state.ForceKeyframe();
            }
            var e = TickEntries(t, true, true);
            state.Encode(bytes, true, true, 5_000 + t * 5, e);
            expected.Add((5_000 + t * 5, e));
        }

        var decoded = DecodeAll(bytes.ToArray(), true, true, out _);

        Assert.Equal(20, decoded.Count);
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(expected[i].Item2, decoded[i].Entries);
        }
    }

    [Fact]
    public void ForceKeyframe_ProducesAKeyframeRecord_ThatIsSelfContained()
    {
        var state = new AppTickCodec.State();
        var bytes = new List<byte>(Header());
        state.Encode(bytes, false, false, 100, new[] { new AppTickEntry(1, 0, 500, 0) });
        var afterFirst = bytes.Count;
        state.Encode(bytes, false, false, 105, new[] { new AppTickEntry(1, 0, 501, 0) });
        var deltaLength = bytes.Count - afterFirst;
        var beforeForced = bytes.Count;
        state.ForceKeyframe();
        state.Encode(bytes, false, false, 110, new[] { new AppTickEntry(1, 0, 502, 0) });

        Assert.True(bytes.Count - beforeForced > deltaLength);

        // A fresh decoder starting at the forced keyframe reads it without earlier state.
        var fresh = new AppTickCodec.State();
        var pos = beforeForced;
        var entries = new List<AppTickEntry>();
        Assert.True(fresh.TryDecode(bytes.ToArray(), ref pos, false, false, out var ts, entries));
        Assert.Equal(110, ts);
        Assert.Equal(new AppTickEntry(1, 0, 502, 0), entries.Single());
    }

    [Fact]
    public void CorruptedCrc_StopsDecodingAtTheLastGoodRecord()
    {
        var state = new AppTickCodec.State();
        var bytes = new List<byte>(Header());
        var boundaries = new List<int>();
        for (var t = 0; t < 6; t++)
        {
            state.Encode(bytes, true, true, 100 + t * 5, TickEntries(t, true, true));
            boundaries.Add(bytes.Count);
        }
        var file = bytes.ToArray();
        file[boundaries[2] - 1] ^= 0xFF;

        var decoded = DecodeAll(file, true, true, out var end);

        Assert.Equal(2, decoded.Count);
        Assert.Equal(boundaries[1], end);
    }

    [Fact]
    public void CorruptedBodyByte_StopsDecoding()
    {
        var state = new AppTickCodec.State();
        var bytes = new List<byte>(Header());
        state.Encode(bytes, false, false, 100, TickEntries(0, false, false));
        var firstEnd = bytes.Count;
        state.Encode(bytes, false, false, 105, TickEntries(1, false, false));
        var file = bytes.ToArray();
        file[firstEnd + 3] ^= 0x01;

        var decoded = DecodeAll(file, false, false, out var end);

        Assert.Single(decoded);
        Assert.Equal(firstEnd, end);
    }

    [Fact]
    public void TruncatedTail_StopsAtTheLastCompleteRecord()
    {
        var state = new AppTickCodec.State();
        var bytes = new List<byte>(Header());
        state.Encode(bytes, false, false, 100, TickEntries(0, false, false));
        var firstEnd = bytes.Count;
        state.Encode(bytes, false, false, 105, TickEntries(1, false, false));
        var file = bytes.Take(bytes.Count - 2).ToArray();

        var decoded = DecodeAll(file, false, false, out var end);

        Assert.Single(decoded);
        Assert.Equal(firstEnd, end);
    }

    [Fact]
    public void Magic_IsRecognizedOnlyWhenWhole()
    {
        var header = Header();
        Assert.True(AppTickCodec.HasMagic(header));
        Assert.False(AppTickCodec.HasMagic(header.AsSpan(0, 7)));
        Assert.False(AppTickCodec.HasMagic(new byte[16]));
    }

    [Fact]
    public void GarbageBodyLengthVarint_IsRejectedWithoutThrowing()
    {
        var file = new List<byte>(Header());
        file.AddRange(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01 });
        file.AddRange(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
        var pos = AppTickCodec.MagicBytes;

        var ok = new AppTickCodec.State().TryDecode(file.ToArray(), ref pos, false, false, out _, new List<AppTickEntry>());

        Assert.False(ok);
        Assert.Equal(AppTickCodec.MagicBytes, pos);
    }
}
