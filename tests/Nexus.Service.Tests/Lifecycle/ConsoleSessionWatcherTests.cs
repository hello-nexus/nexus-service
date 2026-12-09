using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Lifecycle;
using Xunit;

namespace Nexus.Service.Tests.Lifecycle;

public sealed class ConsoleSessionWatcherTests
{
    // Mirrors the real handler: the lock tracker plus a console-user resolver that reports a switch only when
    // the resolved account differs, as WindowsActiveSessionUserSource does.
    private sealed class Rig : IDisposable
    {
        public volatile int Console = 1;
        public volatile bool Locked;
        public int Switches;
        public int HandlerCalls;
        public readonly List<string> Reasons = new();
        public readonly List<bool> LockRaised = new();
        public readonly ConsoleSessionWatcher Watcher;
        private int _user = 1;

        public Rig()
        {
            var tracker = new ConsoleLockTracker(() => Console, () => Locked, locked => LockRaised.Add(locked));
            Watcher = new ConsoleSessionWatcher(() => Console, () => Locked, (type, session, why) =>
            {
                HandlerCalls++;
                Reasons.Add(why);
                tracker.OnSessionEvent(type, session);
                if (Console != _user)
                {
                    _user = Console;
                    Switches++;
                }
            });
            Watcher.Seed();
        }

        public void Dispose() => Watcher.Dispose();
    }

    [Fact]
    public void PollWithNoChangeCallsNothing()
    {
        using var rig = new Rig();
        rig.Watcher.Poll();
        rig.Watcher.Poll();
        Assert.Equal(0, rig.HandlerCalls);
    }

    [Fact]
    public void PollDetectsAConsoleChangeWithNoEventAndSwitchesOnce()
    {
        using var rig = new Rig();
        rig.Console = 2;
        rig.Watcher.Poll();
        rig.Watcher.Poll();
        Assert.Equal(1, rig.Switches);
        Assert.Equal(new[] { "poll: console changed" }, rig.Reasons);
    }

    [Fact]
    public void PollDetectsALockChangeAndRaisesOnce()
    {
        using var rig = new Rig();
        rig.Locked = true;
        rig.Watcher.Poll();
        rig.Watcher.Poll();
        Assert.Equal(new[] { "poll: lock changed" }, rig.Reasons);
        Assert.Equal(new[] { true }, rig.LockRaised);
        rig.Locked = false;
        rig.Watcher.Poll();
        Assert.Equal(new[] { true, false }, rig.LockRaised);
    }

    [Fact]
    public void EventThenPollForTheSameChangeSwitchesOnce()
    {
        using var rig = new Rig();
        rig.Console = 2;
        rig.Watcher.OnWtsEvent(ConsoleLockTracker.ConsoleConnect, 2);
        rig.Watcher.Poll();
        Assert.Equal(1, rig.Switches);
        Assert.Equal(1, rig.HandlerCalls);
    }

    [Fact]
    public void PollThenEventForTheSameChangeSwitchesOnce()
    {
        using var rig = new Rig();
        rig.Console = 2;
        rig.Watcher.Poll();
        rig.Watcher.OnWtsEvent(ConsoleLockTracker.ConsoleConnect, 2);
        Assert.Equal(1, rig.Switches);
    }

    [Fact]
    public async Task ConcurrentEventAndPollSwitchExactlyOnce()
    {
        for (var i = 0; i < 200; i++)
        {
            using var rig = new Rig();
            rig.Console = 2;
            using var barrier = new Barrier(2);
            var evt = Task.Run(() =>
            {
                barrier.SignalAndWait();
                rig.Watcher.OnWtsEvent(ConsoleLockTracker.ConsoleConnect, 2);
            });
            var poll = Task.Run(() =>
            {
                barrier.SignalAndWait();
                rig.Watcher.Poll();
            });
            await Task.WhenAll(evt, poll);
            Assert.Equal(1, rig.Switches);
        }
    }

    [Fact]
    public void DisposedWatcherDoesNoWork()
    {
        var rig = new Rig();
        rig.Watcher.Dispose();
        rig.Console = 2;
        rig.Watcher.Poll();
        rig.Watcher.OnWtsEvent(ConsoleLockTracker.ConsoleConnect, 2);
        Assert.Equal(0, rig.HandlerCalls);
    }

    [Fact]
    public async Task StartedTimerPollsUntilDisposed()
    {
        var rig = new Rig();
        rig.Watcher.Start(TimeSpan.FromMilliseconds(10));
        rig.Console = 2;
        for (var i = 0; i < 200 && rig.Switches == 0; i++)
        {
            await Task.Delay(10);
        }
        Assert.Equal(1, rig.Switches);
        rig.Watcher.Dispose();
        rig.Console = 3;
        await Task.Delay(60);
        Assert.Equal(1, rig.Switches);
    }
}
