using Nexus.Service.Platform.Clipboard.History;
using Xunit;

namespace Nexus.Service.Tests.Clipboard;

public sealed class ClipboardImageCodecTests
{
    private static byte[] Gradient(int w, int h)
    {
        var bgra = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var i = (y * w + x) * 4;
                bgra[i] = (byte)(x * 255 / Math.Max(1, w - 1));
                bgra[i + 1] = (byte)(y * 255 / Math.Max(1, h - 1));
                bgra[i + 2] = 40;
                bgra[i + 3] = 255;
            }
        }
        return bgra;
    }

    [Fact]
    public void FromBgra_StoresPng_AndThumbnailWithin256OnTheLongEdge()
    {
        var image = ClipboardImageCodec.FromBgra(Gradient(1000, 500), 1000, 500, useAlpha: false);

        Assert.NotNull(image);
        Assert.False(image!.TooLarge);
        Assert.Equal((1000, 500), (image.Width, image.Height));
        Assert.True(ClipboardImageCodec.IsPng(image.Png!));
        var thumb = ClipboardImageCodec.DecodeToBgra(image.Thumbnail, out var tw, out var th);
        Assert.NotNull(thumb);
        Assert.Equal((256, 128), (tw, th));
    }

    [Fact]
    public void FromBgra_SmallImage_ThumbnailKeepsItsSize()
    {
        var image = ClipboardImageCodec.FromBgra(Gradient(20, 10), 20, 10, useAlpha: false);

        ClipboardImageCodec.DecodeToBgra(image!.Thumbnail, out var tw, out var th);
        Assert.Equal((20, 10), (tw, th));
    }

    [Fact]
    public void FromBgra_OverTheByteCap_KeepsThumbnailOnly()
    {
        var image = ClipboardImageCodec.FromBgra(Gradient(64, 64), 64, 64, useAlpha: false, maxImageBytes: 16);

        Assert.NotNull(image);
        Assert.True(image!.TooLarge);
        Assert.Null(image.Png);
        Assert.NotEmpty(image.Thumbnail);
        Assert.Equal(image.Thumbnail.Length, image.ByteSize);
    }

    [Fact]
    public void Png_RoundTripsThroughDecode()
    {
        var source = Gradient(16, 8);
        var image = ClipboardImageCodec.FromBgra(source, 16, 8, useAlpha: false);

        var back = ClipboardImageCodec.DecodeToBgra(image!.Png!, out var w, out var h);

        Assert.Equal((16, 8), (w, h));
        Assert.Equal(source, back);
    }

    [Fact]
    public void FromEncoded_KeepsPngBytes_AndSameImageHashesEqual()
    {
        var png = ClipboardImageCodec.FromBgra(Gradient(10, 10), 10, 10, useAlpha: false)!.Png!;

        var a = ClipboardImageCodec.FromEncoded(png);
        var b = ClipboardImageCodec.FromEncoded(png);

        Assert.Equal(png, a!.Png);
        Assert.Equal(a.Key, b!.Key);
    }

    [Fact]
    public void FromEncoded_Garbage_IsNull()
    {
        Assert.Null(ClipboardImageCodec.FromEncoded(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }));
    }

    [Fact]
    public void FromBgra_RejectsBadDimensions()
    {
        Assert.Null(ClipboardImageCodec.FromBgra(new byte[4], 0, 1, useAlpha: false));
        Assert.Null(ClipboardImageCodec.FromBgra(new byte[4], 4, 4, useAlpha: false));
    }
}
