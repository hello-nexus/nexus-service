using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nexus.Service.Monitoring.History;
using Nexus.Service.Monitoring.History.Binary;
using Xunit;

namespace Nexus.Service.Tests.Monitoring.History.Binary;

/// <summary>Legacy fixed-width day segments converted at open, and torn compressed tails repaired before the next append.</summary>
public class AppUsageStoreSegmentFormatTests : IDisposable
{
    private const long Base = 1_000;

    private readonly string _dir;

    public AppUsageStoreSegmentFormatTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "nexus-appusagefmt-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private AppUsageStore Open() => new(_dir, _ => 0);

    private static AppUsageTick Tick(long ts, string metric, params (string Name, double Value, double? Vram)[] apps) =>
        new(ts, new[] { new AppMetricSample(metric, apps.Select(a => new AppUsagePoint(a.Name, a.Value, a.Vram)).ToList()) });

    private static List<AppUsageTick> Ticks(string metric, int count, bool vram = false)
    {
        var names = new[] { "alpha.exe", "beta.exe", "gamma.exe", "delta.exe" };
        var list = new List<AppUsageTick>();
        for (var i = 0; i < count; i++)
        {
            var apps = new List<(string, double, double?)>();
            for (var a = 0; a < names.Length; a++)
            {
                if ((i + a) % 5 == 4)
                {
                    continue;
                }
                var value = metric.StartsWith("net", StringComparison.Ordinal) ? 1_000_000.0 + i * 37 + a * 1000 : 5.0 + a * 10 + i % 7;
                apps.Add((names[a], value, vram ? 100.0 + a * 50 + i : null));
            }
            list.Add(Tick(Base + i * 5, metric, apps.ToArray()));
        }
        return list;
    }

    private string KindSeg(string kind) => Path.Combine(_dir, kind, "0.seg");

    private sealed record Snapshot(
        IReadOnlyList<AppRawPoint> Alpha, IReadOnlyList<AppRawPoint> Gamma, IReadOnlyList<AppWindowStat> Top, IReadOnlyList<long> Ticks, long? FirstSeen);

    private static Snapshot Capture(AppUsageStore s, string metric) => new(
        s.QueryAppSeries(metric, "alpha.exe", 0, 100_000),
        s.QueryAppSeries(metric, "gamma.exe", 0, 100_000),
        s.QueryTopApps(metric, 0, 100_000, 10),
        s.QuerySampledTicks(metric, 0, 100_000),
        s.QueryFirstSeen("alpha.exe"));

    private static void AssertSame(Snapshot expected, Snapshot actual)
    {
        Assert.Equal(expected.Alpha, actual.Alpha);
        Assert.Equal(expected.Gamma, actual.Gamma);
        Assert.Equal(expected.Top, actual.Top);
        Assert.Equal(expected.Ticks, actual.Ticks);
        Assert.Equal(expected.FirstSeen, actual.FirstSeen);
    }

    // Legacy day segment: tick records `ts i64 | count u16 | entries | crc u32 over ts..entries`.
    // Entry widths: simple 6 (u16 id, i32), gpu 10 (u16 id, u16 gpu, i16, i32 vram), vram 8 (u16 id, u16 gpu, i32), storage 10 (u16 id, i64).
    private static byte[] ToLegacy(byte[] compressed, string kind)
    {
        var (hasGpu, hasVram) = kind switch
        {
            "gpu" => (true, true),
            "vram" => (true, false),
            _ => (false, false),
        };
        var state = new AppTickCodec.State();
        var entries = new List<AppTickEntry>();
        var pos = AppTickCodec.MagicBytes;
        var output = new List<byte>();
        while (state.TryDecode(compressed, ref pos, hasGpu, hasVram, out var ts, entries))
        {
            var record = new List<byte>();
            var head = new byte[10];
            BinaryPrimitives.WriteInt64LittleEndian(head, ts);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(8), (ushort)entries.Count);
            record.AddRange(head);
            foreach (var e in entries)
            {
                var w = new byte[kind switch { "cpu" or "mem" => 6, "vram" => 8, _ => 10 }];
                BinaryPrimitives.WriteUInt16LittleEndian(w, e.LocalId);
                switch (kind)
                {
                    case "cpu":
                    case "mem":
                        BinaryPrimitives.WriteInt32LittleEndian(w.AsSpan(2), (int)e.Value);
                        break;
                    case "gpu":
                        BinaryPrimitives.WriteUInt16LittleEndian(w.AsSpan(2), e.GpuIndex);
                        BinaryPrimitives.WriteInt16LittleEndian(w.AsSpan(4), (short)e.Value);
                        BinaryPrimitives.WriteInt32LittleEndian(w.AsSpan(6), e.Vram);
                        break;
                    case "vram":
                        BinaryPrimitives.WriteUInt16LittleEndian(w.AsSpan(2), e.GpuIndex);
                        BinaryPrimitives.WriteInt32LittleEndian(w.AsSpan(4), (int)e.Value);
                        break;
                    default:
                        BinaryPrimitives.WriteInt64LittleEndian(w.AsSpan(2), e.Value);
                        break;
                }
                record.AddRange(w);
            }
            var crc = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(crc, Crc32.Compute(record.ToArray()));
            record.AddRange(crc);
            output.AddRange(record);
        }
        return output.ToArray();
    }

    [Theory]
    [InlineData("cpu", "cpu", false)]
    [InlineData("mem", "memory", false)]
    [InlineData("net", "net", false)]
    [InlineData("storage-read", "storage-read", false)]
    [InlineData("gpu", "gpu:gpu-0", true)]
    public void LegacyFixedWidthSegment_IsConvertedLosslessly_AtOpen(string kind, string metric, bool vram)
    {
        Snapshot before;
        using (var store = Open())
        {
            store.Append(Ticks(metric, 40, vram), null);
            before = Capture(store, metric);
        }
        Assert.NotEmpty(before.Alpha);
        var compressed = File.ReadAllBytes(KindSeg(kind));
        Assert.True(AppTickCodec.HasMagic(compressed));
        var legacy = ToLegacy(compressed, kind);
        Assert.False(AppTickCodec.HasMagic(legacy));
        File.WriteAllBytes(KindSeg(kind), legacy);

        using var reopened = Open();

        Assert.True(AppTickCodec.HasMagic(File.ReadAllBytes(KindSeg(kind))));
        Assert.True(new FileInfo(KindSeg(kind)).Length < legacy.Length);
        AssertSame(before, Capture(reopened, metric));
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, kind), "*.tmp"));
    }

    [Fact]
    public void LegacySegmentWithATornTail_ConvertsTheValidRecords()
    {
        Snapshot before;
        using (var store = Open())
        {
            store.Append(Ticks("cpu", 20), null);
            before = Capture(store, "cpu");
        }
        var legacy = ToLegacy(File.ReadAllBytes(KindSeg("cpu")), "cpu");
        File.WriteAllBytes(KindSeg("cpu"), legacy.Concat(new byte[] { 1, 2, 3, 4, 5 }).ToArray());

        using var reopened = Open();

        AssertSame(before, Capture(reopened, "cpu"));
    }

    [Fact]
    public void ConvertedSegment_AcceptsFurtherAppends_AndKeepsTheOldRecords()
    {
        Snapshot before;
        using (var store = Open())
        {
            store.Append(Ticks("cpu", 20), null);
            before = Capture(store, "cpu");
        }
        File.WriteAllBytes(KindSeg("cpu"), ToLegacy(File.ReadAllBytes(KindSeg("cpu")), "cpu"));

        using (var reopened = Open())
        {
            reopened.Append(new[] { Tick(Base + 500, "cpu", ("alpha.exe", 33, null)) }, null);
        }

        using var again = Open();
        var alpha = again.QueryAppSeries("cpu", "alpha.exe", 0, 100_000);
        Assert.Equal(before.Alpha.Count + 1, alpha.Count);
        Assert.Equal(before.Alpha, alpha.Take(before.Alpha.Count));
        Assert.Equal(Base + 500, alpha[^1].TsSec);
        Assert.Equal(33, alpha[^1].Value);
    }

    [Fact]
    public void AlreadyCompressedSegment_IsLeftByteIdenticalAtOpen()
    {
        using (var store = Open())
        {
            store.Append(Ticks("cpu", 20), null);
        }
        var before = File.ReadAllBytes(KindSeg("cpu"));

        using var reopened = Open();

        Assert.Equal(before, File.ReadAllBytes(KindSeg("cpu")));
    }

    [Fact]
    public void TornCompressedTail_IsTruncatedOnReopen_AndWritingContinues()
    {
        using (var store = Open())
        {
            store.Append(Ticks("cpu", 3), null);
        }
        var seg = KindSeg("cpu");
        var full = File.ReadAllBytes(seg);
        File.WriteAllBytes(seg, full[..^3]);

        using (var store = Open())
        {
            store.Append(new[] { Tick(Base + 100, "cpu", ("alpha.exe", 77, null)) }, null);
            var ticks = store.QuerySampledTicks("cpu", 0, 100_000);
            Assert.Equal(new[] { Base, Base + 5, Base + 100 }, ticks);
        }

        var repaired = File.ReadAllBytes(seg);
        var state = new AppTickCodec.State();
        var pos = AppTickCodec.MagicBytes;
        var entries = new List<AppTickEntry>();
        var count = 0;
        while (state.TryDecode(repaired, ref pos, false, false, out _, entries))
        {
            count++;
        }
        Assert.Equal(3, count);
        Assert.Equal(repaired.Length, pos);
    }

    [Fact]
    public void GarbageAfterTheLastGoodRecord_IsDroppedBeforeTheNextAppend()
    {
        using (var store = Open())
        {
            store.Append(Ticks("cpu", 3), null);
        }
        var seg = KindSeg("cpu");
        var clean = new FileInfo(seg).Length;
        using (var fs = new FileStream(seg, FileMode.Append))
        {
            fs.Write(Enumerable.Range(0, 40).Select(i => (byte)(i * 13 + 1)).ToArray());
        }

        using var again = Open();
        again.Append(new[] { Tick(Base + 100, "cpu", ("alpha.exe", 77, null)) }, null);

        Assert.Equal(new[] { Base, Base + 5, Base + 10, Base + 100 }, again.QuerySampledTicks("cpu", 0, 100_000));
        Assert.True(new FileInfo(seg).Length < clean + 40 + 40);
    }

    [Fact]
    public void TornMagicHeader_IsRewrittenOnTheNextAppend()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "cpu"));
        using (var store = Open())
        {
            store.Append(Ticks("cpu", 1), null);
        }
        var seg = KindSeg("cpu");
        File.WriteAllBytes(seg, File.ReadAllBytes(seg)[..3]);

        using (var store = Open())
        {
            store.Append(new[] { Tick(Base + 100, "cpu", ("alpha.exe", 77, null)) }, null);
            Assert.Equal(new[] { Base + 100 }, store.QuerySampledTicks("cpu", 0, 100_000));
        }

        Assert.True(AppTickCodec.HasMagic(File.ReadAllBytes(seg)));
    }

    [Fact]
    public void FailedConversion_NeverWipesTheLegacyDay_AndRetriesNextOpen()
    {
        Snapshot before;
        using (var store = Open())
        {
            store.Append(Ticks("cpu", 20), null);
            before = Capture(store, "cpu");
        }
        var legacy = ToLegacy(File.ReadAllBytes(KindSeg("cpu")), "cpu");
        File.WriteAllBytes(KindSeg("cpu"), legacy);
        // A directory squatting on the temp name makes the conversion fail.
        Directory.CreateDirectory(KindSeg("cpu") + ".tmp");

        using (var store = Open())
        {
            store.Append(new[] { Tick(Base + 500, "cpu", ("alpha.exe", 33, null)) }, null);
        }
        Assert.Equal(legacy, File.ReadAllBytes(KindSeg("cpu")));

        Directory.Delete(KindSeg("cpu") + ".tmp");
        using var recovered = Open();
        AssertSame(before, Capture(recovered, "cpu"));
    }
}
