using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Platform;

namespace Nexus.Service.Scan;

/// <summary>Asks the automatic check whether it is due: first well after boot, then on a slow jittered cadence.</summary>
public sealed class ScanAutoCheckWorker : BackgroundService
{
    internal static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(8);
    internal static readonly TimeSpan StartupJitter = TimeSpan.FromMinutes(7);
    internal static readonly TimeSpan NotDueEvery = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan DeferredEvery = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan AfterRunEvery = TimeSpan.FromHours(6);
    private const double Spread = 0.2;

    private readonly ScanAutoCheck _check;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<double> _random;

    public ScanAutoCheckWorker(ScanAutoCheck check, Func<TimeSpan, CancellationToken, Task>? delay = null, Func<double>? random = null)
    {
        _check = check;
        _delay = delay ?? Task.Delay;
        _random = random ?? Random.Shared.NextDouble;
    }

    /// <summary>The wait before the first check: never right at boot, and spread so many PCs do not call the api together.</summary>
    internal TimeSpan FirstWait() => StartupDelay + TimeSpan.FromTicks((long)(StartupJitter.Ticks * _random()));

    /// <summary>The wait after a check, stretched or shrunk by up to a fifth.</summary>
    internal TimeSpan NextWait(ScanAutoCheckResult result)
    {
        var baseWait = result switch
        {
            ScanAutoCheckResult.Deferred => DeferredEvery,
            ScanAutoCheckResult.NotDue => NotDueEvery,
            _ => AfterRunEvery,
        };
        return TimeSpan.FromTicks((long)(baseWait.Ticks * (1 - Spread + (2 * Spread * _random()))));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _delay(FirstWait(), stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                var result = ScanAutoCheckResult.Failed;
                try
                {
                    result = await _check.RunIfDueAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ServiceLog.Warn($"[scan] automatic check failed: {ex.GetType().Name}");
                }
                await _delay(NextWait(result), stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
