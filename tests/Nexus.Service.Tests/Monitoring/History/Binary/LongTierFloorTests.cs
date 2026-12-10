using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using Nexus.Service.Monitoring.History;
using Nexus.Service.Monitoring.History.Binary;
using Xunit;

namespace Nexus.Service.Tests.Monitoring.History.Binary;

/// <summary>Temp-bucket and tracked-sensor minute tiers keep their legacy-ring history across the upgrade and across retention changes.</summary>
public class LongTierFloorTests : IDisposable
{
    private const long Now = 1_800_000_000L;
    private const long Day = 86_400L;
    private const int Days = 90;
    private const string SeriesId = "rule-1";

    private readonly string _dir;

    public LongTierFloorTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "nexus-longtier-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // A pre-segmented install: 7-day super block floor, 90 days of hourly temp buckets and sensor minutes in legacy rings.
    private void BuildLegacyInstall()
    {
        using (var sb = SuperBlock.CreateOrOpen(Path.Combine(_dir, "super"), 7 * Day))
        {
            sb.Persist(Now - 7 * Day, Now - 7 * Day);
        }

        var bucketDir = Path.Combine(_dir, "tempbucket");
        Directory.CreateDirectory(bucketDir);
        using (var reg = TempComponentRegistry.Open(Path.Combine(bucketDir, "entities.reg"), 65))
        {
            Assert.Equal(0, reg.RegisterOrGet("cpu", "cpu", "CPU"));
        }
        var bucketBody = new byte[10];
        BinaryPrimitives.WriteInt32LittleEndian(bucketBody, 500);
        BinaryPrimitives.WriteInt32LittleEndian(bucketBody.AsSpan(4), 10);
        BinaryPrimitives.WriteInt16LittleEndian(bucketBody.AsSpan(8), 600);
        using (var ring = RingFile.CreateOrOpen(Path.Combine(bucketDir, "0.ring"), Days * Day / TempBucketTier.SecondsPerBucket, 10))
        {
            for (var t = Now - Days * Day; t < Now; t += 3600)
            {
                ring.WriteSlot(TempBucketTier.ToIndex(TempBucketTier.FloorToBucketSec(t)), bucketBody);
            }
            ring.Flush();
        }

        var sensorDir = Path.Combine(_dir, "sensorseries");
        Directory.CreateDirectory(sensorDir);
        // A series is discovered through its raw ring file.
        using (RingFile.CreateOrOpen(Path.Combine(sensorDir, SeriesId + ".ring"), 100, 4))
        {
        }
        var minuteBody = new byte[16];
        BinaryPrimitives.WriteDoubleLittleEndian(minuteBody, 10);
        BinaryPrimitives.WriteInt32LittleEndian(minuteBody.AsSpan(8), 1);
        BinaryPrimitives.WriteSingleLittleEndian(minuteBody.AsSpan(12), 10);
        using (var ring = RingFile.CreateOrOpen(Path.Combine(sensorDir, SeriesId + ".min"), Days * 1440L, 16))
        {
            for (var t = Now - Days * Day; t < Now; t += 3600)
            {
                ring.WriteSlot(MinuteTier.ToIndex(MinuteTier.FloorToMinuteSec(t)), minuteBody);
            }
            ring.Flush();
        }
    }

    private static int Expected => Days * 24;

    private (int Buckets, int SensorPoints) Count(BinaryMetricsHistoryStore store) =>
        (store.QueryTemperatureBuckets((Now - Days * Day) * 1000, Now * 1000).Count,
         store.QuerySensorSeriesDecimated(Now - Days * Day, Now, 3600).Count);

    [Fact]
    public void LegacyRings_ReopenedAtDefaultRetention_KeepAllNinetyDays()
    {
        BuildLegacyInstall();

        using var store = new BinaryMetricsHistoryStore(_dir, () => 90);
        store.Append(Array.Empty<MetricSample>(), Now - 90 * Day);

        Assert.Equal((Expected, Expected), Count(store));
    }

    [Fact]
    public void RaisingRetentionAfterAMigration_KeepsAllNinetyDays()
    {
        BuildLegacyInstall();
        using (var store = new BinaryMetricsHistoryStore(_dir, () => 7))
        {
            store.Append(Array.Empty<MetricSample>(), Now - 7 * Day);
            Assert.Equal((Expected, Expected), Count(store));
        }

        using var raised = new BinaryMetricsHistoryStore(_dir, () => 365);
        raised.Append(Array.Empty<MetricSample>(), Now - 365 * Day);

        Assert.Equal((Expected, Expected), Count(raised));
    }

    [Fact]
    public void LoweringRetention_StillTrimsLongTiersToNinetyDays()
    {
        BuildLegacyInstall();
        using var store = new BinaryMetricsHistoryStore(_dir, () => 7);
        store.Append(Array.Empty<MetricSample>(), Now - 7 * Day);
        store.Append(Array.Empty<MetricSample>(), Now + 10 * Day - 7 * Day);

        var (buckets, points) = Count(store);
        Assert.InRange(buckets, 1, Expected - 24 * 9);
        Assert.InRange(points, 1, Expected - 24 * 9);
    }
}
