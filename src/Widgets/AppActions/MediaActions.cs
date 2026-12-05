using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Activity;
using Nexus.Service.Models.Activity;
using Nexus.Service.Serialization;
using static Nexus.Service.Widgets.AppActions.AppActionHelpers;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>Host actions for media: read the focused now-playing session,
/// drive transport, set system volume. Gated through the manifest's
/// capabilities.dispatch allowlist by the dispatch route.</summary>
public static class MediaActions
{
    public static void RegisterAll(AppActionRegistry registry)
    {
        registry.Register("media.nowPlaying", (services, _, _) =>
        {
            var media = services.GetRequiredService<IMediaProvider>();
            var s = Focused(media);
            if (s is null) return Task.FromResult<JsonElement?>(null);
            var node = JsonSerializer.SerializeToNode(s, AppJsonContext.Default.MediaSession)!.AsObject();
            node["albumArt"] = AlbumArtDataUrl(media, s);
            using var doc = JsonDocument.Parse(node.ToJsonString());
            return Task.FromResult<JsonElement?>(doc.RootElement.Clone());
        }, AppActionTier.Phone);

        registry.Register("media.seek", (services, args, _) =>
        {
            var ms = Num(args, "positionMs");
            if (ms is null || !double.IsFinite(ms.Value) || ms < 0 || ms > Nexus.Service.Routes.ActivityRoutes.MaxSeekPositionMs)
            {
                return Task.FromResult<JsonElement?>(Ack(false, $"positionMs must be between 0 and {Nexus.Service.Routes.ActivityRoutes.MaxSeekPositionMs}"));
            }
            var media = services.GetRequiredService<IMediaProvider>();
            var source = Str(args, "source");
            if (string.IsNullOrEmpty(source))
            {
                source = Focused(media)?.SourceAppName;
            }
            if (string.IsNullOrEmpty(source))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "no active media"));
            }
            if (!media.GetSessions().ContainsKey(source!))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "unknown source"));
            }
            media.Seek(source!, (long)Math.Round(ms.Value));
            return Task.FromResult<JsonElement?>(Ack(true));
        }, AppActionTier.Phone);

        registry.Register("media.transport", (services, args, _) =>
        {
            var action = Str(args, "action");
            if (string.IsNullOrEmpty(action))
                return Task.FromResult<JsonElement?>(Ack(false, "missing action"));
            var media = services.GetRequiredService<IMediaProvider>();
            var source = Str(args, "source");
            if (string.IsNullOrEmpty(source)) source = Focused(media)?.SourceAppName;
            if (string.IsNullOrEmpty(source))
                return Task.FromResult<JsonElement?>(Ack(false, "no active media"));
            media.Control(source!, action!);
            return Task.FromResult<JsonElement?>(Ack(true));
        }, AppActionTier.Phone);

        registry.Register("media.setVolume", (services, args, _) =>
        {
            var v = Num(args, "value");
            if (v is null || v < 0 || v > 1)
                return Task.FromResult<JsonElement?>(Ack(false, "value must be 0..1"));
            var vol = services.GetRequiredService<IVolumeProvider>();
            vol.SetVolume(v.Value);
            BroadcastVolume(services);
            var json = JsonSerializer.Serialize(vol.GetState(), AppJsonContext.Default.VolumeState);
            using var doc = JsonDocument.Parse(json);
            return Task.FromResult<JsonElement?>(doc.RootElement.Clone());
        }, AppActionTier.Phone);
    }

    // Larger art is left out so one now-playing frame stays small.
    private const int MaxArtBytes = 1024 * 1024;

    // A track that has no art yet is asked again after this long, since a player can publish art a moment after the title.
    private static readonly TimeSpan EmptyArtRetry = TimeSpan.FromSeconds(10);

    private static readonly object ArtLock = new();
    private static readonly Dictionary<string, (string Track, string? Url, DateTime At)> ArtBySource = new(StringComparer.Ordinal);

    /// <summary>The session's art as a data URL the sandbox draws without any network access, or null when there is none or it is too large. Fetched and encoded once per track.</summary>
    private static string? AlbumArtDataUrl(IMediaProvider media, MediaSession session)
    {
        var source = session.SourceAppName;
        // ArtVersion is the provider's own art signal where it has one; title, artist and album cover the others.
        var track = $"{session.Song.Title}|{session.Song.Artist}|{session.Song.Album}|{session.Song.ArtVersion}";
        lock (ArtLock)
        {
            if (ArtBySource.TryGetValue(source, out var hit) && hit.Track == track
                && (hit.Url is not null || DateTime.UtcNow - hit.At < EmptyArtRetry))
            {
                return hit.Url;
            }
        }
        var bytes = media.GetAlbumArt(source);
        var url = bytes.Length == 0 || bytes.Length > MaxArtBytes || ImageMime(bytes) is not { } mime
            ? null
            : $"data:{mime};base64," + Convert.ToBase64String(bytes);
        lock (ArtLock)
        {
            ArtBySource[source] = (track, url, DateTime.UtcNow);
        }
        return url;
    }

    /// <summary>The image type from the leading magic bytes, or null for anything else.</summary>
    internal static string? ImageMime(ReadOnlySpan<byte> b)
    {
        if (b.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
        {
            return "image/png";
        }
        if (b.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }))
        {
            return "image/jpeg";
        }
        if (b.StartsWith("GIF8"u8))
        {
            return "image/gif";
        }
        if (b.StartsWith("BM"u8))
        {
            return "image/bmp";
        }
        if (b.Length >= 12 && b[..4].SequenceEqual("RIFF"u8) && b.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            return "image/webp";
        }
        return null;
    }

    private static MediaSession? Focused(IMediaProvider media)
    {
        MediaSession? first = null;
        foreach (var kv in media.GetSessions())
        {
            if (kv.Value.IsFocused) return kv.Value;
            first ??= kv.Value;
        }
        return first;
    }

    public static IReadOnlyList<string> AllActions => new[] { "media.nowPlaying", "media.transport", "media.seek", "media.setVolume" };
}
