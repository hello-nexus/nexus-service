using System;
using System.Buffers;
using System.Text.Json;
using Nexus.Service.Assist.Envelope;

namespace Nexus.Service.Assist.Session;

public static class SupportTunnelTypes
{
    public const string Req = "req";
    public const string Res = "res";
    public const string Chunk = "chunk";
    public const string End = "end";
    public const string Cancel = "cancel";
    public const string Credit = "credit";
}

/// <summary>One parsed tunnel frame. Body and Data are raw bytes; the wire carries them as base64.</summary>
public sealed record SupportTunnelFrame(
    string Type,
    int Id,
    string? Method = null,
    string? Path = null,
    string? ContentType = null,
    string? Accept = null,
    string? Range = null,
    byte[]? Body = null,
    long BodyLen = 0,
    uint Seq = 0,
    int Credit = 0);

/// <summary>Stream framing for the Remote Assist HTTP tunnel inside the sealed rid_rest session.</summary>
public static class SupportTunnelWire
{
    public const int InitialCredit = 8;
    public const int InlineBodyMaxRawBytes = 128 * 1024;
    public const int ChunkMaxRawBytes = 184_320;
    public const long MaxRequestBodyBytes = 128L * 1024 * 1024;
    public const int MaxRedactedTextBytes = 32 * 1024 * 1024;

    public static bool IsTunnelType(string? t)
        => t is SupportTunnelTypes.Req or SupportTunnelTypes.Chunk or SupportTunnelTypes.End
            or SupportTunnelTypes.Cancel or SupportTunnelTypes.Credit;

    public static byte[] SerializeRes(int id, int status, string? contentType, string? contentDisposition, ReadOnlySpan<byte> inlineBody, bool end)
    {
        var buffer = new ArrayBufferWriter<byte>(256 + inlineBody.Length * 4 / 3);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("t", SupportTunnelTypes.Res);
            w.WriteNumber("id", id);
            w.WriteNumber("status", status);
            w.WriteStartObject("headers");
            if (!string.IsNullOrEmpty(contentType))
                w.WriteString("content-type", contentType);
            if (!string.IsNullOrEmpty(contentDisposition))
                w.WriteString("content-disposition", contentDisposition);
            w.WriteEndObject();
            if (inlineBody.Length > 0)
                w.WriteBase64String("body", inlineBody);
            if (end)
                w.WriteBoolean("end", true);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    public static byte[] SerializeChunk(int id, uint seq, ReadOnlySpan<byte> data)
    {
        var buffer = new ArrayBufferWriter<byte>(128 + data.Length * 4 / 3);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("t", SupportTunnelTypes.Chunk);
            w.WriteNumber("id", id);
            w.WriteNumber("seq", seq);
            w.WriteBase64String("data", data);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    public static byte[] SerializeEnd(int id) => SerializeIdOnly(SupportTunnelTypes.End, id);

    public static byte[] SerializeCancel(int id) => SerializeIdOnly(SupportTunnelTypes.Cancel, id);

    public static byte[] SerializeCredit(int id, int n)
    {
        var buffer = new ArrayBufferWriter<byte>(64);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("t", SupportTunnelTypes.Credit);
            w.WriteNumber("id", id);
            w.WriteNumber("n", n);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    public static byte[] SerializeJsonRes(int id, int status, string bodyJson)
        => SerializeRes(id, status, "application/json", null, System.Text.Encoding.UTF8.GetBytes(bodyJson), end: true);

    private static byte[] SerializeIdOnly(string type, int id)
    {
        var buffer = new ArrayBufferWriter<byte>(48);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("t", type);
            w.WriteNumber("id", id);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Parses a rep-to-service tunnel frame; returns false for non-tunnel or malformed input.</summary>
    public static bool TryParse(ReadOnlySpan<byte> plaintextUtf8, out SupportTunnelFrame? frame)
    {
        frame = null;
        if (!StrictJsonReader.ValidateStructure(plaintextUtf8, out _))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(plaintextUtf8.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("t", out var tEl)
                || tEl.ValueKind != JsonValueKind.String
                || tEl.GetString() is not { } type
                || !IsTunnelType(type)
                || !root.TryGetProperty("id", out var idEl)
                || !idEl.TryGetInt32(out var id))
            {
                return false;
            }

            switch (type)
            {
                case SupportTunnelTypes.End:
                case SupportTunnelTypes.Cancel:
                    frame = new SupportTunnelFrame(type, id);
                    return true;

                case SupportTunnelTypes.Credit:
                    if (!root.TryGetProperty("n", out var nEl) || !nEl.TryGetInt32(out var n) || n <= 0 || n > 1024)
                        return false;
                    frame = new SupportTunnelFrame(type, id, Credit: n);
                    return true;

                case SupportTunnelTypes.Chunk:
                    if (!root.TryGetProperty("seq", out var seqEl) || !seqEl.TryGetUInt32(out var seq)
                        || !root.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }
                    frame = new SupportTunnelFrame(type, id, Body: dataEl.GetBytesFromBase64(), Seq: seq);
                    return true;

                default:
                    return TryParseReq(root, id, out frame);
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool TryParseReq(JsonElement root, int id, out SupportTunnelFrame? frame)
    {
        frame = null;
        if (!root.TryGetProperty("method", out var mEl) || mEl.ValueKind != JsonValueKind.String
            || !root.TryGetProperty("path", out var pEl) || pEl.ValueKind != JsonValueKind.String
            || string.IsNullOrEmpty(mEl.GetString()) || string.IsNullOrEmpty(pEl.GetString()))
        {
            return false;
        }

        string? contentType = null, accept = null, range = null;
        if (root.TryGetProperty("headers", out var hEl) && hEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var h in hEl.EnumerateObject())
            {
                if (h.Value.ValueKind != JsonValueKind.String)
                    continue;
                if (h.Name.Equals("content-type", StringComparison.OrdinalIgnoreCase))
                    contentType = h.Value.GetString();
                else if (h.Name.Equals("accept", StringComparison.OrdinalIgnoreCase))
                    accept = h.Value.GetString();
                else if (h.Name.Equals("range", StringComparison.OrdinalIgnoreCase))
                    range = h.Value.GetString();
            }
        }

        byte[]? body = null;
        if (root.TryGetProperty("body", out var bEl) && bEl.ValueKind == JsonValueKind.String)
            body = bEl.GetBytesFromBase64();

        long bodyLen = 0;
        if (root.TryGetProperty("bodyLen", out var blEl) && (!blEl.TryGetInt64(out bodyLen) || bodyLen < 0 || bodyLen > MaxRequestBodyBytes))
            return false;
        if (body is not null && bodyLen > 0)
            return false;

        frame = new SupportTunnelFrame(
            SupportTunnelTypes.Req, id, mEl.GetString(), pEl.GetString(), contentType, accept, range, body, bodyLen);
        return true;
    }
}

/// <summary>A rep-to-service ui frame: ui_nav, ui_state, ping or lighting.</summary>
public sealed record SupportUiFrame(
    string Type,
    long Seq,
    string? Route = null,
    string? Key = null,
    string? Value = null,
    string? Target = null,
    double Dx = 0,
    double Dy = 0,
    bool On = false);

public static class SupportUiWire
{
    public static bool TryParse(ReadOnlySpan<byte> plaintextUtf8, out SupportUiFrame? frame)
    {
        frame = null;
        if (!StrictJsonReader.ValidateStructure(plaintextUtf8, out _))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(plaintextUtf8.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("t", out var tEl)
                || tEl.ValueKind != JsonValueKind.String)
            {
                return false;
            }
            var type = tEl.GetString();
            if (type is not ("ui_nav" or "ui_state" or "ping" or "lighting" or "cb_in"))
                return false;
            long seq = root.TryGetProperty("seq", out var sEl) && sEl.TryGetInt64(out var s) ? s : 0;
            switch (type)
            {
                case "ui_nav":
                    if (!root.TryGetProperty("route", out var rEl) || rEl.ValueKind != JsonValueKind.String)
                        return false;
                    frame = new SupportUiFrame(type, seq, Route: rEl.GetString());
                    return true;
                case "ui_state":
                    if (!root.TryGetProperty("key", out var kEl) || kEl.ValueKind != JsonValueKind.String)
                        return false;
                    string? value = null;
                    if (root.TryGetProperty("value", out var vEl))
                    {
                        if (vEl.ValueKind == JsonValueKind.String) value = vEl.GetString();
                        else if (vEl.ValueKind != JsonValueKind.Null) return false;
                    }
                    frame = new SupportUiFrame(type, seq, Key: kEl.GetString(), Value: value);
                    return true;
                case "cb_in":
                    if (!root.TryGetProperty("d", out var cbEl) || cbEl.ValueKind != JsonValueKind.String)
                        return false;
                    frame = new SupportUiFrame(type, seq, Value: cbEl.GetString());
                    return true;
                case "ping":
                    if (!root.TryGetProperty("target", out var tgEl) || tgEl.ValueKind != JsonValueKind.String
                        || !root.TryGetProperty("dx", out var dxEl) || !dxEl.TryGetDouble(out var dx)
                        || !root.TryGetProperty("dy", out var dyEl) || !dyEl.TryGetDouble(out var dy))
                    {
                        return false;
                    }
                    frame = new SupportUiFrame(type, seq, Target: tgEl.GetString(), Dx: dx, Dy: dy);
                    return true;
                default:
                    frame = new SupportUiFrame(type, seq, On: root.TryGetProperty("on", out var onEl) && onEl.ValueKind == JsonValueKind.True);
                    return true;
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return false;
        }
    }
}
