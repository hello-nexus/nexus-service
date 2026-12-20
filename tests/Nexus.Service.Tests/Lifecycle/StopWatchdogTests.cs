using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using Nexus.Service.Lifecycle;
using Xunit;

namespace Nexus.Service.Tests.Lifecycle;

public sealed class StopWatchdogTests
{
    [Fact]
    public void Deadline_IsTheTeardownBudgetOfTheStopKindPlusSlack()
    {
        Assert.Equal(HostShutdown.FastTeardownBudget + StopWatchdog.Slack, StopWatchdog.Deadline(osShutdown: false));
        Assert.Equal(HostShutdown.OsShutdownTeardownBudget + StopWatchdog.Slack, StopWatchdog.Deadline(osShutdown: true));
    }

    [Fact]
    public void Deadline_StaysWellInsideTheInstallerStopBound()
    {
        Assert.True(HostShutdown.FlashWaitBudget + StopWatchdog.Deadline(osShutdown: true) < HostShutdown.StopWaitBound);
    }

    [Fact]
    public void Arm_FiresAfterTheDeadline()
    {
        using var fired = new ManualResetEventSlim(false);

        using var handle = StopWatchdog.Arm(TimeSpan.FromMilliseconds(30), fired.Set);

        Assert.True(fired.Wait(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void Arm_DoesNotFireOnceDisposed()
    {
        using var fired = new ManualResetEventSlim(false);

        StopWatchdog.Arm(TimeSpan.FromMilliseconds(200), fired.Set).Dispose();

        Assert.False(fired.Wait(TimeSpan.FromMilliseconds(600)));
    }

    // The installer script mirrors these two values as milliseconds; a drift would
    // make the script wait for a different bound than the service enforces.
    [Fact]
    public void InstallerScript_MirrorsTheServiceBounds()
    {
        var script = File.ReadAllText(FindInstallerScript());

        Assert.Equal((long)HostShutdown.StopWaitBound.TotalMilliseconds, ReadMs(script, "StopWaitBoundMs"));
        Assert.Equal((long)HostShutdown.FlashWaitBudget.TotalMilliseconds, ReadMs(script, "FlashWaitBudgetMs"));
    }

    private static long ReadMs(string script, string name)
    {
        var m = Regex.Match(script, @"^\s*" + name + @"\s*=\s*(\d+)\s*;", RegexOptions.Multiline);
        Assert.True(m.Success, $"{name} not found in Nexus.iss");
        return long.Parse(m.Groups[1].Value);
    }

    private static string FindInstallerScript()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "installer", "Nexus.iss");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        throw new FileNotFoundException("installer/Nexus.iss not found above the test binaries");
    }
}
