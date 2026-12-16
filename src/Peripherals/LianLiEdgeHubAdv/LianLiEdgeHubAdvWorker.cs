using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Devices;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.LianLiEdgeHubAdv;

/// <summary>Polls <see cref="LianLiEdgeHubAdvHub"/> while enabled by <see cref="DeviceControlGate"/> and present on USB.</summary>
public sealed class LianLiEdgeHubAdvWorker : BackgroundService
{
    private const int DisabledPollMs = 5000;

    private readonly LianLiEdgeHubAdvHub _hub;
    private readonly DeviceControlGate _gate;

    public LianLiEdgeHubAdvWorker(LianLiEdgeHubAdvHub hub, DeviceControlGate gate)
    {
        _hub = hub;
        _gate = gate;
    }

    internal TimeSpan RunTick()
    {
        if (!_gate.IsEnabled(LianLiEdgeHubAdvProtocol.DeviceId))
        {
            _hub.Disconnect();
            return TimeSpan.FromMilliseconds(DisabledPollMs);
        }

        return _hub.PollOnce();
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
                    delay = RunTick();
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
