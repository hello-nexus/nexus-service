using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp.History;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Monitoring.History;
using Nexus.Service.Sensors;
using Nexus.Service.Serialization;

namespace Nexus.Service.Mcp.Tools;

/// <summary>Read-only history tool: one sensor's series over a time window, tiered
/// by window length and read from the always-on monitoring store.</summary>
public sealed class QuerySensorHistoryTool : IMcpTool
{
    internal const int DefaultMaxPoints = 200;
    internal const int MaxAllowedPoints = 2000;
    private static int RetentionDays => MetricsHistory.RetentionDays;

    private readonly MonitoringSensorHistoryReader _reader;
    private readonly ISensorProvider _sensors;

    public QuerySensorHistoryTool(MonitoringSensorHistoryReader reader, ISensorProvider sensors)
    {
        _reader = reader;
        _sensors = sensors;
    }

    public string Name => "query_sensor_history";
    public string Title => "Sensor History";

    public string Description =>
        "Returns a time series of {t, avg, max} points for one sensor over a window (minutes back from now, or absolute from/to), up to " +
        $"{RetentionDays} days back. Accepts a get_history_summary/get_sensors " +
        "historyId directly, or - for cpu/gpu load and temperature and RAM temperature - the raw id " +
        "get_sensors returns in its 'id' field; call get_history_summary first if unsure which ids " +
        "have history. The result states peak and peakAt (the start of the slot that held it, so only as exact as stepSeconds, the width of a point; each max is a true peak), with local-time ISO fields. Use this to see how a specific sensor has trended, for example whether a " +
        "temperature has been rising.";

    public McpCapability Capability => McpCapability.History;
    public bool ReadOnly => true;

    public string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{" +
        "\"sensorId\":{\"type\":\"string\",\"description\":\"Sensor id from get_history_summary, or the raw id get_sensors returns for a sensor with tracked history.\"}," +
        McpTimeWindow.SchemaProperties + "," +
        "\"maxPoints\":{\"type\":\"integer\",\"minimum\":1,\"description\":\"Maximum points to return; thinned evenly when the window has more.\"}" +
        "},\"required\":[\"sensorId\"],\"additionalProperties\":false}";

    public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        var sensorId = McpArgs.StringArg(args, "sensorId");
        if (string.IsNullOrEmpty(sensorId))
        {
            return Task.FromResult(McpToolExecutionResult.Error("'sensorId' is required."));
        }

        var nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (McpTimeWindow.Resolve(args, nowSec, out var window) is { } windowError)
        {
            return Task.FromResult(McpToolExecutionResult.Error(windowError));
        }

        var maxPoints = McpArgs.IntArg(args, "maxPoints") is { } requested && requested > 0
            ? Math.Min(requested, MaxAllowedPoints)
            : DefaultMaxPoints;

        var fromUtcMs = window.FromSec * 1000;
        var nowUtcMs = window.ToSec * 1000;

        var series = _reader.QuerySensorHistory(sensorId, fromUtcMs, nowUtcMs, maxPoints);
        if (series is null && ResolveRawSensorId(sensorId) is { } resolvedId)
        {
            series = _reader.QuerySensorHistory(resolvedId, fromUtcMs, nowUtcMs, maxPoints);
        }
        if (series is null)
        {
            var known = _reader.KnownSensorIds();
            var list = known.Count == 0 ? "(none recorded yet)" : string.Join(", ", known);
            return Task.FromResult(McpToolExecutionResult.Error($"Unknown sensorId '{sensorId}'. Recorded sensors: {list}."));
        }

        var result = new McpQuerySensorHistoryResult
        {
            SensorId = series.SensorId,
            Name = series.Name,
            Unit = series.Unit,
            Tier = TierName(series.Tier),
            From = fromUtcMs,
            To = nowUtcMs,
            FromLocal = McpTimeWindow.LocalMs(fromUtcMs),
            ToLocal = McpTimeWindow.LocalMs(nowUtcMs),
            StepSeconds = series.StepSeconds,
            Points = series.Points.Select(p => new McpHistoryPoint { T = p.TUtcMs, Avg = Math.Round(p.Value, 2), Max = Math.Round(p.Max, 2) }).ToList(),
        };
        if (series.Points.Count > 0)
        {
            var peak = series.Points.MaxBy(p => p.Max);
            result.Peak = Math.Round(peak.Max, 2);
            result.PeakAt = peak.TUtcMs;
            result.PeakAtLocal = McpTimeWindow.LocalMs(peak.TUtcMs);
        }
        var json = JsonSerializer.Serialize(result, AppJsonContext.Default.McpQuerySensorHistoryResult);
        return Task.FromResult(McpToolExecutionResult.Ok(json));
    }

    internal static string TierName(AiHistoryTier tier) => tier switch
    {
        AiHistoryTier.Raw => "raw",
        AiHistoryTier.OneMinute => "1m",
        _ => "5m",
    };

    // Only reached when sensorId did not already match the history vocabulary;
    // resolves a get_sensors raw id via HistoryIdMapping, which only ever maps
    // cpu/gpu load and temperature and RAM temperature - see its doc comment
    // for why fan and storage raw ids have no entry to resolve here.
    private string? ResolveRawSensorId(string rawId)
    {
        if (HistoryIdMapping.CpuTempSensorId(_sensors.GetCpuSensors()) == rawId)
        {
            return "cpu.temp";
        }
        foreach (var gpu in _sensors.GetGpus())
        {
            if (HistoryIdMapping.GpuSensorIds(gpu).TryGetValue(rawId, out var gpuHistoryId))
            {
                return gpuHistoryId;
            }
        }
        if (HistoryIdMapping.RamSensorIds(_sensors.GetMemorySensors()).TryGetValue(rawId, out var ramHistoryId))
        {
            return ramHistoryId;
        }
        return null;
    }
}
