using System;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Lifecycle;
using Xunit;

namespace Nexus.Service.Tests.Lifecycle;

public class UserSessionReadinessTests
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);

    [Fact]
    public async Task Returns_at_once_when_ready()
    {
        var delays = 0;
        var ok = await UserSessionReadiness.WaitUntilAsync(() => true, TimeSpan.FromSeconds(20), Poll, default,
            (_, _) => { delays++; return Task.CompletedTask; }, () => 0);
        Assert.True(ok);
        Assert.Equal(0, delays);
    }

    [Fact]
    public async Task Waits_until_the_signal_appears()
    {
        long now = 0;
        var polls = 0;
        var ok = await UserSessionReadiness.WaitUntilAsync(() => ++polls > 3, TimeSpan.FromSeconds(20), Poll, default,
            (d, _) => { now += (long)d.TotalMilliseconds; return Task.CompletedTask; }, () => now);
        Assert.True(ok);
        Assert.Equal(750, now);
    }

    [Fact]
    public async Task Gives_up_at_the_timeout()
    {
        long now = 0;
        var ok = await UserSessionReadiness.WaitUntilAsync(() => false, TimeSpan.FromSeconds(2), Poll, default,
            (d, _) => { now += (long)d.TotalMilliseconds; return Task.CompletedTask; }, () => now);
        Assert.False(ok);
        Assert.Equal(2000, now);
    }

    [Fact]
    public async Task Cancellation_ends_the_wait_without_blocking_or_throwing()
    {
        using var cts = new CancellationTokenSource();
        var ok = await UserSessionReadiness.WaitUntilAsync(() => false, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1), cts.Token,
            (_, ct) => { cts.Cancel(); return Task.FromCanceled(ct); }, () => 0);
        Assert.False(ok);
    }

    [Fact]
    public void LogonAge_is_the_gap_between_the_two_clocks()
    {
        Assert.Equal(TimeSpan.FromSeconds(3), UserSessionReadiness.LogonAge(1_000, 1_000 + TimeSpan.FromSeconds(3).Ticks));
        Assert.Null(UserSessionReadiness.LogonAge(0, 5_000));
        Assert.Null(UserSessionReadiness.LogonAge(9_000, 5_000));
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(59, true)]
    [InlineData(60, false)]
    [InlineData(3600, false)]
    public void Only_a_recent_logon_is_waited_for(int ageSeconds, bool wait)
    {
        Assert.Equal(wait, UserSessionReadiness.ShouldWait(TimeSpan.FromSeconds(ageSeconds), UserSessionReadiness.RecentLogon));
    }

    [Fact]
    public void An_unknown_logon_age_is_not_waited_for_unless_a_logon_is_known_to_be_in_progress()
    {
        Assert.False(UserSessionReadiness.ShouldWait(null, UserSessionReadiness.RecentLogon));
        Assert.True(UserSessionReadiness.ShouldWait(null, UserSessionReadiness.RecentLogon, assumeRecentWhenUnknown: true));
        Assert.False(UserSessionReadiness.ShouldWait(TimeSpan.FromMinutes(5), UserSessionReadiness.RecentLogon, assumeRecentWhenUnknown: true));
    }

    [Theory]
    [InlineData(null, "explorer")]
    [InlineData("", "explorer")]
    [InlineData("explorer.exe", "explorer")]
    [InlineData("C:\\Windows\\explorer.exe", "explorer")]
    [InlineData("\"C:\\Program Files\\Shell\\MyShell.exe\" /flag", "MyShell")]
    [InlineData("kiosk.exe --fullscreen", "kiosk")]
    public void Shell_process_name_comes_from_the_winlogon_value(string? value, string expected)
    {
        Assert.Equal(expected, UserSessionReadiness.ShellProcessName(value));
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, true, false)]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, true, true)]
    public void The_shell_is_ready_when_it_runs_or_userinit_came_and_went(bool shell, bool userinit, bool seenBefore, bool expected)
    {
        var seen = seenBefore;
        Assert.Equal(expected, UserSessionReadiness.ShellReady(shell, userinit, ref seen));
    }
}
