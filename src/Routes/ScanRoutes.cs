using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Models;
using Nexus.Service.Scan;
using Nexus.Service.Serialization;

namespace Nexus.Service.Routes;

/// <summary>Wingman Scan: inventory findings, marks and the two confirmed actions.</summary>
public static class ScanRoutes
{
    public static void MapScanEndpoints(this WebApplication app)
    {
        app.MapPost("/scan/run", (ScanService scan) =>
            Results.Json(scan.Start(), AppJsonContext.Default.ScanRunResponse));

        app.MapPost("/scan/cancel", (ScanService scan) =>
            scan.Cancel() ? Results.Ok(ApiResponse.Ok()) : Results.Conflict(ApiResponse.Fail("no scan is running")));

        app.MapGet("/scan/status", (ScanService scan) =>
            Results.Json(scan.Status(), AppJsonContext.Default.ScanStatusResponse));

        app.MapGet("/scan/findings", (ScanService scan) =>
            Results.Json(scan.Findings(), AppJsonContext.Default.ScanFindingsResponse));

        app.MapGet("/scan/marks", (ScanService scan) =>
            Results.Json(scan.Marks(), AppJsonContext.Default.ScanMarksResponse));

        app.MapPut("/scan/marks/{key}", (string key, ScanMarkBody? body, ScanService scan) =>
        {
            if (body?.Mark is not { } mark || !ScanMerge.MarkValues.Contains(mark))
            {
                return Results.BadRequest(ApiResponse.Fail("mark must be known or ignored"));
            }
            return scan.SetMark(key, mark, body.Note) ? Results.Ok(ApiResponse.Ok()) : Results.NotFound(ApiResponse.Fail("item not found"));
        });

        app.MapDelete("/scan/marks/{key}", (string key, ScanService scan) =>
            scan.RemoveMark(key) ? Results.Ok(ApiResponse.Ok()) : Results.NotFound(ApiResponse.Fail("mark not found")));

        app.MapPost("/scan/first-review", (ScanService scan) =>
            scan.MarkFirstScanReviewed() ? Results.Ok(ApiResponse.Ok()) : Results.Conflict(ApiResponse.Fail("the first scan has not completed")));

        app.MapPost("/scan/seen", async (HttpContext ctx, ScanService scan) =>
        {
            var body = await ReadSeenBodyAsync(ctx);
            return scan.MarkSeen(body?.Keys)
                ? Results.Ok(ApiResponse.Ok())
                : Results.BadRequest(ApiResponse.Fail($"keys must be up to {ScanService.SeenKeysMax} strings of at most {ScanService.SeenKeyMaxLength} characters"));
        });

        app.MapPost("/scan/cleanup", (ScanCleanupBody? body, ScanService scan) =>
        {
            var started = scan.StartCleanup(body);
            return started.Error ? Results.BadRequest(started) : Results.Json(started, AppJsonContext.Default.ScanCleanupStartResponse);
        });

        app.MapGet("/scan/cleanup/{jobId}", (string jobId, ScanService scan) =>
            scan.GetCleanup(jobId) is { } job
                ? Results.Json(job, AppJsonContext.Default.ScanCleanupJobResponse)
                : Results.NotFound(ApiResponse.Fail("job not found")));

        app.MapPost("/scan/items/{key}/startup", async (string key, ScanStartupBody? body, ScanService scan, CancellationToken ct) =>
        {
            if (body is null)
            {
                return Results.BadRequest(ApiResponse.Fail("enabled is required"));
            }
            var result = await scan.SetStartupAsync(key, body.Enabled, ct);
            return result.Error ? Results.BadRequest(result) : Results.Json(result, AppJsonContext.Default.ScanStartupResponse);
        });

        app.MapPost("/scan/items/{key}/uninstall", async (string key, ScanService scan, CancellationToken ct) =>
        {
            var result = await scan.UninstallAsync(key, ct);
            return result.Error ? Results.BadRequest(result) : Results.Json(result, AppJsonContext.Default.ScanUninstallResponse);
        });
    }

    /// <summary>Sized for the most keys of the longest length when they are ASCII, plus JSON framing; non-ASCII keys that escape larger are refused.</summary>
    internal const int SeenBodyLimitBytes = 512 * 1024;

    // The service-wide body limit is sized for media uploads, so this route sets its own before reading; a declared length over it is refused up front, a chunked body by Kestrel.
    private static async Task<ScanSeenBody?> ReadSeenBodyAsync(HttpContext ctx)
    {
        if (ctx.Request.ContentLength > SeenBodyLimitBytes)
        {
            return null;
        }
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
        {
            size.MaxRequestBodySize = SeenBodyLimitBytes;
        }
        try
        {
            return await System.Text.Json.JsonSerializer.DeserializeAsync(ctx.Request.Body, AppJsonContext.Default.ScanSeenBody, ctx.RequestAborted);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or BadHttpRequestException)
        {
            return null;
        }
    }
}
