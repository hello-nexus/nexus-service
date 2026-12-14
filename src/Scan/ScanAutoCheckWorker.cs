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
    internal static readonly TimeSpan ResumeSlack = TimeSpan.FromMinutes(3);
    private const double Spread = 0.2;

    private readonly ScanAutoCheck _check;
    private readonly ScanService _scan;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<double> _random;
    private readonly Func<long> _now;

    public ScanAutoCheckWorker(
        ScanAutoCheck check, ScanService scan, Func<TimeSpan, CancellationToken, Task>? delay = null, Func<double>? random = null, Func<long>? now = null)
    {
        _check = check;
        _scan = scan;
        _delay = delay ?? Task.Delay;
        _random = random ?? Random.Shared.NextDouble;
        _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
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
        if (!_scan.Supported)
        {
            return;
        }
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
                var wait = NextWait(result);
                var waitStart = _now();
                await _delay(wait, stoppingToken).ConfigureAwait(false);
                // A timer that fires long after it was due means the PC slept: the check waits again as it does after boot.
                if (_now() - waitStart > wait.TotalMilliseconds + ResumeSlack.TotalMilliseconds)
                {
                    await _delay(FirstWait(), stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
