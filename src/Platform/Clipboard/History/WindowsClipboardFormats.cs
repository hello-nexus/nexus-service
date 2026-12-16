using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace Nexus.Service.Platform.Clipboard.History;

/// <summary>
/// Pure byte-level parsers and builders for the Windows clipboard formats the
/// history reads and writes (CF_DIB / CF_DIBV5, CF_HDROP). No Win32 calls, so
/// they run, and are tested, on every platform.
/// </summary>
internal static class WindowsClipboardFormats
{
    private const int BiRgb = 0;
    private const int BiBitfields = 3;
    private const int BiAlphaBitfields = 6;
    private const int V5HeaderSize = 124;
    private const uint MaskRed = 0x00FF0000;
    private const uint MaskGreen = 0x0000FF00;
    private const uint MaskBlue = 0x000000FF;
    private const uint MaskAlpha = 0xFF000000;

    /// <summary>
    /// Converts a packed DIB (CF_DIB or CF_DIBV5 payload) to top-down BGRA. Handles 24 and 32 bpp
    /// BI_RGB / BI_BITFIELDS with the standard BGRA masks; anything else (palettes, 16 bpp, exotic masks) is false.
    /// <paramref name="useAlpha"/> is true only for a V5 32 bpp bitmap that declares an alpha mask and carries
    /// non-zero alpha; CF_DIB alpha is unreliable and treated as opaque.
    /// </summary>
    public static bool TryDibToBgra(ReadOnlySpan<byte> dib, out byte[] bgra, out int width, out int height, out bool useAlpha)
    {
        bgra = Array.Empty<byte>();
        width = 0;
        height = 0;
        useAlpha = false;
        if (dib.Length < 40)
        {
            return false;
        }
        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(dib);
        var w = BinaryPrimitives.ReadInt32LittleEndian(dib[4..]);
        var rawHeight = BinaryPrimitives.ReadInt32LittleEndian(dib[8..]);
        var bitCount = BinaryPrimitives.ReadInt16LittleEndian(dib[14..]);
        var compression = BinaryPrimitives.ReadInt32LittleEndian(dib[16..]);
        var clrUsed = BinaryPrimitives.ReadInt32LittleEndian(dib[32..]);
        if (headerSize < 40 || clrUsed < 0 || w <= 0 || rawHeight == 0 || rawHeight == int.MinValue || (bitCount != 24 && bitCount != 32))
        {
            return false;
        }
        if (compression is not (BiRgb or BiBitfields or BiAlphaBitfields))
        {
            return false;
        }
        var h = Math.Abs(rawHeight);
        // Sizes come from an untrusted header: check them in 64-bit math before any allocation or index.
        if ((long)w * h > ClipboardImageCodec.MaxPixels)
        {
            return false;
        }
        var bottomUp = rawHeight > 0;

        long offset = headerSize;
        uint alphaMask = 0;
        if (headerSize >= 108 && compression is BiBitfields or BiAlphaBitfields)
        {
            // V4/V5 carry the masks inside the header.
            if (dib.Length < 56
                || BinaryPrimitives.ReadUInt32LittleEndian(dib[40..]) != MaskRed
                || BinaryPrimitives.ReadUInt32LittleEndian(dib[44..]) != MaskGreen
                || BinaryPrimitives.ReadUInt32LittleEndian(dib[48..]) != MaskBlue)
            {
                return false;
            }
            alphaMask = BinaryPrimitives.ReadUInt32LittleEndian(dib[52..]);
        }
        else if (compression is BiBitfields or BiAlphaBitfields)
        {
            var maskBytes = compression == BiAlphaBitfields ? 16 : 12;
            if (headerSize == 40 && dib.Length >= 40 + maskBytes)
            {
                if (BinaryPrimitives.ReadUInt32LittleEndian(dib[40..]) != MaskRed
                    || BinaryPrimitives.ReadUInt32LittleEndian(dib[44..]) != MaskGreen
                    || BinaryPrimitives.ReadUInt32LittleEndian(dib[48..]) != MaskBlue)
                {
                    return false;
                }
            }
            offset += maskBytes;
        }
        if (clrUsed > 0)
        {
            offset += (long)clrUsed * 4;
        }

        var bytesPerPixel = bitCount / 8;
        var stride = (((long)w * bitCount) + 31) / 32 * 4;
        if (offset < 0 || stride * h + offset > dib.Length)
        {
            return false;
        }
        var start = (int)offset;
        var rowStride = (int)stride;

        var wantAlpha = bitCount == 32 && headerSize >= V5HeaderSize && alphaMask == MaskAlpha;
        var outBytes = new byte[(long)w * h * 4];
        var anyAlpha = false;
        for (var y = 0; y < h; y++)
        {
            var srcRow = start + (bottomUp ? h - 1 - y : y) * rowStride;
            var dstRow = y * w * 4;
            for (var x = 0; x < w; x++)
            {
                var s = srcRow + x * bytesPerPixel;
                var d = dstRow + x * 4;
                outBytes[d] = dib[s];
                outBytes[d + 1] = dib[s + 1];
                outBytes[d + 2] = dib[s + 2];
                var a = bitCount == 32 ? dib[s + 3] : (byte)255;
                outBytes[d + 3] = a;
                anyAlpha |= bitCount == 32 && a != 0;
            }
        }
        useAlpha = wantAlpha && anyAlpha;
        if (!useAlpha)
        {
            for (var i = 3; i < outBytes.Length; i += 4)
            {
                outBytes[i] = 255;
            }
        }
        bgra = outBytes;
        width = w;
        height = h;
        return true;
    }

    /// <summary>Builds a bottom-up 32 bpp CF_DIBV5 payload (sRGB, BGRA masks) from top-down BGRA pixels.</summary>
    public static byte[] BuildDibV5(byte[] bgra, int width, int height)
    {
        var imageSize = width * height * 4;
        var dib = new byte[V5HeaderSize + imageSize];
        var span = dib.AsSpan();
        BinaryPrimitives.WriteInt32LittleEndian(span, V5HeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], width);
        BinaryPrimitives.WriteInt32LittleEndian(span[8..], height);
        BinaryPrimitives.WriteInt16LittleEndian(span[12..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(span[14..], 32);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], BiBitfields);
        BinaryPrimitives.WriteInt32LittleEndian(span[20..], imageSize);
        BinaryPrimitives.WriteUInt32LittleEndian(span[40..], MaskRed);
        BinaryPrimitives.WriteUInt32LittleEndian(span[44..], MaskGreen);
        BinaryPrimitives.WriteUInt32LittleEndian(span[48..], MaskBlue);
        BinaryPrimitives.WriteUInt32LittleEndian(span[52..], MaskAlpha);
        // LCS_sRGB
        BinaryPrimitives.WriteUInt32LittleEndian(span[56..], 0x73524742);
        // LCS_GM_IMAGES
        BinaryPrimitives.WriteUInt32LittleEndian(span[108..], 4);
        var rowBytes = width * 4;
        for (var y = 0; y < height; y++)
        {
            Buffer.BlockCopy(bgra, y * rowBytes, dib, V5HeaderSize + (height - 1 - y) * rowBytes, rowBytes);
        }
        return dib;
    }

    /// <summary>Paths of a CF_HDROP DROPFILES payload; empty when malformed. A narrow list is decoded with <paramref name="ansi"/>, the system ANSI code page the caller resolves.</summary>
    public static List<string> ParseDropFiles(ReadOnlySpan<byte> data, int maxPaths, Encoding? ansi = null)
    {
        var paths = new List<string>();
        if (data.Length < 20)
        {
            return paths;
        }
        var start = BinaryPrimitives.ReadInt32LittleEndian(data);
        var wide = BinaryPrimitives.ReadInt32LittleEndian(data[16..]) != 0;
        if (start < 20 || start >= data.Length)
        {
            return paths;
        }
        var list = data[start..];
        var unit = wide ? 2 : 1;
        var pos = 0;
        while (pos + unit <= list.Length && paths.Count < maxPaths)
        {
            var end = pos;
            while (end + unit <= list.Length && (wide ? BinaryPrimitives.ReadUInt16LittleEndian(list[end..]) : list[end]) != 0)
            {
                end += unit;
            }
            if (end == pos)
            {
                break;
            }
            var text = wide ? Encoding.Unicode.GetString(list[pos..end]) : (ansi ?? Encoding.Latin1).GetString(list[pos..end]);
            paths.Add(text);
            pos = end + unit;
        }
        return paths;
    }

    /// <summary>A wide CF_HDROP payload for the paths.</summary>
    public static byte[] BuildDropFiles(IReadOnlyList<string> paths)
    {
        var list = new StringBuilder();
        foreach (var p in paths)
        {
            list.Append(p).Append('\0');
        }
        list.Append('\0');
        var body = Encoding.Unicode.GetBytes(list.ToString());
        var data = new byte[20 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(data, 20);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(16), 1);
        Buffer.BlockCopy(body, 0, data, 20, body.Length);
        return data;
    }

    /// <summary>Trims a registered "PNG" clipboard block to the PNG itself (GlobalSize can round up past IEND).</summary>
    public static byte[] TrimPng(ReadOnlySpan<byte> data)
    {
        var iend = "IEND"u8;
        var i = data.LastIndexOf(iend);
        var end = i >= 0 && i + 8 <= data.Length ? i + 8 : data.Length;
        return data[..end].ToArray();
    }
}
