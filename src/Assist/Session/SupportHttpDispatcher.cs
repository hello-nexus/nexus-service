using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Assist.Audit;
using Nexus.Service.Assist.Crypto;
using Nexus.Service.Auth;
using Nexus.Service.Models.Panel;

namespace Nexus.Service.Assist.Session;

public sealed record SupportDispatchOutcome(
    RelayHttpResponse Response,
    byte[] SerializedPlaintextUtf8,
    string RouteTemplate,
    string RouteClass);

public sealed record SupportExportStartedInfo(
    string ExportId,
    string Kind,
    long TotalBytes,
    uint TotalChunks,
    string Sha256Digest,
    string RouteTemplate);

public enum SupportExportOutcomeStatus
{
    Completed = 0,
    RejectedBeforeStart = 1,
    AbortedMidStream = 2,
}

public enum SupportExportStartAuditResult
{
    Allowed = 0,
    StateChanged = 1,
    AuditFlushFailed = 2,
}

public sealed record SupportExportDispatchOutcome(
    SupportExportOutcomeStatus Status,
    SupportDispatchOutcome? ErrorResponse,
    string? ExportId,
    string? Kind,
    long TotalBytes,
    uint TotalChunks,
    string? Sha256Digest,
    string RouteTemplate,
    string RouteClass,
    string? AbortReason = null);

/// <summary>
/// Dedicated in-process REST dispatcher for Nexus Assist support sessions (Spec Sections 0.2, 7.1, PLAN 5.4).
/// - Attaches the mutually exclusive SupportSessionPrincipal via SupportSessionContext.AttachPrincipal
///   (never reuses PhoneSessionId or TrustedMarker).
/// - Enforces MaxConcurrentHttpRequests = 32 for View routes.
/// - Enforces MAX_FRAME_PLAINTEXT_BYTES (262,116 bytes) on request and serialized UTF-8 response;
///   any ordinary non-export reply exceeding 262,116 bytes is rejected cleanly with sealed HTTP 413
///   {"error":"response_too_large"}.
/// - Applies support-session response redaction for sensitive patterns (Windows product keys,
///   user home paths, email addresses, IPv4 addresses) in addition to route-level SupportResponseRedactor.
/// </summary>
public sealed partial class SupportHttpDispatcher
{
    public const int MaxConcurrentViewRequests = 32;
    public const int MaxPlaintextFrameBytes = SupportAeadChannel.MaxFramePlaintextBytes; // 262,116
    public const int MaxRequestBodyBytes = MaxPlaintextFrameBytes;
    // Reads up to this size are gzip-compressed into one frame instead of refused.
    public const int MaxCompressibleResponseBytes = 16 * 1024 * 1024;
    public const int MaxExportChunkRawBytes = 184_320; // 180 KiB raw -> 245,760 standard base64 chars
    public const int MaxSupportBundleBytes = 64 * 1024 * 1024; // 64 MiB
    public const int MaxDiagnosticsReportBytes = 16 * 1024 * 1024; // 16 MiB
    public const string ExportKindSupportBundle = "support_bundle";
    public const string ExportKindDiagnosticsReport = "diagnostics_report";

    private const string ContentTypeJson = "application/json";

    private readonly IServiceProvider _services;
    private readonly SemaphoreSlim _viewConcurrencyGate = new(MaxConcurrentViewRequests, MaxConcurrentViewRequests);
    private volatile RequestDelegate? _pipeline;

    public SupportHttpDispatcher(IServiceProvider services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
    }

    public bool IsReady => _pipeline is not null;

    internal void SetPipeline(RequestDelegate pipeline)
    {
        Interlocked.CompareExchange(ref _pipeline, pipeline, null);
    }

    public async Task<SupportDispatchOutcome> DispatchAsync(
        RelayHttpRequest request,
        SupportSessionPrincipal principal,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(principal);

        if (!TryValidateRequestPath(request.Path, out var pathOnly, out var query))
        {
            return BuildBoundedRejection(
                request.Id,
                StatusCodes.Status400BadRequest,
                "{\"error\":\"invalid_path\"}",
                string.Empty,
                AuditRouteClasses.None);
        }

        if (TryGetChunkedExportKind(request.Method, pathOnly, out _, out _))
        {
            return BuildBoundedRejection(
                request.Id,
                StatusCodes.Status400BadRequest,
                "{\"error\":\"chunked_export_required\"}",
                pathOnly,
                AuditRouteClasses.View);
        }

        if (request.Body is not null && Encoding.UTF8.GetByteCount(request.Body) > MaxRequestBodyBytes)
        {
            return BuildBoundedRejection(
                request.Id,
                StatusCodes.Status413PayloadTooLarge,
                "{\"error\":\"request_too_large\"}",
                request.Path ?? string.Empty,
                AuditRouteClasses.None);
        }

        var pipeline = _pipeline;
        if (pipeline is null)
        {
            return BuildBoundedRejection(
                request.Id,
                StatusCodes.Status503ServiceUnavailable,
                "{\"error\":\"support_dispatch_not_ready\"}",
                request.Path ?? string.Empty,
                AuditRouteClasses.None);
        }

        await _viewConcurrencyGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var scope = _services.CreateAsyncScope();
            var ctx = BuildContext(request, pathOnly, query, principal, scope.ServiceProvider, ct);

            using var responseBody = new BoundedMemoryStream(MaxCompressibleResponseBytes);
            ctx.Response.Body = responseBody;

            try
            {
                await pipeline(ctx).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return BuildBoundedRejection(
                    request.Id,
                    StatusCodes.Status500InternalServerError,
                    "{\"error\":\"dispatch_error\"}",
                    ExtractRouteTemplate(ctx, request.Path),
                    ExtractRouteClass(ctx));
            }

            var routeTemplate = ExtractRouteTemplate(ctx, request.Path);
            var routeClass = ExtractRouteClass(ctx);

            if (responseBody.Overflowed)
            {
                return BuildBoundedRejection(
                    request.Id,
                    StatusCodes.Status413PayloadTooLarge,
                    "{\"error\":\"response_too_large\"}",
                    routeTemplate,
                    routeClass);
            }

            var response = BuildResponse(request.Id, ctx, responseBody.ToArray());
            var serialized = AssistControlMessages.SerializeRelayHttpResponse(response);
            if (serialized.Length > MaxPlaintextFrameBytes)
            {
                response = CompressResponse(response);
                serialized = AssistControlMessages.SerializeRelayHttpResponse(response);
            }
            if (serialized.Length > MaxPlaintextFrameBytes)
            {
                return BuildBoundedRejection(
                    request.Id,
                    StatusCodes.Status413PayloadTooLarge,
                    "{\"error\":\"response_too_large\"}",
                    routeTemplate,
                    routeClass);
            }

            return new SupportDispatchOutcome(response, serialized, routeTemplate, routeClass);
        }
        finally
        {
            _viewConcurrencyGate.Release();
        }
    }

    private static bool TryValidateRequestPath(string? rawPath, out string pathOnly, out string query)
    {
        pathOnly = string.Empty;
        query = string.Empty;

        if (string.IsNullOrEmpty(rawPath))
            return false;

        for (var i = 0; i < rawPath.Length; i++)
        {
            var c = rawPath[i];
            if (c < 0x20 || c == 0x7F)
                return false;
        }

        var q = rawPath.IndexOf('?');
        (pathOnly, query) = q < 0 ? (rawPath, string.Empty) : (rawPath[..q], rawPath[q..]);
        if (string.IsNullOrEmpty(pathOnly) || !pathOnly.StartsWith('/') || pathOnly.Contains('\\'))
            return false;

        return true;
    }

    /// <summary>
    /// Returns true strictly for the two chunked diagnostics export routes (GET /diagnostics/support-bundle/download
    /// and GET /diagnostics/report.pdf). No other route may ever use export_start/export_chunk (Spec Section 7.1).
    /// </summary>
    public static bool TryGetChunkedExportKind(
        string? method,
        string? rawPath,
        out SupportDownloadKind kind,
        out string kindString)
    {
        kind = default;
        kindString = string.Empty;

        if (!string.IsNullOrWhiteSpace(method)
            && !string.Equals(method, HttpMethods.Get, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!TryValidateRequestPath(rawPath, out var pathOnly, out _))
            return false;

        var normalized = SupportAuthPolicy.NormalizePath(pathOnly);
        if (string.Equals(normalized, SupportAuthPolicy.SupportBundlePath, StringComparison.OrdinalIgnoreCase))
        {
            kind = SupportDownloadKind.SupportBundle;
            kindString = ExportKindSupportBundle;
            return true;
        }
        if (string.Equals(normalized, SupportAuthPolicy.DiagnosticsReportPath, StringComparison.OrdinalIgnoreCase))
        {
            kind = SupportDownloadKind.DiagnosticsReport;
            kindString = ExportKindDiagnosticsReport;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Executes a bounded chunked diagnostics export (Spec Section 7.1, PLAN R4):
    /// - Enforces one export at a time and per-session quota (2 bundles + 2 reports), counting on export_start.
    /// - Builds the redacted export once via the real ASP.NET Core pipeline (capped at 64 MiB bundle / 16 MiB report
    ///   and lease.max_bytes).
    /// - Emits export_start then sequential export_chunk frames (&lt;= 184,320 raw bytes, standard base64,
    ///   each serialized UTF-8 envelope &lt;= 262,116 bytes) via <paramref name="sendFrameAsync"/>.
    /// - Releases the one-at-a-time slot in finally on every completion, failure, or abort path.
    /// </summary>
    public Task<SupportExportDispatchOutcome> DispatchChunkedExportAsync(
        RelayHttpRequest request,
        SupportSessionPrincipal principal,
        long leaseMaxBytes,
        Func<byte[], CancellationToken, Task<bool>> sendFrameAsync,
        Func<SupportExportStartedInfo, CancellationToken, Task<SupportExportStartAuditResult>>? onExportStartAsync = null,
        CancellationToken ct = default)
        => DispatchChunkedExportCoreAsync(
            request,
            principal,
            leaseMaxBytes,
            sendFrameAsync,
            onExportStartAsync,
            MaxExportChunkRawBytes,
            MaxPlaintextFrameBytes,
            ct);

    internal async Task<SupportExportDispatchOutcome> DispatchChunkedExportCoreAsync(
        RelayHttpRequest request,
        SupportSessionPrincipal principal,
        long leaseMaxBytes,
        Func<byte[], CancellationToken, Task<bool>> sendFrameAsync,
        Func<SupportExportStartedInfo, CancellationToken, Task<SupportExportStartAuditResult>>? onExportStartAsync,
        int chunkRawByteLimit,
        int envelopeByteLimit,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(sendFrameAsync);

        if (!TryValidateRequestPath(request.Path, out var pathOnly, out var query)
            || !TryGetChunkedExportKind(request.Method, pathOnly, out var kind, out var kindString))
        {
            var err = BuildBoundedRejection(
                request.Id,
                StatusCodes.Status400BadRequest,
                "{\"error\":\"invalid_export_path\"}",
                string.Empty,
                AuditRouteClasses.None);
            return new SupportExportDispatchOutcome(
                SupportExportOutcomeStatus.RejectedBeforeStart, err, null, null, 0, 0, null, string.Empty, AuditRouteClasses.None);
        }

        if (request.Body is not null && Encoding.UTF8.GetByteCount(request.Body) > MaxRequestBodyBytes)
        {
            var err = BuildBoundedRejection(
                request.Id,
                StatusCodes.Status413PayloadTooLarge,
                "{\"error\":\"request_too_large\"}",
                pathOnly,
                AuditRouteClasses.View);
            return new SupportExportDispatchOutcome(
                SupportExportOutcomeStatus.RejectedBeforeStart, err, null, kindString, 0, 0, null, pathOnly, AuditRouteClasses.View);
        }

        var pipeline = _pipeline;
        if (pipeline is null)
        {
            var err = BuildBoundedRejection(
                request.Id,
                StatusCodes.Status503ServiceUnavailable,
                "{\"error\":\"support_dispatch_not_ready\"}",
                pathOnly,
                AuditRouteClasses.View);
            return new SupportExportDispatchOutcome(
                SupportExportOutcomeStatus.RejectedBeforeStart, err, null, kindString, 0, 0, null, pathOnly, AuditRouteClasses.View);
        }

        long kindCap = kind == SupportDownloadKind.SupportBundle ? MaxSupportBundleBytes : MaxDiagnosticsReportBytes;
        long effectiveCapLong = leaseMaxBytes > 0 ? Math.Min(kindCap, leaseMaxBytes) : 0;
        if (effectiveCapLong <= 0)
        {
            var err = BuildBoundedRejection(
                request.Id,
                StatusCodes.Status413PayloadTooLarge,
                "{\"error\":\"export_too_large\"}",
                pathOnly,
                AuditRouteClasses.View);
            return new SupportExportDispatchOutcome(
                SupportExportOutcomeStatus.RejectedBeforeStart, err, null, kindString, 0, 0, null, pathOnly, AuditRouteClasses.View);
        }
        int effectiveCap = (int)effectiveCapLong;

        var sessionState = _services.GetService<ISupportSessionState>() ?? InactiveSupportSessionState.Instance;
        if (!sessionState.TryBeginExport(principal.SessionId, kind, out var denial))
        {
            var (status, body) = denial switch
            {
                SupportAuthDecision.DenyExportInProgress =>
                    (StatusCodes.Status409Conflict, "{\"error\":\"export_already_in_progress\"}"),
                SupportAuthDecision.DenyDownloadCapExceeded =>
                    (StatusCodes.Status429TooManyRequests, "{\"error\":\"download_cap_exceeded\"}"),
                SupportAuthDecision.DenySessionInactive =>
                    (StatusCodes.Status403Forbidden, "{\"error\":\"session_inactive\"}"),
                _ =>
                    (StatusCodes.Status403Forbidden, "{\"error\":\"support_forbidden\"}"),
            };
            var err = BuildBoundedRejection(request.Id, status, body, pathOnly, AuditRouteClasses.View);
            return new SupportExportDispatchOutcome(
                SupportExportOutcomeStatus.RejectedBeforeStart, err, null, kindString, 0, 0, null, pathOnly, AuditRouteClasses.View);
        }

        try
        {
            using var responseBody = new BoundedMemoryStream(effectiveCap);
            ArraySegment<byte> rawSegment;
            string routeTemplate;
            string routeClass;

            await _viewConcurrencyGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await using var scope = _services.CreateAsyncScope();
                var ctx = BuildContext(request, pathOnly, query, principal, scope.ServiceProvider, ct);
                SupportSessionContext.MarkChunkedExportManaged(ctx);

                ctx.Response.Body = responseBody;

                try
                {
                    await pipeline(ctx).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return new SupportExportDispatchOutcome(
                        SupportExportOutcomeStatus.AbortedMidStream, null, null, kindString, 0, 0, null, pathOnly, AuditRouteClasses.View, "cancelled");
                }
                catch (Exception)
                {
                    var err = BuildBoundedRejection(
                        request.Id,
                        StatusCodes.Status500InternalServerError,
                        "{\"error\":\"dispatch_error\"}",
                        ExtractRouteTemplate(ctx, request.Path),
                        ExtractRouteClass(ctx));
                    return new SupportExportDispatchOutcome(
                        SupportExportOutcomeStatus.RejectedBeforeStart, err, null, kindString, 0, 0, null, err.RouteTemplate, err.RouteClass);
                }

                routeTemplate = ExtractRouteTemplate(ctx, request.Path);
                routeClass = ExtractRouteClass(ctx);

                if (ctx.Response.StatusCode < 200 || ctx.Response.StatusCode >= 300)
                {
                    if (responseBody.Overflowed)
                    {
                        var err = BuildBoundedRejection(
                            request.Id,
                            ctx.Response.StatusCode >= 400 ? ctx.Response.StatusCode : StatusCodes.Status502BadGateway,
                            "{\"error\":\"export_failed\"}",
                            routeTemplate,
                            routeClass);
                        return new SupportExportDispatchOutcome(
                            SupportExportOutcomeStatus.RejectedBeforeStart, err, null, kindString, 0, 0, null, routeTemplate, routeClass);
                    }

                    var errResp = BuildResponse(request.Id, ctx, responseBody.ToArray());
                    var errSerialized = AssistControlMessages.SerializeRelayHttpResponse(errResp);
                    if (errSerialized.Length > MaxPlaintextFrameBytes)
                    {
                        var err = BuildBoundedRejection(
                            request.Id,
                            ctx.Response.StatusCode >= 400 ? ctx.Response.StatusCode : StatusCodes.Status502BadGateway,
                            "{\"error\":\"export_failed\"}",
                            routeTemplate,
                            routeClass);
                        return new SupportExportDispatchOutcome(
                            SupportExportOutcomeStatus.RejectedBeforeStart, err, null, kindString, 0, 0, null, routeTemplate, routeClass);
                    }

                    var errOutcome = new SupportDispatchOutcome(errResp, errSerialized, routeTemplate, routeClass);
                    return new SupportExportDispatchOutcome(
                        SupportExportOutcomeStatus.RejectedBeforeStart, errOutcome, null, kindString, 0, 0, null, routeTemplate, routeClass);
                }

                if (responseBody.Overflowed)
                {
                    var err = BuildBoundedRejection(
                        request.Id,
                        StatusCodes.Status413PayloadTooLarge,
                        "{\"error\":\"export_too_large\"}",
                        routeTemplate,
                        routeClass);
                    return new SupportExportDispatchOutcome(
                        SupportExportOutcomeStatus.RejectedBeforeStart, err, null, kindString, 0, 0, null, routeTemplate, routeClass);
                }

                rawSegment = responseBody.GetWrittenSegment();
            }
            finally
            {
                _viewConcurrencyGate.Release();
            }

            if (rawSegment.Count == 0)
            {
                var err = BuildBoundedRejection(
                    request.Id,
                    StatusCodes.Status502BadGateway,
                    "{\"error\":\"empty_export\"}",
                    routeTemplate,
                    routeClass);
                return new SupportExportDispatchOutcome(
                    SupportExportOutcomeStatus.RejectedBeforeStart, err, null, kindString, 0, 0, null, routeTemplate, routeClass);
            }

            if (chunkRawByteLimit <= 0)
                throw new ArgumentOutOfRangeException(nameof(chunkRawByteLimit));
            if (envelopeByteLimit <= 0)
                throw new ArgumentOutOfRangeException(nameof(envelopeByteLimit));

            var exportId = Guid.NewGuid().ToString("D");
            var sha256Digest = Convert.ToHexStringLower(SHA256.HashData(rawSegment.AsSpan()));
            long totalBytes = rawSegment.Count;
            uint totalChunks = (uint)((rawSegment.Count + chunkRawByteLimit - 1) / chunkRawByteLimit);

            var startFrame = AssistControlMessages.SerializeExportStart(
                exportId, kindString, totalBytes, totalChunks, sha256Digest);
            if (startFrame.Length > envelopeByteLimit)
            {
                var err = BuildBoundedRejection(
                    request.Id,
                    StatusCodes.Status413PayloadTooLarge,
                    "{\"error\":\"response_too_large\"}",
                    routeTemplate,
                    routeClass);
                return new SupportExportDispatchOutcome(
                    SupportExportOutcomeStatus.RejectedBeforeStart, err, exportId, kindString, totalBytes, totalChunks, sha256Digest, routeTemplate, routeClass);
            }

            if (ct.IsCancellationRequested)
            {
                return new SupportExportDispatchOutcome(
                    SupportExportOutcomeStatus.AbortedMidStream, null, exportId, kindString, totalBytes, totalChunks, sha256Digest, routeTemplate, routeClass, "cancelled");
            }

            // Spec Section 7.5: flush checkpointed download-start audit entry BEFORE emitting export_start.
            if (onExportStartAsync is not null)
            {
                var startResult = await onExportStartAsync(
                    new SupportExportStartedInfo(exportId, kindString, totalBytes, totalChunks, sha256Digest, routeTemplate),
                    ct).ConfigureAwait(false);
                if (startResult != SupportExportStartAuditResult.Allowed)
                {
                    var abortReason = startResult == SupportExportStartAuditResult.AuditFlushFailed
                        ? "audit_flush_failed"
                        : "state_changed";
                    return new SupportExportDispatchOutcome(
                        SupportExportOutcomeStatus.AbortedMidStream, null, exportId, kindString, totalBytes, totalChunks, sha256Digest, routeTemplate, routeClass, abortReason);
                }
            }

            // R4: count quota consumption atomically on export_start.
            if (!sessionState.TryCommitExportStart(principal.SessionId, kind))
            {
                var err = BuildBoundedRejection(
                    request.Id,
                    StatusCodes.Status429TooManyRequests,
                    "{\"error\":\"download_cap_exceeded\"}",
                    routeTemplate,
                    routeClass);
                return new SupportExportDispatchOutcome(
                    SupportExportOutcomeStatus.RejectedBeforeStart, err, exportId, kindString, totalBytes, totalChunks, sha256Digest, routeTemplate, routeClass);
            }

            var startSent = await sendFrameAsync(startFrame, ct).ConfigureAwait(false);
            if (!startSent)
            {
                return new SupportExportDispatchOutcome(
                    SupportExportOutcomeStatus.AbortedMidStream, null, exportId, kindString, totalBytes, totalChunks, sha256Digest, routeTemplate, routeClass, "gate_rejected_start");
            }

            for (uint seq = 0; seq < totalChunks; seq++)
            {
                if (ct.IsCancellationRequested)
                {
                    return new SupportExportDispatchOutcome(
                        SupportExportOutcomeStatus.AbortedMidStream, null, exportId, kindString, totalBytes, totalChunks, sha256Digest, routeTemplate, routeClass, "cancelled");
                }

                int offset = (int)(seq * chunkRawByteLimit);
                int len = Math.Min(chunkRawByteLimit, rawSegment.Count - offset);
                string base64Data = Convert.ToBase64String(rawSegment.AsSpan(offset, len));
                byte[] chunkFrame = AssistControlMessages.SerializeExportChunk(exportId, seq, (uint)len, base64Data);

                if (chunkFrame.Length > envelopeByteLimit)
                {
                    return new SupportExportDispatchOutcome(
                        SupportExportOutcomeStatus.AbortedMidStream, null, exportId, kindString, totalBytes, totalChunks, sha256Digest, routeTemplate, routeClass, "chunk_envelope_too_large");
                }

                var chunkSent = await sendFrameAsync(chunkFrame, ct).ConfigureAwait(false);
                if (!chunkSent)
                {
                    return new SupportExportDispatchOutcome(
                        SupportExportOutcomeStatus.AbortedMidStream, null, exportId, kindString, totalBytes, totalChunks, sha256Digest, routeTemplate, routeClass, "gate_rejected_chunk");
                }
            }

            return new SupportExportDispatchOutcome(
                SupportExportOutcomeStatus.Completed, null, exportId, kindString, totalBytes, totalChunks, sha256Digest, routeTemplate, routeClass);
        }
        finally
        {
            sessionState.EndExport(principal.SessionId);
        }
    }

    private static DefaultHttpContext BuildContext(
        RelayHttpRequest request,
        string pathOnly,
        string query,
        SupportSessionPrincipal principal,
        IServiceProvider scopeServices,
        CancellationToken ct)
    {
        var ctx = new DefaultHttpContext { RequestServices = scopeServices };
        ctx.RequestAborted = ct;

        var req = ctx.Request;
        req.Method = string.IsNullOrWhiteSpace(request.Method)
            ? HttpMethods.Get
            : request.Method.ToUpperInvariant();

        req.Path = new PathString(pathOnly);
        if (!string.IsNullOrEmpty(query))
            req.QueryString = new QueryString(query);
        req.Scheme = "https";

        if (request.Body is { Length: > 0 } body)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            req.Body = new MemoryStream(bytes);
            req.ContentLength = bytes.Length;
            req.ContentType = string.IsNullOrEmpty(request.ContentType) ? ContentTypeJson : request.ContentType;
            ctx.Features.Set<IHttpRequestBodyDetectionFeature>(CanHaveBodyFeature.Instance);
        }

        SupportSessionContext.AttachPrincipal(ctx, principal);
        return ctx;
    }

    private static RelayHttpResponse BuildResponse(int id, HttpContext ctx, byte[] rawBytes)
    {
        var contentType = ctx.Response.ContentType;
        if (IsTextContentType(contentType))
        {
            var text = Encoding.UTF8.GetString(rawBytes);
            var redacted = RedactSensitiveText(text);
            return new RelayHttpResponse
            {
                Id = id,
                Status = ctx.Response.StatusCode,
                Body = redacted,
                ContentType = contentType,
            };
        }

        return new RelayHttpResponse
        {
            Id = id,
            Status = ctx.Response.StatusCode,
            Body = Convert.ToBase64String(rawBytes),
            ContentType = contentType,
            Base64 = true,
        };
    }

    private static RelayHttpResponse CompressResponse(RelayHttpResponse response)
    {
        var raw = response.Base64 ? Convert.FromBase64String(response.Body) : Encoding.UTF8.GetBytes(response.Body);
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(raw, 0, raw.Length);
        return new RelayHttpResponse
        {
            Id = response.Id,
            Status = response.Status,
            Body = Convert.ToBase64String(ms.GetBuffer(), 0, (int)ms.Length),
            ContentType = response.ContentType,
            Base64 = true,
            Gzip = true,
        };
    }

    /// <summary>
    /// Redacts support-sensitive PII/secret patterns from text/JSON responses per PLAN Section 5 item 4:
    /// Windows product keys, email addresses, Windows/Unix user home paths, and non-loopback IPv4 addresses.
    /// </summary>
    public static string RedactSensitiveText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        var result = SecretJsonFieldRegex().Replace(text, "$1\"[REDACTED]\"");
        result = WindowsProductKeyRegex().Replace(result, "[REDACTED_PRODUCT_KEY]");
        result = EmailRegex().Replace(result, "[REDACTED_EMAIL]");
        result = WindowsUserPathRegex().Replace(result, "$1[REDACTED_USER]");
        result = UnixUserPathRegex().Replace(result, "$1[REDACTED_USER]");
        result = Ipv4Regex().Replace(result, m =>
            m.Value is "127.0.0.1" or "0.0.0.0" ? m.Value : "[REDACTED_IP]");
        return result;
    }

    private static SupportDispatchOutcome BuildBoundedRejection(
        int id,
        int status,
        string bodyJson,
        string routeTemplate,
        string routeClass)
    {
        var resp = new RelayHttpResponse
        {
            Id = id,
            Status = status,
            Body = bodyJson,
            ContentType = ContentTypeJson,
        };
        var bytes = AssistControlMessages.SerializeRelayHttpResponse(resp);
        return new SupportDispatchOutcome(resp, bytes, routeTemplate, routeClass);
    }

    private static string ExtractRouteTemplate(HttpContext ctx, string? rawPath)
    {
        var endpoint = ctx.GetEndpoint();
        if (endpoint is RouteEndpoint routeEp && !string.IsNullOrEmpty(routeEp.RoutePattern.RawText))
            return routeEp.RoutePattern.RawText;

        if (string.IsNullOrEmpty(rawPath))
            return string.Empty;

        var q = rawPath.IndexOf('?');
        return q < 0 ? rawPath : rawPath[..q];
    }

    private static string ExtractRouteClass(HttpContext ctx)
    {
        var endpoint = ctx.GetEndpoint();
        if (endpoint is null)
            return AuditRouteClasses.Never;

        var caps = endpoint.Metadata.GetOrderedMetadata<SupportCapabilityAccess>();
        if (caps.Count != 1)
            return AuditRouteClasses.Never;

        return caps[0].Capability switch
        {
            SupportCapability.View => AuditRouteClasses.View,
            SupportCapability.Change => AuditRouteClasses.Change,
            _ => AuditRouteClasses.Never,
        };
    }

    private static bool IsTextContentType(string? contentType)
    {
        if (string.IsNullOrEmpty(contentType))
            return true;
        return contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("xml", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("javascript", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("svg", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"\b[BCDFGHJKMPQRTVWXY2346789]{5}-[BCDFGHJKMPQRTVWXY2346789]{5}-[BCDFGHJKMPQRTVWXY2346789]{5}-[BCDFGHJKMPQRTVWXY2346789]{5}-[BCDFGHJKMPQRTVWXY2346789]{5}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WindowsProductKeyRegex();

    [GeneratedRegex(@"(""[A-Za-z0-9_]*(?:[Tt]oken|[Ss]ecret|[Pp]assword|[Pp]asswd|[Aa]pi[_]?[Kk]ey|[Cc]redential|[Cc]ookie)[A-Za-z0-9_]*""\s*:\s*)""(?:[^""\\]|\\.)*""", RegexOptions.CultureInvariant)]
    private static partial Regex SecretJsonFieldRegex();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"([A-Za-z]:\\+Users\\+)([^\\""'\s/,;]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WindowsUserPathRegex();

    [GeneratedRegex(@"(/(?:Users|home)/)([^/""'\s,;]+)", RegexOptions.CultureInvariant)]
    private static partial Regex UnixUserPathRegex();

    [GeneratedRegex(@"\b(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\b", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv4Regex();

    private sealed class CanHaveBodyFeature : IHttpRequestBodyDetectionFeature
    {
        public static readonly CanHaveBodyFeature Instance = new();
        public bool CanHaveBody => true;
    }

    private sealed class BoundedMemoryStream : Stream
    {
        private readonly MemoryStream _inner = new();
        private readonly int _maxBytes;

        public bool Overflowed { get; private set; }

        public BoundedMemoryStream(int maxBytes) => _maxBytes = maxBytes;

        public byte[] ToArray() => _inner.ToArray();

        public ArraySegment<byte> GetWrittenSegment() =>
            _inner.TryGetBuffer(out var seg) ? seg : new ArraySegment<byte>(_inner.ToArray());

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Overflowed)
                return;
            if (_inner.Length + count > _maxBytes)
            {
                Overflowed = true;
                _inner.SetLength(0);
                _inner.Capacity = 0;
                return;
            }
            _inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Overflowed)
                return;
            if (_inner.Length + buffer.Length > _maxBytes)
            {
                Overflowed = true;
                _inner.SetLength(0);
                _inner.Capacity = 0;
                return;
            }
            _inner.Write(buffer);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
