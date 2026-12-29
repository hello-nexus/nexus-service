#if WINDOWS
using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Helper;
using Nexus.Service.Helper.Domains;
using Nexus.Service.Models.Clipboard;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;

namespace Nexus.Service.Platform.Clipboard.History;

/// <summary>
/// Service-mode Windows: the history lives in the user-session helper, which pushes
/// the payload on every change. This caches the latest push and forwards operations.
/// A new routed helper starts empty (another user's clipboard), so the cache is dropped
/// when the routed helper changes.
/// </summary>
public sealed class HelperRoutedClipboardHistory : IClipboardHistory, IDisposable
{
    private readonly HelperRegistry _registry;
    private readonly IConfigStore _config;
    private ClipboardHistoryPayload? _cached;
    private readonly CancellationTokenSource _cts = new();
    private int _pushGeneration;

    public HelperRoutedClipboardHistory(HelperRegistry registry, IConfigStore config)
    {
        _registry = registry;
        _config = config;
        _registry.ConsoleInboundEnvelope += OnEnvelope;
        _registry.ConsoleHelperChanged += OnRoutedChanged;
        _registry.Connected += OnConnected;
        var existing = _registry.GetForConsoleOrAny();
        if (existing is not null)
        {
            StartPush(existing);
        }
    }

    public event Action? Changed;

    private void OnEnvelope(HelperConnection _, HelperEnvelope env)
    {
        if (env.Type != ClipboardHistoryCommands.ChangedType || env.Payload is null)
        {
            return;
        }
        try
        {
            var payload = JsonSerializer.Deserialize(env.Payload.Value, AppJsonContext.Default.ClipboardHistoryPayload);
            if (payload is null)
            {
                return;
            }
            Volatile.Write(ref _cached, payload);
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[clipboard-history] helper push decode failed: {ex.GetType().Name}");
        }
    }

    private void OnRoutedChanged(HelperConnection? previous, HelperConnection? current)
    {
        Volatile.Write(ref _cached, null);
        Changed?.Invoke();
    }

    // Raised for every new connection, including a pipe reconnect inside the same session, which
    // ConsoleHelperChanged does not report.
    private void OnConnected(HelperConnection conn)
    {
        if (ReferenceEquals(_registry.GetForConsoleOrAny(), conn))
        {
            StartPush(conn);
        }
    }

    private void StartPush(HelperConnection conn)
    {
        var generation = Interlocked.Increment(ref _pushGeneration);
        _ = Task.Run(() => PushPausedAsync(conn, generation, _cts.Token));
    }

    // A helper captures nothing until it has been told whether history is paused, so this retries until
    // the send succeeds, the connection stops being the routed one, or a newer connection takes over.
    private async Task PushPausedAsync(HelperConnection conn, int generation, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested
            && generation == Volatile.Read(ref _pushGeneration)
            && ReferenceEquals(_registry.GetForConsoleOrAny(), conn))
        {
            try
            {
                var reply = await ClipboardHistoryCommands.SendAsync(_registry, new ClipboardHistoryRequest { Op = "pause", Paused = _config.Load().ClipboardHistoryPaused }, ct).ConfigureAwait(false);
                if (reply is not null)
                {
                    Volatile.Write(ref _cached, reply.Payload);
                    Changed?.Invoke();
                    return;
                }
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[clipboard-history] paused push failed: {ex.GetType().Name}");
                try { await Task.Delay(1000, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    public async Task<ClipboardHistoryPayload> GetAsync()
    {
        var cached = Volatile.Read(ref _cached);
        if (cached is not null)
        {
            return cached;
        }
        var reply = await ClipboardHistoryCommands.SendAsync(_registry, new ClipboardHistoryRequest { Op = "get" }).ConfigureAwait(false);
        if (reply is null)
        {
            return new ClipboardHistoryPayload { Supported = false };
        }
        Volatile.Write(ref _cached, reply.Payload);
        return reply.Payload;
    }

    public async Task<byte[]?> GetThumbnailAsync(string id)
    {
        var reply = await ClipboardHistoryCommands.SendAsync(_registry, new ClipboardHistoryRequest { Op = "thumbnail", Id = id }).ConfigureAwait(false);
        return reply?.Thumbnail;
    }

    public Task<ClipboardHistoryOutcome> CopyAsync(string id) => OperateAsync(new ClipboardHistoryRequest { Op = "copy", Id = id });
    public Task<ClipboardHistoryOutcome> RemoveAsync(string id) => OperateAsync(new ClipboardHistoryRequest { Op = "remove", Id = id });
    public Task<ClipboardHistoryOutcome> ClearAsync() => OperateAsync(new ClipboardHistoryRequest { Op = "clear" });
    public Task<ClipboardHistoryOutcome> SetPausedAsync(bool paused)
    {
        // Saved here, not in the helper: the helper restarts and reconnects, the service settings outlive both.
        _config.Update(s => s.ClipboardHistoryPaused = paused);
        return OperateAsync(new ClipboardHistoryRequest { Op = "pause", Paused = paused });
    }

    private async Task<ClipboardHistoryOutcome> OperateAsync(ClipboardHistoryRequest request)
    {
        var reply = await ClipboardHistoryCommands.SendAsync(_registry, request).ConfigureAwait(false);
        if (reply is null)
        {
            return new ClipboardHistoryOutcome(
                new ClipboardHistoryPayload { Supported = false },
                ClipboardHistoryErrors.Unsupported,
                "The clipboard helper is not running.",
                503);
        }
        Volatile.Write(ref _cached, reply.Payload);
        return new ClipboardHistoryOutcome(reply.Payload, reply.Error, reply.Msg, reply.Status);
    }

    public void Dispose()
    {
        _registry.ConsoleInboundEnvelope -= OnEnvelope;
        _registry.ConsoleHelperChanged -= OnRoutedChanged;
        _registry.Connected -= OnConnected;
        _cts.Cancel();
    }
}
#endif
