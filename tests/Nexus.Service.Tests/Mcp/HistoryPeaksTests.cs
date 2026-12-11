using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp.History;
using Nexus.Service.Mcp.Tools;
using Nexus.Service.Monitoring.History;
using Xunit;

namespace Nexus.Service.Tests.Mcp;

/// <summary>History tools return {t, avg, max} per point plus the window peak, honor absolute from/to, and
/// say when each app peaked.</summary>
public sealed class HistoryPeaksTests
{
    private static readonly long Now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static InMemoryMetricsHistoryStore AppStoreWithSpike()
    {
        var store = new InMemoryMetricsHistoryStore();
        var ticks = Enumerable.Range(0, 60).Select(i =>
            new AppUsageTick(Now - 3600 + i * 60, new[]
            {
                new AppMetricSample("cpu", new[]
                {
                    new AppUsagePoint("unity.exe", i == 20 ? 74.4 : 10, null),
                    new AppUsagePoint("idle.exe", 2, null),
                }),
            })).ToArray();
        store.Append(ticks, null);
        return store;
    }

    private static JsonElement Args(object o) => JsonSerializer.SerializeToElement(o);

    [Fact]
    public async Task QueryAppHistory_reports_the_true_peak_and_when_even_when_the_window_averages_it_away()
    {
        var tool = new QueryAppHistoryTool(AppStoreWithSpike());

        var result = await tool.ExecuteAsync(Args(new { metric = "cpu", app = "unity.exe", minutes = 120, maxPoints = 3 }), CancellationToken.None);

        Assert.False(result.IsError);
        using var doc = JsonDocument.Parse(result.Text);
        var root = doc.RootElement;
        Assert.Equal(74.4, root.GetProperty("peak").GetDouble());
        Assert.Equal((Now - 3600 + 20 * 60) * 1000, root.GetProperty("peakAt").GetInt64());
        Assert.True(root.GetProperty("stepSeconds").GetInt32() >= 1800);
        var points = root.GetProperty("points").EnumerateArray().ToList();
        Assert.True(points.Count <= 4);
        Assert.Contains(points, p => p.GetProperty("max").GetDouble() == 74.4);
        Assert.All(points, p => Assert.True(p.GetProperty("avg").GetDouble() < 74.4));
    }

    [Fact]
    public async Task GetTopApps_states_when_each_leading_app_hit_its_max()
    {
        var tool = new GetTopAppsTool(AppStoreWithSpike());

        var result = await tool.ExecuteAsync(Args(new { metric = "cpu", minutes = 120 }), CancellationToken.None);

        using var doc = JsonDocument.Parse(result.Text);
        var unity = doc.RootElement.GetProperty("apps").EnumerateArray().First(a => a.GetProperty("name").GetString() == "unity.exe");
        Assert.Equal(74.4, unity.GetProperty("max").GetDouble());
        Assert.Equal((Now - 3600 + 20 * 60) * 1000, unity.GetProperty("maxAt").GetInt64());
    }

    [Fact]
    public async Task Absolute_from_and_to_select_the_window_in_iso_or_unix_seconds()
    {
        var tool = new GetTopAppsTool(AppStoreWithSpike());
        var before = Now - 3600 + 10 * 60;
        var after = Now - 3600 + 30 * 60;

        var iso = await tool.ExecuteAsync(Args(new
        {
            metric = "cpu",
            from = DateTimeOffset.FromUnixTimeSeconds(before).ToString("o"),
            to = after.ToString(),
        }), CancellationToken.None);
        var outside = await tool.ExecuteAsync(Args(new { metric = "cpu", from = before - 600, to = before }), CancellationToken.None);

        using var inWindow = JsonDocument.Parse(iso.Text);
        using var outWindow = JsonDocument.Parse(outside.Text);
        Assert.Equal(74.4, inWindow.RootElement.GetProperty("apps")[0].GetProperty("max").GetDouble());
        Assert.Equal(before * 1000, inWindow.RootElement.GetProperty("from").GetInt64());
        Assert.Equal(after * 1000, inWindow.RootElement.GetProperty("to").GetInt64());
        Assert.Equal(10, outWindow.RootElement.GetProperty("apps").EnumerateArray().First(a => a.GetProperty("name").GetString() == "unity.exe").GetProperty("max").GetDouble());
    }

    [Theory]
    [InlineData("{\"metric\":\"cpu\"}")]
    [InlineData("{\"metric\":\"cpu\",\"from\":\"not a time\"}")]
    [InlineData("{\"metric\":\"cpu\",\"from\":\"2999-01-01T00:00:00Z\"}")]
    [InlineData("{\"metric\":\"cpu\",\"from\":1000,\"to\":500}")]
    [InlineData("{\"metric\":\"cpu\",\"to\":\"2020-01-01T00:00:00Z\"}")]
    public async Task Bad_windows_are_errors(string json)
    {
        var tool = new GetTopAppsTool(new InMemoryMetricsHistoryStore());

        var result = await tool.ExecuteAsync(JsonDocument.Parse(json).RootElement, CancellationToken.None);

        Assert.True(result.IsError);
    }

    [Fact]
    public async Task A_window_older_than_retention_is_capped_and_a_future_end_is_clamped_to_now()
    {
        var tool = new GetTopAppsTool(new InMemoryMetricsHistoryStore());

        var result = await tool.ExecuteAsync(Args(new { metric = "cpu", from = 1_577_836_801L, to = Now + 100_000 }), CancellationToken.None);

        Assert.False(result.IsError);
        using var doc = JsonDocument.Parse(result.Text);
        var span = (doc.RootElement.GetProperty("to").GetInt64() - doc.RootElement.GetProperty("from").GetInt64()) / 1000;
        Assert.Equal(MetricsHistory.RetentionDays * 86400L, span);
    }

    [Fact]
    public async Task QuerySensorHistory_carries_the_slot_max_and_the_window_peak()
    {
        var store = new InMemoryMetricsHistoryStore();
        store.Append(Enumerable.Range(0, 60).Select(i => new MetricSample(
            Now - 600 + i * 10, i == 30 ? 95 : 20, null, null, null, null, Array.Empty<GpuReading>(), Array.Empty<FanReading>())).ToArray(), null);
        var tool = new QuerySensorHistoryTool(new MonitoringSensorHistoryReader(store), new McpTestHarness.StubSensorProvider());

        var result = await tool.ExecuteAsync(Args(new { sensorId = "cpu.load", minutes = 20, maxPoints = 2 }), CancellationToken.None);

        Assert.False(result.IsError);
        using var doc = JsonDocument.Parse(result.Text);
        Assert.Equal(95, doc.RootElement.GetProperty("peak").GetDouble());
        Assert.True(doc.RootElement.GetProperty("stepSeconds").GetInt32() > 1);
        var points = doc.RootElement.GetProperty("points").EnumerateArray().ToList();
        var peaked = points.First(p => p.GetProperty("max").GetDouble() == 95);
        Assert.True(peaked.GetProperty("avg").GetDouble() < 95);
        Assert.Equal(peaked.GetProperty("t").GetInt64(), doc.RootElement.GetProperty("peakAt").GetInt64());
    }

    [Fact]
    public async Task GetHistorySummary_names_when_the_max_happened()
    {
        var store = new InMemoryMetricsHistoryStore();
        store.Append(Enumerable.Range(0, 60).Select(i => new MetricSample(
            Now - 600 + i * 10, i == 30 ? 95 : 20, null, null, null, null, Array.Empty<GpuReading>(), Array.Empty<FanReading>())).ToArray(), null);
        var tool = new GetHistorySummaryTool(new MonitoringSensorHistoryReader(store));

        var result = await tool.ExecuteAsync(Args(new { from = Now - 1200, to = Now }), CancellationToken.None);

        using var doc = JsonDocument.Parse(result.Text);
        var cpu = doc.RootElement.GetProperty("sensors").EnumerateArray().First(s => s.GetProperty("sensorId").GetString() == "cpu.load");
        Assert.Equal(95, cpu.GetProperty("max").GetDouble());
        Assert.InRange(cpu.GetProperty("maxAtUtc").GetInt64(), (Now - 600 + 30 * 10 - 300) * 1000, (Now - 600 + 30 * 10) * 1000);
    }

    [Theory]
    [InlineData("{\"metric\":\"cpu\",\"from\":1000}")]
    [InlineData("{\"metric\":\"cpu\",\"from\":\"1000\"}")]
    [InlineData("{\"metric\":\"cpu\",\"from\":\"1000\",\"to\":\"2000\"}")]
    public async Task A_number_too_small_to_be_a_recent_unix_time_is_an_error_not_all_history(string json)
    {
        var tool = new GetTopAppsTool(AppStoreWithSpike());

        var result = await tool.ExecuteAsync(JsonDocument.Parse(json).RootElement, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("unix seconds", result.Text);
    }

    [Fact]
    public async Task An_iso_time_without_an_offset_is_the_pcs_local_time_and_results_carry_local_iso_with_offset()
    {
        var tool = new GetTopAppsTool(AppStoreWithSpike());
        var local = DateTime.SpecifyKind(DateTimeOffset.FromUnixTimeSeconds(Now - 1800).LocalDateTime, DateTimeKind.Unspecified);

        var result = await tool.ExecuteAsync(Args(new { metric = "cpu", from = local.ToString("yyyy-MM-ddTHH:mm:ss") }), CancellationToken.None);

        using var doc = JsonDocument.Parse(result.Text);
        Assert.InRange(doc.RootElement.GetProperty("from").GetInt64(), (Now - 1801) * 1000, (Now - 1799) * 1000);
        var offset = DateTimeOffset.Now.ToString("zzz");
        Assert.EndsWith(offset, doc.RootElement.GetProperty("fromLocal").GetString());
        var unity = doc.RootElement.GetProperty("apps").EnumerateArray().First(a => a.GetProperty("name").GetString() == "unity.exe");
        Assert.EndsWith(offset, unity.GetProperty("maxAtLocal").GetString());
    }
}
