using System.Buffers.Binary;
using System.Text;
using Nexus.Service.Platform.Clipboard.History;
using Xunit;

namespace Nexus.Service.Tests.Clipboard;

public sealed class WindowsClipboardFormatsTests
{
    private static byte[] Dib24(int w, int h, bool bottomUp, byte[] topDownBgr)
    {
        var stride = ((w * 24) + 31) / 32 * 4;
        var dib = new byte[40 + stride * h];
        BinaryPrimitives.WriteInt32LittleEndian(dib, 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), w);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), bottomUp ? h : -h);
        BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(12), 1);
        BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(14), 24);
        for (var y = 0; y < h; y++)
        {
            var row = bottomUp ? h - 1 - y : y;
            for (var x = 0; x < w; x++)
            {
                Buffer.BlockCopy(topDownBgr, (y * w + x) * 3, dib, 40 + row * stride + x * 3, 3);
            }
        }
        return dib;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Dib24_ConvertsToTopDownOpaqueBgra_WithRowPadding(bool bottomUp)
    {
        // 3 px wide: rows are padded to 12 bytes.
        var pixels = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18 };
        var dib = Dib24(3, 2, bottomUp, pixels);

        var ok = WindowsClipboardFormats.TryDibToBgra(dib, out var bgra, out var w, out var h, out var useAlpha);

        Assert.True(ok);
        Assert.Equal((3, 2), (w, h));
        Assert.False(useAlpha);
        Assert.Equal(new byte[] { 1, 2, 3, 255, 4, 5, 6, 255, 7, 8, 9, 255, 10, 11, 12, 255, 13, 14, 15, 255, 16, 17, 18, 255 }, bgra);
    }

    [Fact]
    public void DibV5_RoundTripsThroughBuildAndParse_KeepingAlpha()
    {
        var bgra = new byte[] { 10, 20, 30, 128, 40, 50, 60, 255, 70, 80, 90, 0, 1, 2, 3, 200 };

        var dib = WindowsClipboardFormats.BuildDibV5(bgra, 2, 2);
        var ok = WindowsClipboardFormats.TryDibToBgra(dib, out var back, out var w, out var h, out var useAlpha);

        Assert.True(ok);
        Assert.Equal((2, 2), (w, h));
        Assert.True(useAlpha);
        Assert.Equal(bgra, back);
    }

    [Fact]
    public void Dib32WithPlainHeader_TreatsAlphaAsOpaque()
    {
        // CF_DIB 32 bpp alpha is unreliable: zeros there must not make a screenshot transparent.
        var dib = new byte[40 + 4];
        BinaryPrimitives.WriteInt32LittleEndian(dib, 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), 1);
        BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(14), 32);
        dib[40] = 9;
        dib[41] = 8;
        dib[42] = 7;

        Assert.True(WindowsClipboardFormats.TryDibToBgra(dib, out var bgra, out _, out _, out var useAlpha));

        Assert.False(useAlpha);
        Assert.Equal(new byte[] { 9, 8, 7, 255 }, bgra);
    }

    [Fact]
    public void PaletteAndTruncatedDibs_AreRejected()
    {
        var palette = new byte[44];
        BinaryPrimitives.WriteInt32LittleEndian(palette, 40);
        BinaryPrimitives.WriteInt32LittleEndian(palette.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(palette.AsSpan(8), 1);
        BinaryPrimitives.WriteInt16LittleEndian(palette.AsSpan(14), 8);
        var truncated = Dib24(4, 4, true, new byte[48])[..60];

        Assert.False(WindowsClipboardFormats.TryDibToBgra(palette, out _, out _, out _, out _));
        Assert.False(WindowsClipboardFormats.TryDibToBgra(truncated, out _, out _, out _, out _));
        Assert.False(WindowsClipboardFormats.TryDibToBgra(new byte[10], out _, out _, out _, out _));
    }

    [Fact]
    public void DropFiles_RoundTripsWidePaths()
    {
        var paths = new[] { @"C:\Users\me\a b.txt", @"D:\data\\u00e9t\u00e9.png" };

        var data = WindowsClipboardFormats.BuildDropFiles(paths);

        Assert.Equal(paths, WindowsClipboardFormats.ParseDropFiles(data, 100));
    }

    [Theory]
    [InlineData(int.MaxValue, 1)]
    [InlineData(1, int.MaxValue)]
    [InlineData(46341, 46341)]
    [InlineData(100000, 100000)]
    public void Dib_WithHugeDeclaredSize_IsRejectedBeforeAnyAllocation(int width, int height)
    {
        var dib = new byte[40 + 64];
        BinaryPrimitives.WriteInt32LittleEndian(dib, 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), height);
        BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(12), 1);
        BinaryPrimitives.WriteInt16LittleEndian(dib.AsSpan(14), 32);

        Assert.False(WindowsClipboardFormats.TryDibToBgra(dib, out var bgra, out _, out _, out _));
        Assert.Empty(bgra);
    }

    [Fact]
    public void Dib_WithNegativeColorTableCount_IsRejected()
    {
        var dib = Dib24(2, 2, true, new byte[12]);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(32), int.MinValue);

        Assert.False(WindowsClipboardFormats.TryDibToBgra(dib, out _, out _, out _, out _));
    }

    [Fact]
    public void DropFiles_NarrowList_DecodesWithTheGivenAnsiEncoding()
    {
        var path = "C:\\caf\u00e9.txt";
        var ansi = Encoding.Latin1;
        var body = ansi.GetBytes(path + "\0\0");
        var data = new byte[20 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(data, 20);
        Buffer.BlockCopy(body, 0, data, 20, body.Length);

        Assert.Equal(new[] { path }, WindowsClipboardFormats.ParseDropFiles(data, 10, ansi));
    }

    [Fact]
    public void DropFiles_RespectsMaxAndIgnoresMalformedInput()
    {
        var data = WindowsClipboardFormats.BuildDropFiles(new[] { "a", "b", "c" });

        Assert.Equal(2, WindowsClipboardFormats.ParseDropFiles(data, 2).Count);
        Assert.Empty(WindowsClipboardFormats.ParseDropFiles(new byte[5], 10));
    }

    [Fact]
    public void TrimPng_CutsAtIendChunk()
    {
        var png = ClipboardImageCodec.FromBgra(new byte[4 * 4 * 4], 4, 4, useAlpha: false)!.Png!;
        var padded = png.Concat(new byte[37]).ToArray();

        Assert.Equal(png, WindowsClipboardFormats.TrimPng(padded));
    }
}
