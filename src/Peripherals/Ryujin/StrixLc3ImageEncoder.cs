using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Media;
using Nexus.Service.Platform;
using Nexus.Service.Rendering;

namespace Nexus.Service.Peripherals.Ryujin;

/// <summary>
/// Encodes an image (or the first frame of a GIF) into a 480x480 baseline JFIF 4:2:0 JPEG
/// for the ROG STRIX LC III LCD. Animated GIF support is unverified on 0B05:1B4F.
/// </summary>
public static class StrixLc3ImageEncoder
{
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
            var raw = Path.Combine(dir, "frame.raw");
            await File.WriteAllBytesAsync(src, source, ct).ConfigureAwait(false);
            await MediaImporter.RunFfmpeg(TimeoutSeconds, ct, Arguments(src, raw)).ConfigureAwait(false);
            if (!File.Exists(raw) || new FileInfo(raw).Length < FrameBytes)
            {
                return new(null, 0, "ffmpeg produced no frames.");
            }
            var pixels = new byte[FrameBytes];
            await using (var stream = File.OpenRead(raw))
            {
                await stream.ReadExactlyAsync(pixels, ct).ConfigureAwait(false);
            }
            return CompressFrame(pixels);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[ryujin-upload] JPEG conversion failed for a {source.Length} byte {RyujinMediaEncoder.SafeExtension(extension)} source: {ex.Message}");
            return new(null, 0, ex.Message);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch { /* best effort */ }
        }
    }

    internal static string[] Arguments(string src, string raw)
    {
        var w = StrixLc3Protocol.Width.ToString(CultureInfo.InvariantCulture);
        var h = StrixLc3Protocol.Height.ToString(CultureInfo.InvariantCulture);
        var filter = $"scale={w}:{h}:force_original_aspect_ratio=increase:flags=lanczos,crop={w}:{h}";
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
}
