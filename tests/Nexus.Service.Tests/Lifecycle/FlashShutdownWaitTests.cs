using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Nexus.Service.Devices.Firmware;
using Nexus.Service.Lifecycle;
using Xunit;

namespace Nexus.Service.Tests.Lifecycle;

public sealed class FlashShutdownWaitTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(5);

    [Fact]
    public async Task NoFlash_ReturnsImmediatelyWithoutLoggingOrPending()
    {
        var gate = new FlashGate();
        var logs = new List<string>();
        var pending = 0;

        var ok = await FlashShutdownWait.WaitAsync(gate, TimeSpan.FromSeconds(5), Tick, logs.Add, () => pending++);

        Assert.True(ok);
        Assert.Empty(logs);
        Assert.Equal(0, pending);
    }

    [Fact]
    public async Task FlashThatFinishes_WaitsUntilDone()
    {
        var gate = new FlashGate();
        Assert.True(gate.TryAcquire(out _));
        var logs = new List<string>();
        var pending = 0;

        var wait = FlashShutdownWait.WaitAsync(gate, TimeSpan.FromSeconds(10), Tick, logs.Add, () => pending++);
        Assert.False(wait.IsCompleted);
        gate.Release();

        Assert.True(await wait);
        Assert.True(pending >= 1);
        Assert.Equal(2, logs.Count);
        Assert.Contains("waiting", logs[0]);
        Assert.Contains("finished", logs[1]);
    }

    [Fact]
    public async Task FlashThatNeverFinishes_ExpiresAndLogs()
    {
        var gate = new FlashGate();
        Assert.True(gate.TryAcquire(out _));
        var logs = new List<string>();

        var ok = await FlashShutdownWait.WaitAsync(gate, TimeSpan.FromMilliseconds(50), Tick, logs.Add);

        Assert.False(ok);
        Assert.Equal(2, logs.Count);
        Assert.Contains("continuing shutdown", logs[1]);
    }

    [Fact]
    public async Task ShutdownLatch_RefusesANewFlash()
    {
        var gate = new FlashGate();

        await FlashShutdownWait.WaitAsync(gate, TimeSpan.FromSeconds(1), Tick, _ => { });

        Assert.False(gate.TryAcquire(out var error));
        Assert.Contains("shutting down", error);
        Assert.False(gate.IsFlashing);
    }

    [Fact]
    public async Task ShutdownLatch_DoesNotStopTheRunningFlashFromReleasing()
    {
        var gate = new FlashGate();
        Assert.True(gate.TryAcquire(out _));

        var wait = FlashShutdownWait.WaitAsync(gate, TimeSpan.FromSeconds(10), Tick, _ => { });
        Assert.False(gate.TryAcquire(out _));
        gate.Release();

        Assert.True(await wait);
        Assert.False(gate.TryAcquire(out _));
    }

    [Fact]
    public void Budgets_FitPreshutdownAndKeepTeardownCaps()
    {
        Assert.Equal(TimeSpan.FromMinutes(3), HostShutdown.FlashWaitBudget);
        Assert.True(HostShutdown.StopWaitBound > HostShutdown.FlashWaitBudget + HostShutdown.OsShutdownTeardownBudget);
        Assert.Equal(HostShutdown.StopWaitBound, HostShutdown.PreshutdownTimeout);
        Assert.Equal(TimeSpan.FromMilliseconds(4_000), HostShutdown.FastTeardownBudget);
        Assert.Equal(TimeSpan.FromMilliseconds(6_000), HostShutdown.OsShutdownTeardownBudget);
    }
}
