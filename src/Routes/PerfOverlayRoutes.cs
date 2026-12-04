using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Auth;
using Nexus.Service.Models.PerfOverlay;
using Nexus.Service.PerfOverlay;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;

namespace Nexus.Service.Routes;

/// <summary>
/// The in-game performance overlay: its settings for the dashboard (local desktop only), and the feed
/// the nexus-overlay host polls with the service token.
/// </summary>
public static class PerfOverlayRoutes
{
    private const int DefaultGraphFrames = 200;

    public static void MapPerfOverlayEndpoints(this WebApplication app)
    {
        app.MapGet("/perf-overlay", (IConfigStore store, PerfOverlayFeed feed) =>
            Body(store, feed))
            .LocalhostOnly();

        app.MapPost("/perf-overlay", (PerfOverlaySettingsPatch? body, IConfigStore store, PerfOverlayFeed feed) =>
        {
            if (body is null)
                return Results.BadRequest(Models.ApiResponse.Fail("settings required"));
            if (body.Preset is not null && !IsKnownPreset(PerfOverlayRules.Normalized(store.Load().PerfOverlay), body.Preset))
                return Results.BadRequest(Models.ApiResponse.Fail("unknown preset"));
            store.Update(s => s.PerfOverlay = Apply(s.PerfOverlay, body));
            return Body(store, feed);
        }).LocalhostOnly();

        app.MapPost("/perf-overlay/presets", (PerfOverlayPresetBody? body, IConfigStore store, PerfOverlayFeed feed) =>
        {
            var name = PerfOverlayRules.CleanName(body?.Name);
            if (name is null)
                return Results.BadRequest(Models.ApiResponse.Fail($"name must be 1 to {PerfOverlayRules.MaxPresetNameLength} characters"));
            return SaveNamed(store, name)
                ? Body(store, feed)
                : Results.Json(Models.ApiResponse.Fail($"at most {PerfOverlayRules.MaxSavedPresets} saved presets"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status409Conflict);
        }).LocalhostOnly();

        app.MapPatch("/perf-overlay/presets/{id}", (string id, PerfOverlayPresetBody? body, IConfigStore store, PerfOverlayFeed feed) =>
        {
            var name = PerfOverlayRules.CleanName(body?.Name);
            if (name is null)
                return Results.BadRequest(Models.ApiResponse.Fail($"name must be 1 to {PerfOverlayRules.MaxPresetNameLength} characters"));
            return RenameNamed(store, id, name) ? Body(store, feed) : Results.NotFound(Models.ApiResponse.Fail("preset not found"));
        }).LocalhostOnly();

        app.MapDelete("/perf-overlay/presets/{id}", (string id, IConfigStore store, PerfOverlayFeed feed) =>
            DeleteNamed(store, id) ? Body(store, feed) : Results.NotFound(Models.ApiResponse.Fail("preset not found")))
            .LocalhostOnly();

        app.MapPost("/perf-overlay/presets/{id}/reset", (string id, IConfigStore store, PerfOverlayFeed feed) =>
        {
            if (!PerfOverlayPresets.IsBuiltIn(id))
                return Results.NotFound(Models.ApiResponse.Fail("preset not found"));
            ResetBuiltIn(store, id);
            return Body(store, feed);
        }).LocalhostOnly();

        app.MapPost("/perf-overlay/editing", (PerfOverlayEditingBody? body, PerfOverlayEditing editing) =>
        {
            if (body is null)
                return Results.BadRequest(Models.ApiResponse.Fail("editing required"));
            editing.Set(body.Editing, body.Client);
            return Results.Ok(Models.ApiResponse.Ok());
        }).LocalhostOnly();

        // One request per overlay tick.
        app.MapGet("/overlay/perf", (int? frames, HttpContext ctx, PerfOverlayFeed feed, TokenService tokens) =>
        {
            if (!ServiceTokenRequests.HasServiceToken(ctx, tokens))
                return Results.Unauthorized();
            return Results.Json(feed.Read(frames ?? DefaultGraphFrames), AppJsonContext.Default.PerfOverlayFeedResponse);
        });
    }

    // Each write decides and commits inside one store lock, so a rejection writes and notifies nothing, whatever races it.
    internal static bool SaveNamed(IConfigStore store, string name) => store.TryUpdate(s =>
    {
        var next = SavePreset(s.PerfOverlay, name, out var saved);
        if (saved) s.PerfOverlay = next;
        return saved;
    });

    internal static bool RenameNamed(IConfigStore store, string id, string name) => store.TryUpdate(s =>
    {
        var next = RenamePreset(s.PerfOverlay, id, name, out var found);
        if (found) s.PerfOverlay = next;
        return found;
    });

    internal static bool DeleteNamed(IConfigStore store, string id) => store.TryUpdate(s =>
    {
        var next = DeletePreset(s.PerfOverlay, id, out var found);
        if (found) s.PerfOverlay = next;
        return found;
    });

    private static bool IsKnownPreset(PerfOverlaySettings normalized, string id) =>
        PerfOverlayRules.PresetLook(id, normalized.PresetOverrides, normalized.SavedPresets) is not null;

    // Idempotent: nothing to remove writes and notifies nothing.
    internal static bool ResetBuiltIn(IConfigStore store, string id) => store.TryUpdate(s =>
    {
        var next = ResetBuiltIn(s.PerfOverlay, id, out var changed);
        if (changed) s.PerfOverlay = next;
        return changed;
    });

    /// <summary>Drops a built-in's override; when it is the selected preset its shipped look is applied.</summary>
    internal static PerfOverlaySettings ResetBuiltIn(PerfOverlaySettings? current, string id, out bool changed)
    {
        var s = PerfOverlayRules.Normalized(current);
        changed = s.PresetOverrides.Remove(id);
        if (changed && s.Preset == id && PerfOverlayPresets.BuiltIn(id) is { } builtIn) PerfOverlayRules.ApplyLook(s, builtIn);
        return PerfOverlayRules.Normalized(s);
    }

    private static IResult Body(IConfigStore store, PerfOverlayFeed feed) =>
        Results.Json(ToResponse(store.Load().PerfOverlay, feed.Availability()), AppJsonContext.Default.PerfOverlaySettingsResponse);

    /// <summary>The perfOverlay block of /overlay/state.</summary>
    public static PerfOverlayStateDto State(PerfOverlaySettings stored, bool editing = false)
    {
        var s = PerfOverlayRules.Normalized(stored);
        return new PerfOverlayStateDto
        {
            Enabled = s.Enabled && OperatingSystem.IsWindows(),
            DisplayId = s.DisplayId,
            HideFromCapture = s.HideFromCapture,
            Corner = s.Corner,
            OffsetX = s.OffsetX,
            OffsetY = s.OffsetY,
            ScalePercent = s.ScalePercent,
            Layout = s.Layout,
            ValueColor = s.ValueColor,
            LabelColor = s.LabelColor,
            Outline = s.Outline,
            Plate = s.Plate,
            PlateOpacity = s.PlateOpacity,
            PlateColor = s.PlateColor,
            ThresholdColors = s.ThresholdColors,
            GraphSize = s.GraphSize,
            Items = PerfOverlayRules.OnItems(s.Items),
            Editing = editing,
        };
    }

    /// <summary>The stored settings with <paramref name="patch"/> applied: preset first, then the scalars, then the item list; normalizing stores a changed look into the selected preset.</summary>
    internal static PerfOverlaySettings Apply(PerfOverlaySettings? current, PerfOverlaySettingsPatch patch)
    {
        var s = PerfOverlayRules.Normalized(current);
        if (patch.Preset is not null && PerfOverlayRules.PresetLook(patch.Preset, s.PresetOverrides, s.SavedPresets) is { } look)
        {
            PerfOverlayRules.ApplyLook(s, look);
            s.Preset = patch.Preset;
        }
        if (patch.Enabled is { } enabled) s.Enabled = enabled;
        if (patch.DisplayId is not null) s.DisplayId = patch.DisplayId;
        if (patch.HideFromCapture is { } hide) s.HideFromCapture = hide;
        if (patch.Corner is not null) s.Corner = patch.Corner;
        if (patch.OffsetX is { } offsetX) s.OffsetX = offsetX;
        if (patch.OffsetY is { } offsetY) s.OffsetY = offsetY;
        if (patch.ScalePercent is { } scale) s.ScalePercent = scale;
        if (patch.Layout is not null) s.Layout = patch.Layout;
        if (patch.ValueColor is not null) s.ValueColor = patch.ValueColor;
        if (patch.LabelColor is not null) s.LabelColor = patch.LabelColor;
        if (patch.Outline is { } outline) s.Outline = outline;
        if (patch.Plate is { } plate) s.Plate = plate;
        if (patch.PlateOpacity is { } opacity) s.PlateOpacity = opacity;
        if (patch.PlateColor is not null) s.PlateColor = patch.PlateColor;
        if (patch.ThresholdColors is { } thresholds) s.ThresholdColors = thresholds;
        if (patch.GraphSize is not null) s.GraphSize = patch.GraphSize;
        if (patch.Items is not null) s.Items = patch.Items;
        return PerfOverlayRules.Normalized(s);
    }

    /// <summary>Saves the current look as a new preset and selects it; <paramref name="saved"/> is false at the limit.</summary>
    internal static PerfOverlaySettings SavePreset(PerfOverlaySettings? current, string name, out bool saved)
    {
        var s = PerfOverlayRules.Normalized(current);
        saved = s.SavedPresets.Count < PerfOverlayRules.MaxSavedPresets;
        if (!saved) return s;
        var id = "u-" + Guid.NewGuid().ToString("N");
        s.SavedPresets.Add(new PerfOverlaySavedPreset { Id = id, Name = name, Config = PerfOverlayRules.Compact(PerfOverlayRules.LookOf(s)) });
        s.Preset = id;
        return PerfOverlayRules.Normalized(s);
    }

    internal static PerfOverlaySettings RenamePreset(PerfOverlaySettings? current, string id, string name, out bool found)
    {
        var s = PerfOverlayRules.Normalized(current);
        var preset = s.SavedPresets.Find(p => p.Id == id);
        found = preset is not null;
        preset?.Name = name;
        return s;
    }

    /// <summary>Deletes a saved preset. When it was selected, <c>standard</c> is selected and its effective look applied.</summary>
    internal static PerfOverlaySettings DeletePreset(PerfOverlaySettings? current, string id, out bool found)
    {
        var s = PerfOverlayRules.Normalized(current);
        found = s.SavedPresets.RemoveAll(p => p.Id == id) > 0;
        if (found && s.Preset == id)
        {
            s.Preset = PerfOverlayPresets.Default;
            PerfOverlayRules.ApplyLook(s, PerfOverlayRules.PresetLook(s.Preset, s.PresetOverrides, s.SavedPresets)!);
        }
        return PerfOverlayRules.Normalized(s);
    }

    internal static PerfOverlaySettingsResponse ToResponse(PerfOverlaySettings stored, IReadOnlyDictionary<string, bool> availability)
    {
        var s = PerfOverlayRules.Normalized(stored);
        var response = new PerfOverlaySettingsResponse
        {
            Supported = OperatingSystem.IsWindows(),
            CaptureExclusionSupported = PerfOverlayRules.CaptureExclusionSupported(Environment.OSVersion),
            Enabled = s.Enabled,
            DisplayId = s.DisplayId,
            HideFromCapture = s.HideFromCapture,
            Corner = s.Corner,
            OffsetX = s.OffsetX,
            OffsetY = s.OffsetY,
            ScalePercent = s.ScalePercent,
            Preset = s.Preset,
            Layout = s.Layout,
            ValueColor = s.ValueColor,
            LabelColor = s.LabelColor,
            Outline = s.Outline,
            Plate = s.Plate,
            PlateOpacity = s.PlateOpacity,
            PlateColor = s.PlateColor,
            ThresholdColors = s.ThresholdColors,
            GraphSize = s.GraphSize,
            Items = s.Items!,
        };
        foreach (var metric in PerfOverlayCatalog.All)
        {
            response.Catalog.Add(new PerfOverlayCatalogEntry
            {
                Id = metric.Id,
                Group = metric.Group,
                Modes = metric.Modes,
                Available = !availability.TryGetValue(metric.Id, out var available) || available,
            });
        }
        foreach (var id in PerfOverlayPresets.BuiltInIds)
        {
            response.Presets.Add(new PerfOverlayPresetDto
            {
                Id = id,
                BuiltIn = true,
                Customized = s.PresetOverrides.ContainsKey(id),
                Config = PerfOverlayRules.Compact(PerfOverlayRules.PresetLook(id, s.PresetOverrides, s.SavedPresets)!),
            });
        }
        foreach (var saved in s.SavedPresets)
            response.Presets.Add(new PerfOverlayPresetDto { Id = saved.Id, BuiltIn = false, Name = saved.Name, Config = saved.Config });
        return response;
    }
}
