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
using Nexus.Service.Auth;

namespace Nexus.Service.Assist.Session;

public sealed record SupportStreamOutcome(int Status, string RouteTemplate, bool Completed);

/// <summary>Sends one sealed tunnel frame; bulk frames yield to control frames. False means the session is gone.</summary>
public delegate Task<bool> SupportFrameSender(byte[] frame, bool bulk, CancellationToken ct);

/// <summary>
/// Re-enters the real ASP.NET pipeline for tunneled rep requests and streams the response as res/chunk/end frames.
/// Policy is enforced in PathAuthMiddleware (SupportAuthPolicy); text bodies are redacted before they leave.
/// </summary>
public sealed partial class SupportHttpDispatcher
{
    public const int MaxConcurrentRequests = 32;

    private const string ContentTypeJson = "application/json";

    private readonly IServiceProvider _services;
    private readonly SemaphoreSlim _concurrencyGate = new(MaxConcurrentRequests, MaxConcurrentRequests);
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

    /// <summary>
    /// Runs one tunneled request. <paramref name="credits"/> holds the rep's chunk credit for this stream.
    /// </summary>
    public async Task<SupportStreamOutcome> DispatchStreamAsync(
        SupportTunnelFrame request,
        byte[]? body,
        SupportSessionPrincipal principal,
        SemaphoreSlim credits,
        SupportFrameSender send,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(credits);
        ArgumentNullException.ThrowIfNull(send);

        if (!TryValidateRequestPath(request.Path, out var pathOnly, out var query))
            return await RejectAsync(request, StatusCodes.Status400BadRequest, "{\"error\":\"invalid_path\"}", string.Empty, send, ct).ConfigureAwait(false);

        var pipeline = _pipeline;
        if (pipeline is null)
            return await RejectAsync(request, StatusCodes.Status503ServiceUnavailable, "{\"error\":\"support_dispatch_not_ready\"}", pathOnly, send, ct).ConfigureAwait(false);

        await _concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var scope = _services.CreateAsyncScope();
            var ctx = BuildContext(request, body, pathOnly, query, principal, scope.ServiceProvider, ct);
            var sink = new TunnelResponseBody(request.Id, ctx, credits, send, ct);
            ctx.Response.Body = sink;

            try
            {
                await pipeline(ctx).ConfigureAwait(false);
                await sink.CompleteAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new SupportStreamOutcome(ctx.Response.StatusCode, ExtractRouteTemplate(ctx, request.Path), false);
            }
            catch (Exception)
            {
                await sink.FailAsync().ConfigureAwait(false);
                return new SupportStreamOutcome(StatusCodes.Status500InternalServerError, ExtractRouteTemplate(ctx, request.Path), false);
            }

            return new SupportStreamOutcome(ctx.Response.StatusCode, ExtractRouteTemplate(ctx, request.Path), sink.Completed);
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    private static async Task<SupportStreamOutcome> RejectAsync(
        SupportTunnelFrame request,
        int status,
        string bodyJson,
        string routeTemplate,
        SupportFrameSender send,
        CancellationToken ct)
    {
        var sent = await send(SupportTunnelWire.SerializeJsonRes(request.Id, status, bodyJson), false, ct).ConfigureAwait(false);
        return new SupportStreamOutcome(status, routeTemplate, sent);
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

    private static DefaultHttpContext BuildContext(
        SupportTunnelFrame request,
        byte[]? body,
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

        if (!string.IsNullOrEmpty(request.Accept))
            req.Headers.Accept = request.Accept;
        if (!string.IsNullOrEmpty(request.Range))
            req.Headers.Range = request.Range;

        if (body is { Length: > 0 })
        {
            req.Body = new MemoryStream(body, writable: false);
            req.ContentLength = body.Length;
            req.ContentType = string.IsNullOrEmpty(request.ContentType) ? ContentTypeJson : request.ContentType;
            ctx.Features.Set<IHttpRequestBodyDetectionFeature>(CanHaveBodyFeature.Instance);
        }

        SupportSessionContext.AttachPrincipal(ctx, principal);
        return ctx;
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

    /// <summary>
    /// Response body stream that frames output as res/chunk/end. Binary bodies stream under credit; text bodies are
    /// buffered so redaction sees whole JSON fields.
    /// </summary>
    private sealed class TunnelResponseBody : Stream
    {
        private readonly int _id;
        private readonly HttpContext _ctx;
        private readonly SemaphoreSlim _credits;
        private readonly SupportFrameSender _send;
        private readonly CancellationToken _ct;
        private byte[] _buf = Array.Empty<byte>();
        private int _len;
        private bool _decided;
        private bool _text;
        private MemoryStream? _textBuf;
        private bool _textOverflow;
        private bool _headSent;
        private uint _seq;

        public bool Completed { get; private set; }

        public TunnelResponseBody(int id, HttpContext ctx, SemaphoreSlim credits, SupportFrameSender send, CancellationToken ct)
        {
            _id = id;
            _ctx = ctx;
            _credits = credits;
            _send = send;
            _ct = ct;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
            => WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            if (!_decided)
            {
                _decided = true;
                _text = IsTextContentType(_ctx.Response.ContentType);
            }

            if (_text)
            {
                if (_textOverflow)
                    return;
                _textBuf ??= new MemoryStream();
                if (_textBuf.Length + data.Length > SupportTunnelWire.MaxRedactedTextBytes)
                {
                    _textOverflow = true;
                    _textBuf.Dispose();
                    _textBuf = null;
                    return;
                }
                _textBuf.Write(data.Span);
                return;
            }

            while (!data.IsEmpty)
            {
                if (_buf.Length < SupportTunnelWire.ChunkMaxRawBytes && _len == _buf.Length)
                    Array.Resize(ref _buf, Math.Min(Math.Max(_buf.Length * 2, 16 * 1024), SupportTunnelWire.ChunkMaxRawBytes));
                var take = Math.Min(data.Length, _buf.Length - _len);
                data.Span[..take].CopyTo(_buf.AsSpan(_len));
                _len += take;
                data = data[take..];
                if (_len == SupportTunnelWire.ChunkMaxRawBytes)
                    await FlushChunkAsync().ConfigureAwait(false);
            }
        }

        public async Task CompleteAsync()
        {
            if (!_decided)
                _text = IsTextContentType(_ctx.Response.ContentType);

            if (_text)
            {
                if (_textOverflow)
                {
                    Completed = await _send(SupportTunnelWire.SerializeJsonRes(_id, StatusCodes.Status413PayloadTooLarge, "{\"error\":\"response_too_large\"}"), false, _ct).ConfigureAwait(false);
                    return;
                }
                var raw = _textBuf?.ToArray() ?? Array.Empty<byte>();
                var redacted = raw.Length == 0 ? raw : Encoding.UTF8.GetBytes(RedactSensitiveText(Encoding.UTF8.GetString(raw)));
                await SendWholeAsync(redacted).ConfigureAwait(false);
                return;
            }

            if (!_headSent)
            {
                await SendWholeAsync(_buf.AsMemory(0, _len)).ConfigureAwait(false);
                return;
            }

            if (_len > 0)
                await FlushChunkAsync().ConfigureAwait(false);
            Completed = await _send(SupportTunnelWire.SerializeEnd(_id), false, _ct).ConfigureAwait(false);
        }

        public async Task FailAsync()
        {
            if (_headSent)
                await _send(SupportTunnelWire.SerializeCancel(_id), false, _ct).ConfigureAwait(false);
            else
                await _send(SupportTunnelWire.SerializeJsonRes(_id, StatusCodes.Status500InternalServerError, "{\"error\":\"dispatch_error\"}"), false, _ct).ConfigureAwait(false);
        }

        private async Task SendWholeAsync(ReadOnlyMemory<byte> body)
        {
            if (body.Length <= SupportTunnelWire.InlineBodyMaxRawBytes)
            {
                Completed = await _send(BuildHead(body.Span, end: true), false, _ct).ConfigureAwait(false);
                return;
            }

            await SendHeadAsync().ConfigureAwait(false);
            while (!body.IsEmpty)
            {
                var take = Math.Min(body.Length, SupportTunnelWire.ChunkMaxRawBytes);
                await SendChunkAsync(body[..take]).ConfigureAwait(false);
                body = body[take..];
            }
            Completed = await _send(SupportTunnelWire.SerializeEnd(_id), false, _ct).ConfigureAwait(false);
        }

        private async Task FlushChunkAsync()
        {
            await SendHeadAsync().ConfigureAwait(false);
            await SendChunkAsync(_buf.AsMemory(0, _len)).ConfigureAwait(false);
            _len = 0;
        }

        private async Task SendHeadAsync()
        {
            if (_headSent)
                return;
            _headSent = true;
            if (!await _send(BuildHead(ReadOnlySpan<byte>.Empty, end: false), false, _ct).ConfigureAwait(false))
                throw new IOException("Support tunnel closed.");
        }

        private async Task SendChunkAsync(ReadOnlyMemory<byte> data)
        {
            await _credits.WaitAsync(_ct).ConfigureAwait(false);
            if (!await _send(SupportTunnelWire.SerializeChunk(_id, _seq++, data.Span), true, _ct).ConfigureAwait(false))
                throw new IOException("Support tunnel closed.");
        }

        private byte[] BuildHead(ReadOnlySpan<byte> inlineBody, bool end)
        {
            var headers = _ctx.Response.Headers;
            return SupportTunnelWire.SerializeRes(
                _id,
                _ctx.Response.StatusCode,
                _ctx.Response.ContentType,
                headers.ContentDisposition.ToString(),
                inlineBody,
                end);
        }
    }
}
