using Nexus.Service.Platform.Clipboard.History;
using Xunit;

namespace Nexus.Service.Tests.Clipboard;

public sealed class LinuxClipboardSurfaceTests
{
    [Fact]
    public void PickRead_PrefersFiles_ThenText_ThenPng()
    {
        Assert.Equal(('f', "text/uri-list"), LinuxClipboardSurface.PickRead(new[] { "text/plain", "text/uri-list", "image/png" }));
        Assert.Equal(('t', "text/plain;charset=utf-8"), LinuxClipboardSurface.PickRead(new[] { "image/png", "text/plain;charset=utf-8", "text/plain" }));
        Assert.Equal(('t', "UTF8_STRING"), LinuxClipboardSurface.PickRead(new[] { "TARGETS", "UTF8_STRING" }));
        Assert.Equal(('i', "image/png"), LinuxClipboardSurface.PickRead(new[] { "image/png", "text/html" }));
        Assert.Null(LinuxClipboardSurface.PickRead(new[] { "text/html", "image/bmp" }));
    }

    [Fact]
    public void ParseUriList_KeepsLocalFilesDecoded_AndSkipsCommentsAndOtherSchemes()
    {
        var text = "# comment\r\nfile:///home/me/My%20Doc.txt\r\nhttps://example.com/x\r\nfile:///tmp/a\r\n";

        var paths = LinuxClipboardSurface.ParseUriList(text, 10);

        Assert.Equal(new[] { "/home/me/My Doc.txt", "/tmp/a" }, paths);
    }

    [Fact]
    public void ParseUriList_StopsAtTheMax()
    {
        Assert.Single(LinuxClipboardSurface.ParseUriList("file:///a\nfile:///b\n", 1));
    }

    [Fact]
    public void Surface_WithoutTools_ReportsUnsupportedAndNeverThrows()
    {
        using var surface = new LinuxClipboardSurface();

        // On a host with no display session (CI, headless) the backend is None; on a desktop this still must not throw.
        _ = surface.IsSupported;
        if (!surface.IsSupported)
        {
            Assert.Null(surface.Read());
            Assert.Equal(-1, surface.Write(Content.Text("x")));
        }
    }
}
