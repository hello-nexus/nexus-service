using System;
using System.Collections.Generic;
using SkiaSharp;

namespace Nexus.Service.Lighting;

/// <summary>One dominant color of an app icon. Hue, saturation and value are 0 to 1 on the color
/// wheel's own scale, so they feed the gradient effects' parameters unchanged.</summary>
public sealed record PaletteColor(byte R, byte G, byte B, float H, float S, float V, float Share)
{
    public string Hex => $"#{R:x2}{G:x2}{B:x2}";
}

/// <summary>Dominant colors of an icon image: decode, sample on a coarse grid, bucket, rank.</summary>
public static class AppPalette
{
    private const int MaxSamplesPerAxis = 64;
    private const int MaxColors = 3;
    private const byte MinAlpha = 128;
    private const float MinSaturation = 0.25f;
    private const float MinValue = 0.2f;
    // Hues closer than this read as one color, so a palette offers distinct looks.
    private const float MinHueGap = 0.07f;
    // Greys carry no hue, so a grey is told apart from the picked ones by value.
    private const float MinValueGap = 0.15f;

    /// <summary>The dominant colors, ranked by share weighted toward vivid ones. Near-black, near-white and grey pixels are
    /// dropped unless nothing else is left. Null when the bytes do not decode or the image has no opaque pixel.</summary>
    public static IReadOnlyList<PaletteColor>? Extract(byte[] image)
    {
        if (image.Length == 0)
        {
            return null;
        }
        using var bitmap = TryDecode(image);
        if (bitmap is null || bitmap.Width == 0 || bitmap.Height == 0)
        {
            return null;
        }

        var stepX = Math.Max(1, bitmap.Width / MaxSamplesPerAxis);
        var stepY = Math.Max(1, bitmap.Height / MaxSamplesPerAxis);
        // Coarse channel buckets, so antialiasing and gradients fall into one bucket.
        var buckets = new Dictionary<int, Bucket>();
        var total = 0;
        for (var y = 0; y < bitmap.Height; y += stepY)
        {
            for (var x = 0; x < bitmap.Width; x += stepX)
            {
                var px = bitmap.GetPixel(x, y);
                if (px.Alpha < MinAlpha)
                {
                    continue;
                }
                total++;
                var key = ((px.Red >> 5) << 6) | ((px.Green >> 5) << 3) | (px.Blue >> 5);
                buckets.TryGetValue(key, out var bucket);
                bucket.Count++;
                bucket.R += px.Red;
                bucket.G += px.Green;
                bucket.B += px.Blue;
                buckets[key] = bucket;
            }
        }
        if (total == 0)
        {
            return null;
        }

        var ranked = new List<PaletteColor>(buckets.Count);
        foreach (var bucket in buckets.Values)
        {
            ranked.Add(ToColor(bucket, total));
        }
        // Vivid colors outrank equally common dull ones, so a logo beats its anti-aliased rim.
        ranked.Sort((a, b) => Score(b).CompareTo(Score(a)));

        var vivid = Pick(ranked.FindAll(c => c.S >= MinSaturation && c.V >= MinValue), true);
        return vivid.Count > 0 ? vivid : Pick(ranked, false);
    }

    private static SKBitmap? TryDecode(byte[] image)
    {
        try
        {
            return SKBitmap.Decode(image);
        }
        catch (ArgumentNullException)
        {
            // Decode throws, rather than returning null, when no codec recognizes the bytes.
            return null;
        }
    }

    private static float Score(PaletteColor c) => c.Share * (0.5f + c.S);

    private static List<PaletteColor> Pick(List<PaletteColor> candidates, bool distinctHue)
    {
        var picked = new List<PaletteColor>(MaxColors);
        foreach (var c in candidates)
        {
            if (picked.Count == MaxColors)
            {
                break;
            }
            var clash = picked.Exists(p => distinctHue
                ? HueGap(p.H, c.H) < MinHueGap
                : Math.Abs(p.V - c.V) < MinValueGap);
            if (!clash)
            {
                picked.Add(c);
            }
        }
        return picked;
    }

    private static float HueGap(float a, float b)
    {
        var d = Math.Abs(a - b);
        return d > 0.5f ? 1f - d : d;
    }

    private static PaletteColor ToColor(Bucket bucket, int total)
    {
        var r = (byte)(bucket.R / bucket.Count);
        var g = (byte)(bucket.G / bucket.Count);
        var b = (byte)(bucket.B / bucket.Count);
        new SKColor(r, g, b).ToHsv(out var h, out var s, out var v);
        // SkiaSharp reports hue in degrees and saturation and value in percent.
        return new PaletteColor(r, g, b, h / 360f, s / 100f, v / 100f, bucket.Count / (float)total);
    }

    private struct Bucket
    {
        public int Count;
        public long R;
        public long G;
        public long B;
    }
}
