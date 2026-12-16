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
using Nexus.Service.Assist.Enrollment;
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
    [property: JsonPropertyName("appId")] string? AppId,
    [property: JsonPropertyName("consentVersion")] string? ConsentVersion = null);

public sealed record AssistAppEligibilityResponse(
    [property: JsonPropertyName("appId")] string AppId,
    [property: JsonPropertyName("marketplaceVerified")] bool MarketplaceVerified,
    [property: JsonPropertyName("declaresSupportAssist")] bool DeclaresSupportAssist,
    [property: JsonPropertyName("approved")] bool Approved,
    [property: JsonPropertyName("directoryListed"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] bool? DirectoryListed,
    [property: JsonPropertyName("pcEligible")] bool? PcEligible = null,
    [property: JsonPropertyName("brandId")] string? BrandId = null,
    [property: JsonPropertyName("brandName")] string? BrandName = null);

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
    [property: JsonPropertyName("pending")] bool Pending = false,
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
    [property: JsonPropertyName("extensionPending")] bool ExtensionPending = false,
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
    [property: JsonPropertyName("endReason")] string? EndReason,
    [property: JsonPropertyName("repDisplayName")] string? RepDisplayName = null,
    [property: JsonPropertyName("brandName")] string? BrandName = null,
    [property: JsonPropertyName("consentVersion")] string? ConsentVersion = null,
    [property: JsonPropertyName("exports")] List<AssistExportActivityDto>? Exports = null);

public sealed record AssistReceiptListResponse(
    [property: JsonPropertyName("receipts")] List<AssistReceiptSummaryDto> Receipts,
    [property: JsonPropertyName("integrityCompromised")] bool IntegrityCompromised);

#if DEV_TOOLS
public sealed record AssistDevPendingApprovalResponse(
    [property: JsonPropertyName("pending")] bool Pending,
    [property: JsonPropertyName("kind")] string? Kind = null,
    [property: JsonPropertyName("approvalId")] string? ApprovalId = null,
    [property: JsonPropertyName("sessionId")] string? SessionId = null,
    [property: JsonPropertyName("brandName")] string? BrandName = null,
    [property: JsonPropertyName("repDisplayName")] string? RepDisplayName = null,
    [property: JsonPropertyName("repId")] string? RepId = null,
    [property: JsonPropertyName("extensionMinutes")] int? ExtensionMinutes = null,
    [property: JsonPropertyName("newMaxSessionExpUnixSeconds")] long? NewMaxSessionExpUnixSeconds = null,
    [property: JsonPropertyName("timeoutSeconds")] int TimeoutSeconds = 0);

public sealed record AssistDevIdentityDecisionRequest(
    [property: JsonPropertyName("approvalId")] string? ApprovalId,
    [property: JsonPropertyName("allowed")] bool Allowed);
#endif

[JsonSerializable(typeof(AssistStartOfferRequest))]
[JsonSerializable(typeof(AssistAppEligibilityResponse))]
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
            IAppEligibilityChecker eligibility,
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

            var appId = body.AppId.Trim();
            if (!AppIds.IsValid(appId))
            {
                return Results.Json(
                    new AssistStartOfferResponse(Ok: false, Error: "Invalid appId."),
                    AssistRouteJsonContext.Default.AssistStartOfferResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (string.IsNullOrWhiteSpace(body.ConsentVersion))
            {
                return Results.Json(
                    new AssistStartOfferResponse(Ok: false, Error: "consentVersion is required."),
                    AssistRouteJsonContext.Default.AssistStartOfferResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var consentVersion = body.ConsentVersion.Trim();
            if (!IsValidConsentVersion(consentVersion))
            {
                return Results.Json(
                    new AssistStartOfferResponse(Ok: false, Error: "Invalid consentVersion format."),
                    AssistRouteJsonContext.Default.AssistStartOfferResponse,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            // Validate local app eligibility BEFORE any remote directory fetch so machines
            // without a locally eligible app generate zero outbound directory traffic.
            if (!eligibility.IsLocallyEligible(appId, out var localFailure))
            {
                return Results.Json(
                    new AssistStartOfferResponse(Ok: false, Error: localFailure ?? "App is not locally eligible for Remote Assist."),
                    AssistRouteJsonContext.Default.AssistStartOfferResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }

            // Spec Section 6.1: poll/refresh directory at offer creation when a fetcher is configured.
            if (fetcher.IsConfigured)
            {
                _ = await fetcher.FetchAndApplyAsync(ct).ConfigureAwait(false);
                await coordinator.EvaluateDirectoryPolicyAsync().ConfigureAwait(false);
            }

            var caller = PathAuthMiddleware.GetDesktopCaller(ctx)!;
            var result = await coordinator.StartOfferAsync(appId, ct, caller.UserId, caller.SessionId, consentVersion).ConfigureAwait(false);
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
            if (RejectIfNotSessionOwner(ctx, coordinator) is { } wrongOwner)
                return wrongOwner;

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
            if (RejectIfNotSessionOwner(ctx, coordinator) is { } wrongOwner)
                return wrongOwner;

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
                ExtensionPending: snap.ExtensionPending,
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
            if (RejectIfNotSessionOwner(ctx, coordinator) is { } wrongOwner)
                return wrongOwner;

            await coordinator.EndSessionByCustomerAsync().ConfigureAwait(false);
            return Results.Json(new AssistActionResponse(Ok: true), AssistRouteJsonContext.Default.AssistActionResponse);
        }).LocalhostOnly().SupportNever();

        app.MapPost("/assist/session/extend", (
            HttpContext ctx,
            IBrandDirectoryService directory,
            AssistSessionCoordinator coordinator) =>
        {
            if (RejectIfUnprovisionedOrUnauthorized(ctx, directory) is { } denied)
                return denied;
            if (RejectIfNotSessionOwner(ctx, coordinator) is { } wrongOwner)
                return wrongOwner;

            // Spec Sections 5.2, 7.3, 7.4: session extension MUST go through INativeApprovalService
            // with a single-use approval_id; the HTTP route only triggers the native prompt and returns pending.
            var result = coordinator.RequestSessionExtensionApproval();
            if (!result.Succeeded)
            {
                return Results.Json(
                    new AssistExtendResponseDto(Ok: false, Pending: false, Error: result.FailureReason ?? "Session extension refused."),
                    AssistRouteJsonContext.Default.AssistExtendResponseDto,
                    statusCode: result.IsForbidden ? StatusCodes.Status403Forbidden : StatusCodes.Status409Conflict);
            }

            return Results.Json(
                new AssistExtendResponseDto(Ok: true, Pending: true),
                AssistRouteJsonContext.Default.AssistExtendResponseDto,
                statusCode: StatusCodes.Status202Accepted);
        }).LocalhostOnly().SupportNever();

        app.MapGet("/assist/receipts", (
            HttpContext ctx,
            IBrandDirectoryService directory,
            IAssistClock clock,
            ILocalAuditChainStore auditStore,
            AssistSessionCoordinator coordinator) =>
        {
            if (RejectIfUnprovisionedOrUnauthorized(ctx, directory) is { } denied)
                return denied;
            if (RejectIfNotSessionOwner(ctx, coordinator) is { } wrongOwner)
                return wrongOwner;

            _ = directory.TryGetActiveDirectory(clock.UtcNowUnixSeconds, out var activeDir, out _);

            var sessions = auditStore.ListSessions();
            var list = new List<AssistReceiptSummaryDto>(sessions.Count);
            for (var i = 0; i < sessions.Count; i++)
            {
                var r = sessions[i];
                var first = r.Entries.Count > 0 ? r.Entries[0] : null;
                var last = r.Entries.Count > 0 ? r.Entries[^1] : null;
                ExtractReceiptMetadata(r.Entries, activeDir, out var repDisplayName, out var brandName, out var consentVersion, out var exports);
                list.Add(new AssistReceiptSummaryDto(
                    LocalSessionId: r.LocalSessionId,
                    SessionId: r.SessionId,
                    IsClosed: r.IsClosed,
                    StartedAtUtcMs: first?.TimestampUtcMs ?? 0UL,
                    EndedAtUtcMs: r.IsClosed ? last?.TimestampUtcMs : null,
                    EntryCount: r.Entries.Count,
                    CheckpointCount: r.Checkpoints.Count,
                    EndReason: r.IsClosed ? last?.RedactedSummary : null,
                    RepDisplayName: repDisplayName,
                    BrandName: brandName,
                    ConsentVersion: consentVersion,
                    Exports: exports));
            }

            return Results.Json(
                new AssistReceiptListResponse(list, auditStore.IsChainIntegrityCompromised),
                AssistRouteJsonContext.Default.AssistReceiptListResponse);
        }).LocalhostOnly().SupportNever();

        app.MapGet("/assist/receipts/{localSessionId}/export", (
            string localSessionId,
            HttpContext ctx,
            IBrandDirectoryService directory,
            ILocalAuditChainStore auditStore,
            AssistSessionCoordinator coordinator) =>
        {
            if (RejectIfUnprovisionedOrUnauthorized(ctx, directory) is { } denied)
                return denied;
            if (RejectIfNotSessionOwner(ctx, coordinator) is { } wrongOwner)
                return wrongOwner;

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

        app.MapGet("/assist/apps/{appId}/status", (
            string appId,
            HttpContext ctx,
            IBrandDirectoryService directory,
            AssistSessionCoordinator coordinator,
            MarketplaceAppEligibilityChecker eligibilityChecker,
            ISmbiosProofChecker smbiosProofChecker) =>
        {
            if (RejectIfUnprovisionedOrUnauthorized(ctx, directory) is { } denied)
                return denied;
            if (RejectIfNotSessionOwner(ctx, coordinator) is { } wrongOwner)
                return wrongOwner;

            if (!AppIds.IsValid(appId))
                return Results.Json(new AssistActionResponse(Ok: false, Error: "Invalid appId."), AssistRouteJsonContext.Default.AssistActionResponse, statusCode: StatusCodes.Status400BadRequest);

#if DEV_TOOLS
            var status = ctx.RequestServices.GetService<IAppEligibilityChecker>() is DevAppEligibilityChecker devChecker
                ? devChecker.GetAppEligibilityStatus(appId, smbiosProofChecker)
                : eligibilityChecker.GetAppEligibilityStatus(appId, smbiosProofChecker);
#else
            var status = eligibilityChecker.GetAppEligibilityStatus(appId, smbiosProofChecker);
#endif
            return Results.Json(
                new AssistAppEligibilityResponse(
                    AppId: status.AppId,
                    MarketplaceVerified: status.MarketplaceVerified,
                    DeclaresSupportAssist: status.DeclaresSupportAssist,
                    Approved: status.Approved,
                    DirectoryListed: status.DirectoryListed,
                    PcEligible: status.PcEligible,
                    BrandId: status.BrandId,
                    BrandName: status.BrandName),
                AssistRouteJsonContext.Default.AssistAppEligibilityResponse);
        }).LocalhostOnly().SupportNever();

        app.MapPost("/assist/apps/{appId}/approve", (
            string appId,
            HttpContext ctx,
            IBrandDirectoryService directory,
            IAssistClock clock,
            MarketplaceAppEligibilityChecker eligibilityChecker,
            StoreProvenanceStore provenance) =>
        {
            if (RejectIfUnprovisionedOrUnauthorized(ctx, directory) is { } denied)
                return denied;

            if (!AppIds.IsValid(appId))
                return Results.Json(new AssistActionResponse(Ok: false, Error: "Invalid appId."), AssistRouteJsonContext.Default.AssistActionResponse, statusCode: StatusCodes.Status400BadRequest);

#if DEV_TOOLS
            if (ctx.RequestServices.GetService<IAppEligibilityChecker>() is DevAppEligibilityChecker devChecker
                && devChecker.IsDevApp(appId))
            {
                if (!directory.TryFindActiveBrandForApp(appId, clock.UtcNowUnixSeconds, out var devBrand, out var devDirFailure)
                    || devBrand is null)
                {
                    return Results.Json(
                        new AssistActionResponse(Ok: false, Error: $"Dev app '{appId}' is not listed as an active entry point in the signed brand directory ({devDirFailure})."),
                        AssistRouteJsonContext.Default.AssistActionResponse,
                        statusCode: StatusCodes.Status403Forbidden);
                }
                if (!devChecker.GetAppEligibilityStatus(appId, ctx.RequestServices.GetRequiredService<ISmbiosProofChecker>()).DeclaresSupportAssist)
                {
                    return Results.Json(
                        new AssistActionResponse(Ok: false, Error: $"Dev app '{appId}' is not installed or does not declare support.assist."),
                        AssistRouteJsonContext.Default.AssistActionResponse,
                        statusCode: StatusCodes.Status403Forbidden);
                }
                devChecker.SetDevAppApproved(true);
                return Results.Json(new AssistActionResponse(Ok: true), AssistRouteJsonContext.Default.AssistActionResponse);
            }
#endif
            if (!eligibilityChecker.VerifyLocalMarketplaceIntegrity(appId, out var integrityError))
            {
                return Results.Json(
                    new AssistActionResponse(Ok: false, Error: integrityError ?? "App failed local Marketplace integrity verification."),
                    AssistRouteJsonContext.Default.AssistActionResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }

            if (directory.TryGetActiveDirectory(clock.UtcNowUnixSeconds, out var activeDir, out _) && activeDir is not null)
            {
                if (!directory.TryFindActiveBrandForApp(appId, clock.UtcNowUnixSeconds, out var brand, out var dirFailure)
                    || brand is null)
                {
                    return Results.Json(
                        new AssistActionResponse(Ok: false, Error: $"App '{appId}' is not listed as an active entry point in the signed brand directory ({dirFailure})."),
                        AssistRouteJsonContext.Default.AssistActionResponse,
                        statusCode: StatusCodes.Status403Forbidden);
                }
            }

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

#if DEV_TOOLS
            if (ctx.RequestServices.GetService<IAppEligibilityChecker>() is DevAppEligibilityChecker devChecker
                && devChecker.IsDevApp(appId)
                && devChecker.SetDevAppApproved(false))
            {
                // Mirrors the provenance CapabilityRevokedOrRemoved event, which the dev app never raises.
                ctx.RequestServices.GetRequiredService<AssistSessionCoordinator>().NotifyAppCapabilityRevokedOrRemoved(appId, removed: false);
            }
#endif
            _ = provenance.SetSupportAssistApproved(appId, approved: false);
            return Results.Json(new AssistActionResponse(Ok: true), AssistRouteJsonContext.Default.AssistActionResponse);
        }).LocalhostOnly().SupportNever();

#if MACOS && DEV_TOOLS
        app.MapGet("/assist/dev/pending-approval", (
            HttpContext ctx,
            IBrandDirectoryService directory,
            INativeApprovalService nativeApproval,
            AssistSessionCoordinator coordinator) =>
        {
            if (RejectIfUnprovisionedOrUnauthorized(ctx, directory) is { } denied)
                return denied;
            if (RejectIfNotSessionOwner(ctx, coordinator) is { } wrongOwner)
                return wrongOwner;
            if (nativeApproval is not DevNativeApprovalService dev)
            {
                return Results.Json(
                    new AssistActionResponse(Ok: false, Error: "Dev approval harness is not active."),
                    AssistRouteJsonContext.Default.AssistActionResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }

            if (dev.PendingPrompt is { } prompt)
            {
                return Results.Json(
                    new AssistDevPendingApprovalResponse(
                        Pending: true,
                        Kind: "identity",
                        ApprovalId: prompt.ApprovalId,
                        SessionId: prompt.SessionId,
                        BrandName: prompt.BrandName,
                        RepDisplayName: prompt.RepDisplayName,
                        RepId: prompt.RepId,
                        TimeoutSeconds: prompt.TimeoutSeconds),
                    AssistRouteJsonContext.Default.AssistDevPendingApprovalResponse);
            }

            if (dev.PendingExtensionPrompt is { } extPrompt)
            {
                return Results.Json(
                    new AssistDevPendingApprovalResponse(
                        Pending: true,
                        Kind: "extension",
                        ApprovalId: extPrompt.ApprovalId,
                        SessionId: extPrompt.SessionId,
                        BrandName: extPrompt.BrandName,
                        RepDisplayName: extPrompt.RepDisplayName,
                        RepId: extPrompt.RepId,
                        ExtensionMinutes: extPrompt.ExtensionMinutes,
                        NewMaxSessionExpUnixSeconds: extPrompt.NewMaxSessionExpUnixSeconds,
                        TimeoutSeconds: extPrompt.TimeoutSeconds),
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
            if (RejectIfNotSessionOwner(ctx, coordinator) is { } wrongOwner)
                return wrongOwner;
            if (nativeApproval is not DevNativeApprovalService dev)
            {
                return Results.Json(
                    new AssistActionResponse(Ok: false, Error: "Dev approval harness is not active."),
                    AssistRouteJsonContext.Default.AssistActionResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }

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
            if (string.IsNullOrWhiteSpace(approvalId))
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
            if (ok)
                dev.ClearPending(approvalId);
            return Results.Json(
                new AssistActionResponse(Ok: ok, Error: ok ? null : "Identity decision was not accepted."),
                AssistRouteJsonContext.Default.AssistActionResponse,
                statusCode: ok ? StatusCodes.Status200OK : StatusCodes.Status409Conflict);
        }).LocalhostOnly().SupportNever();

        app.MapPost("/assist/dev/extension-decision", async (
            HttpContext ctx,
            IBrandDirectoryService directory,
            INativeApprovalService nativeApproval,
            AssistSessionCoordinator coordinator,
            CancellationToken ct) =>
        {
            if (RejectIfUnprovisionedOrUnauthorized(ctx, directory) is { } denied)
                return denied;
            if (RejectIfNotSessionOwner(ctx, coordinator) is { } wrongOwner)
                return wrongOwner;
            if (nativeApproval is not DevNativeApprovalService dev)
            {
                return Results.Json(
                    new AssistExtendResponseDto(Ok: false, Error: "Dev approval harness is not active."),
                    AssistRouteJsonContext.Default.AssistExtendResponseDto,
                    statusCode: StatusCodes.Status403Forbidden);
            }

            AssistDevIdentityDecisionRequest? body;
            try
            {
                body = await ctx.Request.ReadFromJsonAsync(AssistRouteJsonContext.Default.AssistDevIdentityDecisionRequest, ct).ConfigureAwait(false);
            }
            catch
            {
                return Results.Json(
                    new AssistExtendResponseDto(Ok: false, Error: "Invalid JSON request body."),
                    AssistRouteJsonContext.Default.AssistExtendResponseDto,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (body is null)
            {
                return Results.Json(
                    new AssistExtendResponseDto(Ok: false, Error: "Request body is required."),
                    AssistRouteJsonContext.Default.AssistExtendResponseDto,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var approvalId = body.ApprovalId;
            if (string.IsNullOrWhiteSpace(approvalId))
            {
                approvalId = dev.PendingExtensionPrompt?.ApprovalId;
            }

            if (string.IsNullOrWhiteSpace(approvalId))
            {
                return Results.Json(
                    new AssistExtendResponseDto(Ok: false, Error: "No pending extension approvalId."),
                    AssistRouteJsonContext.Default.AssistExtendResponseDto,
                    statusCode: StatusCodes.Status409Conflict);
            }

            var result = await coordinator.SubmitExtensionDecisionAsync(approvalId, body.Allowed, ct).ConfigureAwait(false);
            dev.ClearPending(approvalId);
            if (!result.Succeeded)
            {
                return Results.Json(
                    new AssistExtendResponseDto(Ok: false, Error: result.FailureReason ?? "Extension decision was not accepted."),
                    AssistRouteJsonContext.Default.AssistExtendResponseDto,
                    statusCode: StatusCodes.Status409Conflict);
            }

            return Results.Json(
                new AssistExtendResponseDto(
                    Ok: true,
                    Pending: false,
                    NewMaxSessionExpUnixSeconds: result.NewMaxSessionExpUnixSeconds,
                    RemainingSessionSeconds: result.RemainingSessionSeconds),
                AssistRouteJsonContext.Default.AssistExtendResponseDto);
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

    private static IResult? RejectIfNotSessionOwner(HttpContext ctx, AssistSessionCoordinator coordinator)
    {
        var caller = PathAuthMiddleware.GetDesktopCaller(ctx);
        if (caller is null || !coordinator.IsCallerAuthorizedForActiveSession(caller.UserId, caller.SessionId))
        {
            return Results.Json(
                new AssistActionResponse(Ok: false, Error: "Caller OS user/session does not match the user who opened the active support session."),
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

    internal static bool IsValidConsentVersion(string? value)
        => AssistSessionCoordinator.IsValidConsentVersion(value);

    private static void ExtractReceiptMetadata(
        IReadOnlyList<AuditEntry> entries,
        BrandDirectory? activeDir,
        out string? repDisplayName,
        out string? brandName,
        out string? consentVersion,
        out List<AssistExportActivityDto>? exports)
    {
        repDisplayName = null;
        brandName = null;
        consentVersion = null;
        exports = null;

        string? brandId = null;
        Dictionary<string, int>? exportIndexById = null;

        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (string.Equals(e.EventType, AuditEventTypes.OfferCreated, StringComparison.Ordinal))
            {
                if (brandId is null && TryGetSummaryField(e.RedactedSummary, "brand", out var b) && !string.IsNullOrEmpty(b))
                    brandId = b;
                if (consentVersion is null && TryGetSummaryField(e.RedactedSummary, "consent", out var c) && IsValidConsentVersion(c))
                    consentVersion = c;
            }
            else if (string.Equals(e.EventType, AuditEventTypes.HandshakeComplete, StringComparison.Ordinal))
            {
                if (repDisplayName is null && TryGetSummaryField(e.RedactedSummary, "rep_name", out var rawName) && !string.IsNullOrWhiteSpace(rawName))
                {
                    var sanitized = StrictJsonReader.SanitizeDisplayText(rawName, 64);
                    if (!string.IsNullOrWhiteSpace(sanitized))
                        repDisplayName = sanitized;
                }
            }
            else if (string.Equals(e.EventType, AuditEventTypes.Download, StringComparison.Ordinal))
            {
                if (!TryGetSummaryField(e.RedactedSummary, "export_id", out var exportId) || string.IsNullOrEmpty(exportId))
                    continue;
                _ = TryGetSummaryField(e.RedactedSummary, "status", out var status);
                _ = TryGetSummaryField(e.RedactedSummary, "kind", out var kind);
                _ = TryGetSummaryField(e.RedactedSummary, "sha256", out var sha256);
                long totalBytes = 0;
                if (TryGetSummaryField(e.RedactedSummary, "total_bytes", out var bytesStr))
                    _ = long.TryParse(bytesStr, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out totalBytes);

                exports ??= new List<AssistExportActivityDto>();
                exportIndexById ??= new Dictionary<string, int>(StringComparer.Ordinal);

                var normalizedStatus = string.IsNullOrEmpty(status) ? "started" : status;
                if (exportIndexById.TryGetValue(exportId, out var idx))
                {
                    var prev = exports[idx];
                    exports[idx] = prev with
                    {
                        Kind = string.IsNullOrEmpty(kind) ? prev.Kind : kind,
                        Status = normalizedStatus,
                        TotalBytes = totalBytes > 0 ? totalBytes : prev.TotalBytes,
                        Sha256Digest = string.IsNullOrEmpty(sha256) ? prev.Sha256Digest : sha256,
                        CompletedAtUtcMs = normalizedStatus is "completed" or "aborted" ? e.TimestampUtcMs : prev.CompletedAtUtcMs,
                    };
                }
                else
                {
                    exportIndexById[exportId] = exports.Count;
                    exports.Add(new AssistExportActivityDto(
                        ExportId: exportId,
                        Kind: kind ?? string.Empty,
                        Status: normalizedStatus,
                        TotalBytes: totalBytes,
                        Sha256Digest: sha256 ?? string.Empty,
                        StartedAtUtcMs: e.TimestampUtcMs,
                        CompletedAtUtcMs: normalizedStatus is "completed" or "aborted" ? e.TimestampUtcMs : null));
                }
            }
        }

        if (brandId is not null && activeDir is not null)
        {
            for (int i = 0; i < activeDir.Brands.Count; i++)
            {
                var brand = activeDir.Brands[i];
                if (string.Equals(brand.BrandId, brandId, StringComparison.Ordinal))
                {
                    brandName = brand.SanitizedDisplayName;
                    break;
                }
            }
        }
    }

    private static bool TryGetSummaryField(string? summary, string key, out string? value)
    {
        value = null;
        if (string.IsNullOrEmpty(summary))
            return false;

        int pos = 0;
        while (pos < summary.Length)
        {
            int semi = summary.IndexOf(';', pos);
            var segment = semi < 0 ? summary.AsSpan(pos) : summary.AsSpan(pos, semi - pos);
            int eq = segment.IndexOf('=');
            if (eq > 0 && segment.Slice(0, eq).Equals(key.AsSpan(), StringComparison.Ordinal))
            {
                value = segment.Slice(eq + 1).ToString();
                return true;
            }
            if (semi < 0)
                break;
            pos = semi + 1;
        }
        return false;
    }
}
#endif
