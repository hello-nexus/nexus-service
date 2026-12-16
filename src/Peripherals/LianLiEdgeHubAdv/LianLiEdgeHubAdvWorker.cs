using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.LianLiEdgeHubAdv;

/// <summary>Polls <see cref="LianLiEdgeHubAdvHub"/> on a dedicated loop only while the hub is present.</summary>
public sealed class LianLiEdgeHubAdvWorker : BackgroundService
{
    private readonly LianLiEdgeHubAdvHub _hub;

    public LianLiEdgeHubAdvWorker(LianLiEdgeHubAdvHub hub)
    {
        _hub = hub;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                TimeSpan delay;
                try
                {
                    delay = _hub.PollOnce();
                }
                catch (Exception ex)
                {
                    ServiceLog.Warn($"[edge-hub-adv] poll tick failed: {ex.GetType().Name}: {ex.Message}");
                    delay = TimeSpan.FromMilliseconds(LianLiEdgeHubAdvHub.DefaultMaxBackoffMs);
                }

                await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            _hub.Dispose();
        }
    }
}
