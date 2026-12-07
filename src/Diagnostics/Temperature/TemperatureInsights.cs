using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Monitoring.History;

namespace Nexus.Service.Diagnostics.Temperature;

/// <summary>One chart point: t is the bucket's start (UTC ms).</summary>
public sealed record TemperaturePoint(long T, double Avg, double Max);

/// <summary>A sustained-high-temperature window for one component. Kind is
/// cpu/gpu/storage/ram (the same values the temp_buckets rollup tags each
/// row with); it gates which DiagnosticsSettings.Components flag applies to
/// this episode.</summary>
public sealed record TemperatureEpisode(
    string ComponentId, string Name, DateTime StartUtc, DateTime EndUtc,
    double PeakC, double ThresholdC, string Kind = "");

/// <summary>
/// Pure analysis over stored temperature buckets: no I/O, fully unit-testable.
/// Sustained-high detection and chart decimation both operate on
/// TemperatureBucketRow lists already read from IMetricsHistoryStore.
/// </summary>
public static class TemperatureInsights
{
    public const double CpuThresholdC = 90;
    public const double GpuThresholdC = 85;
    public const double StorageThresholdC = 70;
    public const double RamThresholdC = 60;

    /// <summary>Native bucket width (minutes) of the temp_buckets rollup that
    /// backs every TemperatureBucketRow this class consumes - used for
    /// bucket-adjacency checks (DetectEpisodes) and as MergeToWidth's no-op
    /// floor. Mirrors MetricsHistory.TempBucketMinutes so callers outside
    /// Monitoring.History don't need that namespace just for this one
    /// number.</summary>
    public const int NativeBucketMinutes = MetricsHistory.TempBucketMinutes;

    /// <summary>Days of temperature history retained; mirrors MetricsHistory.LongRetentionDays so callers outside Monitoring.History do not need that namespace.</summary>
    public static int RetentionDays => MetricsHistory.LongRetentionDays;

    /// <summary>Widest temperature window in hours: every retained day.</summary>
    public static int MaxWindowHours => MaxWindowHoursFor(MetricsHistory.RetentionDays);

    /// <summary>Widest window for a retention setting; temperature buckets keep at least the temperature floor.</summary>
    public static int MaxWindowHoursFor(int retentionDays) => Math.Max(retentionDays, MetricsHistory.TempRetentionDays) * 24;

    // A single above-threshold bucket can be a noisy sample, not sustained
    // heat; requiring more than one in a row filters that out.
    private const int MinConsecutiveBuckets = 2;

    /// <summary>overrides lets a caller substitute the user-configured
    /// DiagnosticsSettings.Thresholds per kind; a kind missing from overrides,
    /// or a null overrides map, falls back to the hardcoded default.</summary>
    public static double? ThresholdFor(string kind, IReadOnlyDictionary<string, double>? overrides = null)
    {
        if (overrides is not null && overrides.TryGetValue(kind, out var configured))
        {
            return configured;
        }
        return kind switch
        {
            "cpu" => CpuThresholdC,
            "gpu" => GpuThresholdC,
            "storage" => StorageThresholdC,
            "ram" => RamThresholdC,
            _ => null,
        };
    }

    /// <summary>Chart granularity tier for a requested window: wider windows get a
    /// coarser target bucket width in minutes, bounding merged point counts by
    /// width instead of relying on a raw point cap alone.</summary>
    public static int TierWidthMinutesFor(int windowHours) => windowHours switch
    {
        <= 24 => 5,
        <= 72 => 15,
        <= 168 => 30,
        <= 336 => 60,
        <= 720 => 120,
        <= 2160 => 360,
        _ => 1440,
    };

    /// <summary>
    /// Finds every run of at least <see cref="MinConsecutiveBuckets"/> time-adjacent
    /// buckets whose AvgC is at or above the kind's threshold, per component. A
    /// missing bucket (a gap in bucket_utc) breaks a run even if both sides are
    /// above threshold - the run must be one unbroken stretch of sampled buckets.
    /// thresholdOverrides substitutes user-configured per-kind thresholds; null
    /// (the graph-history caller) keeps the hardcoded defaults.
    /// </summary>
    public static IReadOnlyList<TemperatureEpisode> DetectEpisodes(
        IReadOnlyList<TemperatureBucketRow> rows,
        IReadOnlyDictionary<string, double>? thresholdOverrides = null)
    {
        var bucketMs = NativeBucketMinutes * 60_000L;
        var episodes = new List<TemperatureEpisode>();

        foreach (var group in rows.GroupBy(r => r.ComponentId))
        {
            var ordered = group.OrderBy(r => r.BucketUtcMs).ToList();
            var kind = ordered[0].Kind;
            if (ThresholdFor(kind, thresholdOverrides) is not { } thresholdC)
            {
                continue;
            }

            long? streakStartMs = null;
            long? streakLastMs = null;
            var streakLen = 0;
            var streakPeak = 0.0;
            var streakName = ordered[0].Name;

            void CloseStreak()
            {
                if (streakLen >= MinConsecutiveBuckets)
                {
                    episodes.Add(new TemperatureEpisode(
                        group.Key,
                        streakName,
                        DateTimeOffset.FromUnixTimeMilliseconds(streakStartMs!.Value).UtcDateTime,
                        DateTimeOffset.FromUnixTimeMilliseconds(streakLastMs!.Value + bucketMs).UtcDateTime,
                        streakPeak,
                        thresholdC,
                        kind));
                }
                streakLen = 0;
                streakStartMs = null;
                streakPeak = 0.0;
            }

            foreach (var row in ordered)
            {
                var above = row.AvgC >= thresholdC;
                var contiguous = streakLastMs is { } lastMs && row.BucketUtcMs - lastMs == bucketMs;

                if (above && streakLen > 0 && contiguous)
                {
                    streakLen++;
                    streakPeak = Math.Max(streakPeak, row.MaxC);
                    streakName = row.Name;
                }
                else if (above)
                {
                    CloseStreak();
                    streakLen = 1;
                    streakStartMs = row.BucketUtcMs;
                    streakPeak = row.MaxC;
                    streakName = row.Name;
                }
                else
                {
                    CloseStreak();
                }
                streakLastMs = row.BucketUtcMs;
            }
            CloseStreak();
        }

        return episodes.OrderBy(e => e.StartUtc).ToList();
    }

    /// <summary>
    /// Merges buckets into fixed-width slots aligned to widthMs boundaries (slot
    /// start = bucketUtc / widthMs * widthMs), so merged points land on the same
    /// grid positions across requests instead of drifting with row count. avg is
    /// the samples-weighted average, max is the max of maxes; ComponentId/Kind/Name
    /// come from the slot's last row. Rows must already be ordered by BucketUtcMs.
    /// A no-op when widthMs is not wider than the raw bucket width.
    /// </summary>
    public static IReadOnlyList<TemperatureBucketRow> MergeToWidth(IReadOnlyList<TemperatureBucketRow> rows, long widthMs)
    {
        const long rawBucketMs = NativeBucketMinutes * 60_000L;
        if (rows.Count == 0 || widthMs <= rawBucketMs)
        {
            return rows;
        }

        var result = new List<TemperatureBucketRow>();
        var chunk = new List<TemperatureBucketRow>();
        var currentSlot = 0L;

        foreach (var row in rows)
        {
            var slot = row.BucketUtcMs / widthMs * widthMs;
            if (chunk.Count > 0 && slot != currentSlot)
            {
                result.Add(MergeChunk(chunk, currentSlot));
                chunk.Clear();
            }
            currentSlot = slot;
            chunk.Add(row);
        }
        if (chunk.Count > 0)
        {
            result.Add(MergeChunk(chunk, currentSlot));
        }
        return result;
    }

    private static TemperatureBucketRow MergeChunk(List<TemperatureBucketRow> chunk, long slotStartMs)
    {
        var totalSamples = chunk.Sum(r => r.Samples);
        var avg = totalSamples > 0
            ? chunk.Sum(r => r.AvgC * r.Samples) / totalSamples
            : chunk.Average(r => r.AvgC);
        var max = chunk.Max(r => r.MaxC);
        return chunk[^1] with { BucketUtcMs = slotStartMs, AvgC = avg, MaxC = max, Samples = totalSamples };
    }

    /// <summary>
    /// Merges adjacent buckets so a series never exceeds maxPoints: avg is the
    /// samples-weighted average of the merged buckets' averages, max is the
    /// max of their maxes, t is the first merged bucket's start.
    /// </summary>
    public static IReadOnlyList<TemperaturePoint> Decimate(IReadOnlyList<TemperatureBucketRow> rows, int maxPoints)
    {
        if (rows.Count == 0)
        {
            return Array.Empty<TemperaturePoint>();
        }
        if (rows.Count <= maxPoints)
        {
            return rows.Select(r => new TemperaturePoint(r.BucketUtcMs, r.AvgC, r.MaxC)).ToList();
        }

        var groupSize = (int)Math.Ceiling(rows.Count / (double)maxPoints);
        var result = new List<TemperaturePoint>();
        for (var i = 0; i < rows.Count; i += groupSize)
        {
            var chunk = rows.Skip(i).Take(groupSize).ToList();
            var totalSamples = chunk.Sum(r => r.Samples);
            var avg = totalSamples > 0
                ? chunk.Sum(r => r.AvgC * r.Samples) / totalSamples
                : chunk.Average(r => r.AvgC);
            var max = chunk.Max(r => r.MaxC);
            result.Add(new TemperaturePoint(chunk[0].BucketUtcMs, avg, max));
        }
        return result;
    }
}
