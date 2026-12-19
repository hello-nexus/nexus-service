using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Media;
using Nexus.Service.Platform;
using Nexus.Service.Rendering;

namespace Nexus.Service.Peripherals.Ryujin;

/// <summary>
/// Encodes media for the ROG STRIX LC III LCD (0B05:1B4F):
/// - Still images (single frame or identical frames): 480x480 baseline JFIF 4:2:0 JPEG (slot 0x01).
/// - Animated GIFs (multiple distinct frames): 480x480 25 fps MJPEG AVI via <see cref="RyujinMediaAvi"/> (slot 0x00).
/// </summary>
public static class StrixLc3ImageEncoder
{
    internal const int MaxFrames = 100;
    internal const int MaxSpanSeconds = 4;
    internal const int MaxAviBytes = 4 * 1024 * 1024;

    private const int TimeoutSeconds = 120;
    private const int FrameBytes = StrixLc3Protocol.Width * StrixLc3Protocol.Height * 4;
    private static readonly int[] Qualities = { 90, 75, 60, 45, 30 };

    public static async Task<RyujinEncodeResult> EncodeAsync(byte[] source, string extension, CancellationToken ct)
    {
        if (source.Length == 0)
        {
            return new(null, 0, "Empty source.");
        }
        if (FfmpegResolver.Path is null)
        {
            return new(null, 0, "Media encode requires ffmpeg, which is missing. Reinstall nexus-service.");
        }
        var dir = Path.Combine(Path.GetTempPath(), "nexus-strix-lc3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var ext = RyujinMediaEncoder.SafeExtension(extension);
            var src = Path.Combine(dir, "source" + ext);
            await File.WriteAllBytesAsync(src, source, ct).ConfigureAwait(false);
            var (raw, decoded) = (string.Empty, 0);
            try
            {
                (raw, decoded) = await DecodeAsync(src, dir, withFps: true, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ServiceLog.Warn($"[ryujin-upload] fps decode failed, trying a single frame: {ex.Message}");
                decoded = 0;
            }
            if (decoded == 0)
            {
                (raw, decoded) = await DecodeAsync(src, dir, withFps: false, ct).ConfigureAwait(false);
            }
            if (decoded == 0)
            {
                return new(null, 0, "ffmpeg produced no frames.");
            }
            if (decoded == 1 || await AllIdenticalAsync(raw, decoded, ct).ConfigureAwait(false))
            {
                var pixels = new byte[FrameBytes];
                await using (var stream = File.OpenRead(raw))
                {
                    await stream.ReadExactlyAsync(pixels, ct).ConfigureAwait(false);
                }
                return CompressFrame(pixels);
            }
            return await CompressAviAsync(raw, decoded, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[ryujin-upload] media conversion failed for a {source.Length} byte {RyujinMediaEncoder.SafeExtension(extension)} source: {ex.Message}");
            return new(null, 0, ex.Message);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch { /* best effort */ }
        }
    }

    internal static string[] Arguments(string src, string raw, bool withFps = false)
    {
        var w = StrixLc3Protocol.Width.ToString(CultureInfo.InvariantCulture);
        var h = StrixLc3Protocol.Height.ToString(CultureInfo.InvariantCulture);
        var filter = $"scale={w}:{h}:force_original_aspect_ratio=increase:flags=lanczos,crop={w}:{h}";
        if (withFps)
        {
            filter += $",fps={StrixLc3Protocol.Fps}:eof_action=pass";
            return new[]
            {
                "-y", "-t", MaxSpanSeconds.ToString(CultureInfo.InvariantCulture), "-i", src, "-vf", filter,
                "-frames:v", MaxFrames.ToString(CultureInfo.InvariantCulture), "-f", "rawvideo", "-pix_fmt", "rgb0", raw,
            };
        }
        return new[]
        {
            "-y", "-i", src, "-vf", filter, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb0", raw,
        };
    }

    internal static RyujinEncodeResult CompressFrame(ReadOnlySpan<byte> rgbx)
    {
        foreach (int quality in Qualities)
        {
            var jpeg = TurboJpegOneShot.TryCompress(rgbx, StrixLc3Protocol.Width, StrixLc3Protocol.Height, TurboJpeg.PixelFormatRgbx, quality);
            if (jpeg is null)
            {
                return new(null, 0, "The JPEG encoder is unavailable.");
            }
            if (jpeg.Length <= StrixLc3Protocol.MaxFileBytes)
            {
                return new(jpeg, 1, null);
            }
        }
        return new(null, 0, "The converted file is too large for the screen to store.");
    }

    private static async Task<(string Raw, int Frames)> DecodeAsync(string src, string dir, bool withFps, CancellationToken ct)
    {
        var raw = Path.Combine(dir, withFps ? "frames-fps.raw" : "frame.raw");
        await MediaImporter.RunFfmpeg(TimeoutSeconds, ct, Arguments(src, raw, withFps)).ConfigureAwait(false);
        long length = File.Exists(raw) ? new FileInfo(raw).Length : 0;
        int limit = withFps ? MaxFrames : 1;
        return (raw, (int)Math.Min(limit, length / FrameBytes));
    }

    private static async Task<bool> AllIdenticalAsync(string raw, int decoded, CancellationToken ct)
    {
        await using var stream = File.OpenRead(raw);
        var first = new byte[FrameBytes];
        var next = new byte[FrameBytes];
        await stream.ReadExactlyAsync(first, ct).ConfigureAwait(false);
        for (int i = 1; i < decoded; i++)
        {
            await stream.ReadExactlyAsync(next, ct).ConfigureAwait(false);
            if (!next.AsSpan().SequenceEqual(first))
            {
                return false;
            }
        }
        return true;
    }

    private static async Task<RyujinEncodeResult> CompressAviAsync(string raw, int count, CancellationToken ct)
    {
        foreach (int quality in Qualities)
        {
            var jpegs = new List<byte[]>(count);
            long total = RyujinMediaAvi.MoviDataOffset;
            var frame = new byte[FrameBytes];
            await using var stream = File.OpenRead(raw);
            for (int i = 0; i < count && total <= MaxAviBytes; i++)
            {
                await stream.ReadExactlyAsync(frame, ct).ConfigureAwait(false);
                var jpeg = TurboJpegOneShot.TryCompress(frame, StrixLc3Protocol.Width, StrixLc3Protocol.Height, TurboJpeg.PixelFormatRgbx, quality, optimize: true, out _);
                if (jpeg is null)
                {
                    return new(null, 0, "The JPEG encoder is unavailable.");
                }
                jpeg = RyujinMediaAvi.WithComment(jpeg);
                jpegs.Add(jpeg);
                total += 8 + jpeg.Length + (jpeg.Length & 1) + 16;
            }
            if (total <= MaxAviBytes)
            {
                var avi = RyujinMediaAvi.Build(jpegs, StrixLc3Protocol.Width, StrixLc3Protocol.Height, StrixLc3Protocol.Fps, StrixLc3Protocol.MaxBytesPerSec);
                return new(avi, jpegs.Count, null);
            }
        }
        return new(null, 0, "The animation is too detailed to fit the screen's storage.");
    }
}
