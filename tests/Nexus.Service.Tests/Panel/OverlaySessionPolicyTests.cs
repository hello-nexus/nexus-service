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
}
