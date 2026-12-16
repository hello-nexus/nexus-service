using System;
using System.IO;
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

        // Chunked diagnostics exports are deferred to a later track (Spec Section 7.1).
        // Reject before invoking the pipeline or consuming download quota.
        if (IsDeferredDiagnosticsExportPath(pathOnly))
        {
            return BuildBoundedRejection(
                request.Id,
                StatusCodes.Status501NotImplemented,
                "{\"error\":\"chunked_export_not_implemented\"}",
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

            // Capture at most MaxPlaintextFrameBytes + 1 bytes in memory so a huge handler response
            // cannot force unbounded allocation before being rejected as response_too_large.
            using var responseBody = new BoundedMemoryStream(MaxPlaintextFrameBytes);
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

    private static bool IsDeferredDiagnosticsExportPath(string pathOnly)
    {
        var normalized = pathOnly.TrimEnd('/');
        return string.Equals(normalized, "/diagnostics/support-bundle/download", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "/diagnostics/report.pdf", StringComparison.OrdinalIgnoreCase);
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

    /// <summary>
    /// Redacts support-sensitive PII/secret patterns from text/JSON responses per PLAN Section 5 item 4:
    /// Windows product keys, email addresses, Windows/Unix user home paths, and non-loopback IPv4 addresses.
    /// </summary>
    public static string RedactSensitiveText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        var result = WindowsProductKeyRegex().Replace(text, "[REDACTED_PRODUCT_KEY]");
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
