using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Nexus.Service.Lifecycle;
using Xunit;

namespace Nexus.Service.Tests.Lifecycle;

public sealed class FlashShutdownWaitTests
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(5);

    [Fact]
    public async Task NoFlash_ReturnsImmediatelyWithoutLoggingOrPending()
    {
        var logs = new List<string>();
        var pending = 0;

        var ok = await FlashShutdownWait.WaitAsync(() => false, TimeSpan.FromSeconds(5), Poll, logs.Add, () => pending++);

        Assert.True(ok);
        Assert.Empty(logs);
        Assert.Equal(0, pending);
    }

    [Fact]
    public async Task FlashThatFinishes_WaitsUntilDone()
    {
        var logs = new List<string>();
        var pending = 0;
        var polls = 0;

        var ok = await FlashShutdownWait.WaitAsync(() => ++polls <= 5, TimeSpan.FromSeconds(5), Poll, logs.Add, () => pending++);

        Assert.True(ok);
        Assert.True(pending >= 3);
        Assert.Equal(2, logs.Count);
        Assert.Contains("waiting", logs[0]);
        Assert.Contains("finished", logs[1]);
    }

    [Fact]
    public async Task FlashThatNeverFinishes_ExpiresAndLogs()
    {
        var logs = new List<string>();

        var ok = await FlashShutdownWait.WaitAsync(() => true, TimeSpan.FromMilliseconds(50), Poll, logs.Add);

        Assert.False(ok);
        Assert.Equal(2, logs.Count);
        Assert.Contains("continuing shutdown", logs[1]);
    }

    [Fact]
    public void Budgets_CoverEveryDfuStepAndFitPreshutdown()
    {
        Assert.True(HostShutdown.FlashWaitBudget > Nexus.Service.Devices.Firmware.DfuUtil.DownloadTimeout * 3 + Nexus.Service.Devices.Firmware.DfuUtil.UploadTimeout * 2);
        Assert.True(HostShutdown.PreshutdownTimeout > HostShutdown.FlashWaitBudget + HostShutdown.OsShutdownTeardownBudget);
        Assert.Equal(TimeSpan.FromMilliseconds(1_500), HostShutdown.FastTeardownBudget);
        Assert.Equal(TimeSpan.FromMilliseconds(6_000), HostShutdown.OsShutdownTeardownBudget);
    }
}
