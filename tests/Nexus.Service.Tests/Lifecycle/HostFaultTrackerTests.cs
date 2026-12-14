using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nexus.Service.Lifecycle;
using Xunit;

namespace Nexus.Service.Tests.Lifecycle;

public sealed class HostFaultTrackerTests
{
    private sealed class ThrowingService : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
            throw new InvalidOperationException("boom");
    }

    private sealed class ThrowsOnStopService : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try { await Task.Delay(Timeout.Infinite, stoppingToken); }
            catch (OperationCanceledException) { }
            throw new ObjectDisposedException("teardown");
        }
    }

    private sealed class IdleService : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;
    }

    private static async Task<HostFaultTracker> RunHostAsync<TService>(bool stopDeliberately)
        where TService : BackgroundService
    {
        var tracker = new HostFaultTracker();
        using var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(l =>
            {
                l.ClearProviders();
                l.AddProvider(new HostFaultTracker.Provider(tracker));
            })
            .ConfigureServices(s => s.AddHostedService<TService>())
            .Build();

        tracker.LatchOnStopping(host.Services.GetRequiredService<IHostApplicationLifetime>());

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await host.StartAsync(timeout.Token);
        try
        {
            if (stopDeliberately)
            {
                await host.StopAsync(timeout.Token);
            }
            else
            {
                await host.WaitForShutdownAsync(timeout.Token);
            }
        }
        catch (Exception) when (!timeout.IsCancellationRequested && typeof(TService) != typeof(IdleService))
        {
            // Since .NET 11, Host.StopAsync rethrows an unhandled BackgroundService exception.
        }

        return tracker;
    }

    [Fact]
    public async Task Host_stopped_by_a_throwing_background_service_exits_non_zero()
    {
        var tracker = await RunHostAsync<ThrowingService>(stopDeliberately: false);

        Assert.True(tracker.Faulted);
        Assert.Equal(1, tracker.ExitCode);
    }

    [Fact]
    public async Task Service_that_throws_while_a_deliberate_stop_tears_it_down_exits_zero()
    {
        var tracker = await RunHostAsync<ThrowsOnStopService>(stopDeliberately: true);

        Assert.False(tracker.Faulted);
        Assert.Equal(0, tracker.ExitCode);
    }

    [Fact]
    public async Task Deliberate_stop_exits_zero()
    {
        var tracker = await RunHostAsync<IdleService>(stopDeliberately: true);

        Assert.False(tracker.Faulted);
        Assert.Equal(0, tracker.ExitCode);
    }

    [Theory]
    [InlineData("Microsoft.Extensions.Hosting.Internal.Host", LogLevel.Critical, 10, true)]
    [InlineData("Microsoft.Extensions.Hosting.Internal.Host", LogLevel.Error, 10, false)]
    [InlineData("Microsoft.Extensions.Hosting.Internal.Host", LogLevel.Critical, 9, false)]
    [InlineData("Some.Other.Category", LogLevel.Critical, 10, false)]
    public void Only_the_hosts_background_service_fault_entry_counts(string category, LogLevel level, int id, bool expected)
    {
        var tracker = new HostFaultTracker();

        tracker.Observe(category, level, new EventId(id));

        Assert.Equal(expected, tracker.Faulted);
    }
}
