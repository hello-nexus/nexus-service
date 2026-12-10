using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Nexus.Service.Monitoring.History.Binary;

/// <summary>
/// Estimates the total disk use of all monitoring history at a retention, from the
/// files on disk: the latest complete day file per 1 s series, observed bytes per
/// day for the long minute and bucket tiers, and the latest complete app day.
/// </summary>
internal static class HistoryStorageEstimator
{
    // Measured bytes per day, used for a series with no complete day yet and no same-kind peer to take a median from.
    internal const long ScalarsFallbackPerDay = 1_070_000;
    internal const long FpsFallbackPerDay = 15_000;
    internal const long GpuFallbackPerDay = 100_000;
    internal const long FanFallbackPerDay = 230_000;
    internal const long ComponentTempFallbackPerDay = 78_000;
    internal const long SensorFallbackPerDay = 285_000;
    internal const long AppsFallbackPerDay = 4_100_000;

    private const int SecondsPerDay = 86_400;
    private static readonly string[] AppKindDirs = { "cpu", "mem", "gpu", "vram", "storage", "net", "storage-read", "storage-write", "net-down", "net-up" };

    /// <summary>Estimated bytes for each of <paramref name="retentionDays"/>, in order; a missing or null dir yields pure fallbacks.</summary>
    internal static long[] Estimate(string? dbDir, IReadOnlyList<int> retentionDays, long nowUtcSec)
    {
        var exists = dbDir is not null && Directory.Exists(dbDir);
        var rawPerDay = exists ? RawBytesPerDay(dbDir!) : FallbackRawBytesPerDay();
        var minuteRate = exists ? LongTierBytesPerDay(dbDir!, minuteTier: true) : 0;
        var bucketRate = exists ? LongTierBytesPerDay(dbDir!, minuteTier: false) : 0;
        var appsPerDay = exists ? AppBytesPerDay(dbDir!, nowUtcSec / SecondsPerDay) : AppsFallbackPerDay;
        var fixedBytes = exists ? FixedBytes(dbDir!) : 0;

        var result = new long[retentionDays.Count];
        for (var i = 0; i < result.Length; i++)
        {
            var days = retentionDays[i];
            var longDays = Math.Max(days, MetricsHistory.TempRetentionDays);
            result[i] = fixedBytes + (long)((rawPerDay + appsPerDay) * days) + (long)((minuteRate + bucketRate) * longDays);
        }
        return result;
    }

    private static long FallbackRawBytesPerDay() => ScalarsFallbackPerDay + FpsFallbackPerDay;

    private static long RawBytesPerDay(string dbDir)
    {
        // Scalars and fps are fixed series; the rest scale with what the machine has registered.
        var total = SeriesPerDay(Path.Combine(dbDir, "scalars.ring.hist"), ScalarsFallbackPerDay)
            + SeriesPerDay(Path.Combine(dbDir, "fps.ring.hist"), FpsFallbackPerDay);
        total += KindPerDay(Path.Combine(dbDir, "gpu"), GpuFallbackPerDay);
        total += KindPerDay(Path.Combine(dbDir, "fan"), FanFallbackPerDay);
        total += KindPerDay(Path.Combine(dbDir, "tempcomponent"), ComponentTempFallbackPerDay);
        total += KindPerDay(Path.Combine(dbDir, "sensorseries"), SensorFallbackPerDay);
        return total;
    }

    private static long SeriesPerDay(string seriesDir, long fallback) => LatestCompleteDayBytes(seriesDir) ?? fallback;

    private static long KindPerDay(string kindDir, long fallback)
    {
        if (!Directory.Exists(kindDir))
        {
            return 0;
        }
        var known = new List<long>();
        var unknown = 0;
        foreach (var dir in Directory.EnumerateDirectories(kindDir, "*.ring.hist"))
        {
            if (LatestCompleteDayBytes(dir) is { } bytes)
            {
                known.Add(bytes);
            }
            else
            {
                unknown++;
            }
        }
        if (unknown == 0)
        {
            return known.Sum();
        }
        known.Sort();
        var median = known.Count == 0 ? fallback : (known[(known.Count - 1) / 2] + known[known.Count / 2]) / 2;
        return known.Sum() + median * unknown;
    }

    /// <summary>Segment plus index bytes of the series' second-newest day file; the newest is still being written. Null without one.</summary>
    internal static long? LatestCompleteDayBytes(string seriesDir)
    {
        if (!Directory.Exists(seriesDir))
        {
            return null;
        }
        var days = new List<long>();
        foreach (var f in Directory.EnumerateFiles(seriesDir, "*.seg"))
        {
            if (long.TryParse(Path.GetFileNameWithoutExtension(f), out var n))
            {
                days.Add(n);
            }
        }
        if (days.Count < 2)
        {
            return null;
        }
        days.Sort();
        var pick = days[^2];
        return SizeOrZero(Path.Combine(seriesDir, pick + ".seg")) + SizeOrZero(Path.Combine(seriesDir, pick + ".idx"));
    }

    // Current bytes of every minute (or bucket) series divided by the days its blocks span, so the rate holds when the tier is not yet full.
    private static long LongTierBytesPerDay(string dbDir, bool minuteTier)
    {
        var dirs = new List<string>();
        if (minuteTier)
        {
            AddIfExists(dirs, Path.Combine(dbDir, "scalars.min.hist"));
            AddIfExists(dirs, Path.Combine(dbDir, "fps.min.hist"));
            foreach (var kind in new[] { "gpu", "fan", "tempcomponent", "sensorseries" })
            {
                var kindDir = Path.Combine(dbDir, kind);
                if (Directory.Exists(kindDir))
                {
                    dirs.AddRange(Directory.EnumerateDirectories(kindDir, "*.min.hist"));
                }
            }
        }
        else
        {
            var bucketDir = Path.Combine(dbDir, "tempbucket");
            if (Directory.Exists(bucketDir))
            {
                dirs.AddRange(Directory.EnumerateDirectories(bucketDir, "*.ring.hist"));
            }
        }

        var keysPerBlock = minuteTier ? SlotFiles.MinuteKeysPerBlock : SlotFiles.BucketKeysPerBlock;
        var keysPerDay = minuteTier ? 1440 : SecondsPerDay / TempBucketTier.SecondsPerBucket;
        long bytes = 0;
        var spanKeys = 0L;
        foreach (var dir in dirs)
        {
            bytes += DirBytes(dir);
            spanKeys = Math.Max(spanKeys, BlockSpanKeys(dir, keysPerBlock));
        }
        var days = Math.Max(1.0, (double)spanKeys / keysPerDay);
        return (long)(bytes / days);
    }

    private static long BlockSpanKeys(string dir, int keysPerBlock)
    {
        long min = long.MaxValue;
        long max = long.MinValue;
        Span<byte> entry = stackalloc byte[SegmentedSlotFile.IdxEntryBytes];
        foreach (var idx in Directory.EnumerateFiles(dir, "*.idx"))
        {
            byte[] data;
            try
            {
                data = File.ReadAllBytes(idx);
            }
            catch (IOException)
            {
                continue;
            }
            for (var o = 0; o + SegmentedSlotFile.IdxEntryBytes <= data.Length; o += SegmentedSlotFile.IdxEntryBytes)
            {
                data.AsSpan(o, SegmentedSlotFile.IdxEntryBytes).CopyTo(entry);
                if (Crc32.Compute(entry[..20]) != BinaryPrimitives.ReadUInt32LittleEndian(entry[20..]))
                {
                    continue;
                }
                var start = BinaryPrimitives.ReadInt64LittleEndian(entry);
                min = Math.Min(min, start);
                max = Math.Max(max, start);
            }
        }
        return min == long.MaxValue ? 0 : max - min + keysPerBlock;
    }

    // Per kind, the latest day below today that has a segment (plus its id map); a kind with none adds nothing, and no kind at all uses the fallback.
    private static long AppBytesPerDay(string dbDir, long todayDay)
    {
        long total = 0;
        var any = false;
        foreach (var kind in AppKindDirs)
        {
            var dir = Path.Combine(dbDir, "apps", kind);
            if (!Directory.Exists(dir))
            {
                continue;
            }
            long best = -1;
            foreach (var f in Directory.EnumerateFiles(dir, "*.seg"))
            {
                if (long.TryParse(Path.GetFileNameWithoutExtension(f), out var day) && day < todayDay && day > best)
                {
                    best = day;
                }
            }
            if (best >= 0)
            {
                any = true;
                total += SizeOrZero(Path.Combine(dir, best + ".seg")) + SizeOrZero(Path.Combine(dir, best + ".ids"));
            }
        }
        return any ? total : AppsFallbackPerDay;
    }

    // Top-level files (events, privacy, super), entity registries and the app name dictionary.
    private static long FixedBytes(string dbDir)
    {
        long total = 0;
        foreach (var f in Directory.EnumerateFiles(dbDir))
        {
            total += SizeOrZero(f);
        }
        foreach (var kind in new[] { "gpu", "fan", "tempcomponent", "tempbucket" })
        {
            total += SizeOrZero(Path.Combine(dbDir, kind, "entities.reg"));
        }
        return total + SizeOrZero(Path.Combine(dbDir, "apps", "apps.dict")) + SizeOrZero(Path.Combine(dbDir, "apps", "prune.floor"));
    }

    private static void AddIfExists(List<string> dirs, string dir)
    {
        if (Directory.Exists(dir))
        {
            dirs.Add(dir);
        }
    }

    private static long DirBytes(string dir)
    {
        long total = 0;
        foreach (var f in Directory.EnumerateFiles(dir))
        {
            total += SizeOrZero(f);
        }
        return total;
    }

    private static long SizeOrZero(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
