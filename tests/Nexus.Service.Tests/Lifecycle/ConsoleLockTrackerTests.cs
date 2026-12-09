using System.Collections.Generic;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting;
using Xunit;

namespace Nexus.Service.Tests.Lifecycle;

public sealed class ConsoleLockTrackerTests
{
    private const uint Disconnect = 0x2;

    private sealed class Rig
    {
        public int Console = 2;
        public bool? ConsoleLocked = false;
        public readonly List<bool> Raised = new();
        public readonly LcdLockState Lcd = new();
        public readonly ConsoleLockTracker Tracker;

        public Rig()
        {
            Tracker = new ConsoleLockTracker(() => Console, () => ConsoleLocked, locked =>
            {
                Raised.Add(locked);
                Lcd.Set(locked);
            });
        }

        public void Event(uint type, int session) => Tracker.OnSessionEvent(type, session);
    }

    [Fact]
    public void LockAtTheConsoleSleepsAndUnlockWakes()
    {
        var rig = new Rig();
        rig.Event(ConsoleLockTracker.SessionLock, 2);
        Assert.True(rig.Lcd.IsLocked);
        rig.Event(ConsoleLockTracker.SessionUnlock, 2);
        Assert.False(rig.Lcd.IsLocked);
        Assert.Equal(new[] { true, false }, rig.Raised);
    }

    [Fact]
    public void LockThenLogonOfAnotherUserWakes()
    {
        // Switch user: session 2 locks at the console, then Poppy logs on in session 3.
        var rig = new Rig();
        rig.Event(ConsoleLockTracker.SessionLock, 2);
        Assert.True(rig.Lcd.IsLocked);
        rig.Console = 3;
        rig.ConsoleLocked = false;
        rig.Event(Disconnect, 2);
        rig.Event(ConsoleLockTracker.ConsoleConnect, 3);
        rig.Event(ConsoleLockTracker.SessionLogon, 3);
        Assert.False(rig.Lcd.IsLocked);
    }

    [Fact]
    public void LogonWithAnUnreadableStateCountsAsUnlocked()
    {
        var rig = new Rig();
        rig.Event(ConsoleLockTracker.SessionLock, 2);
        rig.Console = 5;
        rig.ConsoleLocked = null;
        rig.Event(ConsoleLockTracker.SessionLogon, 5);
        Assert.False(rig.Lcd.IsLocked);
    }

    [Fact]
    public void LockOfASessionThatIsNotAtTheConsoleDoesNotSleep()
    {
        // The console moved to session 5 before session 2's lock arrived.
        var rig = new Rig { Console = 5 };
        rig.Event(ConsoleLockTracker.SessionLock, 2);
        Assert.False(rig.Lcd.IsLocked);
        Assert.Empty(rig.Raised);
    }

    [Fact]
    public void UnlockOfASessionThatIsNotAtTheConsoleKeepsTheLock()
    {
        var rig = new Rig();
        rig.Event(ConsoleLockTracker.SessionLock, 2);
        rig.Event(ConsoleLockTracker.SessionUnlock, 3);
        Assert.True(rig.Lcd.IsLocked);
    }

    [Fact]
    public void ReturningToALockedSessionSleepsUntilItUnlocks()
    {
        // The returning user's session reconnects to the console showing its lock screen.
        var rig = new Rig { Console = 2, ConsoleLocked = true };
        rig.Event(ConsoleLockTracker.ConsoleConnect, 2);
        Assert.True(rig.Lcd.IsLocked);
        rig.ConsoleLocked = false;
        rig.Event(ConsoleLockTracker.SessionUnlock, 2);
        Assert.False(rig.Lcd.IsLocked);
    }

    [Fact]
    public void ConsoleConnectWithAnUnreadableStateLeavesTheLockAlone()
    {
        var rig = new Rig();
        rig.Event(ConsoleLockTracker.SessionLock, 2);
        rig.ConsoleLocked = null;
        rig.Event(ConsoleLockTracker.ConsoleConnect, 1);
        Assert.True(rig.Lcd.IsLocked);
    }

    [Fact]
    public void RepeatedEventsRaiseOnlyChanges()
    {
        var rig = new Rig();
        rig.Event(ConsoleLockTracker.SessionLogon, 2);
        rig.Event(ConsoleLockTracker.SessionLock, 2);
        rig.Event(ConsoleLockTracker.SessionLock, 2);
        rig.ConsoleLocked = false;
        rig.Event(ConsoleLockTracker.SessionLogon, 2);
        rig.Event(ConsoleLockTracker.SessionLogon, 2);
        Assert.Equal(new[] { true, false }, rig.Raised);
    }

    [Fact]
    public void LockWithNoConsoleSessionStillApplies()
    {
        var rig = new Rig { Console = -1 };
        rig.Event(ConsoleLockTracker.SessionLock, 2);
        Assert.True(rig.Lcd.IsLocked);
    }

    [Fact]
    public void SleepSetWakesWhatTheLockPutToSleepWhenLogonClearsIt()
    {
        var rig = new Rig();
        var sleepSet = new LcdLockSleepSet(rig.Lcd);
        rig.Event(ConsoleLockTracker.SessionLock, 2);
        Assert.True(sleepSet.IsSleeping("titan", () => true));
        rig.Console = 3;
        rig.ConsoleLocked = false;
        rig.Event(ConsoleLockTracker.SessionLogon, 3);
        Assert.False(sleepSet.IsSleeping("titan", () => true));
    }

    [Fact]
    public void SeedRaisesALockThatPredatesTheService()
    {
        var rig = new Rig { ConsoleLocked = true };
        rig.Tracker.Seed();
        Assert.True(rig.Lcd.IsLocked);
        Assert.Equal(new[] { true }, rig.Raised);
    }

    [Fact]
    public void SeedOfAnUnlockedConsoleRaisesNothing()
    {
        var rig = new Rig();
        rig.Tracker.Seed();
        Assert.Empty(rig.Raised);
    }

    [Fact]
    public void SeedWithAnUnreadableStateChangesNothing()
    {
        var rig = new Rig();
        rig.Event(ConsoleLockTracker.SessionLock, 2);
        rig.ConsoleLocked = null;
        rig.Tracker.Seed();
        Assert.True(rig.Lcd.IsLocked);
    }

    [Fact]
    public void SeedFollowedByTheUnlockWakes()
    {
        var rig = new Rig { ConsoleLocked = true };
        rig.Tracker.Seed();
        rig.ConsoleLocked = false;
        rig.Event(ConsoleLockTracker.SessionUnlock, 2);
        Assert.False(rig.Lcd.IsLocked);
        Assert.Equal(new[] { true, false }, rig.Raised);
    }

    [Fact]
    public void SeedRaisesALockAnEarlierEventSetBeforeAnyoneSubscribed()
    {
        // The event set the flag and raised to nobody; the seed must still deliver the lock.
        var rig = new Rig();
        rig.Event(ConsoleLockTracker.SessionLock, 2);
        rig.Raised.Clear();
        rig.ConsoleLocked = true;
        rig.Tracker.Seed();
        Assert.Equal(new[] { true }, rig.Raised);
    }
}
