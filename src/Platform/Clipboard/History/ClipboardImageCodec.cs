using System;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Nexus.Service.Platform.Clipboard.History;

/// <summary>
/// Pixels to the compressed PNG the history keeps, plus the small thumbnail the
/// widget shows. Skia raster only; no GDI+ / System.Drawing so it stays AOT-safe
/// and identical across platforms.
/// </summary>
internal static class ClipboardImageCodec
{
    /// <summary>Per-image cap on the compressed bytes; larger keeps a thumbnail-only entry.</summary>
    public const int MaxImageBytes = 20 * 1024 * 1024;

    public const int ThumbnailEdge = 256;

    /// <summary>Decode ceiling, so a pathological bitmap cannot exhaust memory before the byte cap applies.</summary>
    internal const long MaxPixels = 64L * 1024 * 1024;

    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    /// <summary>
    /// Builds image content from top-down BGRA pixels (<paramref name="width"/> * 4 bytes per row).
    /// With <paramref name="useAlpha"/> false the alpha bytes are ignored: CF_DIB 32-bit alpha is
    /// unreliable and would otherwise turn opaque screenshots transparent.
    /// </summary>
    public static ImageContent? FromBgra(byte[] bgra, int width, int height, bool useAlpha, int maxImageBytes = MaxImageBytes)
    {
        if (width <= 0 || height <= 0 || (long)width * height > MaxPixels || bgra.Length < (long)width * height * 4)
        {
            return null;
        }
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, useAlpha ? SKAlphaType.Unpremul : SKAlphaType.Opaque);
        using var bitmap = new SKBitmap(info);
        Marshal.Copy(bgra, 0, bitmap.GetPixels(), width * height * 4);
        return FromBitmap(bitmap, null, maxImageBytes);
    }

    /// <summary>Builds image content from an encoded image (PNG kept as-is; anything else re-encoded). Null when undecodable.</summary>
    public static ImageContent? FromEncoded(byte[] encoded, int maxImageBytes = MaxImageBytes)
    {
        try
        {
            using var bitmap = Decode(encoded, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            return bitmap is null ? null : FromBitmap(bitmap, IsPng(encoded) ? encoded : null, maxImageBytes);
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[clipboard-history] image decode failed: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>Decodes PNG bytes to top-down non-premultiplied BGRA. Null when undecodable.</summary>
    public static byte[]? DecodeToBgra(byte[] png, out int width, out int height)
    {
        width = 0;
        height = 0;
        try
        {
            using var bitmap = Decode(png, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            if (bitmap is null)
            {
                return null;
            }
            width = bitmap.Width;
            height = bitmap.Height;
            var bytes = new byte[width * height * 4];
            Marshal.Copy(bitmap.GetPixels(), bytes, 0, bytes.Length);
            return bytes;
        }
        catch
        {
            return null;
        }
    }

    private static SKBitmap? Decode(byte[] encoded, SKColorType colorType, SKAlphaType alphaType)
    {
        using var data = SKData.CreateCopy(encoded);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0 || (long)codec.Info.Width * codec.Info.Height > MaxPixels)
        {
            return null;
        }
        var bitmap = new SKBitmap(new SKImageInfo(codec.Info.Width, codec.Info.Height, colorType, alphaType));
        if (bitmap.GetPixels() != IntPtr.Zero
            && codec.GetPixels(bitmap.Info, bitmap.GetPixels()) is SKCodecResult.Success or SKCodecResult.IncompleteInput)
        {
            return bitmap;
        }
        bitmap.Dispose();
        return null;
    }

    public static bool IsPng(ReadOnlySpan<byte> data) => data.Length > PngSignature.Length && data[..PngSignature.Length].SequenceEqual(PngSignature);

    private static ImageContent? FromBitmap(SKBitmap bitmap, byte[]? existingPng, int maxImageBytes)
    {
        var png = existingPng ?? EncodePng(bitmap);
        var thumbnail = Thumbnail(bitmap);
        if (png is null || thumbnail is null)
        {
            return null;
        }
        var hash = ClipboardHash.Of(png);
        var tooLarge = png.Length > maxImageBytes;
        return new ImageContent(bitmap.Width, bitmap.Height, tooLarge ? null : png, thumbnail, tooLarge, hash);
    }

    private static byte[]? EncodePng(SKBitmap bitmap)
    {
        using var pixmap = bitmap.PeekPixels();
        using var data = pixmap.Encode(SKPngEncoderOptions.Default);
        return data?.ToArray();
    }

    private static byte[]? Thumbnail(SKBitmap bitmap)
    {
        var longEdge = Math.Max(bitmap.Width, bitmap.Height);
        if (longEdge <= ThumbnailEdge)
        {
            return EncodePng(bitmap);
        }
        var scale = (double)ThumbnailEdge / longEdge;
        var w = Math.Max(1, (int)Math.Round(bitmap.Width * scale));
        var h = Math.Max(1, (int)Math.Round(bitmap.Height * scale));
        using var scaled = bitmap.Resize(new SKImageInfo(w, h, bitmap.ColorType, bitmap.AlphaType), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        return scaled is null ? null : EncodePng(scaled);
    }
}
