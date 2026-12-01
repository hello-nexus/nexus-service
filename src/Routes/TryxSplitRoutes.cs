using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Persistence;
using Nexus.Service.Peripherals.Tryx.Panorama;
using Nexus.Service.Serialization;

namespace Nexus.Service.Routes;

/// <summary>One split area's overlay, shared by the request bodies and the snapshot. Sensors are
/// catalog ids; color is "white" or "black"; align is "left", "center" or "right".</summary>
public sealed class TryxSplitAreaDto
{
    public string[] Sensors { get; set; } = [];
    public string Color { get; set; } = "white";
    public string Align { get; set; } = "left";
    public string Font { get; set; } = TryxSplitSensors.DefaultFont;
    public bool CpuBadge { get; set; }
    public bool GpuBadge { get; set; }
    /// <summary>"normal" or "large".</summary>
    public string BadgeSize { get; set; } = "normal";
    /// <summary>This area's clip cycle. Status only: ignored in an overlay request, set through /tryx/split/slideshow.</summary>
    public TryxSlideshowSnapshot Slideshow { get; set; } = new();
}

public sealed class TryxSplitSensorInfo
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string Unit { get; set; } = "";
}

public sealed class TryxSplitFontInfo
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
}

/// <summary>Screen Splitting state plus the option lists the UI renders its controls from.</summary>
public sealed class TryxSplitSnapshot
{
    public bool Enabled { get; set; }
    /// <summary>True while split is on but an area has no clip: the panel stays on full screen until both have one.</summary>
    public bool WaitingForClips { get; set; }
    public string LeftMedia { get; set; } = "";
    public string RightMedia { get; set; } = "";
    public TryxSplitAreaDto Left { get; set; } = new();
    public TryxSplitAreaDto Right { get; set; } = new();
    public TryxSplitSensorInfo[] Sensors { get; set; } = [];
    public int MaxSensors { get; set; }
    public TryxSplitFontInfo[] Fonts { get; set; } = [];
}

public sealed class TryxSplitModeRequest
{
    public bool Enabled { get; set; }
}

public sealed class TryxSplitMediaRequest
{
    /// <summary>"left" or "right".</summary>
    public string Area { get; set; } = "";
    /// <summary>A 1:1 clip name; empty clears the area.</summary>
    public string Name { get; set; } = "";
}

public sealed class TryxSplitSlideshowRequest
{
    /// <summary>"left" or "right".</summary>
    public string Area { get; set; } = "";
    public TryxSlideshowSnapshot Slideshow { get; set; } = new();
}

public sealed class TryxSplitOverlayRequest
{
    /// <summary>"left" or "right".</summary>
    public string Area { get; set; } = "";
    public TryxSplitAreaDto Overlay { get; set; } = new();
}

/// <summary>Tryx Panorama Screen Splitting routes (two 1120x1080 areas). Every change applies at once:
/// in split mode it goes to the panel as f200 + f201, off split it is stored for the next switch.</summary>
public static class TryxSplitRoutes
{
    public static TryxSplitSnapshot BuildSnapshot(TryxSplitSettings s)
    {
        var sensors = new TryxSplitSensorInfo[TryxSplitSensors.Catalog.Length];
        for (var i = 0; i < sensors.Length; i++)
        {
            var c = TryxSplitSensors.Catalog[i];
            sensors[i] = new TryxSplitSensorInfo { Id = c.Id, Label = c.Label, Unit = c.Unit };
        }
        return new TryxSplitSnapshot
        {
            Enabled = s.Enabled,
            WaitingForClips = s.Enabled && (s.LeftMedia.Length == 0 || s.RightMedia.Length == 0),
            LeftMedia = s.LeftMedia,
            RightMedia = s.RightMedia,
            Left = ToDto(s.Left, !TryxPanoramaHub.SplitReady(s)),
            Right = ToDto(s.Right, !TryxPanoramaHub.SplitReady(s)),
            Sensors = sensors,
            MaxSensors = TryxSplitSensors.MaxPerArea,
            Fonts = TryxSplitSensors.Fonts.Select(f => new TryxSplitFontInfo { Id = f.Id, Label = f.Label }).ToArray(),
        };
    }

    private static TryxSplitAreaDto ToDto(TryxSplitAreaSettings a, bool paused) => new()
    {
        Sensors = a.Sensors.ToArray(),
        Color = a.Color,
        Align = a.Align,
        Font = a.Font,
        CpuBadge = a.CpuBadge,
        GpuBadge = a.GpuBadge,
        BadgeSize = a.BadgeSize,
        Slideshow = TryxRoutes.BuildSlideshowSnapshot(TryxPanoramaHub.SplitSlideshowConfig(a), paused),
    };

    internal static TryxSplitAreaSettings FromDto(TryxSplitAreaDto? d) => new()
    {
        Sensors = new List<string>(d?.Sensors ?? []),
        Color = d?.Color ?? "white",
        Align = d?.Align ?? "left",
        Font = d?.Font ?? TryxSplitSensors.DefaultFont,
        CpuBadge = d?.CpuBadge ?? false,
        GpuBadge = d?.GpuBadge ?? false,
        BadgeSize = d?.BadgeSize ?? "normal",
    };

    /// <summary>1 for "left", 2 for "right", 0 for anything else.</summary>
    internal static int ParseArea(string? area) => area switch { "left" => 1, "right" => 2, _ => 0 };

    private static IResult Ack(bool ok, string? msg = null)
        => Results.Json(new TryxAckResponse { Ok = ok, Msg = msg }, AppJsonContext.Default.TryxAckResponse);

    public static void MapTryxSplitEndpoints(this WebApplication app)
    {
        app.MapGet("/tryx/split", (TryxPanoramaHub hub)
            => Results.Json(BuildSnapshot(hub.Split), AppJsonContext.Default.TryxSplitSnapshot));

        app.MapPost("/tryx/split/mode", (TryxSplitModeRequest body, TryxPanoramaHub hub)
            => Ack(hub.SetSplitEnabled(body.Enabled)));

        app.MapPost("/tryx/split/media", (TryxSplitMediaRequest body, TryxPanoramaHub hub) =>
        {
            var area = ParseArea(body.Area);
            if (area == 0) return Ack(false, "area must be left or right");
            var name = body.Name ?? "";
            if (name.Length > 0 && (!TryxThumbnailCache.IsSafeDeviceName(name) || !TryxRkProtocol.IsSplitMediaFile(name)))
            {
                return Ack(false, "not a split clip");
            }
            return Ack(hub.SetSplitMedia(area, name));
        });

        app.MapPost("/tryx/split/swap", (TryxPanoramaHub hub) => Ack(hub.SwapSplitMedia()));

        app.MapPost("/tryx/split/slideshow", (TryxSplitSlideshowRequest body, TryxPanoramaHub hub) =>
        {
            var area = ParseArea(body.Area);
            if (area == 0) return Ack(false, "area must be left or right");
            var s = body.Slideshow ?? new TryxSlideshowSnapshot();
            return Ack(hub.SetSplitSlideshow(area, new TryxSlideshowConfig
            {
                Enabled = s.Enabled,
                IntervalSec = s.IntervalSec,
                Shuffle = s.Shuffle,
                FinishVideos = s.FinishVideos,
            }));
        });

        app.MapPost("/tryx/split/overlay", (TryxSplitOverlayRequest body, TryxPanoramaHub hub) =>
        {
            var area = ParseArea(body.Area);
            if (area == 0) return Ack(false, "area must be left or right");
            return Ack(hub.SetSplitOverlay(area, FromDto(body.Overlay)));
        });

        // The panel's 1:1 clips, same item shape as /tryx/media (which lists only full-screen clips).
        app.MapGet("/tryx/split/media", (TryxPanoramaHub hub) =>
        {
            hub.RefreshMediaList();
            var resp = new TryxMediaListResponse();
            foreach (var name in hub.ListSplitMedia())
            {
                var thumb = TryxThumbnailCache.ReadDataUrl(name);
                var label = TryxThumbnailCache.ReadLabel(name);
                if (thumb is null) hub.QueueThumbnail(name);
                var durationSec = TryxThumbnailCache.ReadDuration(name);
                if (durationSec <= 0) hub.QueueDuration(name);
                var areas = hub.Split.MediaAreas;
                resp.Media.Add(new TryxMediaItem
                {
                    Name = name,
                    Thumb = thumb,
                    DurationSec = durationSec,
                    Label = label,
                    Area = areas.TryGetValue(name, out var tagged) ? tagged : null,
                });
            }
            return Results.Json(resp, AppJsonContext.Default.TryxMediaListResponse);
        });

        // multipart: file, area ("left"|"right"), optional crop ("x,y,w,h[,rotate,mirror]" normalized 0..1).
        app.MapPost("/tryx/split/media/upload", async (HttpContext ctx, TryxPanoramaHub hub) =>
        {
            static IResult Fail(string msg)
                => Results.Json(new TryxMediaImportResponse { Error = true, Msg = msg }, AppJsonContext.Default.TryxMediaImportResponse);

            if (!ctx.Request.HasFormContentType) return Fail("Expected multipart/form-data");
            var form = await ctx.Request.ReadFormAsync();
            var file = form.Files.Count > 0 ? form.Files[0] : null;
            if (file is null || file.Length == 0) return Fail("No file provided");
            var area = ParseArea(form["area"].ToString());
            if (area == 0) return Fail("area must be left or right");
            if (!hub.IsConnected) return Fail("Tryx Panorama not connected");

            var crop = TryxRoutes.ParseCrop(form["crop"].ToString());
            var tempInput = Path.Combine(Path.GetTempPath(), $"nexus-tryx-in-{Guid.NewGuid()}{Path.GetExtension(file.FileName)}");
            try
            {
                await using (var s = File.Create(tempInput))
                {
                    await file.CopyToAsync(s);
                }
                var (ok, msg) = await hub.ImportSplitClipAsync(
                    area, tempInput, Path.GetFileNameWithoutExtension(file.FileName), crop, ctx.RequestAborted);
                if (!ok)
                {
                    return Fail(string.IsNullOrEmpty(msg) ? "Import failed (transcode, push, or verification error)" : msg);
                }
                var assigned = area == 1 ? hub.Split.LeftMedia : hub.Split.RightMedia;
                return Results.Json(new TryxMediaImportResponse { Media = assigned }, AppJsonContext.Default.TryxMediaImportResponse);
            }
            finally
            {
                try { File.Delete(tempInput); } catch { /* best effort */ }
            }
        }).DisableAntiforgery();
    }
}
