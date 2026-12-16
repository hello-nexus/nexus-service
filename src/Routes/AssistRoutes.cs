#if OFFICIAL_BUILD || DEV_TOOLS
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Assist.Audit;
using Nexus.Service.Assist.Directory;
using Nexus.Service.Assist.Envelope;
using Nexus.Service.Assist.Session;
using Nexus.Service.Auth;
using Nexus.Service.Store;
using Nexus.Service.Widgets;
#if DEV_TOOLS
using Nexus.Service.Assist.Dev;
#endif

namespace Nexus.Service.Routes;

public sealed record AssistStartOfferRequest(
    [property: JsonPropertyName("appId")] string? AppId);

public sealed record AssistStartOfferResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("localSessionId")] string? LocalSessionId = null,
    [property: JsonPropertyName("sessionId")] string? SessionId = null,
    [property: JsonPropertyName("brandId")] string? BrandId = null,
    [property: JsonPropertyName("brandName")] string? BrandName = null,
    [property: JsonPropertyName("locator4")] string? Locator4 = null,
    [property: JsonPropertyName("displayCode")] string? DisplayCode = null,
    [property: JsonPropertyName("offerTtlSeconds")] int OfferTtlSeconds = 0,
    [property: JsonPropertyName("offerRemainingSeconds")] long OfferRemainingSeconds = 0,
    [property: JsonPropertyName("error")] string? Error = null);

public sealed record AssistActionResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("error")] string? Error = null);

public sealed record AssistExtendResponseDto(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("newMaxSessionExpUnixSeconds")] long NewMaxSessionExpUnixSeconds = 0,
    [property: JsonPropertyName("remainingSessionSeconds")] long RemainingSessionSeconds = 0,
    [property: JsonPropertyName("error")] string? Error = null);

public sealed record AssistExportActivityDto(
    [property: JsonPropertyName("exportId")] string ExportId,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("totalBytes")] long TotalBytes,
    [property: JsonPropertyName("sha256Digest")] string Sha256Digest,
    [property: JsonPropertyName("startedAtUtcMs")] ulong StartedAtUtcMs,
    [property: JsonPropertyName("completedAtUtcMs")] ulong? CompletedAtUtcMs);

public sealed record AssistStatusResponse(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("localSessionId")] string? LocalSessionId,
    [property: JsonPropertyName("sessionId")] string? SessionId,
    [property: JsonPropertyName("brandId")] string? BrandId,
    [property: JsonPropertyName("brandName")] string? BrandName,
    [property: JsonPropertyName("displayCode")] string? DisplayCode,
    [property: JsonPropertyName("offerRemainingSeconds")] long OfferRemainingSeconds,
    [property: JsonPropertyName("repDisplayName")] string? RepDisplayName,
    [property: JsonPropertyName("repId")] string? RepId,
    [property: JsonPropertyName("elapsedSeconds")] long ElapsedSeconds,
    [property: JsonPropertyName("remainingSessionSeconds")] long RemainingSessionSeconds,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("canExtend")] bool CanExtend,
    [property: JsonPropertyName("extended")] bool Extended,
    [property: JsonPropertyName("activeExport")] AssistExportActivityDto? ActiveExport = null,
    [property: JsonPropertyName("completedExports")] List<AssistExportActivityDto>? CompletedExports = null);

public sealed record AssistReceiptSummaryDto(
    [property: JsonPropertyName("localSessionId")] string LocalSessionId,
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("isClosed")] bool IsClosed,
    [property: JsonPropertyName("startedAtUtcMs")] ulong StartedAtUtcMs,
    [property: JsonPropertyName("endedAtUtcMs")] ulong? EndedAtUtcMs,
    [property: JsonPropertyName("entryCount")] int EntryCount,
    [property: JsonPropertyName("checkpointCount")] int CheckpointCount,
    [property: JsonPropertyName("endReason")] string? EndReason);

public sealed record AssistReceiptListResponse(
    [property: JsonPropertyName("receipts")] List<AssistReceiptSummaryDto> Receipts,
    [property: JsonPropertyName("integrityCompromised")] bool IntegrityCompromised);

#if DEV_TOOLS
public sealed record AssistDevPendingApprovalResponse(
    [property: JsonPropertyName("pending")] bool Pending,
    [property: JsonPropertyName("approvalId")] string? ApprovalId = null,
    [property: JsonPropertyName("sessionId")] string? SessionId = null,
    [property: JsonPropertyName("brandName")] string? BrandName = null,
    [property: JsonPropertyName("repDisplayName")] string? RepDisplayName = null,
    [property: JsonPropertyName("repId")] string? RepId = null,
    [property: JsonPropertyName("timeoutSeconds")] int TimeoutSeconds = 0);

public sealed record AssistDevIdentityDecisionRequest(
    [property: JsonPropertyName("approvalId")] string? ApprovalId,
    [property: JsonPropertyName("allowed")] bool Allowed);
#endif

[JsonSerializable(typeof(AssistStartOfferRequest))]
[JsonSerializable(typeof(AssistStartOfferResponse))]
[JsonSerializable(typeof(AssistActionResponse))]
[JsonSerializable(typeof(AssistExtendResponseDto))]
[JsonSerializable(typeof(AssistExportActivityDto))]
[JsonSerializable(typeof(AssistStatusResponse))]
[JsonSerializable(typeof(AssistReceiptSummaryDto))]
[JsonSerializable(typeof(AssistReceiptListResponse))]
#if DEV_TOOLS
[JsonSerializable(typeof(AssistDevPendingApprovalResponse))]
[JsonSerializable(typeof(AssistDevIdentityDecisionRequest))]
#endif
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class AssistRouteJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Customer-facing Nexus Assist routes for the host-owned ui-support-assist element.
///
/// Security invariants:
/// - Every route is marked LocalhostOnly and SupportNever (refused on LAN, phone, panel, relay, and support lane).
/// - Every route requires an OS-verified interactive desktop caller (DesktopCallerAuthority) and rejects opaque origins.
/// - Every route returns 404 when the service is unprovisioned (empty pinned K_dir keyset).
/// </summary>
public static class AssistRoutes
{
    public static void MapAssistEndpoints(this WebApplication app)
    {
        if (app.Services.GetService<AssistSessionCoordinator>() is null)
            return;

        app.MapPost("/assist/offers", async (
            HttpContext ctx,
            IBrandDirectoryService directory,
            IBrandDirectoryFetcher fetcher,
            AssistSessionCoordinator coordinator,
            CancellationToken ct) =>
        {
            if (RejectIfUnprovisionedOrUnauthorized(ctx, directory) is { } denied)
                return denied;

            AssistStartOfferRequest? body;
            try
            {
                body = await ctx.Request.ReadFromJsonAsync(AssistRouteJsonContext.Default.AssistStartOfferRequest, ct).ConfigureAwait(false);
            }
            catch
            {
                return Results.Json(
                    new AssistStartOfferResponse(Ok: false, Error: "Invalid JSON request body."),
                    AssistRouteJsonContext.Default.AssistStartOfferResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (body is null || string.IsNullOrWhiteSpace(body.AppId))
            {
                return Results.Json(
                    new AssistStartOfferResponse(Ok: false, Error: "appId is required."),
                    AssistRouteJsonContext.Default.AssistStartOfferResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            // Spec Section 6.1: poll/refresh directory at offer creation when a fetcher is configured.
            if (fetcher.IsConfigured)
            {
                _ = await fetcher.FetchAndApplyAsync(ct).ConfigureAwait(false);
                await coordinator.EvaluateDirectoryPolicyAsync().ConfigureAwait(false);
            }

            var result = await coordinator.StartOfferAsync(body.AppId.Trim(), ct).ConfigureAwait(false);
            if (!result.Succeeded || result.Code is null)
            {
                return Results.Json(
                    new AssistStartOfferResponse(Ok: false, Error: result.FailureReason ?? "Unable to start support offer."),
                    AssistRouteJsonContext.Default.AssistStartOfferResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }

            var snap = coordinator.GetHostStatusSnapshot();
            return Results.Json(
                new AssistStartOfferResponse(
                    Ok: true,
                    LocalSessionId: result.LocalSessionId,
                    SessionId: result.Code.SessionId,
                    BrandId: result.Code.BrandId,
                    BrandName: result.Code.BrandName,
                    Locator4: result.Code.Locator4,
                    DisplayCode: result.Code.DisplayCode,
                    OfferTtlSeconds: result.Code.OfferTtlSeconds,
                    OfferRemainingSeconds: snap.OfferRemainingSeconds),
                AssistRouteJsonContext.Default.AssistStartOfferResponse);
        }).LocalhostOnly().SupportNever();

        app.MapPost("/assist/offers/cancel", async (
            HttpContext ctx,
            IBrandDirectoryService directory,
            AssistSessionCoordinator coordinator,
            CancellationToken ct) =>
        {
            if (RejectIfUnprovisionedOrUnauthorized(ctx, directory) is { } denied)
                return denied;

            await coordinator.CancelOfferAsync(ct).ConfigureAwait(false);
            return Results.Json(new AssistActionResponse(Ok: true), AssistRouteJsonContext.Default.AssistActionResponse);
        }).LocalhostOnly().SupportNever();

        app.MapGet("/assist/status", (
            HttpContext ctx,
            IBrandDirectoryService directory,
            AssistSessionCoordinator coordinator) =>
        {
            if (RejectIfUnprovisionedOrUnauthorized(ctx, directory) is { } denied)
                return denied;

            var snap = coordinator.GetHostStatusSnapshot();
            AssistExportActivityDto? activeExportDto = snap.ActiveExport is { } activeExp
                ? ToExportDto(activeExp)
                : null;
            List<AssistExportActivityDto>? completedExportDtos = null;
            if (snap.CompletedExports is { Count: > 0 } completed)
            {
                completedExportDtos = new List<AssistExportActivityDto>(completed.Count);
                for (var i = 0; i < completed.Count; i++)
                    completedExportDtos.Add(ToExportDto(completed[i]));
            }
            var dto = new AssistStatusResponse(
                State: FormatState(snap.State),
                LocalSessionId: snap.LocalSessionId,
                SessionId: snap.SessionId,
                BrandId: snap.BrandId,
                BrandName: snap.BrandName,
                DisplayCode: snap.DisplayCode,
                OfferRemainingSeconds: snap.OfferRemainingSeconds,
                RepDisplayName: snap.RepDisplayName,
                RepId: snap.RepId,
                ElapsedSeconds: snap.ElapsedSeconds,
                RemainingSessionSeconds: snap.RemainingSessionSeconds,
                Mode: snap.Mode,
                CanExtend: snap.CanExtend,
                Extended: snap.Extended,
                ActiveExport: activeExportDto,
                CompletedExports: completedExportDtos);
            return Results.Json(dto, AssistRouteJsonContext.Default.AssistStatusResponse);
        }).LocalhostOnly().SupportNever();

        app.MapPost("/assist/session/end", async (
            HttpContext ctx,
            IBrandDirectoryService directory,
            AssistSessionCoordinator coordinator) =>
        {
            if (RejectIfUnprovisionedOrUnauthorized(ctx, directory) is { } denied)
                return denied;

            await coordinator.EndSessionByCustomerAsync().ConfigureAwait(false);
            return Results.Json(new AssistActionResponse(Ok: true), AssistRouteJsonContext.Default.AssistActionResponse);
        }).LocalhostOnly().SupportNever();

        app.MapPost("/assist/session/extend", async (
            HttpContext ctx,
            IBrandDirectoryService directory,
            AssistSessionCoordinator coordinator,
            CancellationToken ct) =>
        {
            if (RejectIfUnprovisionedOrUnauthorized(ctx, directory) is { } denied)
                return denied;

            var result = await coordinator.ExtendSessionByCustomerAsync(ct).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                return Results.Json(
                    new AssistExtendResponseDto(Ok: false, Error: result.FailureReason ?? "Session extension refused."),
                    AssistRouteJsonContext.Default.AssistExtendResponseDto,
                    statusCode: StatusCodes.Status409Conflict);
            }

            return Results.Json(
                new AssistExtendResponseDto(
                    Ok: true,
                    NewMaxSessionExpUnixSeconds: result.NewMaxSessionExpUnixSeconds,
                    RemainingSessionSeconds: result.RemainingSessionSeconds),
                AssistRouteJsonContext.Default.AssistExtendResponseDto);
        }).LocalhostOnly().SupportNever();

        app.MapGet("/assist/receipts", (
            HttpContext ctx,
            IBrandDirectoryService directory,
            ILocalAuditChainStore auditStore) =>
        {
            if (RejectIfUnprovisionedOrUnauthorized(ctx, directory) is { } denied)
                return denied;

            var sessions = auditStore.ListSessions();
            var list = new List<AssistReceiptSummaryDto>(sessions.Count);
            for (var i = 0; i < sessions.Count; i++)
            {
                var r = sessions[i];
                var first = r.Entries.Count > 0 ? r.Entries[0] : null;
                var last = r.Entries.Count > 0 ? r.Entries[^1] : null;
                list.Add(new AssistReceiptSummaryDto(
                    LocalSessionId: r.LocalSessionId,
                    SessionId: r.SessionId,
                    IsClosed: r.IsClosed,
                    StartedAtUtcMs: first?.TimestampUtcMs ?? 0UL,
                    EndedAtUtcMs: r.IsClosed ? last?.TimestampUtcMs : null,
                    EntryCount: r.Entries.Count,
                    CheckpointCount: r.Checkpoints.Count,
                    EndReason: r.IsClosed ? last?.RedactedSummary : null));
            }

            return Results.Json(
                new AssistReceiptListResponse(list, auditStore.IsChainIntegrityCompromised),
                AssistRouteJsonContext.Default.AssistReceiptListResponse);
        }).LocalhostOnly().SupportNever();

        app.MapGet("/assist/receipts/{localSessionId}/export", (
            string localSessionId,
            HttpContext ctx,
            IBrandDirectoryService directory,
            ILocalAuditChainStore auditStore) =>
        {
            if (RejectIfUnprovisionedOrUnauthorized(ctx, directory) is { } denied)
                return denied;

            if (!StrictJsonReader.IsCanonicalUuid(localSessionId))
            {
                return Results.Json(
                    new AssistActionResponse(Ok: false, Error: "Invalid localSessionId."),
                    AssistRouteJsonContext.Default.AssistActionResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var jsonBytes = auditStore.ExportReceiptJson(localSessionId);
                ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"assist-receipt-{localSessionId}.json\"";
                return Results.Bytes(jsonBytes, "application/json; charset=utf-8");
            }
            catch (FileNotFoundException)
            {
                return Results.NotFound();
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(
                    new AssistActionResponse(Ok: false, Error: ex.Message),
                    AssistRouteJsonContext.Default.AssistActionResponse,
                    statusCode: StatusCodes.Status409Conflict);
            }
        }).LocalhostOnly().SupportNever();

        app.MapPost("/assist/apps/{appId}/approve", (
            string appId,
            HttpContext ctx,
            IBrandDirectoryService directory,
            StoreProvenanceStore provenance) =>
        {
            if (RejectIfUnprovisionedOrUnauthorized(ctx, directory) is { } denied)
                return denied;

            if (!AppIds.IsValid(appId))
                return Results.Json(new AssistActionResponse(Ok: false, Error: "Invalid appId."), AssistRouteJsonContext.Default.AssistActionResponse, statusCode: StatusCodes.Status400BadRequest);

            if (!provenance.SetSupportAssistApproved(appId, approved: true))
            {
                return Results.Json(
                    new AssistActionResponse(Ok: false, Error: "App is not a Marketplace-installed app declaring support.assist."),
                    AssistRouteJsonContext.Default.AssistActionResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }

            return Results.Json(new AssistActionResponse(Ok: true), AssistRouteJsonContext.Default.AssistActionResponse);
        }).LocalhostOnly().SupportNever();

        app.MapDelete("/assist/apps/{appId}/approve", (
            string appId,
            HttpContext ctx,
            IBrandDirectoryService directory,
            StoreProvenanceStore provenance) =>
        {
            if (RejectIfUnprovisionedOrUnauthorized(ctx, directory) is { } denied)
                return denied;

            if (!AppIds.IsValid(appId))
                return Results.Json(new AssistActionResponse(Ok: false, Error: "Invalid appId."), AssistRouteJsonContext.Default.AssistActionResponse, statusCode: StatusCodes.Status400BadRequest);

            _ = provenance.SetSupportAssistApproved(appId, approved: false);
            return Results.Json(new AssistActionResponse(Ok: true), AssistRouteJsonContext.Default.AssistActionResponse);
        }).LocalhostOnly().SupportNever();

#if DEV_TOOLS
        app.MapGet("/assist/dev/pending-approval", (
            HttpContext ctx,
            IBrandDirectoryService directory,
            INativeApprovalService nativeApproval) =>
        {
            if (RejectIfUnprovisionedOrUnauthorized(ctx, directory) is { } denied)
                return denied;

            if (nativeApproval is DevNativeApprovalService dev && dev.PendingPrompt is { } prompt)
            {
                return Results.Json(
                    new AssistDevPendingApprovalResponse(
                        Pending: true,
                        ApprovalId: prompt.ApprovalId,
                        SessionId: prompt.SessionId,
                        BrandName: prompt.BrandName,
                        RepDisplayName: prompt.RepDisplayName,
                        RepId: prompt.RepId,
                        TimeoutSeconds: prompt.TimeoutSeconds),
                    AssistRouteJsonContext.Default.AssistDevPendingApprovalResponse);
            }

            return Results.Json(
                new AssistDevPendingApprovalResponse(Pending: false),
                AssistRouteJsonContext.Default.AssistDevPendingApprovalResponse);
        }).LocalhostOnly().SupportNever();

        app.MapPost("/assist/dev/identity-decision", async (
            HttpContext ctx,
            IBrandDirectoryService directory,
            INativeApprovalService nativeApproval,
            AssistSessionCoordinator coordinator,
            CancellationToken ct) =>
        {
            if (RejectIfUnprovisionedOrUnauthorized(ctx, directory) is { } denied)
                return denied;

            AssistDevIdentityDecisionRequest? body;
            try
            {
                body = await ctx.Request.ReadFromJsonAsync(AssistRouteJsonContext.Default.AssistDevIdentityDecisionRequest, ct).ConfigureAwait(false);
            }
            catch
            {
                return Results.Json(
                    new AssistActionResponse(Ok: false, Error: "Invalid JSON request body."),
                    AssistRouteJsonContext.Default.AssistActionResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (body is null)
            {
                return Results.Json(
                    new AssistActionResponse(Ok: false, Error: "Request body is required."),
                    AssistRouteJsonContext.Default.AssistActionResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var approvalId = body.ApprovalId;
            if (string.IsNullOrWhiteSpace(approvalId) && nativeApproval is DevNativeApprovalService dev)
            {
                approvalId = dev.PendingPrompt?.ApprovalId;
            }

            if (string.IsNullOrWhiteSpace(approvalId))
            {
                return Results.Json(
                    new AssistActionResponse(Ok: false, Error: "No pending approvalId."),
                    AssistRouteJsonContext.Default.AssistActionResponse,
                    statusCode: StatusCodes.Status409Conflict);
            }

            var ok = await coordinator.SubmitIdentityDecisionAsync(approvalId, body.Allowed, ct).ConfigureAwait(false);
            return Results.Json(
                new AssistActionResponse(Ok: ok, Error: ok ? null : "Identity decision was not accepted."),
                AssistRouteJsonContext.Default.AssistActionResponse,
                statusCode: ok ? StatusCodes.Status200OK : StatusCodes.Status409Conflict);
        }).LocalhostOnly().SupportNever();
#endif
    }

    /// <summary>
    /// Enforces both provisioning (non-empty pinned K_dir) and OS-verified interactive desktop caller
    /// (DesktopCallerAuthority, rejecting phone, panel, relay, MCP, SDK opaque-origin workers, and support lane).
    /// </summary>
    private static IResult? RejectIfUnprovisionedOrUnauthorized(HttpContext ctx, IBrandDirectoryService directory)
    {
        if (!directory.HasPinnedRootKeys)
            return Results.NotFound();

        if (SupportSessionContext.IsSupportDispatch(ctx)
            || PathAuthMiddleware.IsTrustedRelayDispatch(ctx, out _))
        {
            return Results.Json(
                new AssistActionResponse(Ok: false, Error: "Remote Assist customer controls require the local interactive desktop caller."),
                AssistRouteJsonContext.Default.AssistActionResponse,
                statusCode: StatusCodes.Status403Forbidden);
        }

        if (!ctx.Items.TryGetValue(PathAuthMiddleware.DesktopCallerItem, out var isDesktop)
            || isDesktop is not true
            || PathAuthMiddleware.GetDesktopCaller(ctx) is null)
        {
            return Results.Json(
                new AssistActionResponse(Ok: false, Error: "OS-verified interactive desktop caller is required."),
                AssistRouteJsonContext.Default.AssistActionResponse,
                statusCode: StatusCodes.Status403Forbidden);
        }

        // Refuse opaque-origin callers (sandboxed SDK app iframes/workers send Origin: null).
        if (string.Equals(ctx.Request.Headers.Origin.ToString(), "null", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Json(
                new AssistActionResponse(Ok: false, Error: "Sandboxed app origins cannot invoke Remote Assist customer routes."),
                AssistRouteJsonContext.Default.AssistActionResponse,
                statusCode: StatusCodes.Status403Forbidden);
        }

        return null;
    }

    private static AssistExportActivityDto ToExportDto(AssistExportActivitySnapshot snap) => new(
        ExportId: snap.ExportId,
        Kind: snap.Kind,
        Status: snap.Status,
        TotalBytes: snap.TotalBytes,
        Sha256Digest: snap.Sha256Digest,
        StartedAtUtcMs: snap.StartedAtUtcMs,
        CompletedAtUtcMs: snap.CompletedAtUtcMs);

    private static string FormatState(AssistProtocolState state) => state switch
    {
        AssistProtocolState.Off => "off",
        AssistProtocolState.OfferOpen => "offer_open",
        AssistProtocolState.AwaitingIdentityApproval => "awaiting_identity_approval",
        AssistProtocolState.ActiveConnected => "active_connected",
        AssistProtocolState.FrozenForResumption => "frozen_for_resumption",
        AssistProtocolState.Ended => "ended",
        _ => "off",
    };
}
#endif
