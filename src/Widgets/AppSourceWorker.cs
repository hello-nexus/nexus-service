using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.FocusModes;
using Nexus.Service.Platform;

namespace Nexus.Service.Widgets;

/// <summary>Runs the source migration: the local ledger pass at start, then the store classification on a slow cadence.</summary>
public sealed class AppSourceWorker : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    private readonly AppSourceMigration _migration;

    public AppSourceWorker(AppSourceMigration migration) => _migration = migration;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        try
        { _migration.Reconcile(); }
        catch (Exception ex)
        { ServiceLog.Error($"[apps] source ledger pass failed: {ex.GetType().Name}: {ex.Message}"); }

        try
        { await Task.Delay(InitialDelay, stoppingToken).ConfigureAwait(false); }
        catch (OperationCanceledException)
        { return; }

        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                _migration.Reconcile();
                if (!FocusNetworkGate.IsHeld) await _migration.ClassifyAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            { ServiceLog.Error($"[apps] source pass failed: {ex.GetType().Name}: {ex.Message}"); }
        } while (await WaitAsync(timer, stoppingToken).ConfigureAwait(false));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        { return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException)
        { return false; }
    }
}
