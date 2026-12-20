using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.Monitoring.History;
using Nexus.Service.Monitoring.History.Binary;
using Nexus.Service.Tests.Integration;
using Xunit;
using Xunit.Abstractions;

namespace Nexus.Service.Tests.Monitoring.History;

public sealed class HistoryStorageEstimatorTests : IDisposable
{
    private const long Now = 20_000L * 86_400 + 3_600;
    private static readonly IReadOnlyList<int> Choices = MetricsHistory.RetentionChoicesDays;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "nexus-estimate-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ITestOutputHelper _output;

    public HistoryStorageEstimatorTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string SeriesDir(params string[] parts) => Path.Combine(new[] { _root }.Concat(parts).ToArray());

    private static void DayFile(string dir, long day, int segBytes)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, day + ".seg"), new byte[segBytes]);
    }

    private static void IdxFile(string dir, int fileIndex, params long[] blockStarts)
    {
        Directory.CreateDirectory(dir);
        var data = new byte[blockStarts.Length * SegmentedSlotFile.IdxEntryBytes];
        for (var i = 0; i < blockStarts.Length; i++)
        {
            var e = data.AsSpan(i * SegmentedSlotFile.IdxEntryBytes, SegmentedSlotFile.IdxEntryBytes);
            BinaryPrimitives.WriteInt64LittleEndian(e, blockStarts[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(e[20..], Crc32.Compute(e[..20]));
        }
        File.WriteAllBytes(Path.Combine(dir, fileIndex + ".idx"), data);
    }

    private long Estimate(int days) => HistoryStorageEstimator.Estimate(_root, new[] { days }, Now)[0];

    private const long EmptyPerDay = HistoryStorageEstimator.ScalarsFallbackPerDay + HistoryStorageEstimator.FpsFallbackPerDay + HistoryStorageEstimator.AppsFallbackPerDay;

    [Fact]
    public void EmptyDir_UsesFallbackConstants()
    {
        var result = HistoryStorageEstimator.Estimate(_root, Choices, Now);

        for (var i = 0; i < Choices.Count; i++)
        {
            Assert.Equal(EmptyPerDay * Choices[i], result[i]);
        }
    }

    [Fact]
    public void MissingDir_UsesFallbackConstants()
    {
        var result = HistoryStorageEstimator.Estimate(Path.Combine(_root, "nope"), new[] { 30 }, Now);

        Assert.Equal(EmptyPerDay * 30, result[0]);
        Assert.Equal(EmptyPerDay * 30, HistoryStorageEstimator.Estimate(null, new[] { 30 }, Now)[0]);
    }

    [Fact]
    public void CompleteDay_IgnoresTheOpenNewestDay()
    {
        var dir = SeriesDir("scalars.ring.hist");
        DayFile(dir, 100, 5_000);
        DayFile(dir, 101, 7_000);
        DayFile(dir, 102, 1_000);

        Assert.Equal(7_000, HistoryStorageEstimator.LatestCompleteDayBytes(dir));
        Assert.Equal(
            EmptyPerDay - HistoryStorageEstimator.ScalarsFallbackPerDay + 7_000,
            Estimate(1));
    }

    [Fact]
    public void SingleDayFile_HasNoCompleteDay()
    {
        var dir = SeriesDir("scalars.ring.hist");
        DayFile(dir, 100, 5_000);

        Assert.Null(HistoryStorageEstimator.LatestCompleteDayBytes(dir));
        Assert.Equal(EmptyPerDay, Estimate(1));
    }

    [Fact]
    public void SeriesWithoutCompleteDay_GetsTheMedianOfItsKind()
    {
        foreach (var (name, bytes) in new[] { ("0", 100), ("1", 300), ("2", 900) })
        {
            var dir = SeriesDir("fan", name + ".ring.hist");
            DayFile(dir, 10, bytes);
            DayFile(dir, 11, bytes);
            DayFile(dir, 12, 1);
        }
        DayFile(SeriesDir("fan", "3.ring.hist"), 12, 1);
        DayFile(SeriesDir("fan", "4.ring.hist"), 12, 1);

        // 100 + 300 + 900 plus two unknown at the median (300).
        Assert.Equal(EmptyPerDay + 1_300 + 600, Estimate(1));
    }

    [Fact]
    public void KindWithNoCompleteDay_UsesItsFallbackConstant()
    {
        DayFile(SeriesDir("gpu", "0.ring.hist"), 12, 1);
        DayFile(SeriesDir("sensorseries", "a.ring.hist"), 12, 1);

        Assert.Equal(
            EmptyPerDay + HistoryStorageEstimator.GpuFallbackPerDay + HistoryStorageEstimator.SensorFallbackPerDay,
            Estimate(1));
    }

    [Fact]
    public void LongTiers_ScaleWithAtLeastNinetyDays()
    {
        // Two daily minute blocks (2880 keys span) in a 4000 byte dir: 2000 bytes per day.
        var dir = SeriesDir("scalars.min.hist");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "0.seg"), new byte[3_000]);
        IdxFile(dir, 0, 1000 * 1440L, 1001 * 1440L);
        var idxBytes = new FileInfo(Path.Combine(dir, "0.idx")).Length;
        var rate = (3_000 + idxBytes) / 2.0;

        var seven = Estimate(7);
        var year = Estimate(365);

        Assert.Equal(EmptyPerDay * 7 + (long)(rate * 90), seven);
        Assert.Equal(EmptyPerDay * 365 + (long)(rate * 365), year);
    }

    [Fact]
    public void FixedFilesAndAppDays_AreIncluded()
    {
        File.WriteAllBytes(Path.Combine(_root, "events.log"), new byte[111]);
        Directory.CreateDirectory(SeriesDir("apps", "cpu"));
        File.WriteAllBytes(SeriesDir("apps", "apps.dict"), new byte[22]);
        var today = Now / 86_400;
        File.WriteAllBytes(SeriesDir("apps", "cpu", (today - 2) + ".seg"), new byte[500]);
        File.WriteAllBytes(SeriesDir("apps", "cpu", (today - 1) + ".seg"), new byte[800]);
        File.WriteAllBytes(SeriesDir("apps", "cpu", (today - 1) + ".ids"), new byte[40]);
        File.WriteAllBytes(SeriesDir("apps", "cpu", today + ".seg"), new byte[9_999]);

        var perDay = HistoryStorageEstimator.ScalarsFallbackPerDay + HistoryStorageEstimator.FpsFallbackPerDay + 840;

        Assert.Equal(111 + 22 + perDay * 10, Estimate(10));
    }

    [Fact]
    public void Choices_AreInOrderAndNonDecreasing()
    {
        var dir = SeriesDir("scalars.ring.hist");
        DayFile(dir, 1, 1_000);
        DayFile(dir, 2, 1_000);
        DayFile(dir, 3, 1_000);

        var result = HistoryStorageEstimator.Estimate(_root, Choices, Now);

        Assert.Equal(Choices.Count, result.Length);
        for (var i = 1; i < result.Length; i++)
        {
            Assert.True(result[i] >= result[i - 1]);
        }
    }

    [Fact]
    public void NinetyDayDir_EstimatesWithinBudget()
    {
        var today = Now / 86_400;
        for (var i = 0; i < 40; i++)
        {
            var sec = SeriesDir("sensorseries", "s" + i + ".ring.hist");
            for (var d = today - 90; d < today; d++)
            {
                DayFile(sec, d, 1_000);
            }
            var min = SeriesDir("sensorseries", "s" + i + ".min.hist");
            Directory.CreateDirectory(min);
            File.WriteAllBytes(Path.Combine(min, "0.seg"), new byte[10_000]);
            IdxFile(min, 0, Enumerable.Range(0, 90).Select(d => (today - 90 + d) * 1440L).ToArray());
        }

        Estimate(90);
        var sw = Stopwatch.StartNew();
        Estimate(90);
        sw.Stop();
        _output.WriteLine($"estimate over 40 series x 90 days: {sw.ElapsedMilliseconds} ms");

        Assert.True(sw.ElapsedMilliseconds < 500);
    }
}

public sealed class HistoryStorageRouteTests : IClassFixture<NexusAppFactory>
{
    private readonly NexusAppFactory _factory;

    public HistoryStorageRouteTests(NexusAppFactory factory)
    {
        _factory = factory;
        _factory.ResetSettings();
    }

    [Fact]
    public async Task Get_ReturnsOneChoicePerRetentionDayInOrder()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", _factory.Services.GetRequiredService<TokenService>().Token);

        var res = await client.GetAsync("/monitoring/history/storage");

        Assert.Equal(System.Net.HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal(MetricsHistory.RetentionDays, doc.RootElement.GetProperty("retentionDays").GetInt32());
        var choices = doc.RootElement.GetProperty("choices").EnumerateArray().ToList();
        Assert.Equal(MetricsHistory.RetentionChoicesDays, choices.Select(c => c.GetProperty("days").GetInt32()).ToList());
        var bytes = choices.Select(c => c.GetProperty("estimatedBytes").GetInt64()).ToList();
        Assert.All(bytes, b => Assert.True(b > 0));
        Assert.Equal(bytes.OrderBy(b => b).ToList(), bytes);
    }
}
