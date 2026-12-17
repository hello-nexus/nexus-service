#if WINDOWS
using System;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Clipboard;
using Nexus.Service.Platform.Clipboard.History;
using Nexus.Service.Serialization;

namespace Nexus.Service.Helper.Domains;

/// <summary>
/// Request of <c>clipboard.history</c>, service to helper. The clipboard history lives in
/// the user-session helper (the service is SYSTEM in session 0 and cannot see the user's
/// clipboard), so every operation is one small command; image bytes never cross the pipe
/// except a thumbnail.
/// </summary>
public sealed class ClipboardHistoryRequest
{
    /// <summary>"get", "thumbnail", "copy", "remove", "clear" or "pause".</summary>
    public string Op { get; set; } = "get";
    public string Id { get; set; } = "";
    public bool Paused { get; set; }
}

/// <summary>Reply of <c>clipboard.history</c>, carried in <see cref="HelperResult.Payload"/>.</summary>
public sealed class ClipboardHistoryRpcResult
{
    public ClipboardHistoryPayload Payload { get; set; } = new();
    public string? Error { get; set; }
    public string? Msg { get; set; }
    public int Status { get; set; } = 200;
    public byte[]? Thumbnail { get; set; }
}

// JSON source-gen registration lives in src/Serialization/AppJsonContext.cs.

[SupportedOSPlatform("windows")]
public static class ClipboardHistoryCommands
{
    public const string RequestType = "clipboard.history";
    public const string ChangedType = "clipboard.history.changed";

    /// <summary>Null when no helper is connected or it did not answer.</summary>
    public static async Task<ClipboardHistoryRpcResult?> SendAsync(HelperRegistry registry, ClipboardHistoryRequest request, CancellationToken ct = default)
    {
        var conn = registry.GetForConsoleOrAny();
        if (conn is null)
        {
            return null;
        }
        var result = await conn.SendCommandAsync(
            RequestType,
            request,
            AppJsonContext.Default.ClipboardHistoryRequest,
            timeoutMs: 8000,
            ct: ct).ConfigureAwait(false);
        if (!result.Ok || result.Payload is null)
        {
            Nexus.Service.Platform.ServiceLog.Warn($"[clipboard-history] helper command failed: {result.Error}");
            return null;
        }
        return JsonSerializer.Deserialize(result.Payload.Value, AppJsonContext.Default.ClipboardHistoryRpcResult);
    }
}

[SupportedOSPlatform("windows")]
public sealed class ClipboardHistoryHandler
{
    private readonly IClipboardHistory _history;

    public ClipboardHistoryHandler(IClipboardHistory history) => _history = history;

    public void Register(HelperHandlerRegistry registry)
    {
        registry.Register(ClipboardHistoryCommands.RequestType, async (env, _) =>
        {
            var request = env.Payload is null
                ? null
                : JsonSerializer.Deserialize(env.Payload.Value, AppJsonContext.Default.ClipboardHistoryRequest);
            if (request is null)
            {
                return HelperResult.Fail(env.Id, "clipboard.history: no payload");
            }
            var reply = new ClipboardHistoryRpcResult();
            if (request.Op == "thumbnail")
            {
                reply.Thumbnail = await _history.GetThumbnailAsync(request.Id).ConfigureAwait(false);
                reply.Payload = await _history.GetAsync().ConfigureAwait(false);
            }
            else
            {
                var outcome = request.Op switch
                {
                    "copy" => await _history.CopyAsync(request.Id).ConfigureAwait(false),
                    "remove" => await _history.RemoveAsync(request.Id).ConfigureAwait(false),
                    "clear" => await _history.ClearAsync().ConfigureAwait(false),
                    "pause" => await _history.SetPausedAsync(request.Paused).ConfigureAwait(false),
                    _ => new ClipboardHistoryOutcome(await _history.GetAsync().ConfigureAwait(false)),
                };
                reply.Payload = outcome.Payload;
                reply.Error = outcome.Error;
                reply.Msg = outcome.Msg;
                reply.Status = outcome.Status;
            }
            return new HelperResult
            {
                Id = env.Id ?? "",
                Ok = true,
                Payload = JsonSerializer.SerializeToElement(reply, AppJsonContext.Default.ClipboardHistoryRpcResult),
            };
        });
    }

    /// <summary>Pushes the current payload to the service; called on every history change.</summary>
    public static async Task PushAsync(HelperOutbound outbound, IClipboardHistory history)
    {
        var payload = await history.GetAsync().ConfigureAwait(false);
        await outbound.SendAsync(ClipboardHistoryCommands.ChangedType, payload, AppJsonContext.Default.ClipboardHistoryPayload).ConfigureAwait(false);
    }
}
#endif
