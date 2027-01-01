using System;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Conflicts;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Peripherals.Corsair.Galleon;
using Xunit;

namespace Nexus.Service.Tests.Corsair;

/// <summary>OS watches that only serve a Galleon wait for the first one; the Windows registrations themselves are not covered.</summary>
public class GalleonSdDeferredWatchTests
{
    private sealed class Registration : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void First_connected_completes_only_once_an_interface_opens()
    {
        var hid = new FakeLampArrayHid { RefuseOpen = true };
        using var dials = new GalleonSdDialsHub(hid);
        var any = PowerEventListener.FirstGalleonConnected(null, dials)!;

        dials.Reconcile(true);
        Assert.False(dials.FirstConnected.IsCompleted);
        Assert.False(any.IsCompleted);

        hid.RefuseOpen = false;
        dials.Reconcile(true);

        Assert.True(dials.FirstConnected.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Dynamic_lighting_watch_starts_only_after_the_signal()
    {
        var signal = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        using var watcher = new DynamicLightingReleaseWatcher(signal.Task, _ => { started.SetResult(); return Task.CompletedTask; });
        await watcher.StartAsync(CancellationToken.None);
        Assert.False(started.Task.IsCompleted);

        signal.SetResult();

        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await watcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Dynamic_lighting_watch_never_starts_without_a_galleon()
    {
        var started = false;
        using var watcher = new DynamicLightingReleaseWatcher(new TaskCompletionSource().Task, _ => { started = true; return Task.CompletedTask; });
        await watcher.StartAsync(CancellationToken.None);

        await watcher.StopAsync(CancellationToken.None);

        Assert.False(started);
    }

    [Fact]
    public async Task Deferred_watch_registers_on_the_signal_and_unregisters_on_dispose()
    {
        var signal = new TaskCompletionSource();
        var registration = new Registration();
        var created = 0;
        var watch = new DeferredWatch();
        var armed = watch.ArmWhen(signal.Task, () => { created++; return registration; });
        Assert.Equal(0, created);

        signal.SetResult();
        await armed.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, created);

        watch.Dispose();
        Assert.True(registration.Disposed);
    }

    [Fact]
    public async Task Deferred_watch_disposed_before_the_signal_never_registers()
    {
        var signal = new TaskCompletionSource();
        var created = 0;
        var watch = new DeferredWatch();
        var armed = watch.ArmWhen(signal.Task, () => { created++; return new Registration(); });

        watch.Dispose();
        signal.SetResult();
        await armed.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, created);
    }
}
