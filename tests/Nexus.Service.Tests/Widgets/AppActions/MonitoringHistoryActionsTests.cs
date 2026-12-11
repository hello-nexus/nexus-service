using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Activity;
using Nexus.Service.Cooling;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Monitoring.History;
using Nexus.Service.Persistence;
using Nexus.Service.Sensors;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppActions.AppActionTestSupport;

namespace Nexus.Service.Tests.Widgets.AppActions;

/// <summary>monitoring.history and monitoring.topApps run the same reads as GET /monitoring/history and
/// /monitoring/history/apps, with the window and the sizes capped for an app.</summary>
public sealed class MonitoringHistoryActionsTests
{
    private sealed class NoFans : IFanControlProvider
    {
        public IReadOnlyList<FanChannel> GetFanChannels() => Array.Empty<FanChannel>();
        public IReadOnlyList<TemperatureSource> GetTemperatureSources() => Array.Empty<TemperatureSource>();
        public float? ReadTemperature(string sensorId) => null;
        public int SetFanSpeed(string channelId, int dutyPercent) => dutyPercent;
        public void DriveFanSpeed(string channelId, int dutyPercent) { }
        public void ReleaseFan(string channelId) { }
        public void ReleaseAll() { }
        public bool ReleaseRestoresHardwareControl(string channelId) => true;
        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, System.Threading.CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<FanCalibration>>(new List<FanCalibration>());
    }

    private static readonly long Now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private readonly InMemoryMetricsHistoryStore _store = new();
    private readonly AppActionRegistry _registry = new();
    private readonly IServiceProvider _services;

    public MonitoringHistoryActionsTests()
    {
        MonitoringHistoryActions.RegisterAll(_registry);
        _store.Append(Enumerable.Range(0, 120).Select(i => new MetricSample(
            Now - 1200 + i * 10, i == 60 ? 97 : 20, null, null, null, null, Array.Empty<GpuReading>(), Array.Empty<FanReading>())).ToArray(), null);
        _store.Append(new[]
        {
            new AppUsageTick(Now - 600, new[] { new AppMetricSample("cpu", new[] { new AppUsagePoint("unity.exe", 74.4, null), new AppUsagePoint("idle.exe", 2, null) }) }),
            new AppUsageTick(Now - 300, new[] { new AppMetricSample("cpu", new[] { new AppUsagePoint("unity.exe", 10, null), new AppUsagePoint("idle.exe", 2, null) }) }),
        }, null);
        _services = new ServiceCollection()
            .AddSingleton<IMetricsHistoryStore>(_store)
            .AddSingleton<IAppUsageHistoryStore>(_store)
            .AddSingleton(new MetricsSampleBuffer())
            .AddSingleton(new AppSampleBuffer())
            .AddSingleton<ISensorProvider>(new Nexus.Service.Tests.Mcp.McpTestHarness.StubSensorProvider())
            .AddSingleton<IConfigStore>(new InMemoryConfigStore())
            .AddSingleton<IFanControlProvider>(new NoFans())
            .AddSingleton(new ProcessMonitor(new MultiplexHub()))
            .BuildServiceProvider();
    }

    private static string Window(long fromSec, long toSec) => $"\"from\":{fromSec * 1000},\"to\":{toSec * 1000}";

    private static string? Message(JsonElement? r) =>
        r!.Value.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;

    [Fact]
    public async Task History_returns_the_page_wire_with_avg_and_max_points_for_the_asked_series()
    {
        var result = await Call(_registry, _services, "monitoring.history", $"{{\"series\":\"cpu\",{Window(Now - 1200, Now)},\"maxPoints\":10}}");

        Assert.True(result!.Value.GetProperty("supported").GetBoolean());
        var series = result.Value.GetProperty("series").EnumerateArray().First(s => s.GetProperty("id").GetString() == "cpu");
        var points = series.GetProperty("points").EnumerateArray().ToList();
        Assert.InRange(points.Count, 1, 11);
        Assert.Contains(points, p => p.GetProperty("max").GetDouble() == 97);
        Assert.All(points, p => Assert.True(p.GetProperty("avg").GetDouble() <= p.GetProperty("max").GetDouble()));
    }

    [Fact]
    public async Task History_accepts_a_list_of_series_and_refuses_none_or_too_many()
    {
        var two = await Call(_registry, _services, "monitoring.history", $"{{\"series\":[\"cpu\",\"memory\"],{Window(Now - 600, Now)}}}");
        var none = await Call(_registry, _services, "monitoring.history", $"{{{Window(Now - 600, Now)}}}");
        var tooMany = await Call(_registry, _services, "monitoring.history",
            $"{{\"series\":[{string.Join(',', Enumerable.Range(0, MonitoringHistoryActions.MaxSeries + 1).Select(i => $"\"s{i}\""))}],{Window(Now - 600, Now)}}}");

        Assert.True(two!.Value.GetProperty("supported").GetBoolean());
        Assert.False(none!.Value.GetProperty("ok").GetBoolean());
        Assert.False(tooMany!.Value.GetProperty("ok").GetBoolean());
    }

    [Theory]
    [InlineData("{\"series\":\"cpu\",\"from\":5,\"to\":1}", "to must not be before from")]
    [InlineData("{\"series\":\"cpu\",\"from\":\"5\",\"to\":10}", "from and to must be whole numbers of milliseconds since 1970")]
    [InlineData("{\"series\":\"cpu\",\"from\":1000,\"to\":2000}", "the window ends before the retained history starts")]
    [InlineData("{\"series\":\"cpu\",\"from\":1,\"to\":9999999999999,\"maxPoints\":601}", "maxPoints must be a whole number from 1 to 600")]
    public async Task History_refuses_a_bad_window_or_size_with_the_reason(string args, string message)
    {
        var result = await Call(_registry, _services, "monitoring.history", args);

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal(message, Message(result));
    }

    [Fact]
    public async Task A_window_older_than_the_retention_is_cut_to_the_retained_history_and_a_future_end_to_now()
    {
        var result = await Call(_registry, _services, "monitoring.history", "{\"series\":\"cpu\",\"from\":1,\"to\":99999999999999,\"maxPoints\":5}");

        Assert.True(result!.Value.GetProperty("supported").GetBoolean());
        // Decimated for exactly the retained span, not for the year-2000 start or the far-future end that were asked.
        var retained = MetricsHistory.RetentionDays * 86_400L;
        Assert.Equal(MetricsDecimation.StepSecondsFor(retained, 5), result.Value.GetProperty("stepSeconds").GetInt32());
    }

    [Fact]
    public async Task TopApps_ranks_apps_with_their_max_and_one_app_by_process()
    {
        var top = await Call(_registry, _services, "monitoring.topApps", $"{{\"series\":\"cpu\",{Window(Now - 1200, Now)}}}");
        var one = await Call(_registry, _services, "monitoring.topApps", $"{{\"series\":\"cpu\",\"process\":\"idle.exe\",{Window(Now - 1200, Now)}}}");

        var apps = top!.Value.GetProperty("apps").EnumerateArray().ToList();
        Assert.Equal("unity.exe", apps[0].GetProperty("name").GetString());
        Assert.Equal(74.4, apps[0].GetProperty("max").GetDouble());
        Assert.Equal("idle.exe", Assert.Single(one!.Value.GetProperty("apps").EnumerateArray()).GetProperty("name").GetString());
    }

    [Theory]
    [InlineData("{\"series\":\"bogus\",\"from\":1,\"to\":2}", "series must be one of")]
    [InlineData("{\"from\":1,\"to\":2}", "series must be one of")]
    [InlineData("{\"series\":\"cpu\",\"from\":1,\"to\":2,\"maxApps\":51}", "maxApps must be a whole number from 1 to 50")]
    [InlineData("{\"series\":\"cpu\",\"from\":1,\"to\":2,\"maxPoints\":0}", "maxPoints must be a whole number from 1 to 300")]
    public async Task TopApps_refuses_a_bad_series_or_size(string args, string messageStart)
    {
        var result = await Call(_registry, _services, "monitoring.topApps", args.Replace("\"to\":2", $"\"to\":{Now * 1000}"));

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.StartsWith(messageStart, Message(result));
    }

    [Fact]
    public void Both_actions_are_phone_reachable_reads_like_the_routes_they_wrap()
    {
        Assert.Equal(AppActionTier.Phone, _registry.TierOf("monitoring.history"));
        Assert.Equal(AppActionTier.Phone, _registry.TierOf("monitoring.topApps"));
        Assert.False(_registry.RequiresConfirmation("monitoring.history"));
        Assert.False(_registry.RequiresConfirmation("monitoring.topApps"));
    }
}
