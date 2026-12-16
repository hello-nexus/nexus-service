using Nexus.Service.Platform.Clipboard.History;
using Xunit;

namespace Nexus.Service.Tests.Clipboard;

public sealed class MacClipboardSurfaceTests
{
    [Theory]
    [InlineData("file:///.file/id=6571367.346172056", true)]
    [InlineData("file:///.file/id=1.2/", true)]
    [InlineData("file:///Users/me/a%20b.jar", false)]
    [InlineData("file:///Users/me/.file/id=1.2", false)]
    public void IsFileReferenceUrl_MatchesOnlyFinderReferenceIds(string url, bool expected)
        => Assert.Equal(expected, MacClipboardSurface.IsFileReferenceUrl(new Uri(url)));
}
