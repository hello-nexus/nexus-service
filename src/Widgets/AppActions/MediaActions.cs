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
            node["albumArt"] = AlbumArtDataUrl(media, s.SourceAppName);
            using var doc = JsonDocument.Parse(node.ToJsonString());
            return Task.FromResult<JsonElement?>(doc.RootElement.Clone());
        });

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
        });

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
        });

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
        });
    }

    // Larger art is left out so one now-playing frame stays small.
    private const int MaxArtBytes = 1024 * 1024;

    private static readonly object ArtLock = new();
    private static (string Source, byte[] Bytes, string Url)? _lastArt;

    /// <summary>The session's art as a data URL the sandbox draws without any network access, or null when there is none or it is too large.</summary>
    private static string? AlbumArtDataUrl(IMediaProvider media, string source)
    {
        var bytes = media.GetAlbumArt(source);
        if (bytes.Length == 0 || bytes.Length > MaxArtBytes)
        {
            return null;
        }
        lock (ArtLock)
        {
            if (_lastArt is { } last && last.Source == source && ReferenceEquals(last.Bytes, bytes))
            {
                return last.Url;
            }
            var mime = bytes[0] == 0xFF ? "image/jpeg" : "image/png";
            var url = $"data:{mime};base64," + Convert.ToBase64String(bytes);
            _lastArt = (source, bytes, url);
            return url;
        }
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
