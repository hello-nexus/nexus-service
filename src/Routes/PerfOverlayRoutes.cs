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
/// The in-game performance overlay: its settings for the dashboard (local desktop only), and the feed
/// the nexus-overlay host polls with the service token.
/// </summary>
public static class PerfOverlayRoutes
{
    private const int DefaultGraphFrames = 200;

    public static void MapPerfOverlayEndpoints(this WebApplication app)
    {
        app.MapGet("/perf-overlay", (IConfigStore store) =>
            Results.Json(ToResponse(store.Load().PerfOverlay), AppJsonContext.Default.PerfOverlaySettingsResponse))
            .LocalhostOnly();

        app.MapPost("/perf-overlay", (PerfOverlaySettingsPatch? body, IConfigStore store) =>
        {
            if (body is null)
                return Results.BadRequest(Models.ApiResponse.Fail("settings required"));
            store.Update(s => s.PerfOverlay = Apply(s.PerfOverlay, body));
            return Results.Json(ToResponse(store.Load().PerfOverlay), AppJsonContext.Default.PerfOverlaySettingsResponse);
        }).LocalhostOnly();

        // One request per overlay tick.
        app.MapGet("/overlay/perf", (int? frames, HttpContext ctx, PerfOverlayFeed feed, TokenService tokens) =>
        {
            if (!ServiceTokenRequests.HasServiceToken(ctx, tokens))
                return Results.Unauthorized();
            return Results.Json(feed.Read(frames ?? DefaultGraphFrames), AppJsonContext.Default.PerfOverlayFeedResponse);
        });
    }

    /// <summary>The perfOverlay block of /overlay/state.</summary>
    public static PerfOverlayStateDto State(PerfOverlaySettings stored)
    {
        var s = PerfOverlayRules.Normalized(stored);
        return new PerfOverlayStateDto
        {
            Enabled = s.Enabled && OperatingSystem.IsWindows(),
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
        };
    }

    /// <summary>The stored settings with <paramref name="patch"/> applied.</summary>
    internal static PerfOverlaySettings Apply(PerfOverlaySettings? current, PerfOverlaySettingsPatch patch)
    {
        var s = PerfOverlayRules.Normalized(current);
        if (patch.Enabled is { } enabled) s.Enabled = enabled;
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
        return PerfOverlayRules.Normalized(s);
    }

    private static PerfOverlaySettingsResponse ToResponse(PerfOverlaySettings stored)
    {
        var s = PerfOverlayRules.Normalized(stored);
        return new PerfOverlaySettingsResponse
        {
            Supported = OperatingSystem.IsWindows(),
            CaptureExclusionSupported = PerfOverlayRules.CaptureExclusionSupported(Environment.OSVersion),
            Enabled = s.Enabled,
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
        };
    }
}
