using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Activity;
using Nexus.Service.Cooling;
using Nexus.Service.Mcp.Tools;
using Nexus.Service.Monitoring.History;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;
using Nexus.Service.Sensors;
using Nexus.Service.Serialization;
using static Nexus.Service.Widgets.AppActions.AppActionHelpers;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>
/// Host actions for the metrics history the Monitoring page charts. <c>monitoring.history</c> is
/// <c>GET /monitoring/history</c> (<see cref="MonitoringHistoryRoutes.QueryHistory"/>, fan renames applied as the route
/// applies them) and <c>monitoring.topApps</c> is <c>GET /monitoring/history/apps</c>
/// (<see cref="MonitoringHistoryRoutes.QueryAppsHistory"/>), so an app reads the same {t, avg, max} points the page
/// does. Reads only; the window is capped to the retained history and the series, apps and points are capped well below
/// the routes' own limits, since an app polls these.
/// </summary>
public static class MonitoringHistoryActions
{
    internal const int MaxSeries = 8;
    internal const int DefaultHistoryPoints = 200;
    internal const int MaxHistoryPoints = 600;
    internal const int DefaultApps = 10;
    internal const int MaxApps = 50;
    internal const int DefaultAppPoints = 100;
    internal const int MaxAppPoints = 300;

    public static void RegisterAll(AppActionRegistry registry)
    {
        registry.Register("monitoring.history", (services, args, _) =>
        {
            if (TryWindow(args, out var fromSec, out var toSec) is { } windowError)
            {
                return Task.FromResult<JsonElement?>(Ack(false, windowError));
            }
            if (SeriesIds(args) is not { } ids)
            {
                return Task.FromResult<JsonElement?>(Ack(false, $"series must be one series id or an array of 1 to {MaxSeries} series ids"));
            }
            if (!TryCount(args, "maxPoints", DefaultHistoryPoints, 1, MaxHistoryPoints, out var maxPoints))
            {
                return Task.FromResult<JsonElement?>(Ack(false, $"maxPoints must be a whole number from 1 to {MaxHistoryPoints}"));
            }
            try
            {
                var step = MetricsDecimation.StepSecondsFor(Math.Max(0, toSec - fromSec), maxPoints);
                var response = MonitoringHistoryRoutes.QueryHistory(
                    fromSec, toSec, step, maxPoints, new HashSet<string>(ids, StringComparer.Ordinal),
                    services.GetRequiredService<IMetricsHistoryStore>(), services.GetRequiredService<MetricsSampleBuffer>(),
                    services.GetRequiredService<ISensorProvider>());
                if (Nexus.Service.Monitoring.FanNameOverlay.Build(services.GetRequiredService<IConfigStore>(), services.GetRequiredService<IFanControlProvider>()) is { } overlay)
                {
                    response = overlay.Apply(response);
                }
                return Task.FromResult<JsonElement?>(ToElement(response, AppJsonContext.Default.MetricsHistoryResponse));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The route answers an unreadable store the same way: unsupported, not an error.
                Nexus.Service.Platform.ServiceLog.Warn($"[monitoring-history] action query failed: {ex.Message}");
                return Task.FromResult<JsonElement?>(ToElement(new MetricsHistoryResponse { Supported = false }, AppJsonContext.Default.MetricsHistoryResponse));
            }
        }, AppActionTier.Phone);

        registry.Register("monitoring.topApps", (services, args, _) =>
        {
            if (TryWindow(args, out var fromSec, out var toSec) is { } windowError)
            {
                return Task.FromResult<JsonElement?>(Ack(false, windowError));
            }
            var series = Str(args, "series");
            if (string.IsNullOrEmpty(series) || !AppMetricIds.IsValid(series))
            {
                return Task.FromResult<JsonElement?>(Ack(false, $"series must be one of: {AppMetricIds.ValidMetricsText}"));
            }
            if (!TryCount(args, "maxApps", DefaultApps, 1, MaxApps, out var maxApps))
            {
                return Task.FromResult<JsonElement?>(Ack(false, $"maxApps must be a whole number from 1 to {MaxApps}"));
            }
            if (!TryCount(args, "maxPoints", DefaultAppPoints, 1, MaxAppPoints, out var maxPoints))
            {
                return Task.FromResult<JsonElement?>(Ack(false, $"maxPoints must be a whole number from 1 to {MaxAppPoints}"));
            }
            var process = Str(args, "process");
            if (process is { Length: > 260 })
            {
                return Task.FromResult<JsonElement?>(Ack(false, "process is too long"));
            }
            try
            {
                var (response, _) = MonitoringHistoryRoutes.QueryAppsHistory(
                    fromSec, toSec, series, process, maxApps, maxPoints,
                    services.GetRequiredService<IAppUsageHistoryStore>(), services.GetRequiredService<AppSampleBuffer>(),
                    services.GetRequiredService<ProcessMonitor>());
                return Task.FromResult<JsonElement?>(ToElement(response, AppJsonContext.Default.AppUsageHistoryResponse));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Nexus.Service.Platform.ServiceLog.Warn($"[monitoring-history-apps] action query failed: {ex.Message}");
                return Task.FromResult<JsonElement?>(ToElement(new AppUsageHistoryResponse { Supported = false }, AppJsonContext.Default.AppUsageHistoryResponse));
            }
        }, AppActionTier.Phone);
    }

    /// <summary>The window as seconds, or why it was refused. <c>from</c> and <c>to</c> are whole milliseconds since 1970 (the
    /// routes' unit); a window past the retained history starts at its edge, one that ends in the future ends now.</summary>
    private static string? TryWindow(Dictionary<string, JsonElement>? args, out long fromSec, out long toSec)
    {
        fromSec = toSec = 0;
        if (!TryWhole(args, "from", out var from) || !TryWhole(args, "to", out var to))
        {
            return "from and to must be whole numbers of milliseconds since 1970";
        }
        if (to < from)
        {
            return "to must not be before from";
        }
        var nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        toSec = Math.Min(to / 1000, nowSec);
        fromSec = Math.Max(from / 1000, nowSec - MetricsHistory.RetentionDays * 86_400L);
        if (toSec <= fromSec)
        {
            return "the window ends before the retained history starts";
        }
        return null;
    }

    private static List<string>? SeriesIds(Dictionary<string, JsonElement>? args)
    {
        if (args is null || !args.TryGetValue("series", out var el))
        {
            return null;
        }
        var ids = new List<string>();
        if (el.ValueKind == JsonValueKind.String)
        {
            ids.Add(el.GetString() ?? "");
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    return null;
                }
                ids.Add(item.GetString() ?? "");
            }
        }
        else
        {
            return null;
        }
        ids = ids.Select(i => i.Trim()).Distinct(StringComparer.Ordinal).ToList();
        return ids.Count is >= 1 and <= MaxSeries && ids.All(i => i.Length is > 0 and <= 200 && !i.Contains(',')) ? ids : null;
    }

    private static bool TryCount(Dictionary<string, JsonElement>? args, string key, int fallback, int min, int max, out int value)
    {
        value = fallback;
        if (args is null || !args.ContainsKey(key))
        {
            return true;
        }
        if (!TryWhole(args, key, out var whole) || whole < min || whole > max)
        {
            return false;
        }
        value = (int)whole;
        return true;
    }

    private static bool TryWhole(Dictionary<string, JsonElement>? args, string key, out long value)
    {
        value = 0;
        if (args is null || !args.TryGetValue(key, out var el) || el.ValueKind != JsonValueKind.Number
            || !el.TryGetDouble(out var d) || !double.IsFinite(d) || d < 0 || d > 9_007_199_254_740_991d || d != Math.Floor(d))
        {
            return false;
        }
        value = (long)d;
        return true;
    }

    public static IReadOnlyList<string> AllActions => new[] { "monitoring.history", "monitoring.topApps" };
}
