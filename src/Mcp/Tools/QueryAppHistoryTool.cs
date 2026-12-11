using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Monitoring.History;
using Nexus.Service.Serialization;

namespace Nexus.Service.Mcp.Tools;

/// <summary>Read-only history tool: one app's usage series for one metric over
/// a window.</summary>
public sealed class QueryAppHistoryTool : IMcpTool
{
    internal const int DefaultMaxPoints = 200;
    internal const int MaxAllowedPoints = 2000;

    private readonly IAppUsageHistoryStore _apps;

    public QueryAppHistoryTool(IAppUsageHistoryStore apps) => _apps = apps;

    public string Name => "query_app_history";
    public string Title => "App History";

    public string Description =>
        $"Returns a time series for one app's usage under one metric ({AppMetricIds.ValidMetricsText}) " +
        "over a window (minutes, or absolute from/to) as {t, avg, max} points, plus the window peak and when it happened. Call get_top_apps first to find the app's exact name.";

    public McpCapability Capability => McpCapability.History;
    public bool ReadOnly => true;

    public string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{" +
        "\"metric\":{\"type\":\"string\",\"description\":\"" + AppMetricIds.ValidMetricsText + ".\"}," +
        "\"app\":{\"type\":\"string\",\"description\":\"App name from get_top_apps.\"}," +
        McpTimeWindow.SchemaProperties + "," +
        "\"maxPoints\":{\"type\":\"integer\",\"minimum\":1,\"description\":\"Maximum points to return; thinned evenly when the window has more.\"}" +
        "},\"required\":[\"metric\",\"app\"],\"additionalProperties\":false}";

    public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        var metric = McpArgs.StringArg(args, "metric");
        if (string.IsNullOrEmpty(metric))
        {
            return Task.FromResult(McpToolExecutionResult.Error("'metric' is required."));
        }
        if (!AppMetricIds.IsValid(metric))
        {
            return Task.FromResult(McpToolExecutionResult.Error($"'metric' must be one of: {AppMetricIds.ValidMetricsText}."));
        }

        var app = McpArgs.StringArg(args, "app");
        if (string.IsNullOrEmpty(app))
        {
            return Task.FromResult(McpToolExecutionResult.Error("'app' is required."));
        }

        var nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (McpTimeWindow.Resolve(args, nowSec, out var window) is { } windowError)
        {
            return Task.FromResult(McpToolExecutionResult.Error(windowError));
        }
        var fromSec = window.FromSec;
        var toSec = window.ToSec;

        var maxPoints = McpArgs.IntArg(args, "maxPoints") is { } requested && requested > 0
            ? Math.Min(requested, MaxAllowedPoints)
            : DefaultMaxPoints;

        var raw = _apps.QueryAppSeries(metric, app, fromSec, toSec);
        var isGpuMetric = metric == "gpu" || metric.StartsWith("gpu:", StringComparison.Ordinal)
            || metric == "vram" || metric.StartsWith("vram:", StringComparison.Ordinal);

        double? vramAvgMb = null;
        if (isGpuMetric)
        {
            var vramValues = raw.Where(p => p.VramMb is not null).Select(p => p.VramMb!.Value).ToList();
            if (vramValues.Count > 0)
            {
                vramAvgMb = Math.Round(vramValues.Average(), 1);
            }
        }

        var stepSeconds = MetricsDecimation.StepSecondsFor(Math.Max(0, toSec - fromSec), maxPoints);
        var points = MetricsDecimation.Decimate(
            raw.Select(p => new MetricSamplePoint(p.TsSec, p.Value)), fromSec, toSec, stepSeconds);

        var result = new McpAppHistoryResult
        {
            Metric = metric,
            App = app,
            VramAvgMb = vramAvgMb,
            From = fromSec * 1000,
            To = toSec * 1000,
            FromLocal = McpTimeWindow.Local(fromSec),
            ToLocal = McpTimeWindow.Local(toSec),
            StepSeconds = stepSeconds,
            Points = points.Select(p => new McpAppHistoryPoint { T = p.T * 1000, Avg = Math.Round(p.Avg, 1), Max = Math.Round(p.Max, 1) }).ToList(),
        };
        // The true peak and its second, from the raw samples: a decimated slot only knows its own start.
        var top = raw.Where(p => p.Value is not null).MaxBy(p => p.Value);
        if (top is not null)
        {
            result.Peak = Math.Round(top.Value!.Value, 1);
            result.PeakAt = top.TsSec * 1000;
            result.PeakAtLocal = McpTimeWindow.Local(top.TsSec);
        }
        var json = JsonSerializer.Serialize(result, AppJsonContext.Default.McpAppHistoryResult);
        return Task.FromResult(McpToolExecutionResult.Ok(json));
    }
}
