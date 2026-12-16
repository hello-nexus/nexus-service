using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Nexus.Service.Assist.Session;
using Nexus.Service.Models.Panel;

namespace Nexus.Service.Tests.Assist;

/// <summary>Rep-side encoding and reassembly for the tunnel wire, used by the in-memory console.</summary>
internal static class TunnelTestWire
{
    public static byte[] Req(RelayHttpRequest req, long bodyLen = 0)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("t", SupportTunnelTypes.Req);
            w.WriteNumber("id", req.Id);
            w.WriteString("method", req.Method ?? "GET");
            w.WriteString("path", req.Path ?? "/");
            if (!string.IsNullOrEmpty(req.ContentType))
            {
                w.WriteStartObject("headers");
                w.WriteString("content-type", req.ContentType);
                w.WriteEndObject();
            }
            if (bodyLen > 0)
                w.WriteNumber("bodyLen", bodyLen);
            else if (!string.IsNullOrEmpty(req.Body))
                w.WriteBase64String("body", Encoding.UTF8.GetBytes(req.Body));
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    public static byte[] Chunk(int id, uint seq, byte[] data) => SupportTunnelWire.SerializeChunk(id, seq, data);

    public static byte[] End(int id) => SupportTunnelWire.SerializeEnd(id);

    public static byte[] Cancel(int id) => SupportTunnelWire.SerializeCancel(id);

    public static byte[] Credit(int id, int n) => SupportTunnelWire.SerializeCredit(id, n);

    /// <summary>Reads res/chunk/end frames for one stream and returns the reassembled response, granting credit as a rep would.</summary>
    public static async Task<(RelayHttpResponse Response, byte[] Body, List<string> FrameTypes)> ReadResponseAsync(
        Func<Task<JsonDocument>> readNext,
        Func<byte[], Task>? sendFrame = null)
    {
        var body = new MemoryStream();
        var types = new List<string>();
        int id = 0, status = 0;
        string? contentType = null;
        while (true)
        {
            using var doc = await readNext().ConfigureAwait(false);
            var root = doc.RootElement;
            var t = root.GetProperty("t").GetString()!;
            if (t is "liveness_challenge")
                continue;
            types.Add(t);
            id = root.GetProperty("id").GetInt32();
            if (t == SupportTunnelTypes.Res)
            {
                status = root.GetProperty("status").GetInt32();
                if (root.TryGetProperty("headers", out var h) && h.TryGetProperty("content-type", out var ct))
                    contentType = ct.GetString();
                if (root.TryGetProperty("body", out var b))
                    body.Write(b.GetBytesFromBase64());
                if (root.TryGetProperty("end", out var e) && e.GetBoolean())
                    break;
            }
            else if (t == SupportTunnelTypes.Chunk)
            {
                body.Write(root.GetProperty("data").GetBytesFromBase64());
                if (sendFrame is not null)
                    await sendFrame(Credit(id, 1)).ConfigureAwait(false);
            }
            else if (t == SupportTunnelTypes.End)
            {
                break;
            }
            else if (t == SupportTunnelTypes.Cancel)
            {
                break;
            }
        }

        var bytes = body.ToArray();
        return (new RelayHttpResponse
        {
            Id = id,
            Status = status,
            Body = Encoding.UTF8.GetString(bytes),
            ContentType = contentType,
        }, bytes, types);
    }

    /// <summary>Runs one request through the dispatcher with unlimited credit and reassembles the sealed frames.</summary>
    public static async Task<(SupportStreamOutcome Outcome, RelayHttpResponse Response, byte[] Body, List<string> FrameTypes)> DispatchAsync(
        SupportHttpDispatcher dispatcher,
        RelayHttpRequest req,
        Nexus.Service.Auth.SupportSessionPrincipal principal,
        System.Threading.CancellationToken ct = default)
    {
        var frames = new System.Collections.Concurrent.ConcurrentQueue<byte[]>();
        using var credits = new System.Threading.SemaphoreSlim(100_000, int.MaxValue);
        var frame = new SupportTunnelFrame(
            SupportTunnelTypes.Req, req.Id, req.Method, req.Path, req.ContentType,
            Body: string.IsNullOrEmpty(req.Body) ? null : Encoding.UTF8.GetBytes(req.Body));
        var outcome = await dispatcher.DispatchStreamAsync(
            frame,
            frame.Body,
            principal,
            credits,
            (bytes, _, _) =>
            {
                frames.Enqueue(bytes);
                return Task.FromResult(true);
            },
            ct).ConfigureAwait(false);

        var queued = new Queue<byte[]>(frames);
        var (response, body, types) = await ReadResponseAsync(() =>
            Task.FromResult(JsonDocument.Parse(queued.Dequeue()))).ConfigureAwait(false);
        return (outcome, response, body, types);
    }
}
