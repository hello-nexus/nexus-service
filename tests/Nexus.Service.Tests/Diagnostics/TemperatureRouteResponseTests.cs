using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Diagnostics.Temperature;
using Nexus.Service.Monitoring.History;
using Nexus.Service.Routes;
using Xunit;

namespace Nexus.Service.Tests.Diagnostics;

public class TemperatureRouteResponseTests
{
    private const long BucketMs = TemperatureInsights.NativeBucketMinutes * 60_000L;
    private static readonly long T0Ms =
        new DateTimeOffset(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    private static List<TemperatureBucketRow> SeriesOf(int count) =>
        Enumerable.Range(0, count)
            .Select(i => new TemperatureBucketRow("cpu", "cpu", "CPU", T0Ms + i * BucketMs, 50, 55, 10))
            .ToList();

    [Fact]
    public void BuildTemperatureResponse_ReportsTheEffectiveTierWidth()
    {
        var rows = SeriesOf(24 * 12);

        var response = DiagnosticsHealthRoutes.BuildTemperatureResponse(rows, tierWidthMinutes: 30);

        Assert.True(response.Supported);
        Assert.Equal(30, response.BucketMinutes);
    }

    [Fact]
    public void BuildTemperatureResponse_IncludesRetentionDays()
    {
        var rows = SeriesOf(10);

        var response = DiagnosticsHealthRoutes.BuildTemperatureResponse(rows, tierWidthMinutes: 5);

        Assert.Equal(TemperatureInsights.RetentionDays, response.RetentionDays);
    }

    [Fact]
    public void BuildTemperatureResponse_MergesSeriesPointsToTheTierWidth()
    {
        // 14 days of raw 5-min buckets tiered at 60 min -> 336 points.
        var rows = SeriesOf(336 * 12);

        var response = DiagnosticsHealthRoutes.BuildTemperatureResponse(rows, tierWidthMinutes: 60);

        var series = Assert.Single(response.Series);
        Assert.Equal(336, series.Points.Count);
    }

    [Fact]
    public void BuildTemperatureResponse_RawTierLeavesOnePointPerBucket()
    {
        var rows = SeriesOf(24 * 12);

        var response = DiagnosticsHealthRoutes.BuildTemperatureResponse(rows, tierWidthMinutes: TemperatureInsights.NativeBucketMinutes);

        var series = Assert.Single(response.Series);
        Assert.Equal(rows.Count, series.Points.Count);
    }

    [Fact]
    public void BuildTemperatureResponse_EpisodesCoverTheQueriedRows()
    {
        var rows = new List<TemperatureBucketRow>
        {
            new("cpu", "cpu", "CPU", T0Ms, 91, 91, 10),
            new("cpu", "cpu", "CPU", T0Ms + BucketMs, 92, 92, 10),
        };

        var response = DiagnosticsHealthRoutes.BuildTemperatureResponse(rows, tierWidthMinutes: 5);

        var episode = Assert.Single(response.Episodes);
        Assert.Equal("cpu", episode.ComponentId);
    }

    [Fact]
    public void BuildTemperatureResponse_BandsFollowTheUsersLimits()
    {
        var rows = new List<TemperatureBucketRow>
        {
            new("cpu", "cpu", "CPU", T0Ms, 96, 97, 10),
            new("cpu", "cpu", "CPU", T0Ms + BucketMs, 96, 97, 10),
        };

        var lowered = DiagnosticsHealthRoutes.BuildTemperatureResponse(rows, 5, new Dictionary<string, double> { ["cpu"] = 95 });
        var raised = DiagnosticsHealthRoutes.BuildTemperatureResponse(rows, 5, new Dictionary<string, double> { ["cpu"] = 100 });

        Assert.Equal(95, Assert.Single(lowered.Episodes).ThresholdC);
        Assert.Empty(raised.Episodes);
    }

    [Fact]
    public void BuiltInLimits_TakesTheLowestEnabledHighOfEachKindAndIgnoresTemplates()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Diagnostics.SensorAlerts.AddRange(new[]
            {
                Device("cpuTemp", "cpu-temp", 100),
                Device("gpuTemp", "gpu-temp:g0", 90),
                Device("gpuTemp", "gpu-temp:g1", 100),
                Device("storageTemp", "drive-temp:d0", 66),
                Device("ramTemp", "mem-temp", 75),
                new Nexus.Service.Persistence.SensorAlertRule { Id = "builtin-gpu", BuiltIn = "gpuTemp", High = 40 },
            });
        });

        var limits = DiagnosticsHealthRoutes.BuiltInLimits(store);

        Assert.Equal(new Dictionary<string, double> { ["cpu"] = 100, ["gpu"] = 90, ["storage"] = 66, ["ram"] = 75 }, limits);

        store.Update(s => s.Diagnostics.SensorAlerts.Single(r => r.Id == "builtin:gpu-temp:g0").Enabled = false);

        Assert.Equal(100, DiagnosticsHealthRoutes.BuiltInLimits(store)["gpu"]);
    }

    private static Nexus.Service.Persistence.SensorAlertRule Device(string kind, string seriesId, double high)
    {
        var rule = Nexus.Service.Diagnostics.Alerts.BuiltInSensorRules.Defaults(new Nexus.Service.Diagnostics.Alerts.BuiltInDevice(kind, seriesId, "Name", false, ""));
        rule.High = high;
        return rule;
    }

    [Fact]
    public void BuildTemperatureResponse_StreamedFoldMatchesTheRowListHelpers()
    {
        var rows = new List<TemperatureBucketRow>();
        for (var i = 0; i < 3 * 288; i++)
        {
            // Gaps break episodes; the cpu runs hot in two stretches.
            if (i % 97 == 50)
            {
                continue;
            }
            var hot = i is >= 100 and < 130 or >= 500 and < 503;
            rows.Add(new TemperatureBucketRow("cpu", "cpu", "CPU", T0Ms + i * BucketMs, hot ? 93 : 40 + i % 7, hot ? 97 : 50 + i % 11, 1 + i % 5));
            rows.Add(new TemperatureBucketRow("gpu:0", "gpu", "GPU", T0Ms + i * BucketMs, 60 + i % 13, 70 + i % 17, 3));
        }
        // Rows arrive unordered; the fold must not depend on arrival order.
        var shuffled = rows.OrderBy(r => r.BucketUtcMs % 7).ThenBy(r => r.BucketUtcMs).ToList();

        var response = DiagnosticsHealthRoutes.BuildTemperatureResponse(shuffled, tierWidthMinutes: 60);

        foreach (var wire in response.Series)
        {
            var ordered = rows.Where(r => r.ComponentId == wire.Id).OrderBy(r => r.BucketUtcMs).ToList();
            var expected = TemperatureInsights.Decimate(
                    TemperatureInsights.MergeToWidth(ordered, 60 * 60_000L), DiagnosticsHealthRoutes.MaxPointsPerSeries)
                .Select(p => p with { Avg = Math.Round(p.Avg, 1), Max = Math.Round(p.Max, 1) })
                .ToList();
            Assert.Equal(expected, wire.Points);
        }
        var expectedEpisodes = TemperatureInsights.DetectEpisodes(rows)
            .Select(e => e with { PeakC = Math.Round(e.PeakC, 1) })
            .ToList();
        Assert.Equal(2, expectedEpisodes.Count);
        Assert.Equal(expectedEpisodes, response.Episodes);
        Assert.Equal(expectedEpisodes.Count, response.EpisodeTotal);
    }

    [Fact]
    public void BuildTemperatureResponse_KeepsTheNewestEpisodesAndReportsTheTotal()
    {
        // Each three-bucket cycle (hot, hot, cool) is one episode.
        const int cycles = DiagnosticsHealthRoutes.MaxEpisodes + 100;
        var rows = new List<TemperatureBucketRow>();
        for (var c = 0; c < cycles; c++)
        {
            rows.Add(new TemperatureBucketRow("cpu", "cpu", "CPU", T0Ms + (c * 3 + 0) * BucketMs, 95, 99, 10));
            rows.Add(new TemperatureBucketRow("cpu", "cpu", "CPU", T0Ms + (c * 3 + 1) * BucketMs, 95, 99, 10));
            rows.Add(new TemperatureBucketRow("cpu", "cpu", "CPU", T0Ms + (c * 3 + 2) * BucketMs, 40, 45, 10));
        }

        var response = DiagnosticsHealthRoutes.BuildTemperatureResponse(rows, tierWidthMinutes: 1440);

        Assert.Equal(cycles, response.EpisodeTotal);
        Assert.Equal(DiagnosticsHealthRoutes.MaxEpisodes, response.Episodes.Count);
        Assert.Equal(response.Episodes.OrderBy(e => e.StartUtc).ToList(), response.Episodes);
        var newestStart = DateTimeOffset.FromUnixTimeMilliseconds(T0Ms + (cycles - 1) * 3 * BucketMs).UtcDateTime;
        Assert.Equal(newestStart, response.Episodes[^1].StartUtc);
        var oldestKept = DateTimeOffset.FromUnixTimeMilliseconds(T0Ms + (cycles - DiagnosticsHealthRoutes.MaxEpisodes) * 3 * BucketMs).UtcDateTime;
        Assert.Equal(oldestKept, response.Episodes[0].StartUtc);
    }

    [Fact]
    public void BuildTemperatureResponse_CapsEpisodesPerComponentSoAFlappingOneDoesNotHideTheOthers()
    {
        var rows = new List<TemperatureBucketRow>();
        // The quiet gpu has three old episodes; the cpu flaps well past the cap afterwards.
        for (var c = 0; c < 3; c++)
        {
            rows.Add(new TemperatureBucketRow("gpu:0", "gpu", "GPU", T0Ms + (c * 3 + 0) * BucketMs, 95, 99, 10));
            rows.Add(new TemperatureBucketRow("gpu:0", "gpu", "GPU", T0Ms + (c * 3 + 1) * BucketMs, 95, 99, 10));
            rows.Add(new TemperatureBucketRow("gpu:0", "gpu", "GPU", T0Ms + (c * 3 + 2) * BucketMs, 40, 45, 10));
        }
        const int cpuCycles = DiagnosticsHealthRoutes.MaxEpisodes + 50;
        for (var c = 0; c < cpuCycles; c++)
        {
            var b = 100 + c * 3;
            rows.Add(new TemperatureBucketRow("cpu", "cpu", "CPU", T0Ms + b * BucketMs, 95, 99, 10));
            rows.Add(new TemperatureBucketRow("cpu", "cpu", "CPU", T0Ms + (b + 1) * BucketMs, 95, 99, 10));
            rows.Add(new TemperatureBucketRow("cpu", "cpu", "CPU", T0Ms + (b + 2) * BucketMs, 40, 45, 10));
        }

        var response = DiagnosticsHealthRoutes.BuildTemperatureResponse(rows, tierWidthMinutes: 1440);

        Assert.Equal(cpuCycles + 3, response.EpisodeTotal);
        Assert.Equal(3, response.Episodes.Count(e => e.ComponentId == "gpu:0"));
        Assert.Equal(DiagnosticsHealthRoutes.MaxEpisodes, response.Episodes.Count(e => e.ComponentId == "cpu"));
        Assert.Equal(response.Episodes.OrderBy(e => e.StartUtc).ToList(), response.Episodes);
    }

    [Fact]
    public void BuildTemperatureResponse_AGapInsideAHotStretchSplitsItIntoTwoEpisodes()
    {
        var rows = new List<TemperatureBucketRow>
        {
            new("cpu", "cpu", "CPU", T0Ms + 0 * BucketMs, 95, 99, 10),
            new("cpu", "cpu", "CPU", T0Ms + 1 * BucketMs, 95, 99, 10),
            new("cpu", "cpu", "CPU", T0Ms + 3 * BucketMs, 95, 99, 10),
            new("cpu", "cpu", "CPU", T0Ms + 4 * BucketMs, 95, 99, 10),
        };

        var response = DiagnosticsHealthRoutes.BuildTemperatureResponse(rows, tierWidthMinutes: 5);

        Assert.Equal(2, response.EpisodeTotal);
        Assert.Equal(2, response.Episodes.Count);
        Assert.Equal(T0Ms + 3 * BucketMs, new DateTimeOffset(response.Episodes[1].StartUtc).ToUnixTimeMilliseconds());
    }

    [Fact]
    public void BuildTemperatureResponse_TwoComponentsStartingTogetherKeepBothEpisodesInAStableOrder()
    {
        var rows = new List<TemperatureBucketRow>();
        foreach (var (id, kind) in new[] { ("cpu", "cpu"), ("gpu:0", "gpu") })
        {
            rows.Add(new TemperatureBucketRow(id, kind, id, T0Ms, 95, 99, 10));
            rows.Add(new TemperatureBucketRow(id, kind, id, T0Ms + BucketMs, 95, 99, 10));
        }

        var first = DiagnosticsHealthRoutes.BuildTemperatureResponse(rows, tierWidthMinutes: 5);
        var second = DiagnosticsHealthRoutes.BuildTemperatureResponse(rows, tierWidthMinutes: 5);

        Assert.Equal(2, first.Episodes.Count);
        Assert.Equal(first.Episodes[0].StartUtc, first.Episodes[1].StartUtc);
        Assert.Equal(new[] { "cpu", "gpu:0" }, first.Episodes.Select(e => e.ComponentId).OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(first.Episodes, second.Episodes);
    }

    [Fact]
    public void BuildTemperatureResponse_AnEpisodeCrossingATierWidthBoundaryKeepsItsNativeBucketBounds()
    {
        // Tier width 60 min = 12 native buckets; the episode spans buckets 10..13, across the boundary at 12.
        var rows = SeriesOf(24);
        for (var i = 10; i <= 13; i++)
        {
            rows[i] = rows[i] with { AvgC = 95, MaxC = 99 };
        }

        var response = DiagnosticsHealthRoutes.BuildTemperatureResponse(rows, tierWidthMinutes: 60);

        var episode = Assert.Single(response.Episodes);
        Assert.Equal(T0Ms + 10 * BucketMs, new DateTimeOffset(episode.StartUtc).ToUnixTimeMilliseconds());
        Assert.Equal(T0Ms + 14 * BucketMs, new DateTimeOffset(episode.EndUtc).ToUnixTimeMilliseconds());
        Assert.Equal(2, Assert.Single(response.Series).Points.Count);
    }
}
