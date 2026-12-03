using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Auth;
using Nexus.Service.Models.PerfOverlay;
using Nexus.Service.PerfOverlay;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;

namespace Nexus.Service.Routes;

/// <summary>
/// The in-game performance overlay: its settings and live preview for the dashboard (local desktop only),
/// and the feed and shortcut state the nexus-overlay host polls and posts with the service token.
/// </summary>
public static class PerfOverlayRoutes
{
    private const int DefaultGraphFrames = 200;

    public static void MapPerfOverlayEndpoints(this WebApplication app)
    {
        app.MapGet("/perf-overlay", (IConfigStore store, PerfOverlayRuntime runtime) =>
            Results.Json(ToResponse(store.Load().PerfOverlay, runtime), AppJsonContext.Default.PerfOverlaySettingsResponse))
            .LocalhostOnly();

        app.MapPost("/perf-overlay", (PerfOverlaySettingsPatch? body, IConfigStore store, PerfOverlayRuntime runtime) =>
        {
            if (body is null)
                return Results.BadRequest(Models.ApiResponse.Fail("settings required"));
            store.Update(s => s.PerfOverlay = Apply(s.PerfOverlay, body));
            if (body.Enabled == false)
                runtime.ReportHotkey("");
            return Results.Json(ToResponse(store.Load().PerfOverlay, runtime), AppJsonContext.Default.PerfOverlaySettingsResponse);
        }).LocalhostOnly();

        // The open Settings section renews this while mounted, so the overlay shows as if "Always" were set.
        app.MapPost("/perf-overlay/preview", (PerfOverlayPreviewBody? body, PerfOverlayRuntime runtime) =>
        {
            runtime.SetPreview(OperatingSystem.IsWindows() && (body?.Active ?? false));
            return Results.Ok(Models.ApiResponse.Ok("ok"));
        }).LocalhostOnly();

        // One request per overlay tick; the host reports its shortcut registration on the same call.
        app.MapGet("/overlay/perf", (int? frames, string? hotkey, HttpContext ctx, PerfOverlayFeed feed,
            PerfOverlayRuntime runtime, TokenService tokens) =>
        {
            if (!ServiceTokenRequests.HasServiceToken(ctx, tokens))
                return Results.Unauthorized();
            if (hotkey is not null)
                runtime.ReportHotkey(hotkey);
            return Results.Json(feed.Read(frames ?? DefaultGraphFrames), AppJsonContext.Default.PerfOverlayFeedResponse);
        });

        app.MapPost("/overlay/perf/hidden", (PerfOverlayHiddenBody? body, HttpContext ctx, IConfigStore store, TokenService tokens) =>
        {
            if (!ServiceTokenRequests.HasServiceToken(ctx, tokens))
                return Results.Unauthorized();
            if (body is null)
                return Results.BadRequest(Models.ApiResponse.Fail("hidden required"));
            if (store.Load().PerfOverlay.Hidden != body.Hidden)
                store.Update(s => s.PerfOverlay.Hidden = body.Hidden);
            return Results.Ok(Models.ApiResponse.Ok("ok"));
        });
    }

    /// <summary>The perfOverlay block of /overlay/state.</summary>
    public static PerfOverlayStateDto State(PerfOverlaySettings stored, bool preview)
    {
        var s = PerfOverlayRules.Normalized(stored);
        return new PerfOverlayStateDto
        {
            Enabled = s.Enabled && OperatingSystem.IsWindows(),
            Preview = preview,
            Hidden = s.Hidden,
            Show = s.Show,
            Corner = s.Corner,
            DisplayId = s.DisplayId,
            ScalePercent = s.ScalePercent,
            ShowGpu = s.ShowGpu,
            ShowCpu = s.ShowCpu,
            ShowRam = s.ShowRam,
            ShowFps = s.ShowFps,
            ShowFrametime = s.ShowFrametime,
            ShowClock = s.ShowClock,
            ShowPower = s.ShowPower,
            Plate = s.Plate,
            HideFromCapture = s.HideFromCapture,
            IntervalMs = s.IntervalMs,
        };
    }

    /// <summary>The stored settings with <paramref name="patch"/> applied; turning the overlay on clears a shortcut hide.</summary>
    internal static PerfOverlaySettings Apply(PerfOverlaySettings? current, PerfOverlaySettingsPatch patch)
    {
        var s = PerfOverlayRules.Normalized(current);
        if (patch.Enabled is { } enabled)
        {
            if (enabled && !s.Enabled) s.Hidden = false;
            s.Enabled = enabled;
        }
        if (patch.Hidden is { } hidden) s.Hidden = hidden;
        if (patch.Show is not null) s.Show = patch.Show;
        if (patch.Corner is not null) s.Corner = patch.Corner;
        if (patch.DisplayId is not null) s.DisplayId = patch.DisplayId;
        if (patch.ScalePercent is { } scale) s.ScalePercent = scale;
        if (patch.ShowGpu is { } gpu) s.ShowGpu = gpu;
        if (patch.ShowCpu is { } cpu) s.ShowCpu = cpu;
        if (patch.ShowRam is { } ram) s.ShowRam = ram;
        if (patch.ShowFps is { } fps) s.ShowFps = fps;
        if (patch.ShowFrametime is { } frametime) s.ShowFrametime = frametime;
        if (patch.ShowClock is { } clock) s.ShowClock = clock;
        if (patch.ShowPower is { } power) s.ShowPower = power;
        if (patch.Plate is { } plate) s.Plate = plate;
        if (patch.HideFromCapture is { } hide) s.HideFromCapture = hide;
        if (patch.IntervalMs is { } interval) s.IntervalMs = interval;
        return PerfOverlayRules.Normalized(s);
    }

    private static PerfOverlaySettingsResponse ToResponse(PerfOverlaySettings stored, PerfOverlayRuntime runtime)
    {
        var s = PerfOverlayRules.Normalized(stored);
        return new PerfOverlaySettingsResponse
        {
            Supported = OperatingSystem.IsWindows(),
            CaptureExclusionSupported = PerfOverlayRules.CaptureExclusionSupported(Environment.OSVersion),
            HotkeyStatus = runtime.HotkeyStatus,
            Enabled = s.Enabled,
            Hidden = s.Hidden,
            Show = s.Show,
            Corner = s.Corner,
            DisplayId = s.DisplayId,
            ScalePercent = s.ScalePercent,
            ShowGpu = s.ShowGpu,
            ShowCpu = s.ShowCpu,
            ShowRam = s.ShowRam,
            ShowFps = s.ShowFps,
            ShowFrametime = s.ShowFrametime,
            ShowClock = s.ShowClock,
            ShowPower = s.ShowPower,
            Plate = s.Plate,
            HideFromCapture = s.HideFromCapture,
            IntervalMs = s.IntervalMs,
        };
    }
}
