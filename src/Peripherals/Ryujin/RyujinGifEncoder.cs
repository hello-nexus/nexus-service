using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Media;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.Ryujin;

/// <summary>
/// Turns an image, GIF or video into the GIF89a the White Edition stores: centre-cropped to 320x240 with
/// ffmpeg (the tester's working recipe, one palette for the whole file). A still image becomes a one-frame GIF.
/// </summary>
public static class RyujinGifEncoder
{
    private const int TimeoutSeconds = 180;
    private const int Fps = 15;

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
        var dir = Path.Combine(Path.GetTempPath(), "nexus-ryujin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var ext = SafeExtension(extension);
            var src = Path.Combine(dir, "source" + ext);
            var gif = Path.Combine(dir, "out.gif");
            await File.WriteAllBytesAsync(src, source, ct).ConfigureAwait(false);
            await MediaImporter.RunFfmpeg(TimeoutSeconds, ct, Arguments(src, gif)).ConfigureAwait(false);
            if (!File.Exists(gif) || new FileInfo(gif).Length == 0)
            {
                return new(null, 0, "ffmpeg produced no frames.");
            }
            var bytes = await File.ReadAllBytesAsync(gif, ct).ConfigureAwait(false);
            if (!HasGif89aHeader(bytes))
            {
                return new(null, 0, "ffmpeg did not produce a GIF89a file.");
            }
            if (bytes.Length > RyujinWhiteProtocol.MaxFileBytes)
            {
                return new(null, 0, "The file is too large for the screen's 32 MB storage.");
            }
            return new(bytes, 0, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[ryujin-upload] GIF conversion failed for a {source.Length} byte {SafeExtension(extension)} source: {ex.Message}");
            return new(null, 0, ex.Message);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch { /* best effort */ }
        }
    }

    internal static string[] Arguments(string src, string gif)
    {
        var w = RyujinWhiteProtocol.Width.ToString(CultureInfo.InvariantCulture);
        var h = RyujinWhiteProtocol.Height.ToString(CultureInfo.InvariantCulture);
        var filter = $"fps={Fps},scale={w}:{h}:force_original_aspect_ratio=increase:flags=lanczos,crop={w}:{h},split[a][b];[a]palettegen[p];[b][p]paletteuse";
        return new[]
        {
            "-y", "-i", src, "-vf", filter, "-frames:v", RyujinWhiteProtocol.MaxFrames.ToString(CultureInfo.InvariantCulture), "-loop", "0", gif,
        };
    }

    internal static bool HasGif89aHeader(byte[] bytes) =>
        bytes.Length >= 6 && Encoding.ASCII.GetString(bytes, 0, 6) == "GIF89a";

    private static string SafeExtension(string extension)
    {
        var e = extension.StartsWith('.') ? extension[1..] : extension;
        foreach (char c in e)
        {
            if (!char.IsAsciiLetterOrDigit(c))
            {
                return "";
            }
        }
        return e.Length is > 0 and <= 5 ? "." + e : "";
    }
}
