using System;
using Nexus.Service.Peripherals.JpegPanels;
using SkiaSharp;

namespace Nexus.Service.Peripherals.CorsairLink;

/// <summary>Re-encodes a JPEG at another quality so the bytes on the wire differ from the original.</summary>
internal static class JpegRequality
{
    /// <summary>Null when the input does not decode.</summary>
    internal static byte[]? Reencode(ReadOnlySpan<byte> jpeg, int quality)
    {
        try
        {
            return ReencodeCore(jpeg, quality);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static byte[]? ReencodeCore(ReadOnlySpan<byte> jpeg, int quality)
    {
        using var data = SKData.CreateCopy(jpeg);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
        {
            return null;
        }
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var bitmap = new SKBitmap(info);
        var result = codec.GetPixels(info, bitmap.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            return null;
        }
        using var encoder = new BgraJpegEncoder(info.Width, info.Height, quality);
        return encoder.Encode(bitmap.GetPixelSpan()).ToArray();
    }
}
