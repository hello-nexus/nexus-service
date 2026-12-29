using System.IO;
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

    [Fact]
    public void CopyCapped_PastTheCapKeepsThePrefix_WhenPartialIsAllowed()
    {
        var data = new byte[1000];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = (byte)i;
        }
        using var buffer = new MemoryStream();

        var result = LinuxClipboardSurface.CopyCapped(new MemoryStream(data), buffer, 300, allowPartial: true);

        Assert.Equal(LinuxClipboardSurface.CapResult.Truncated, result);
        Assert.Equal(data[..300], buffer.ToArray());
    }

    [Fact]
    public void CopyCapped_PastTheCapOverflows_WhenPartialIsNotAllowed()
    {
        using var buffer = new MemoryStream();
        Assert.Equal(LinuxClipboardSurface.CapResult.Overflow, LinuxClipboardSurface.CopyCapped(new MemoryStream(new byte[1000]), buffer, 300, allowPartial: false));
        using var small = new MemoryStream();
        Assert.Equal(LinuxClipboardSurface.CapResult.Complete, LinuxClipboardSurface.CopyCapped(new MemoryStream(new byte[100]), small, 300, allowPartial: false));
    }

    [Fact]
    public void BuildFingerprint_BackToBackLargeCopiesWithTheSameTypes_DifferByPrefix()
    {
        var types = new[] { "TARGETS", "image/png" };
        var a = LinuxClipboardSurface.BuildFingerprint(types, null, new byte[] { 1, 2, 3 });
        var b = LinuxClipboardSurface.BuildFingerprint(types, null, new byte[] { 9, 9, 9 });
        var empty = LinuxClipboardSurface.BuildFingerprint(types, null, null);

        Assert.NotEqual(a, b);
        Assert.NotEqual(a, empty);
    }

    [Fact]
    public void BuildFingerprint_IgnoresTypeOrder_AndFoldsTheTimestampAndTheContentPrefix()
    {
        var stamp = new byte[] { 5, 0, 0, 0 };
        var first = LinuxClipboardSurface.BuildFingerprint(new[] { "b", "a" }, stamp, new byte[] { 1 });
        var same = LinuxClipboardSurface.BuildFingerprint(new[] { "a", "b" }, stamp, new byte[] { 1 });
        var newStamp = LinuxClipboardSurface.BuildFingerprint(new[] { "a", "b" }, new byte[] { 6, 0, 0, 0 }, new byte[] { 1 });
        var newContentSameStamp = LinuxClipboardSurface.BuildFingerprint(new[] { "a", "b" }, stamp, new byte[] { 2 });

        Assert.Equal(first, same);
        Assert.NotEqual(first, newStamp);
        Assert.NotEqual(first, newContentSameStamp);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(new byte[0], false)]
    [InlineData(new byte[] { 0, 0, 0, 0 }, false)]
    [InlineData(new byte[] { 0x30, 0x0a }, false)]
    [InlineData(new byte[] { 1, 0, 0, 0 }, true)]
    [InlineData(new byte[] { 0x31, 0x32, 0x0a }, true)]
    public void IsUsableStamp_RejectsEmptyAndZeroAnswers(byte[]? stamp, bool usable)
        => Assert.Equal(usable, LinuxClipboardSurface.IsUsableStamp(stamp));
}
