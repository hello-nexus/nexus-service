using System;
using System.Globalization;
using System.Text.Json;
using Nexus.Service.Monitoring.History;

namespace Nexus.Service.Mcp.Tools;

/// <summary>The time window a history tool reads: relative ('minutes' back from now, or from 'to') or
/// absolute ('from' and optional 'to', each an ISO time or unix seconds or milliseconds). Capped to the
/// retained history and never past now.</summary>
internal readonly record struct McpWindow(long FromSec, long ToSec)
{
    public int Minutes => (int)Math.Max(1, (ToSec - FromSec + 59) / 60);
}

internal static class McpTimeWindow
{
    /// <summary>The schema fragment every windowed tool shares.</summary>
    public const string SchemaProperties =
        "\"minutes\":{\"type\":\"integer\",\"minimum\":1,\"description\":\"Window length back from now, or back from 'to'.\"}," +
        "\"from\":{\"type\":\"string\",\"description\":\"Window start (ISO time or unix seconds). Use instead of minutes.\"}," +
        "\"to\":{\"type\":\"string\",\"description\":\"Window end (ISO time or unix seconds); default now.\"}";

    private static long MaxSpanSec => MetricsHistory.RetentionDays * 24L * 3600;

    /// <summary>Null on success, else the error text.</summary>
    public static string? Resolve(JsonElement? args, long nowSec, out McpWindow window)
    {
        window = default;
        var hasFrom = args is { } a && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("from", out var f) && f.ValueKind != JsonValueKind.Null;
        var hasTo = args is { } b && b.ValueKind == JsonValueKind.Object && b.TryGetProperty("to", out var t) && t.ValueKind != JsonValueKind.Null;
        var toSec = nowSec;
        if (hasTo)
        {
            if (!TryTime(args, "to", out toSec))
            {
                return "'to' must be an ISO time or unix seconds.";
            }
            toSec = Math.Min(toSec, nowSec);
        }
        long fromSec;
        if (hasFrom)
        {
            if (!TryTime(args, "from", out fromSec))
            {
                return "'from' must be an ISO time or unix seconds.";
            }
        }
        else
        {
            if (McpArgs.IntArg(args, "minutes") is not { } minutes || minutes < 1)
            {
                return "'minutes' (or 'from') is required; minutes must be a positive integer.";
            }
            fromSec = toSec - Math.Min(minutes, MaxSpanSec / 60) * 60L;
        }
        fromSec = Math.Max(fromSec, nowSec - MaxSpanSec);
        if (toSec <= fromSec)
        {
            return "The window is empty: 'to' must be after 'from', and both must fall inside the retained history.";
        }
        window = new McpWindow(fromSec, toSec);
        return null;
    }

    /// <summary>A unix time in seconds from a number or a string; a magnitude past the seconds range reads as milliseconds.</summary>
    private static bool TryTime(JsonElement? args, string name, out long sec)
    {
        sec = 0;
        if (McpArgs.NumberArg(args, name) is { } n)
        {
            if (!double.IsFinite(n) || n < 0)
            {
                return false;
            }
            sec = FromUnix((long)n);
            return true;
        }
        var text = McpArgs.StringArg(args, name)?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }
        if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var unix))
        {
            sec = FromUnix(unix);
            return true;
        }
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var when))
        {
            sec = when.ToUnixTimeSeconds();
            return true;
        }
        return false;
    }

    private static long FromUnix(long value) => value >= 100_000_000_000L ? value / 1000 : value;
}
