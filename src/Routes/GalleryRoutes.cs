using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Net.Http.Headers;
using Nexus.Service.Auth;
using Nexus.Service.Gallery;
using Nexus.Service.Media;
using Nexus.Service.Models.Gallery;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Sockets;

namespace Nexus.Service.Routes;

/// <summary>
/// Gallery widget backend: per-system shared image and video sources
/// (referenced files/folders). Item reads are panel-accessible; source
/// management and the native file-picker dialog are desktop-tier only and
/// must never be reachable from a paired panel session.
/// </summary>
public static class GalleryRoutes
{
    public static void MapGalleryEndpoints(this WebApplication app)
    {
        app.MapGet("/gallery/sources", (GalleryLibrary lib) =>
            new GallerySourcesResponse { Sources = lib.ListSources() }).SupportNever();

        app.MapPost("/gallery/sources", (AddGallerySourceBody body, HttpContext ctx, GalleryLibrary lib, MultiplexHub hub) =>
        {
            var result = lib.AddReference(body.Path, body.Kind, PathAuthMiddleware.GetDesktopCaller(ctx));
            if (result.Error)
            {
                return Results.BadRequest(result);
            }

            PanelTopics.BroadcastGallery(hub);
            return Results.Ok(result);
        }).SupportNever();

        app.MapDelete("/gallery/sources/{id}", (string id, GalleryLibrary lib, GalleryResizeCache resize, MultiplexHub hub) =>
        {
            // IsValidId is load-bearing here, not hygiene: the static-asset
            // auth lane is method-blind, so "DELETE /gallery/sources/x.json"
            // reaches this handler unauthenticated - the dot-rejecting id
            // check is what turns it into a 404.
            if (!MediaLibrary.IsValidId(id) || !lib.RemoveSource(id))
            {
                return Results.NotFound();
            }

            PurgeDerivatives(lib, resize);
            PanelTopics.BroadcastGallery(hub);
            return Results.Ok(new GallerySourceMutationResponse());
        }).SupportNever();

        app.MapGet("/gallery/items", (GalleryLibrary lib) =>
        {
            var e = lib.Enumerate();
            return new GalleryItemsResponse
            {
                Items = e.Items,
                Truncated = e.Truncated,
                Playlists = lib.ListPlaylists(),
                Sort = e.Sort,
            };
        }).AllowPanel().SupportNever();

        // Desktop-tier: one setting orders every surface's list, read back on
        // /gallery/items. The broadcast makes open widgets refetch in the new order.
        app.MapPut("/gallery/sort", (GallerySort body, GalleryLibrary lib, MultiplexHub hub) =>
        {
            if (!lib.SetSort(body))
            {
                return Results.BadRequest(new GallerySortMutationResponse { Error = true, Msg = "unknown sort key or direction" });
            }

            PanelTopics.BroadcastGallery(hub);
            return Results.Ok(new GallerySortMutationResponse { Sort = lib.GetSort() });
        }).SupportNever();

        // Playlist management is desktop-tier like source management. Reads
        // ride on /gallery/items, so no playlist route needs panel reach.
        app.MapPost("/gallery/playlists", (GalleryPlaylistBody body, GalleryLibrary lib, MultiplexHub hub) =>
        {
            var result = lib.CreatePlaylist(body.Name);
            if (result.Error)
            {
                return Results.BadRequest(result);
            }

            PanelTopics.BroadcastGallery(hub);
            return Results.Ok(result);
        }).SupportNever();

        app.MapPut("/gallery/playlists/{id}", (string id, GalleryPlaylistBody body, GalleryLibrary lib, MultiplexHub hub) =>
        {
            if (!MediaLibrary.IsValidId(id))
            {
                return Results.NotFound();
            }

            var result = lib.UpdatePlaylist(id, body);
            if (result.Error)
            {
                return result.Code == GalleryErrorCodes.NotFound
                    ? Results.NotFound()
                    : Results.BadRequest(result);
            }

            PanelTopics.BroadcastGallery(hub);
            return Results.Ok(result);
        }).SupportNever();

        // Asked before a delete so the confirmation can name the widgets that
        // would fall back to the whole library.
        app.MapGet("/gallery/playlists/{id}/usage", (string id, IConfigStore store) =>
            MediaLibrary.IsValidId(id)
                ? Results.Ok(new GalleryPlaylistUsageResponse { Uses = GalleryPlaylistUsage.Find(store.Load(), id) })
                : Results.NotFound()).SupportNever();

        app.MapDelete("/gallery/playlists/{id}", (string id, GalleryLibrary lib, MultiplexHub hub) =>
        {
            if (!MediaLibrary.IsValidId(id) || !lib.DeletePlaylist(id))
            {
                return Results.NotFound();
            }

            PanelTopics.BroadcastGallery(hub);
            return Results.Ok(new GalleryPlaylistMutationResponse());
        }).SupportNever();

        app.MapGet("/gallery/items/{id}/file",
            async Task<IResult> (string id, GalleryLibrary lib, GalleryResizeCache resize, HttpContext ctx) =>
        {
            var entry = MediaLibrary.IsValidId(id) ? lib.ResolveItemEntry(id) : null;
            if (entry is null)
            {
                return Results.NotFound();
            }

            // Open and validate under the owning user's OS rights (never SYSTEM or root),
            // verify the opened handle's canonical path stays inside the registered source
            // root (no escaping symlinks/reparse points or TOCTOU swap), and verify media
            // magic bytes BEFORE serving or handing the path to ffmpeg (audit H4).
            var caller = PathAuthMiddleware.GetDesktopCaller(ctx);
            var effectiveOwner = entry.OwnerUserId ?? caller?.UserId;
            var effectiveSession = caller is not null
                && (string.IsNullOrEmpty(entry.OwnerUserId) || string.Equals(entry.OwnerUserId, caller.UserId, StringComparison.OrdinalIgnoreCase))
                ? caller.SessionId
                : (int?)null;

            var file = GalleryPathGuard.TryOpenValidatedMedia(
                entry.FilePath, entry.CanonicalRoot, entry.IsFileSource, effectiveOwner, effectiveSession);
            if (file is null)
            {
                return Results.NotFound();
            }

            var path = entry.FilePath;
            var wantsStill = int.TryParse(ctx.Request.Query["w"], out var requested) && requested > 0;
            var isVideo = GalleryLibrary.IsVideoFile(path);
            if (wantsStill)
            {
                var derived = await resize.GetAsync(id, path, requested, ctx.RequestAborted);
                if (derived is not null)
                {
                    try
                    {
                        var stream = new FileStream(derived, FileMode.Open, FileAccess.Read, FileShare.Read);
                        await file.DisposeAsync();
                        ctx.Response.Headers.CacheControl = "private, max-age=0, must-revalidate";
                        var etag = new EntityTagHeaderValue($"\"{Path.GetFileNameWithoutExtension(derived)}\"");
                        return Results.File(stream, "image/jpeg", entityTag: etag);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Swept out from under us; the original still works.
                    }
                }

                // A video has no still to fall back on: 404 rather than land
                // the whole clip in an <img>. The un-suffixed URL still plays it.
                if (isVideo)
                {
                    await file.DisposeAsync();
                    return Results.NotFound();
                }
            }

            DateTimeOffset? lastModified = null;
            try { lastModified = File.GetLastWriteTimeUtc(path); } catch { }
            // Without ranges the Chromium <video> on the panel has to land the
            // whole clip in one uninterrupted response and cannot seek or loop
            // without refetching it.
            return Results.File(file, ContentTypeFor(path), lastModified: lastModified, enableRangeProcessing: isVideo);
        }).AllowPanel().AllowQueryToken().SupportNever();

        // Hide a folder item / clear a source's exclusion list. References
        // only - nothing on disk is ever touched.
        app.MapPost("/gallery/sources/{id}/exclude", (string id, GalleryExcludeBody body, GalleryLibrary lib, GalleryResizeCache resize, MultiplexHub hub) =>
        {
            if (!MediaLibrary.IsValidId(id) || !lib.ExcludeItem(id, body.ItemId))
            {
                return Results.NotFound();
            }

            PurgeDerivatives(lib, resize);
            PanelTopics.BroadcastGallery(hub);
            return Results.Ok(new GallerySourceMutationResponse());
        }).SupportNever();

        app.MapPost("/gallery/sources/{id}/restore", (string id, GalleryLibrary lib, MultiplexHub hub) =>
        {
            if (!MediaLibrary.IsValidId(id) || !lib.RestoreExclusions(id))
            {
                return Results.NotFound();
            }

            PanelTopics.BroadcastGallery(hub);
            return Results.Ok(new GallerySourceMutationResponse());
        }).SupportNever();

        // Native OS file/folder picker on the host PC. Desktop-tier only and
        // deliberately NOT relayed - the dialog opens on the host's screen.
        // RequestAborted flows in so closing the page abandons the wait (and
        // kills the dialog child process on macOS/Linux). IFileDialogPicker
        // is shared with /system/pick-path (SystemRoutes.cs); this route
        // always requests the media-filter multiselect mode.
        app.MapPost("/gallery/pick", async (GalleryPickBody body, IFileDialogPicker picker, HttpContext ctx) =>
        {
            var mode = body.Folder ? FileDialogPickMode.Folder : FileDialogPickMode.MediaMultiSelect;
            var result = await picker.PickAsync(mode, ctx.RequestAborted, PathAuthMiddleware.GetDesktopCaller(ctx));
            return new GalleryPickResponse
            {
                Paths = result.Paths,
                Cancelled = result.Cancelled,
                Error = result.Error,
                Msg = result.Msg,
            };
        }).SupportNever();
    }

    /// <summary>
    /// Drops derivatives of items the mutation just removed from the gallery.
    /// Best-effort and inline: source mutations are rare user actions, and a
    /// failed sweep only leaves reclaimable bytes behind, never a wrong image.
    /// </summary>
    private static void PurgeDerivatives(GalleryLibrary lib, GalleryResizeCache resize)
    {
        try
        {
            var live = new HashSet<string>(lib.EnumerateItems().Select(i => i.Id), StringComparer.Ordinal);
            resize.PurgeExcept(live);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[gallery-resize] purge failed: {ex.Message}");
        }
    }

    private static string ContentTypeFor(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            ".avif" => "image/avif",
            ".mp4" or ".m4v" => "video/mp4",
            ".webm" => "video/webm",
            ".mov" => "video/quicktime",
            _ => "application/octet-stream",
        };
}
