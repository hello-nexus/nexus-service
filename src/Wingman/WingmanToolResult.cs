using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Nexus.Service.Mcp;

namespace Nexus.Service.Wingman;

/// <summary>Shrinks a read-only tool result before a model reads it. Tool JSON is written for programs:
/// it repeats empty strings, false flags and zeroed statistics per sensor, and a day of history is
/// hundreds of points. Nothing is dropped that the model could act on; the system prompt tells it that
/// empty and false fields are omitted. Write-tool results and errors pass through untouched.</summary>
public static class WingmanToolResult
{
    public const int MaxSeriesPoints = 24;

    private static readonly string[] SensorStatKeys = { "min", "max", "average", "usage", "theoreticalMaximum" };

    public static string Compact(IMcpTool tool, McpToolExecutionResult result) =>
        tool.ReadOnly && !result.IsError ? Compact(result.Text) : result.Text;

    public static string Compact(string text)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return text;
        }
        using (doc)
        {
            using var ms = new MemoryStream();
            // The reader is a model, not a browser: keep non-ASCII text such as the degree sign as is.
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                Write(w, doc.RootElement);
            }
            var compact = Encoding.UTF8.GetString(ms.ToArray());
            return compact.Length < text.Length ? compact : text;
        }
    }

    private static void Write(Utf8JsonWriter w, JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                WriteObject(w, e);
                break;
            case JsonValueKind.Array:
                WriteArray(w, e);
                break;
            default:
                e.WriteTo(w);
                break;
        }
    }

    private static void WriteObject(Utf8JsonWriter w, JsonElement obj, int? bucketMinutes = null)
    {
        // A result that states its own point width (stepSeconds) keeps stating the width after the merge.
        var merged = 1;
        JsonElement ownPoints = default;
        if (obj.TryGetProperty("points", out ownPoints) && ownPoints.ValueKind == JsonValueKind.Array
            && ownPoints.GetArrayLength() > MaxSeriesPoints && IsSeries(ownPoints))
        {
            merged = BucketSize(ownPoints.GetArrayLength());
        }
        var sensorLike = obj.TryGetProperty("formatted", out var f) && f.ValueKind == JsonValueKind.String && f.GetString()!.Length > 0;
        w.WriteStartObject();
        foreach (var p in obj.EnumerateObject())
        {
            var v = p.Value;
            if (v.ValueKind == JsonValueKind.Null
                || v.ValueKind == JsonValueKind.False
                || (v.ValueKind == JsonValueKind.String && v.GetString()!.Length == 0))
            {
                continue;
            }
            if (sensorLike && (p.NameEquals("value") || (Array.IndexOf(SensorStatKeys, p.Name) >= 0 && v.ValueKind == JsonValueKind.Number && v.GetDouble() == 0)))
            {
                continue;
            }
            if (merged > 1 && p.NameEquals("stepSeconds") && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var step))
            {
                // A slot with no samples is omitted, so merged neighbors can span more than their count of steps:
                // when the series has gaps, state the widest gap between merged-point starts as an upper bound.
                var width = step * merged;
                var gapped = false;
                var times = ownPoints.EnumerateArray().Select(pt => pt.GetProperty("t").GetDouble()).ToList();
                for (var i = 0; i < times.Count - 1; i++)
                {
                    if ((long)(times[i + 1] - times[i]) != step * 1000)
                    {
                        gapped = true;
                        break;
                    }
                }
                if (gapped)
                {
                    for (var i = 0; i + merged < times.Count; i += merged)
                    {
                        width = Math.Max(width, (long)((times[i + merged] - times[i]) / 1000));
                    }
                }
                w.WriteNumber(p.Name, width);
                if (gapped)
                {
                    w.WriteBoolean("stepUpTo", true);
                }
                continue;
            }
            w.WritePropertyName(p.Name);
            if (p.NameEquals("series") && v.ValueKind == JsonValueKind.Array && obj.TryGetProperty("bucketMinutes", out var bm) && bm.TryGetInt32(out var bucket))
            {
                w.WriteStartArray();
                foreach (var series in v.EnumerateArray())
                {
                    if (series.ValueKind == JsonValueKind.Object)
                    {
                        WriteObject(w, series, bucket);
                    }
                    else
                    {
                        Write(w, series);
                    }
                }
                w.WriteEndArray();
            }
            else
            {
                Write(w, v);
            }
            if (p.NameEquals("points") && v.ValueKind == JsonValueKind.Array && IsSeries(v) && v.GetArrayLength() > MaxSeriesPoints
                && bucketMinutes is { } minutes && !obj.TryGetProperty("stepSeconds", out _))
            {
                // Each point of this series now spans several source buckets.
                w.WriteNumber("pointMinutes", minutes * BucketSize(v.GetArrayLength()));
            }
        }
        w.WriteEndObject();
    }

    private static int BucketSize(int count) => (int)Math.Ceiling(count / (double)MaxSeriesPoints);

    private static void WriteArray(Utf8JsonWriter w, JsonElement arr)
    {
        if (IsSeries(arr) && arr.GetArrayLength() > MaxSeriesPoints)
        {
            WriteDownsampled(w, arr);
            return;
        }
        w.WriteStartArray();
        foreach (var item in arr.EnumerateArray())
        {
            Write(w, item);
        }
        w.WriteEndArray();
    }

    private static bool HasNumber(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number;

    /// <summary>History points: objects with a numeric t and a max or value, and no field the merge would lose.</summary>
    private static bool IsSeries(JsonElement arr)
    {
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("t", out var t) || t.ValueKind != JsonValueKind.Number
                || !(HasNumber(item, "max") || HasNumber(item, "value")))
            {
                return false;
            }
            if (item.EnumerateObject().Any(p => p.Name is not ("t" or "avg" or "max" or "value" or "dominantApp")))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Merges neighboring points into at most <see cref="MaxSeriesPoints"/> buckets that keep the
    /// bucket's start time, the mean of the means (or values), the highest max (or value), when that peak happened
    /// (maxT, when it is not the bucket start) and the app active at that peak.</summary>
    private static double Peak(JsonElement point) =>
        HasNumber(point, "max") ? point.GetProperty("max").GetDouble() : point.GetProperty("value").GetDouble();

    private static void WriteDownsampled(Utf8JsonWriter w, JsonElement arr)
    {
        var items = arr.EnumerateArray().ToList();
        var size = BucketSize(items.Count);
        w.WriteStartArray();
        for (var i = 0; i < items.Count; i += size)
        {
            var bucket = items.Skip(i).Take(size).ToList();
            var peak = bucket.MaxBy(Peak);
            w.WriteStartObject();
            w.WritePropertyName("t");
            bucket[0].GetProperty("t").WriteTo(w);
            var avgs = bucket.Where(b => HasNumber(b, "avg") || HasNumber(b, "value"))
                .Select(b => HasNumber(b, "avg") ? b.GetProperty("avg").GetDouble() : b.GetProperty("value").GetDouble()).ToList();
            if (avgs.Count > 0)
            {
                w.WriteNumber("avg", Math.Round(avgs.Average(), 1));
            }
            w.WriteNumber("max", Peak(peak));
            if (peak.GetProperty("t").GetDouble() != bucket[0].GetProperty("t").GetDouble())
            {
                w.WritePropertyName("maxT");
                peak.GetProperty("t").WriteTo(w);
            }
            if (peak.TryGetProperty("dominantApp", out var app) && app.ValueKind == JsonValueKind.String && app.GetString()!.Length > 0)
            {
                w.WriteString("dominantApp", app.GetString());
            }
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }
}
