using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp.History;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Monitoring.History;
using Nexus.Service.Serialization;

namespace Nexus.Service.Mcp.Tools;

/// <summary>Read-only history tool: min/max/avg/latest for every sensor with
/// data in a window - doubles as the sensor id index query_sensor_history's
/// errors point to.</summary>
public sealed class GetHistorySummaryTool : IMcpTool
{

    private readonly MonitoringSensorHistoryReader _reader;

    public GetHistorySummaryTool(MonitoringSensorHistoryReader reader) => _reader = reader;

    public string Name => "get_history_summary";
    public string Title => "History Summary";

    public string Description =>
        "Returns min/max/average/latest for every sensor with data (CPU/GPU temperature, load, " +
        "network, disk, fan RPMs/duty) over a window (minutes, or absolute from/to). The max is the true peak (maxAtUtc is the start of the slot that held it, coarse on wide windows), but the " +
        "min is approximate - the lowest averaged sample - so a brief dip can read higher than it " +
        "truly was. Call this first to see what sensor ids are available and how they have been " +
        "trending, before drilling into one with query_sensor_history.";

    public McpCapability Capability => McpCapability.History;
    public bool ReadOnly => true;

    public string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{" +
        McpTimeWindow.SchemaProperties +
        "},\"additionalProperties\":false}";

    public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        if (McpTimeWindow.Resolve(args, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), out var window) is { } windowError)
        {
            return Task.FromResult(McpToolExecutionResult.Error(windowError));
        }
        var fromUtcMs = window.FromSec * 1000;
        var nowUtcMs = window.ToSec * 1000;

        var rows = _reader.Summarize(fromUtcMs, nowUtcMs);
        var result = new McpHistorySummaryResult
        {
            Minutes = window.Minutes,
            From = fromUtcMs,
            To = nowUtcMs,
            FromLocal = McpTimeWindow.LocalMs(fromUtcMs),
            ToLocal = McpTimeWindow.LocalMs(nowUtcMs),
            Sensors = rows.Select(r => new McpSensorSummary
            {
                SensorId = r.SensorId,
                Name = r.Name,
                Unit = r.Unit,
                Min = r.Min,
                Max = r.Max,
                Avg = r.Avg,
                Latest = r.Latest,
                LatestAtUtc = r.LatestAtUtcMs,
                Samples = r.Samples,
                MaxAtUtc = r.MaxAtUtcMs,
                MaxAtLocal = r.MaxAtUtcMs > 0 ? McpTimeWindow.LocalMs(r.MaxAtUtcMs) : "",
            }).ToList(),
        };
        var json = JsonSerializer.Serialize(result, AppJsonContext.Default.McpHistorySummaryResult);
        return Task.FromResult(McpToolExecutionResult.Ok(json));
    }
}
