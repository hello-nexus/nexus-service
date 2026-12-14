using Nexus.Service.Platform;

namespace Nexus.Service.Tests.Platform;

public class SmbusMutexReclaimerTests
{
    private static string UniqueName() => "Nexus.Test.Smbus." + Guid.NewGuid().ToString("N");

    // Takes the mutex on a thread that exits without releasing it, which is what a killed owner leaves behind.
    private static Mutex Abandon(string name)
    {
        var mutex = new Mutex(false, name);
        var t = new Thread(() => mutex.WaitOne());
        t.Start();
        t.Join();
        return mutex;
    }

    [Fact]
    public void A_missing_mutex_is_left_alone()
    {
        Assert.Equal(SmbusMutexReclaimer.Outcome.NotPresent, SmbusMutexReclaimer.Reclaim(UniqueName(), TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public void A_free_mutex_is_acquired_and_released()
    {
        var name = UniqueName();
        using var keep = new Mutex(false, name);
        Assert.Equal(SmbusMutexReclaimer.Outcome.Clean, SmbusMutexReclaimer.Reclaim(name, TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public async Task An_abandoned_mutex_is_reclaimed_and_a_later_waiter_acquires_it()
    {
        var name = UniqueName();
        using var keep = Abandon(name);
        Assert.Equal(SmbusMutexReclaimer.Outcome.Reclaimed, SmbusMutexReclaimer.Reclaim(name, TimeSpan.FromMilliseconds(500)));
        var acquired = await Task.Factory.StartNew(() =>
        {
            using var m = Mutex.OpenExisting(name);
            var got = m.WaitOne(TimeSpan.FromMilliseconds(500));
            if (got)
            {
                m.ReleaseMutex();
            }
            return got;
        }, TaskCreationOptions.LongRunning);
        Assert.True(acquired);
    }

    [Fact]
    public void A_mutex_held_by_a_live_thread_times_out_without_being_taken()
    {
        var name = UniqueName();
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var keep = new Mutex(false, name);
        var owner = new Thread(() =>
        {
            keep.WaitOne();
            held.Set();
            release.Wait();
            keep.ReleaseMutex();
        })
        {
            IsBackground = true,
        };
        owner.Start();
        Assert.True(held.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal(SmbusMutexReclaimer.Outcome.HeldByOther, SmbusMutexReclaimer.Reclaim(name, TimeSpan.FromMilliseconds(100)));
        release.Set();
        owner.Join();
    }

    [Fact]
    public void Backoff_retries_held_mutex_and_succeeds_when_owner_releases()
    {
        var probes = 0;
        var sleeps = new List<TimeSpan>();
        var fakeElapsed = TimeSpan.Zero;
        var outcome = SmbusMutexReclaimer.ReclaimWithBackoff(
            () => ++probes < 3 ? SmbusMutexReclaimer.Outcome.HeldByOther : SmbusMutexReclaimer.Outcome.Clean,
            d => { sleeps.Add(d); fakeElapsed += d; },
            () => fakeElapsed,
            TimeSpan.FromMilliseconds(1500));

        Assert.Equal(SmbusMutexReclaimer.Outcome.Clean, outcome);
        Assert.Equal(3, probes);
        Assert.Equal(new[] { TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200) }, sleeps);
    }

    [Fact]
    public void Backoff_bounds_total_wait_and_skips_retry_when_budget_is_zero()
    {
        var shutdownSleeps = 0;
        var shutdownOutcome = SmbusMutexReclaimer.ReclaimWithBackoff(
            () => SmbusMutexReclaimer.Outcome.HeldByOther,
            _ => shutdownSleeps++,
            () => TimeSpan.Zero,
            TimeSpan.Zero);
        Assert.Equal(SmbusMutexReclaimer.Outcome.HeldByOther, shutdownOutcome);
        Assert.Equal(0, shutdownSleeps);

        var sleeps = new List<TimeSpan>();
        var fakeElapsed = TimeSpan.Zero;
        var cappedOutcome = SmbusMutexReclaimer.ReclaimWithBackoff(
            () => { fakeElapsed += TimeSpan.FromMilliseconds(120); return SmbusMutexReclaimer.Outcome.HeldByOther; },
            d => { sleeps.Add(d); fakeElapsed += d; },
            () => fakeElapsed,
            TimeSpan.FromMilliseconds(350));

        Assert.Equal(SmbusMutexReclaimer.Outcome.HeldByOther, cappedOutcome);
        Assert.True(sleeps.Count > 0);
        Assert.True(sleeps.Sum(s => s.TotalMilliseconds) <= 350);
    }

    [Fact]
    public void Backoff_stops_immediately_when_cancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var sleeps = 0;
        var outcome = SmbusMutexReclaimer.ReclaimWithBackoff(
            () => SmbusMutexReclaimer.Outcome.HeldByOther,
            _ => sleeps++,
            () => TimeSpan.Zero,
            TimeSpan.FromSeconds(5),
            cts.Token);

        Assert.Equal(SmbusMutexReclaimer.Outcome.HeldByOther, outcome);
        Assert.Equal(0, sleeps);
    }
}
