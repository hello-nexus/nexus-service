#if WINDOWS
using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Serialization;
using Nexus.Service.Soundpad;

namespace Nexus.Service.Helper.Domains;

public sealed class SoundpadRcRequest
{
    public string Command { get; set; } = "";
}

public sealed class SoundpadRcReply
{
    /// <summary>ok | notRunning | error.</summary>
    public string Status { get; set; } = "";
    public string? Text { get; set; }
}

/// <summary>
/// Soundpad's pipe belongs to the logged-in user, so the LocalSystem service
/// sends each remote-control command through the user-session helper.
/// </summary>
[SupportedOSPlatform("windows")]
public static class SoundpadCommands
{
    public const string RcType = "soundpad.rc";
    private const int TimeoutMs = 8000;

    /// <summary>Null when no user-session helper is connected.</summary>
    public static async Task<SoundpadRcReply?> SendAsync(HelperRegistry registry, string command, CancellationToken ct = default)
    {
        var conn = registry.GetForConsoleOrAny();
        if (conn is null)
        {
            return null;
        }
        var result = await conn.SendCommandAsync(
            RcType,
            new SoundpadRcRequest { Command = command },
            AppJsonContext.Default.SoundpadRcRequest,
            timeoutMs: TimeoutMs,
            ct: ct).ConfigureAwait(false);
        if (!result.Ok || result.Payload is null)
        {
            return new SoundpadRcReply { Status = "error", Text = result.Error };
        }
        return JsonSerializer.Deserialize(result.Payload.Value, AppJsonContext.Default.SoundpadRcReply)
            ?? new SoundpadRcReply { Status = "error", Text = "bad payload" };
    }
}

[SupportedOSPlatform("windows")]
public sealed class SoundpadHandler
{
    private const int FrameMarginBytes = 64 * 1024;

    public void Register(HelperHandlerRegistry registry)
    {
        registry.Register(SoundpadCommands.RcType, async (env, ct) =>
        {
            var req = env.Payload is null ? null : JsonSerializer.Deserialize(env.Payload.Value, AppJsonContext.Default.SoundpadRcRequest);
            var reply = string.IsNullOrEmpty(req?.Command)
                ? new SoundpadRcReply { Status = "error", Text = "no command" }
                : await SoundpadPipe.SendAsync(req.Command, ct).ConfigureAwait(false);
            // JSON escaping of the XML (<, >, " become \uXXXX) can multiply its size; an oversize frame would never reach the service.
            if (JsonSerializer.SerializeToUtf8Bytes(reply, AppJsonContext.Default.SoundpadRcReply).Length > Framing.MaxFrameBytes - FrameMarginBytes)
            {
                reply = new SoundpadRcReply { Status = "error", Text = "reply too large" };
            }
            return new HelperResult
            {
                Id = env.Id ?? "",
                Ok = true,
                Payload = JsonSerializer.SerializeToElement(reply, AppJsonContext.Default.SoundpadRcReply),
            };
        });
    }
}

[SupportedOSPlatform("windows")]
public static class SoundpadPipe
{
    private const int ConnectTimeoutMs = 2000;
    private const int AbsentGraceMs = 250;
    private const int ReplyTimeoutMs = 5000;
    private const int MaxReplyBytes = Framing.MaxFrameBytes;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static Task<SoundpadRcReply> SendAsync(string command, CancellationToken ct) =>
        SendAsync(command, SoundpadProtocol.PipeName, ConnectTimeoutMs, AbsentGraceMs, ct);

    internal static async Task<SoundpadRcReply> SendAsync(string command, string pipeName, int connectTimeoutMs, int absentGraceMs, CancellationToken ct)
    {
        // One exchange at a time, so concurrent key presses never compete for Soundpad's pipe instance.
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await SendLockedAsync(command, pipeName, connectTimeoutMs, absentGraceMs, ct).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<SoundpadRcReply> SendLockedAsync(string command, string pipeName, int connectTimeoutMs, int absentGraceMs, CancellationToken ct)
    {
        // ConnectAsync waits out its whole timeout on a missing pipe; an unlisted name gets only a grace that covers
        // the gap between server instances, and an unreadable listing keeps the full timeout.
        var timeoutMs = PipeListed(pipeName) == false ? Math.Min(absentGraceMs, connectTimeoutMs) : connectTimeoutMs;
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A connect also times out when the pipe exists but another client holds it.
            return PipeListed(pipeName) == true
                ? new SoundpadRcReply { Status = "error", Text = "Soundpad is busy" }
                : new SoundpadRcReply { Status = "notRunning" };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Nexus.Service.Platform.ServiceLog.Warn($"[soundpad] pipe connect failed: {ex.GetType().Name}: {ex.Message}");
            return new SoundpadRcReply { Status = "error", Text = ex.Message };
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ReplyTimeoutMs);
        try
        {
            var request = Encoding.UTF8.GetBytes(command);
            await pipe.WriteAsync(request, cts.Token).ConfigureAwait(false);
            await pipe.FlushAsync(cts.Token).ConfigureAwait(false);

            var messageMode = true;
            try
            {
                pipe.ReadMode = PipeTransmissionMode.Message;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                messageMode = false;
            }

            var buffer = new byte[64 * 1024];
            using var reply = new MemoryStream();
            while (true)
            {
                var n = await pipe.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }
                reply.Write(buffer, 0, n);
                if (reply.Length > MaxReplyBytes)
                {
                    return new SoundpadRcReply { Status = "error", Text = "reply too large" };
                }
                // Byte mode has no message boundary; a short read ends the reply.
                if (messageMode ? pipe.IsMessageComplete : n < buffer.Length)
                {
                    break;
                }
            }
            var text = Encoding.UTF8.GetString(reply.GetBuffer(), 0, (int)reply.Length).TrimEnd('\0');
            return new SoundpadRcReply { Status = "ok", Text = text };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new SoundpadRcReply { Status = "error", Text = "no reply from Soundpad" };
        }
        catch (IOException ex)
        {
            return new SoundpadRcReply { Status = "error", Text = ex.Message };
        }
    }

    /// <summary>Null when the pipe listing cannot be read.</summary>
    private static bool? PipeListed(string pipeName)
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(@"\\.\pipe\"))
            {
                if (string.Equals(Path.GetFileName(path), pipeName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        return false;
    }
}
#endif
