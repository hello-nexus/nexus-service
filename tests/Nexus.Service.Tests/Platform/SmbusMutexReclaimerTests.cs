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
    public async Task RunUnderLock_holds_the_mutex_on_its_own_thread_across_the_action_and_releases()
    {
        var name = UniqueName();
        using var keep = new Mutex(false, name);
        var callerTid = Environment.CurrentManagedThreadId;
        var warns = new List<string>();
        var actionRan = false;
        var actionStayedOnCaller = false;
        var blockedOtherWhileRunning = false;

        var acquired = SmbusMutexReclaimer.RunUnderLock(
            name,
            "MSI LED Keeper",
            TimeSpan.FromSeconds(2),
            () =>
            {
                actionRan = true;
                actionStayedOnCaller = Environment.CurrentManagedThreadId == callerTid;
                var got = false;
                var probe = new Thread(() =>
                {
                    using var m = Mutex.OpenExisting(name);
                    got = m.WaitOne(0);
                    if (got)
                    {
                        m.ReleaseMutex();
                    }
                })
                { IsBackground = true };
                probe.Start();
                probe.Join();
                blockedOtherWhileRunning = !got;
            },
            warns.Add);

        Assert.True(acquired);
        Assert.True(actionRan);
        Assert.True(actionStayedOnCaller);
        Assert.True(blockedOtherWhileRunning);
        Assert.Empty(warns);

        // Released after RunUnderLock returns: another thread acquires immediately.
        var afterAcquired = await Task.Factory.StartNew(() =>
        {
            using var m = Mutex.OpenExisting(name);
            var got = m.WaitOne(TimeSpan.FromMilliseconds(500));
            if (got)
            {
                m.ReleaseMutex();
            }
            return got;
        }, TaskCreationOptions.LongRunning);
        Assert.True(afterAcquired);
    }

    [Fact]
    public void RunUnderLock_when_mutex_held_past_bound_logs_warn_and_still_runs_action()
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

        var warns = new List<string>();
        var actionRan = false;
        var acquired = SmbusMutexReclaimer.RunUnderLock(
            name,
            "MSI LED Keeper",
            TimeSpan.FromMilliseconds(100),
            () => actionRan = true,
            warns.Add,
            getOwnerPid: _ => 9999,
            currentPid: 4242);

        release.Set();
        owner.Join();

        Assert.False(acquired);
        Assert.True(actionRan);
        var warn = Assert.Single(warns);
        Assert.Contains("MSI LED Keeper", warn);
        Assert.Contains("100ms", warn);
        Assert.Contains("owner pid=9999", warn);
    }

    [Fact]
    public void RunUnderLock_when_owner_stays_the_current_process_kills_after_a_short_wait_without_warning()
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

        var tracker = new SmbusHolderTracker(() => 1000);
        var warns = new List<string>();
        var infos = new List<string>();
        var actionRan = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var acquired = SmbusMutexReclaimer.RunUnderLock(
            name,
            "MSI Center",
            TimeSpan.FromSeconds(5),
            () => actionRan = true,
            warns.Add,
            infos.Add,
            tracker,
            getOwnerPid: _ => 4242,
            currentPid: 4242);
        sw.Stop();

        release.Set();
        owner.Join();

        Assert.False(acquired);
        Assert.True(actionRan);
        Assert.Empty(warns);
        Assert.Empty(infos);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected a kill after a short wait, not the full one, took {sw.Elapsed}");
    }

    [Fact]
    public void RunUnderLock_when_our_own_hold_ends_takes_the_lock_before_killing()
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

        var warns = new List<string>();
        var acquired = SmbusMutexReclaimer.RunUnderLock(
            name,
            "MSI Center",
            TimeSpan.FromSeconds(5),
            () => { },
            warns.Add,
            warns.Add,
            new SmbusHolderTracker(() => 1000),
            getOwnerPid: _ =>
            {
                release.Set();
                owner.Join();
                return 4242;
            },
            currentPid: 4242);

        Assert.True(acquired);
        Assert.Empty(warns);
    }

    [Fact]
    public void RunUnderLock_when_a_foreign_owner_follows_our_own_hold_waits_for_it_and_warns()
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

        var warns = new List<string>();
        var probes = 0;
        var acquired = SmbusMutexReclaimer.RunUnderLock(
            name,
            "MSI Center",
            TimeSpan.FromMilliseconds(100),
            () => { },
            warns.Add,
            _ => { },
            new SmbusHolderTracker(() => 1000),
            getOwnerPid: _ => probes++ == 0 ? 4242 : 9999,
            currentPid: 4242);

        release.Set();
        owner.Join();

        Assert.False(acquired);
        Assert.Contains("9999", Assert.Single(warns));
    }

    [Fact]
    public void RunUnderLock_when_owner_is_foreign_waits_and_logs_warn_even_when_in_process_scope_is_active()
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

        var tracker = new SmbusHolderTracker(() => 1000);
        var warns = new List<string>();
        var infos = new List<string>();
        var actionRan = false;
        bool acquired;
        using (tracker.Enter("lhm-open"))
        {
            acquired = SmbusMutexReclaimer.RunUnderLock(
                name,
                "MSI Center",
                TimeSpan.FromMilliseconds(100),
                () => actionRan = true,
                warns.Add,
                infos.Add,
                tracker,
                getOwnerPid: _ => 9999,
                currentPid: 4242);
        }

        release.Set();
        owner.Join();

        Assert.False(acquired);
        Assert.True(actionRan);
        Assert.Empty(infos);
        var warn = Assert.Single(warns);
        Assert.Contains("MSI Center", warn);
        Assert.Contains("100ms", warn);
    }

    [Fact]
    public void RunUnderLock_when_owner_unreadable_and_in_process_scope_active_waits_and_logs_info_naming_scope()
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

        var tracker = new SmbusHolderTracker(() => 1000);
        var warns = new List<string>();
        var infos = new List<string>();
        var actionRan = false;
        bool acquired;
        using (tracker.Enter("lhm-open"))
        {
            acquired = SmbusMutexReclaimer.RunUnderLock(
                name,
                "MSI Center",
                TimeSpan.FromMilliseconds(100),
                () => actionRan = true,
                warns.Add,
                infos.Add,
                tracker,
                getOwnerPid: _ => null,
                currentPid: 4242);
        }

        release.Set();
        owner.Join();

        Assert.False(acquired);
        Assert.True(actionRan);
        Assert.Empty(warns);
        var info = Assert.Single(infos);
        Assert.Contains("MSI Center", info);
        Assert.Contains("100ms", info);
        Assert.Contains("lhm-open", info);
    }

    [Fact]
    public void RunUnderLock_when_owner_unreadable_and_no_in_process_scope_waits_and_logs_warn()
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

        var tracker = new SmbusHolderTracker(() => 1000);
        var warns = new List<string>();
        var infos = new List<string>();
        var actionRan = false;
        var acquired = SmbusMutexReclaimer.RunUnderLock(
            name,
            "MSI Center",
            TimeSpan.FromMilliseconds(100),
            () => actionRan = true,
            warns.Add,
            infos.Add,
            tracker,
            getOwnerPid: _ => null,
            currentPid: 4242);

        release.Set();
        owner.Join();

        Assert.False(acquired);
        Assert.True(actionRan);
        Assert.Empty(infos);
        var warn = Assert.Single(warns);
        Assert.Contains("MSI Center", warn);
        Assert.Contains("100ms", warn);
    }

    [Fact]
    public void RunUnderLock_when_mutex_is_free_acquires_without_probing_owner()
    {
        var name = UniqueName();
        using var keep = new Mutex(false, name);
        var tracker = new SmbusHolderTracker(() => 1000);
        var warns = new List<string>();
        var infos = new List<string>();
        var actionRan = false;

        var acquired = SmbusMutexReclaimer.RunUnderLock(
            name,
            "MSI Center",
            TimeSpan.FromSeconds(2),
            () => actionRan = true,
            warns.Add,
            infos.Add,
            tracker,
            getOwnerPid: _ => throw new InvalidOperationException("should not probe owner when WaitOne(0) succeeds"),
            currentPid: 4242);

        Assert.True(acquired);
        Assert.True(actionRan);
        Assert.Empty(warns);
        Assert.Empty(infos);
    }

    [Fact]
    public void TryGetMutexOwnerPid_returns_current_pid_on_windows_when_held_by_in_process_thread()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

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

        Assert.True(Mutex.TryOpenExisting(name, out var opened));
        using (opened)
        {
            Assert.Equal(Environment.ProcessId, SmbusMutexReclaimer.TryGetMutexOwnerPid(opened));
        }

        release.Set();
        owner.Join();
    }

    [Fact]
    public void RunUnderLock_when_mutex_missing_runs_action_without_warn()
    {
        var warns = new List<string>();
        var actionRan = false;

        var acquired = SmbusMutexReclaimer.RunUnderLock(
            UniqueName(),
            "MSI LED Keeper",
            TimeSpan.FromMilliseconds(100),
            () => actionRan = true,
            warns.Add);

        Assert.False(acquired);
        Assert.True(actionRan);
        Assert.Empty(warns);
    }

    [Fact]
    public async Task RunUnderLock_when_action_throws_still_releases_mutex_and_rethrows()
    {
        var name = UniqueName();
        using var keep = new Mutex(false, name);

        Assert.Throws<InvalidOperationException>(() =>
            SmbusMutexReclaimer.RunUnderLock(
                name,
                "MSI LED Keeper",
                TimeSpan.FromSeconds(1),
                () => throw new InvalidOperationException("kill failed")));

        var afterAcquired = await Task.Factory.StartNew(() =>
        {
            using var m = Mutex.OpenExisting(name);
            var got = m.WaitOne(TimeSpan.FromMilliseconds(500));
            if (got)
            {
                m.ReleaseMutex();
            }
            return got;
        }, TaskCreationOptions.LongRunning);
        Assert.True(afterAcquired);
    }

    [Fact]
    public async Task SmbusKillGate_blocks_sync_and_async_waiters_until_released_and_fast_paths_when_idle()
    {
        var gate = new SmbusKillGate();
        Assert.False(gate.IsActive);
        Assert.True(gate.WaitIfActiveAsync().IsCompletedSuccessfully);

        var blocking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.Blocking = () => blocking.TrySetResult();
        var scope = gate.Enter();
        Assert.True(gate.IsActive);

        var syncWaiter = Task.Run(() => gate.WaitIfActive(TimeSpan.FromSeconds(5)));
        var asyncWaiter = gate.WaitIfActiveAsync(TimeSpan.FromSeconds(5));

        await blocking.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(syncWaiter.IsCompleted);
        Assert.False(asyncWaiter.IsCompleted);

        scope.Dispose();
        Assert.False(gate.IsActive);
        await Task.WhenAll(syncWaiter, asyncWaiter).WaitAsync(TimeSpan.FromSeconds(5));
    }

    // Takes and releases the mutex on a fresh thread, so a recursive hold by the caller cannot pass it.
    private static bool FreeForAnotherThread(string name, TimeSpan wait = default)
    {
        var got = false;
        var probe = new Thread(() =>
        {
            using var m = Mutex.OpenExisting(name);
            got = m.WaitOne(wait);
            if (got)
            {
                m.ReleaseMutex();
            }
        });
        probe.Start();
        probe.Join();
        return got;
    }

    [Fact]
    public async Task A_stop_takes_the_mutex_back_from_a_kill_that_is_still_running()
    {
        var name = UniqueName();
        using var keep = new Mutex(false, name);
        var gate = new SmbusKillGate();
        using var killRunning = new ManualResetEventSlim();
        using var appExited = new ManualResetEventSlim();
        var kill = Task.Factory.StartNew(
            () => SmbusMutexReclaimer.RunUnderLock(
                name,
                "MSI Center",
                TimeSpan.FromSeconds(1),
                () =>
                {
                    killRunning.Set();
                    Assert.True(appExited.Wait(TimeSpan.FromSeconds(10)));
                },
                gate: gate),
            TaskCreationOptions.LongRunning);
        Assert.True(killRunning.Wait(TimeSpan.FromSeconds(5)));
        Assert.False(FreeForAnotherThread(name));

        gate.BeginShutdown();
        gate.WaitForMutexRelease();

        Assert.True(FreeForAnotherThread(name, TimeSpan.FromSeconds(5)));
        Assert.False(kill.IsCompleted);
        appExited.Set();
        Assert.True(await kill.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void A_kill_started_while_stopping_runs_without_taking_the_mutex()
    {
        var name = UniqueName();
        using var keep = new Mutex(false, name);
        var gate = new SmbusKillGate();
        gate.BeginShutdown();
        var freeDuringKill = false;

        var acquired = SmbusMutexReclaimer.RunUnderLock(
            name,
            "MSI Center",
            TimeSpan.FromSeconds(1),
            () => freeDuringKill = FreeForAnotherThread(name),
            gate: gate);

        Assert.False(acquired);
        Assert.True(freeDuringKill);
    }

    [Fact]
    public async Task A_stop_releases_every_held_caller_and_tells_it_not_to_start()
    {
        var gate = new SmbusKillGate();
        var blocking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.Blocking = () => blocking.TrySetResult();
        using var held = gate.Enter();
        var sync = Task.Run(() => gate.WaitIfActive(TimeSpan.FromSeconds(30)));
        var async = gate.WaitIfActiveAsync(TimeSpan.FromSeconds(30));
        await blocking.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(async.IsCompleted);

        gate.BeginShutdown();

        Assert.False(await sync.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(await async.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void A_caller_that_was_never_held_starts_even_while_stopping()
    {
        var gate = new SmbusKillGate();
        gate.BeginShutdown();

        Assert.True(gate.WaitIfActive());
    }

    [Theory]
    [InlineData(SmbusMutexReclaimer.Outcome.Clean)]
    [InlineData(SmbusMutexReclaimer.Outcome.NotPresent)]
    [InlineData(SmbusMutexReclaimer.Outcome.Reclaimed)]
    [InlineData(SmbusMutexReclaimer.Outcome.HeldByOther)]
    [InlineData(SmbusMutexReclaimer.Outcome.Failed)]
    internal void LogOutcome_with_summary_emits_one_info_line_per_outcome(SmbusMutexReclaimer.Outcome outcome)
    {
        var tracker = new SmbusHolderTracker(() => 1000);
        var infos = new List<string>();
        var warns = new List<string>();

        SmbusMutexReclaimer.LogOutcome(
            "after conflict kill (msi-led-keeper)",
            outcome,
            logSummary: true,
            tracker,
            infos.Add,
            warns.Add);

        var line = Assert.Single(infos);
        Assert.StartsWith($"[smbus] after conflict kill (msi-led-keeper): {outcome}", line);
        if (outcome == SmbusMutexReclaimer.Outcome.Reclaimed)
        {
            Assert.Single(warns);
        }
        else
        {
            Assert.Empty(warns);
        }
    }

    [Theory]
    [InlineData(SmbusMutexReclaimer.Outcome.Clean)]
    [InlineData(SmbusMutexReclaimer.Outcome.NotPresent)]
    internal void LogOutcome_without_summary_emits_no_log_lines_for_clean_boot_path(SmbusMutexReclaimer.Outcome outcome)
    {
        var tracker = new SmbusHolderTracker(() => 1000);
        var infos = new List<string>();
        var warns = new List<string>();

        SmbusMutexReclaimer.LogOutcome(
            "before OpenRGB spawn",
            outcome,
            logSummary: false,
            tracker,
            infos.Add,
            warns.Add);

        Assert.Empty(infos);
        Assert.Empty(warns);
    }
}
