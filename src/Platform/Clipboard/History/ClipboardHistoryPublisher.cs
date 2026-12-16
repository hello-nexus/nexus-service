using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Serialization;
using Nexus.Service.Sockets;

namespace Nexus.Service.Platform.Clipboard.History;

/// <summary>
/// Publishes the clipboard history on the <c>clipboard-history</c> topic: the
/// full payload on every change, and a fresh snapshot to each new subscriber.
/// Resolving it at startup also instantiates the history, which starts watching.
/// </summary>
public sealed class ClipboardHistoryPublisher : IHostedService
{
    private readonly IClipboardHistory _history;
    private readonly MultiplexHub _hub;

    public ClipboardHistoryPublisher(IClipboardHistory history, MultiplexHub hub)
    {
        _history = history;
        _hub = hub;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _hub.RegisterSnapshotProvider(PanelTopics.ClipboardHistory, GetSnapshot);
        _history.Changed += OnChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _history.Changed -= OnChanged;
        return Task.CompletedTask;
    }

    private ReadOnlyMemory<byte>? GetSnapshot()
    {
        try { return Build(_history.GetAsync().GetAwaiter().GetResult()); }
        catch { return null; }
    }

    private void OnChanged()
    {
        if (!_hub.TopicHasSubscribers(PanelTopics.ClipboardHistory))
        {
            return;
        }
        _ = BroadcastAsync();
    }

    private async Task BroadcastAsync()
    {
        try
        {
            var payload = await _history.GetAsync().ConfigureAwait(false);
            await _hub.BroadcastTopicAsync(PanelTopics.ClipboardHistory, Build(payload)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[clipboard-history] broadcast failed: {ex.GetType().Name}");
        }
    }

    private static ReadOnlyMemory<byte> Build(Models.Clipboard.ClipboardHistoryPayload payload)
        => WsEnvelope.Build(PanelTopics.ClipboardHistory, payload, AppJsonContext.Default.ClipboardHistoryPayload);
}
