using System;
using System.Collections.Generic;
using System.Text.Json;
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

    public static void MapPerfOverlayEndpoints(this WebApplication app)
    {
        app.MapGet("/perf-overlay", (IConfigStore store, PerfOverlayFeed feed) =>
            Body(store, feed))
            .LocalhostOnly().SupportNever();

        app.MapPost("/perf-overlay", (PerfOverlaySettingsPatch? body, IConfigStore store, PerfOverlayFeed feed) =>
        {
            if (body is null)
                return Results.BadRequest(Models.ApiResponse.Fail("settings required"));
            if (body.Items is not null && body.Items.Exists(i => i?.Sensor is { Length: > 0 })) feed.SensorIndex.EnsureBuilt();
            return ApplyPatch(store, body, feed.SensorIndex.TypeOf)
                ? Body(store, feed)
                : Results.BadRequest(Models.ApiResponse.Fail("unknown preset"));
        }).LocalhostOnly().SupportNever();

        app.MapPost("/perf-overlay/presets", (PerfOverlayPresetBody? body, IConfigStore store, PerfOverlayFeed feed) =>
        {
            var name = PerfOverlayRules.CleanName(body?.Name);
            if (name is null)
                return Results.BadRequest(Models.ApiResponse.Fail($"name must be 1 to {PerfOverlayRules.MaxPresetNameLength} characters"));
            return SaveNamed(store, name)
                ? Body(store, feed)
                : Results.Json(Models.ApiResponse.Fail($"at most {PerfOverlayRules.MaxSavedPresets} saved presets"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status409Conflict);
        }).LocalhostOnly().SupportNever();

        app.MapPatch("/perf-overlay/presets/{id}", (string id, PerfOverlayPresetBody? body, IConfigStore store, PerfOverlayFeed feed) =>
        {
            if (PerfOverlayPresets.IsBuiltIn(id))
            {
                // A built-in may be renamed to anything valid; only an explicit empty name (or its id) goes back to the default.
                if (BuiltInNameError(body?.Name) is { } error)
                    return Results.BadRequest(Models.ApiResponse.Fail(error));
                RenameBuiltIn(store, id, body!.Name!.Trim());
                return Body(store, feed);
            }
            var name = PerfOverlayRules.CleanName(body?.Name);
            if (name is null)
                return Results.BadRequest(Models.ApiResponse.Fail($"name must be 1 to {PerfOverlayRules.MaxPresetNameLength} characters"));
            return RenameNamed(store, id, name) ? Body(store, feed) : Results.NotFound(Models.ApiResponse.Fail("preset not found"));
        }).LocalhostOnly().SupportNever();

        app.MapDelete("/perf-overlay/presets/{id}", (string id, IConfigStore store, PerfOverlayFeed feed) =>
            DeleteNamed(store, id) ? Body(store, feed) : Results.NotFound(Models.ApiResponse.Fail("preset not found")))
            .LocalhostOnly().SupportNever();

        app.MapPost("/perf-overlay/reset", (PerfOverlayResetBody? body, IConfigStore store, PerfOverlayFeed feed) =>
        {
            var part = body?.Part;
            if (part is not ("data" or "look" or "position"))
                return Results.BadRequest(Models.ApiResponse.Fail("part must be data, look or position"));
            var status = ResetPart(store, part);
            return status == StatusCodes.Status409Conflict
                ? Results.Json(Models.ApiResponse.Fail("a saved preset has no shipped values to reset to"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status409Conflict)
                : Body(store, feed);
        }).LocalhostOnly().SupportNever();

        app.MapGet("/perf-overlay/sources", (PerfOverlayFeed feed) =>
            Results.Json(feed.ReadSources(), AppJsonContext.Default.PerfOverlaySourcesResponse))
            .LocalhostOnly().SupportNever();

        app.MapPost("/perf-overlay/editing", (PerfOverlayEditingBody? body, PerfOverlayEditing editing) =>
        {
            if (body is null)
                return Results.BadRequest(Models.ApiResponse.Fail("editing required"));
            editing.Set(body.Editing, body.Client);
            return Results.Ok(Models.ApiResponse.Ok());
        }).LocalhostOnly().SupportNever();

        // One request per overlay tick.
        app.MapGet("/overlay/perf", (HttpContext ctx, PerfOverlayFeed feed, TokenService tokens) =>
        {
            if (!ServiceTokenRequests.HasServiceToken(ctx, tokens))
                return Results.Unauthorized();
            return Results.Json(feed.Read(), AppJsonContext.Default.PerfOverlayFeedResponse);
        }).SupportNever();

        app.MapGet("/overlay/perf/frames", (HttpContext ctx, long? after, PerfOverlayFeed feed, TokenService tokens) =>
        {
            if (!ServiceTokenRequests.HasServiceToken(ctx, tokens))
                return Results.Unauthorized();
            return Results.Json(feed.ReadFrames(after ?? 0), AppJsonContext.Default.PerfOverlayFramesResponse);
        }).SupportNever();
    }

    /// <summary>The problem with a built-in's new name, or null: a missing name is an error and only an explicit empty one clears it.</summary>
    internal static string? BuiltInNameError(string? name)
    {
        if (name is null) return "name required";
        var trimmed = name.Trim();
        return trimmed.Length > 0 && PerfOverlayRules.CleanName(trimmed) is null
            ? $"name must be empty or up to {PerfOverlayRules.MaxPresetNameLength} characters"
            : null;
    }

    /// <summary>Applies a settings patch inside one store lock; false for an unknown preset, and a patch that changes nothing writes and notifies nothing.</summary>
    internal static bool ApplyPatch(IConfigStore store, PerfOverlaySettingsPatch patch, Func<string, string?>? sensorType = null)
    {
        var known = true;
        store.TryUpdate(s =>
        {
            var current = PerfOverlayRules.Normalized(s.PerfOverlay);
            if (patch.Preset is not null && PerfOverlayRules.PresetLook(patch.Preset, current.PresetOverrides, current.SavedPresets) is null)
            {
                known = false;
                return false;
            }
            var next = Apply(s.PerfOverlay, patch, sensorType);
            if (SameSettings(current, next)) return false;
            s.PerfOverlay = next;
            return true;
        });
        return known;
    }

    private static bool SameSettings(PerfOverlaySettings a, PerfOverlaySettings b) =>
        JsonSerializer.Serialize(a, PersistenceJsonContext.Default.PerfOverlaySettings) == JsonSerializer.Serialize(b, PersistenceJsonContext.Default.PerfOverlaySettings);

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

    /// <summary>Sets a built-in preset's name, or removes it for an empty name; writes and notifies nothing when it already matches.</summary>
    internal static bool RenameBuiltIn(IConfigStore store, string id, string name) => store.TryUpdate(s =>
    {
        var next = RenameBuiltIn(s.PerfOverlay, id, name, out var changed);
        if (changed) s.PerfOverlay = next;
        return changed;
    });

    internal static PerfOverlaySettings RenameBuiltIn(PerfOverlaySettings? current, string id, string name, out bool changed)
    {
        var s = PerfOverlayRules.Normalized(current);
        var clean = PerfOverlayRules.CleanName(name);
        var before = s.PresetNames.TryGetValue(id, out var existing) ? existing : null;
        if (clean is null || string.Equals(clean, id, StringComparison.OrdinalIgnoreCase)) s.PresetNames.Remove(id);
        else s.PresetNames[id] = clean;
        s = PerfOverlayRules.Normalized(s);
        changed = (s.PresetNames.TryGetValue(id, out var after) ? after : null) != before;
        return s;
    }

    internal static bool DeleteNamed(IConfigStore store, string id) => store.TryUpdate(s =>
    {
        var next = DeletePreset(s.PerfOverlay, id, out var found);
        if (found) s.PerfOverlay = next;
        return found;
    });

    /// <summary>Resets one tab inside one store lock: returns the HTTP status (200, or 409 for data or look on a saved preset); a reset that changes nothing writes and notifies nothing.</summary>
    internal static int ResetPart(IConfigStore store, string part)
    {
        var status = StatusCodes.Status200OK;
        store.TryUpdate(s =>
        {
            var next = ResetPart(s.PerfOverlay, part, out var result, out var changed);
            status = result;
            if (!changed) return false;
            s.PerfOverlay = next;
            return true;
        });
        return status;
    }

    /// <summary>
    /// Restores one tab to its defaults. Data and look restore the selected built-in's shipped values (a saved preset has none:
    /// 409); position restores the global defaults. <paramref name="changed"/> is false when it already matched.
    /// </summary>
    internal static PerfOverlaySettings ResetPart(PerfOverlaySettings? current, string part, out int status, out bool changed)
    {
        var s = PerfOverlayRules.Normalized(current);
        status = StatusCodes.Status200OK;
        changed = false;
        if (part == "position")
        {
            changed = s.DisplayId != "" || s.Corner != "top-left" || s.OffsetX != 0 || s.OffsetY != 0 || s.ScalePercent != 100;
            s.DisplayId = "";
            s.Corner = "top-left";
            s.OffsetX = 0;
            s.OffsetY = 0;
            s.ScalePercent = 100;
            return s;
        }
        if (PerfOverlayPresets.BuiltIn(s.Preset) is not { } builtIn)
        {
            status = StatusCodes.Status409Conflict;
            return s;
        }
        var before = PerfOverlayRules.LookOf(s);
        var look = before;
        if (part == "data")
        {
            look = PerfOverlayRules.LookOf(s);
            look.Items = builtIn.Items;
        }
        else
        {
            look = builtIn;
            look.Items = before.Items;
        }
        PerfOverlayRules.ApplyLook(s, look);
        s = PerfOverlayRules.Normalized(s);
        changed = !PerfOverlayRules.SameLook(PerfOverlayRules.LookOf(s), before);
        return s;
    }

    /// <summary>Which tabs differ from their defaults: data and look only for a built-in selection, position from the global defaults.</summary>
    internal static PerfOverlayResettable Resettable(PerfOverlaySettings normalized)
    {
        var result = new PerfOverlayResettable
        {
            Position = normalized.DisplayId != "" || normalized.Corner != "top-left" || normalized.OffsetX != 0 || normalized.OffsetY != 0 || normalized.ScalePercent != 100,
        };
        if (PerfOverlayPresets.BuiltIn(normalized.Preset) is { } builtIn)
        {
            var look = PerfOverlayRules.LookOf(normalized);
            result.Data = !PerfOverlayRules.SameItems(look.Items, builtIn.Items);
            look.Items = builtIn.Items;
            result.Look = !PerfOverlayRules.SameLook(look, builtIn);
        }
        return result;
    }

    private static IResult Body(IConfigStore store, PerfOverlayFeed feed) =>
        Results.Json(ToResponse(store.Load().PerfOverlay, feed.Availability()), AppJsonContext.Default.PerfOverlaySettingsResponse);

    /// <summary>The perfOverlay block of /overlay/state. <paramref name="sensorType"/> maps a sensor id to its type for units and tags.</summary>
    public static PerfOverlayStateDto State(PerfOverlaySettings stored, bool editing = false, Func<string, string?>? sensorType = null)
    {
        var s = PerfOverlayRules.Normalized(stored, sensorType);
        return new PerfOverlayStateDto
        {
            Mode = OperatingSystem.IsWindows() ? s.Mode : PerfOverlayRules.ModeOff,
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
            PlateOpacity = s.PlateOpacity,
            ThresholdColors = s.ThresholdColors,
            GraphSize = s.GraphSize,
            Items = StateItems(s.Items!, sensorType),
            Editing = editing,
        };
    }

    internal static List<PerfOverlayStateItem> StateItems(IEnumerable<PerfOverlayItem> items, Func<string, string?>? sensorType)
    {
        var result = new List<PerfOverlayStateItem>();
        foreach (var item in items)
        {
            // The effective source: a sensor when set, else the metric (Auto).
            var row = new PerfOverlayStateItem { Id = item.Id, Label = item.Label ?? "", Metric = item.Sensor is null ? item.Metric : null, Show = item.Show, Color = item.Color };
            if (item.Sensor is not null)
            {
                var kind = PerfOverlaySensorKind.Of(sensorType?.Invoke(item.Sensor));
                row.Unit = kind.Unit;
                row.SubLabel = kind.Tag;
                row.Format = kind.Format;
                row.Template = kind.Template;
            }
            else if (item.Metric is not null && PerfOverlayCatalog.Find(item.Metric) is { } metric)
            {
                row.Unit = metric.Unit;
                row.SubLabel = metric.SubLabel;
                row.Prefix = metric.Prefix;
                row.Format = metric.Format;
                row.Template = metric.Template;
            }
            result.Add(row);
        }
        return result;
    }

    /// <summary>Turns a hidden overlay on as it is; a shown one moves to the next preset in the picker's order (built-ins, then saved), wrapping.</summary>
    internal static PerfOverlaySettings NextPreset(PerfOverlaySettings? current)
    {
        var s = PerfOverlayRules.Normalized(current);
        if (!PerfOverlayRules.IsActive(s.Mode))
        {
            s.Mode = PerfOverlayRules.NormalizedLastOnMode(s.LastOnMode);
            return s;
        }
        var ids = new List<string>(PerfOverlayPresets.BuiltInIds);
        foreach (var saved in s.SavedPresets)
        {
            ids.Add(saved.Id);
        }
        return Apply(s, new PerfOverlaySettingsPatch { Preset = ids[(ids.IndexOf(s.Preset) + 1) % ids.Count] });
    }

    /// <summary>The stored settings with <paramref name="patch"/> applied: preset first, then the scalars, then the item list; normalizing stores a changed look into the selected preset.</summary>
    internal static PerfOverlaySettings Apply(PerfOverlaySettings? current, PerfOverlaySettingsPatch patch, Func<string, string?>? sensorType = null)
    {
        var s = PerfOverlayRules.Normalized(current, sensorType);
        if (patch.Preset is not null && PerfOverlayRules.PresetLook(patch.Preset, s.PresetOverrides, s.SavedPresets) is { } look)
        {
            PerfOverlayRules.ApplyLook(s, look);
            s.Preset = patch.Preset;
        }
        if (patch.Mode is not null) s.Mode = patch.Mode;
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
        if (patch.PlateOpacity is { } opacity) s.PlateOpacity = opacity;
        if (patch.ThresholdColors is { } thresholds) s.ThresholdColors = thresholds;
        if (patch.GraphSize is not null) s.GraphSize = patch.GraphSize;
        if (patch.Items is not null) s.Items = patch.Items;
        return PerfOverlayRules.Normalized(s, sensorType);
    }

    /// <summary>Saves the current look as a new preset and selects it; <paramref name="saved"/> is false at the limit.</summary>
    internal static PerfOverlaySettings SavePreset(PerfOverlaySettings? current, string name, out bool saved)
    {
        var s = PerfOverlayRules.Normalized(current);
        saved = s.SavedPresets.Count < PerfOverlayRules.MaxSavedPresets;
        if (!saved) return s;
        var id = "u-" + Guid.NewGuid().ToString("N");
        s.SavedPresets.Add(new PerfOverlaySavedPreset { Id = id, Name = name, Config = PerfOverlayRules.LookOf(s) });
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
            Mode = s.Mode,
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
            PlateOpacity = s.PlateOpacity,
            ThresholdColors = s.ThresholdColors,
            GraphSize = s.GraphSize,
            Items = s.Items!,
            Resettable = Resettable(s),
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
                Name = s.PresetNames.TryGetValue(id, out var customName) ? customName : null,
                Config = PerfOverlayRules.PresetLook(id, s.PresetOverrides, s.SavedPresets)!,
            });
        }
        foreach (var saved in s.SavedPresets)
            response.Presets.Add(new PerfOverlayPresetDto { Id = saved.Id, BuiltIn = false, Name = saved.Name, Config = saved.Config });
        return response;
    }
}
