using Nexus.Service.Auth;
using Nexus.Service.Models;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Profiles;
using Nexus.Service.Serialization;
using Nexus.Service.Sockets;

namespace Nexus.Service.Routes;

/// <summary>Named desktop dashboard layouts. Dashboard-only, like the panel preset routes; every change rides the prefs topic, which the dashboard already refetches its layout on.</summary>
public static class DashboardPresetRoutes
{
    public static void MapDashboardPresetEndpoints(this WebApplication app)
    {
        app.MapGet("/dashboard/presets", (IConfigStore store) =>
            Results.Json(DashboardPresets.ToResponse(store.Load().Panel), AppJsonContext.Default.DashboardPresetsResponse));

        app.MapPost("/dashboard/presets/seed", (DashboardPresetSeedBody body, HttpContext ctx, IConfigStore store, MultiplexHub hub) =>
        {
            if (RemoteAssistRequest.IsRepMarked(ctx)
                && Nexus.Service.Deck.DeckActionPolicy.IntroducesOsTouching(body.Presets, store.Load()))
            {
                return RemoteAssistRequest.RefuseOsAction();
            }
            var seeded = false;
            DashboardPresetsResponse result = new();
            store.Update(s =>
            {
                seeded = DashboardPresets.Seed(s.Panel, body.Presets);
                result = DashboardPresets.ToResponse(s.Panel);
            });
            if (seeded)
                PanelTopics.BroadcastPrefs(hub);
            return Results.Json(result, AppJsonContext.Default.DashboardPresetsResponse);
        });

        app.MapPost("/dashboard/presets", (PanelPresetNameBody body, IConfigStore store, MultiplexHub hub) =>
        {
            var name = (body.Name ?? "").Trim();
            if (name.Length == 0)
                return Results.BadRequest(ApiResponse.Fail("preset name required"));
            var created = false;
            DashboardPresetsResponse result = new();
            store.Update(s =>
            {
                created = DashboardPresets.Create(s.Panel, name, body.Fresh);
                result = DashboardPresets.ToResponse(s.Panel);
            });
            if (!created)
                return Results.BadRequest(ApiResponse.Fail($"Preset cap of {DashboardPresets.Cap} reached"));
            PanelTopics.BroadcastPrefs(hub);
            return Results.Json(result, AppJsonContext.Default.DashboardPresetsResponse);
        });

        app.MapPut("/dashboard/presets/{presetId}", (string presetId, PanelPresetNameBody body, IConfigStore store, MultiplexHub hub) =>
        {
            var name = (body.Name ?? "").Trim();
            if (name.Length == 0)
                return Results.BadRequest(ApiResponse.Fail("preset name required"));
            var found = false;
            DashboardPresetsResponse result = new();
            store.Update(s =>
            {
                found = DashboardPresets.Rename(s.Panel, presetId, name);
                result = DashboardPresets.ToResponse(s.Panel);
            });
            if (!found)
                return Results.NotFound(ApiResponse.Fail("preset not found"));
            PanelTopics.BroadcastPrefs(hub);
            return Results.Json(result, AppJsonContext.Default.DashboardPresetsResponse);
        });

        app.MapDelete("/dashboard/presets/{presetId}", (string presetId, IConfigStore store, MultiplexHub hub) =>
        {
            DashboardPresetsResponse result = new();
            store.Update(s =>
            {
                DashboardPresets.Delete(s.Panel, presetId);
                result = DashboardPresets.ToResponse(s.Panel);
            });
            PanelTopics.BroadcastPrefs(hub);
            return Results.Json(result, AppJsonContext.Default.DashboardPresetsResponse);
        });

        app.MapPost("/dashboard/presets/{presetId}/activate", (string presetId, IConfigStore store, MultiplexHub hub) =>
        {
            var found = false;
            DashboardPresetsResponse result = new();
            store.Update(s =>
            {
                found = DashboardPresets.Activate(s.Panel, presetId);
                result = DashboardPresets.ToResponse(s.Panel);
            });
            if (!found)
                return Results.NotFound(ApiResponse.Fail("preset not found"));
            PanelTopics.BroadcastPrefs(hub);
            return Results.Json(result, AppJsonContext.Default.DashboardPresetsResponse);
        });

        app.MapGet("/dashboard/presets/{presetId}/export", (string presetId, IConfigStore store, Nexus.Service.Deck.DeckImageStore images) =>
        {
            var preset = DashboardPresets.GetForExport(store.Load().Panel, presetId);
            if (preset is null)
                return Results.NotFound(ApiResponse.Fail("preset not found"));
            var bytes = PresetPackage.WriteDashboard(preset, store.Load().StreamDeck, images);
            var fileName = PresetPackage.SafeExportFileName(preset.Name) + ".nexus-preset";
            return Results.File(bytes, "application/zip", fileName);
        }).LocalhostOnly();

        app.MapPost("/dashboard/presets/import", async (HttpContext ctx, IConfigStore store, MultiplexHub hub,
            Nexus.Service.Deck.DeckImageStore images, Nexus.Service.Deck.ListedAppIds listed, Nexus.Service.Auth.TokenService tokens) =>
        {
            using var body = await PresetPackage.ReadRequestBodyAsync(ctx);
            if (body is null)
                return Results.BadRequest(ApiResponse.Fail(PresetPackageError.InvalidFile));

            var read = PresetPackage.Read(body, PresetPackageKind.Dashboard);
            if (!read.Ok)
                return Results.BadRequest(ApiResponse.Fail(read.ErrorCode!));

            if (RemoteAssistRequest.IsRepMarked(ctx)
                && (Nexus.Service.Deck.DeckActionPolicy.IntroducesOsTouching(read.Manifest!.Dashboard?.Layout, stored: null)
                    || PresetDeckBundle.IntroducesOsTouching(read.Manifest)))
            {
                return RemoteAssistRequest.RefuseOsAction();
            }

            var layout = read.Manifest!.Dashboard!.Layout;
            var isListed = listed.Snapshot();
            if (DeckImportPrivilege.Check(ctx, tokens, PresetDeckBundle.PrivilegedActions(read.Manifest, [layout], isListed), out var dropPrivileged) is { } refusal)
                return refusal;
            if (dropPrivileged)
                Nexus.Service.Deck.DeckLayoutPolicy.StripPrivileged(layout, isListed);

            PresetPackage.RestoreDeckImages(images, read.DeckImages);
            var deckAdded = false;
            var imported = false;
            DashboardPresetsResponse result = new();
            store.Update(s =>
            {
                if (DashboardPresets.CanImport(s.Panel))
                {
                    deckAdded = PresetDeckBundle.Restore(
                        s, read.Manifest!, [layout], dropPrivileged, isListed);
                }
                imported = DashboardPresets.Import(s.Panel, read.Manifest!.Dashboard!, read.Manifest.Name, ctx.Request.Query["liveName"].ToString());
                result = DashboardPresets.ToResponse(s.Panel);
            });
            if (deckAdded)
                DeckRoutes.BroadcastPresetsChanged(hub, store);
            if (!imported)
                return Results.BadRequest(ApiResponse.Fail(PresetPackageError.CapReached));

            PanelTopics.BroadcastPrefs(hub);
            return Results.Json(result, AppJsonContext.Default.DashboardPresetsResponse);
        }).LocalhostOnly();
    }
}
