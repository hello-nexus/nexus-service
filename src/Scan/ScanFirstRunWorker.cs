using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Platform;

namespace Nexus.Service.Scan;

/// <summary>Starts the first scan once Wingman Pro is active on this PC, then goes quiet for good.</summary>
public sealed class ScanFirstRunWorker : BackgroundService
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);

    private readonly ScanService _scan;

    public ScanFirstRunWorker(ScanService scan)
    {
        _scan = scan;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_scan.Supported)
        {
            return;
        }
        try
        {
            await Task.Delay(StartupDelay, stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(CheckEvery);
            do
            {
                if (await _scan.StartFirstScanIfDueAsync(stoppingToken).ConfigureAwait(false))
                {
                    return;
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[scan] first-run check stopped: {ex.GetType().Name}");
        }
    }
}
