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
}
