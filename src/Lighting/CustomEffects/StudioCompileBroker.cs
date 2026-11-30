using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Lighting;
using Nexus.Service.Serialization;
using Nexus.Service.Sockets;

namespace Nexus.Service.Lighting.CustomEffects;

/// <summary>
/// Hands Studio recipes to an open dashboard to compile, because the recipe to shader compiler
/// lives in the web build. Requests ride the studio/compile topic; the first reply per request wins.
/// </summary>
public sealed class StudioCompileBroker
{
    public const string Topic = "studio/compile";
    public const string KindCompile = "compile";
    public const string KindCatalog = "catalog";
    public const string KindSaved = "saved";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);
    public const string NoDashboardMessage = "Open the Nexus dashboard to create effects: the Studio compiler runs there, and no dashboard is connected.";
    public const string TimeoutMessage = "The Nexus dashboard did not answer in time. Keep the dashboard open and try again.";

    private readonly MultiplexHub _hub;
    private readonly TimeSpan _timeout;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<StudioCompileReplyBody>> _pending = new(StringComparer.Ordinal);

    public StudioCompileBroker(MultiplexHub hub, TimeSpan? timeout = null)
    {
        _hub = hub;
        _timeout = timeout ?? DefaultTimeout;
    }

    /// <summary>Sends a request and waits for the first dashboard reply; Error is set instead when none answers.</summary>
    public async Task<(StudioCompileReplyBody? Reply, string? Error)> RequestAsync(string kind, string? recipeJson, CancellationToken ct)
    {
        if (!_hub.TopicHasSubscribers(Topic))
        {
            return (null, NoDashboardMessage);
        }
        var id = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<StudioCompileReplyBody>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            await Broadcast(new StudioCompileFrame { Kind = kind, RequestId = id, Recipe = recipeJson }).ConfigureAwait(false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_timeout);
            try
            {
                return (await tcs.Task.WaitAsync(cts.Token).ConfigureAwait(false), null);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return (null, TimeoutMessage);
            }
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>False when the request is unknown or another dashboard already answered it.</summary>
    public bool TryComplete(string requestId, StudioCompileReplyBody reply) =>
        _pending.TryRemove(requestId, out var tcs) && tcs.TrySetResult(reply);

    /// <summary>Tells open dashboards an authored effect was saved so they refresh their list and cached source.</summary>
    public Task AnnounceSaved(string effectId) => Broadcast(new StudioCompileFrame { Kind = KindSaved, EffectId = effectId });

    private Task Broadcast(StudioCompileFrame frame) =>
        _hub.BroadcastTopicAsync(Topic, WsEnvelope.Build(Topic, frame, AppJsonContext.Default.StudioCompileFrame));
}
