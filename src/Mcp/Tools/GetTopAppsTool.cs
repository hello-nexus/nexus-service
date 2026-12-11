using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Monitoring.History;
using Nexus.Service.Serialization;

namespace Nexus.Service.Mcp.Tools;

/// <summary>Read-only history tool: apps ranked by usage for one metric over a
/// window.</summary>
public sealed class GetTopAppsTool : IMcpTool
{
    internal const int DefaultLimit = 10;
    internal const int MaxAllowedLimit = 100;
    // The peak-time lookup reads each app's raw samples, so only the leaders get it.
    internal const int PeakLookupApps = 10;

    private readonly IAppUsageHistoryStore _apps;

    public GetTopAppsTool(IAppUsageHistoryStore apps) => _apps = apps;

    public string Name => "get_top_apps";
    public string Title => "Top Apps";

    public string Description =>
        $"Returns the top apps ranked by average usage for one metric ({AppMetricIds.ValidMetricsText}) " +
        "over a window (minutes, or absolute from/to); each app carries max and maxAt (the exact second it happened). An app name is the exact value for an open option's with.app. System-wide disk and network totals are available through " +
        "query_sensor_history (disk.read, disk.write, net.in, net.out) instead of this tool.";

    public McpCapability Capability => McpCapability.History;
    public bool ReadOnly => true;

    public string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{" +
        "\"metric\":{\"type\":\"string\",\"description\":\"" + AppMetricIds.ValidMetricsText + ".\"}," +
        McpTimeWindow.SchemaProperties + "," +
        "\"limit\":{\"type\":\"integer\",\"minimum\":1,\"description\":\"Maximum apps to return, ranked by average usage.\"}" +
        "},\"required\":[\"metric\"],\"additionalProperties\":false}";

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

        var nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (McpTimeWindow.Resolve(args, nowSec, out var window) is { } windowError)
        {
            return Task.FromResult(McpToolExecutionResult.Error(windowError));
        }
        var fromSec = window.FromSec;
        var toSec = window.ToSec;

        var limit = McpArgs.IntArg(args, "limit") is { } requested && requested > 0
            ? Math.Min(requested, MaxAllowedLimit)
            : DefaultLimit;

        var top = _apps.QueryTopApps(metric, fromSec, toSec, limit);
        var result = new McpTopAppsResult
        {
            Metric = metric,
            Minutes = window.Minutes,
            From = fromSec * 1000,
            To = toSec * 1000,
            FromLocal = McpTimeWindow.Local(fromSec),
            ToLocal = McpTimeWindow.Local(toSec),
            Apps = top.Select(a => new McpTopApp { Name = a.Name, Avg = Math.Round(a.Avg, 1), Max = Math.Round(a.Max, 1) }).ToList(),
        };
        // When each of the leading apps hit its max: one batched pass over their raw samples.
        var leaders = result.Apps.Take(PeakLookupApps).Select(a => a.Name).ToList();
        if (leaders.Count > 0)
        {
            var series = _apps.QueryAppSeriesBatch(metric, leaders, fromSec, toSec);
            foreach (var app in result.Apps.Take(PeakLookupApps))
            {
                if (series.TryGetValue(app.Name, out var points) && points.Where(p => p.Value is not null).MaxBy(p => p.Value) is { } peak)
                {
                    app.MaxAt = peak.TsSec * 1000;
                    app.MaxAtLocal = McpTimeWindow.Local(peak.TsSec);
                }
            }
        }
        var json = JsonSerializer.Serialize(result, AppJsonContext.Default.McpTopAppsResult);
        return Task.FromResult(McpToolExecutionResult.Ok(json));
    }
}
