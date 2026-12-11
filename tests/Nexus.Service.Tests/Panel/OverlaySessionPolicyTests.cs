using Nexus.Service.Panel;
using Xunit;

namespace Nexus.Service.Tests.Panel;

public sealed class OverlaySessionPolicyTests
{
    [Theory]
    [InlineData(1, 1, true)]
    [InlineData(2, 1, false)]
    [InlineData(null, 1, false)]
    [InlineData(1, -1, false)]
    public void IsInConsole(int? host, int console, bool expected)
        => Assert.Equal(expected, OverlaySessionPolicy.IsInConsole(host, console));

    [Theory]
    [InlineData(1, 1, OverlaySessionAction.Keep)]
    [InlineData(2, 1, OverlaySessionAction.Restart)]
    [InlineData(null, 1, OverlaySessionAction.Start)]
    [InlineData(2, -1, OverlaySessionAction.Keep)]
    [InlineData(null, -1, OverlaySessionAction.Keep)]
    public void Decide(int? host, int console, OverlaySessionAction expected)
        => Assert.Equal(expected, OverlaySessionPolicy.Decide(host, console));

    [Theory]
    // A different user owns the console: reap.
    [InlineData(1, 2, "alice", "bob", true)]
    [InlineData(1, 2, "", "bob", true)]
    // Console at the logon screen: keep.
    [InlineData(1, 2, "alice", "", false)]
    [InlineData(1, 2, "alice", null, false)]
    // The user now at the console owns the host (their own remote session): keep.
    [InlineData(1, 2, "Alice", "alice", false)]
    // Same session or no console: keep.
    [InlineData(2, 2, "bob", "bob", false)]
    [InlineData(1, -1, "alice", "bob", false)]
    public void ShouldReap(int host, int console, string? hostUser, string? consoleUser, bool expected)
        => Assert.Equal(expected, OverlaySessionPolicy.ShouldReap(host, console, hostUser, consoleUser));

    [Theory]
    // The console session's overlay owns the stream.
    [InlineData(3, 3, "poppy", "poppy", true)]
    // An overlay left in the session of a user switched away from does not.
    [InlineData(2, 3, "steve", "poppy", false)]
    // The console user's own session reached another way (remote desktop) keeps its stream, as its host is kept.
    [InlineData(2, 3, "Poppy", "poppy", true)]
    // The console at the logon screen has no user, so nobody else is displaced.
    [InlineData(2, 3, "steve", "", true)]
    // Caller or console unknown: allowed, so a failed lookup never strands a working overlay.
    [InlineData(null, 3, "steve", "poppy", true)]
    [InlineData(2, -1, "steve", "poppy", true)]
    public void MayOwnStream(int? caller, int console, string callerUser, string consoleUser, bool expected)
        => Assert.Equal(expected, OverlaySessionPolicy.MayOwnStream(caller, console, s => s == console ? consoleUser : callerUser));

    [Fact]
    public void SelectForeignHostsStopsATrayOverlayOfTheUserSwitchedAwayFrom()
    {
        var users = new System.Collections.Generic.Dictionary<int, string> { [2] = "steve", [5] = "poppy" };
        var hosts = new[] { (Pid: 100, Session: 2), (Pid: 200, Session: 5) };

        var doomed = OverlaySessionPolicy.SelectForeignHosts(hosts, 5, s => users.GetValueOrDefault(s));

        Assert.Equal(new[] { 100 }, doomed);
    }

    [Fact]
    public void SelectForeignHostsKeepsEveryHostWhenTheConsoleHasNoUserOrNoSession()
    {
        var users = new System.Collections.Generic.Dictionary<int, string> { [2] = "steve" };
        var hosts = new[] { (Pid: 100, Session: 2) };

        Assert.Empty(OverlaySessionPolicy.SelectForeignHosts(hosts, 1, s => users.GetValueOrDefault(s)));
        Assert.Empty(OverlaySessionPolicy.SelectForeignHosts(hosts, -1, s => users.GetValueOrDefault(s)));
    }
}
