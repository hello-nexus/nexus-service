using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Persistence;

namespace Nexus.Service.Mcp;

/// <summary>
/// Owns the MCP (Model Context Protocol) listener: a separate slim Kestrel
/// host bound to loopback by default (all interfaces only when
/// AiIntegrationSettings.AllowRemote is set), serving one endpoint (POST /mcp) that speaks
/// Streamable HTTP per MCP spec revision 2025-11-25. Stateless - every
/// request is a single JSON-RPC message and no Mcp-Session-Id is ever issued.
///
/// Implements plain IHostedService (not BackgroundService): StartAsync
/// completes only after the listener has actually bound or failed, so a test
/// awaiting host.StartAsync/ApplyConfiguredStateAsync observes the real
/// outcome instead of racing a BackgroundService's async ExecuteAsync prefix.
/// Start/stop are serialized under a semaphore so a boot-time autostart can
/// never interleave with a concurrent /ai/config apply.
/// </summary>
public sealed class McpServerHost : IHostedService, IAsyncDisposable
{
    public const string LatestProtocolVersion = "2025-11-25";

    /// <summary>The same server as /mcp, narrowed for Wingman: tools/list advertises only
    /// <see cref="Nexus.Service.Wingman.WingmanToolScope"/> (a client re-reads every schema on each model call),
    /// tools/call refuses the rest, and read-only results are compacted.</summary>
    public const string WingmanScopePath = "/mcp/wingman";

    private static readonly HashSet<string> SupportedProtocolVersions = new(StringComparer.Ordinal)
    {
        "2025-03-26", "2025-06-18", LatestProtocolVersion,
    };

    private readonly IConfigStore _store;
    private readonly McpToolRegistry _registry;
    private readonly bool _testHost;
    private readonly bool _mapWingmanScope;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private WebApplication? _app;

    public McpServerHost(IConfigStore store, McpToolRegistry registry)
        : this(store, registry, Nexus.Service.Lifecycle.BuildFlavor.Wingman)
    {
    }

    /// <summary>Tests choose the flavor so both are covered by a build that is only one of them.</summary>
    internal McpServerHost(IConfigStore store, McpToolRegistry registry, bool mapWingmanScope)
    {
        _store = store;
        _registry = registry;
        _mapWingmanScope = mapWingmanScope;
        _testHost = Environment.GetEnvironmentVariable("NEXUS_TEST_HOST") == "1";
    }

    public bool Running { get; private set; }
    public int? BoundPort { get; private set; }
    public string? LastError { get; private set; }
    /// <summary>True while the running listener is bound to all interfaces rather than loopback.</summary>
    public bool BoundRemote { get; private set; }

    /// <summary>
    /// NEXUS_TEST_HOST hosts skip autostart entirely - the integration suite
    /// starts the listener explicitly via <see cref="ApplyConfiguredStateAsync"/>
    /// against its own isolated config store.
    /// </summary>
    public Task StartAsync(CancellationToken ct) => _testHost ? Task.CompletedTask : ApplyConfiguredStateAsync(ct);

    public Task StopAsync(CancellationToken ct) => StopListenerAsync();

    /// <summary>
    /// Reconciles the listener with the persisted AiIntegrationSettings: stops
    /// any running listener, then starts a fresh one on the configured port
    /// when enabled. Called on boot and after every /ai/config write.
    /// </summary>
    public async Task ApplyConfiguredStateAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopInternalAsync().ConfigureAwait(false);
            var settings = _store.Load().AiIntegration;
            if (!settings.Enabled)
            {
                return;
            }
            await StartInternalAsync(settings.Port, settings.AllowRemote, ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StartInternalAsync(int port, bool allowRemote, CancellationToken ct)
    {
        WebApplication? app = null;
        try
        {
            if (allowRemote && port != 0)
            {
                ProbeLoopbackFree(IPAddress.Loopback, port);
                if (Socket.OSSupportsIPv6)
                {
                    ProbeLoopbackFree(IPAddress.IPv6Loopback, port);
                }
            }
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = Array.Empty<string>() });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k =>
            {
                if (allowRemote)
                {
                    k.ListenAnyIP(port);
                }
                else
                {
                    k.Listen(IPAddress.Loopback, port);
                }
            });

            app = builder.Build();
            app.MapPost("/mcp", ctx => HandlePostAsync(ctx, wingmanScope: false));
            app.MapMethods("/mcp", new[] { "GET", "DELETE" },
                () => Results.StatusCode(StatusCodes.Status405MethodNotAllowed));
            // The Wingman-narrowed scope (its own descriptions and schemas) exists only where Wingman does.
            if (_mapWingmanScope)
            {
                app.MapPost(WingmanScopePath, ctx => HandlePostAsync(ctx, wingmanScope: true));
                app.MapMethods(WingmanScopePath, new[] { "GET", "DELETE" },
                    () => Results.StatusCode(StatusCodes.Status405MethodNotAllowed));
            }

            await app.StartAsync(ct).ConfigureAwait(false);

            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
            var boundAddress = addresses?.FirstOrDefault();
            BoundPort = boundAddress is not null && Uri.TryCreate(boundAddress, UriKind.Absolute, out var boundUri)
                ? boundUri.Port
                : port;

            _app = app;
            BoundRemote = allowRemote;
            Running = true;
            LastError = null;
        }
        catch (OperationCanceledException)
        {
            if (app is not null)
            {
                await app.DisposeAsync().ConfigureAwait(false);
            }
            throw;
        }
        catch (Exception ex)
        {
            if (app is not null)
            {
                await app.DisposeAsync().ConfigureAwait(false);
            }
            LastError = ex.Message;
            Running = false;
            BoundPort = null;
            BoundRemote = false;
        }
    }

    /// <summary>
    /// A wildcard bind succeeds even when another process already holds
    /// a loopback address on the port (measured on macOS and Windows), and loopback clients
    /// then reach that process instead of this listener, handing it the bearer
    /// token. Fail the start instead.
    /// </summary>
    private static void ProbeLoopbackFree(IPAddress loopback, int port)
    {
        var probe = new TcpListener(loopback, port);
        try
        {
            probe.Start();
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressFamilyNotSupported
            or SocketError.AddressNotAvailable or SocketError.ProtocolNotSupported)
        {
            // This loopback family is unavailable on the box, so nothing can squat it.
        }
        catch (SocketException ex)
        {
            throw new InvalidOperationException($"{loopback}:{port} is already in use by another process", ex);
        }
        finally
        {
            probe.Stop();
        }
    }

    private async Task StopListenerAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopInternalAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopInternalAsync()
    {
        if (_app is null)
        {
            return;
        }
        var app = _app;
        _app = null;
        Running = false;
        BoundPort = null;
        BoundRemote = false;
        try
        {
            await app.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync() => await StopListenerAsync().ConfigureAwait(false);

    private async Task HandlePostAsync(HttpContext ctx, bool wingmanScope)
    {
        var origin = ctx.Request.Headers.Origin.ToString();
        if (!string.IsNullOrEmpty(origin) && !IsLoopbackOrigin(origin))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var providedToken = ExtractBearerToken(ctx);
        var expectedToken = _store.Load().AiIntegration.Token;
        if (!TokensMatch(providedToken, expectedToken))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var protocolVersionHeader = ctx.Request.Headers["MCP-Protocol-Version"].ToString();
        if (!string.IsNullOrEmpty(protocolVersionHeader) && !SupportedProtocolVersions.Contains(protocolVersionHeader))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        string body;
        using (var reader = new StreamReader(ctx.Request.Body))
        {
            body = await reader.ReadToEndAsync(ctx.RequestAborted).ConfigureAwait(false);
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(string.IsNullOrEmpty(body) ? "null" : body);
        }
        catch (JsonException)
        {
            await McpJsonRpc.WriteErrorAsync(ctx, null, -32700, "Parse error").ConfigureAwait(false);
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                // Batches (arrays) and any other non-object body are rejected
                // outright - this server only ever accepts one JSON-RPC message.
                await McpJsonRpc.WriteErrorAsync(ctx, null, -32600, "Invalid Request").ConfigureAwait(false);
                return;
            }

            var hasId = root.TryGetProperty("id", out var id);
            var hasMethod = root.TryGetProperty("method", out var methodElement) && methodElement.ValueKind == JsonValueKind.String;
            if (!hasId || !hasMethod)
            {
                // Notifications (no id) and response-shaped messages (no method,
                // since this server never sends requests of its own) get no body.
                ctx.Response.StatusCode = StatusCodes.Status202Accepted;
                return;
            }

            root.TryGetProperty("params", out var paramsElement);
            var method = methodElement.GetString() ?? "";
            switch (method)
            {
                case "initialize":
                    await WriteInitializeResultAsync(ctx, id, paramsElement).ConfigureAwait(false);
                    return;
                case "ping":
                    await McpJsonRpc.WriteResultAsync(ctx, id, w =>
                    {
                        w.WriteStartObject();
                        w.WriteEndObject();
                    }).ConfigureAwait(false);
                    return;
                case "tools/list":
                    await WriteToolsListResultAsync(ctx, id, wingmanScope).ConfigureAwait(false);
                    return;
                case "tools/call":
                    await HandleToolsCallAsync(ctx, id, paramsElement, wingmanScope, ctx.RequestAborted).ConfigureAwait(false);
                    return;
                default:
                    await McpJsonRpc.WriteErrorAsync(ctx, id, -32601, $"Method not found: {method}").ConfigureAwait(false);
                    return;
            }
        }
    }

    private Task WriteInitializeResultAsync(HttpContext ctx, JsonElement id, JsonElement paramsElement) =>
        McpJsonRpc.WriteResultAsync(ctx, id, writer =>
        {
            var requestedVersion = paramsElement.ValueKind == JsonValueKind.Object
                && paramsElement.TryGetProperty("protocolVersion", out var pv)
                && pv.ValueKind == JsonValueKind.String
                ? pv.GetString()
                : null;
            var negotiated = requestedVersion is not null && SupportedProtocolVersions.Contains(requestedVersion)
                ? requestedVersion
                : LatestProtocolVersion;

            writer.WriteStartObject();
            writer.WriteString("protocolVersion", negotiated);
            writer.WritePropertyName("capabilities");
            writer.WriteStartObject();
            writer.WritePropertyName("tools");
            writer.WriteStartObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WritePropertyName("serverInfo");
            writer.WriteStartObject();
            writer.WriteString("name", "nexus-service");
            writer.WriteString("title", "Nexus");
            writer.WriteString("version", Nexus.Service.BuildInfo.Version);
            writer.WriteEndObject();
            writer.WriteString("instructions",
                "Nexus exposes this PC's live hardware telemetry (CPU, GPU, memory, cooling, lighting) as MCP tools. " +
                "Call tools/list to see what is available; each tool description explains when to call it.");
            writer.WriteEndObject();
        });

    private Task WriteToolsListResultAsync(HttpContext ctx, JsonElement id, bool wingmanScope) =>
        McpJsonRpc.WriteResultAsync(ctx, id, writer =>
        {
            writer.WriteStartObject();
            writer.WritePropertyName("tools");
            writer.WriteStartArray();
            foreach (var tool in wingmanScope ? Nexus.Service.Wingman.WingmanToolScope.Select(_registry).Where(t => HasJobAccess(ctx, t)) : _registry.Tools.Where(t => t is not Nexus.Service.Wingman.IWingmanAuthoringTool and not Nexus.Service.Wingman.IWingmanOnlyTool))
            {
                writer.WriteStartObject();
                writer.WriteString("name", tool.Name);
                writer.WriteString("title", tool.Title);
                writer.WriteString("description", wingmanScope ? Nexus.Service.Wingman.WingmanToolScope.DescriptionFor(tool) : tool.Description);
                writer.WritePropertyName("inputSchema");
                writer.WriteRawValue(wingmanScope ? Nexus.Service.Wingman.WingmanToolScope.SchemaFor(tool) : tool.InputSchemaJson);
                writer.WritePropertyName("annotations");
                writer.WriteStartObject();
                writer.WriteBoolean("readOnlyHint", tool.ReadOnly);
                writer.WriteBoolean("destructiveHint", !tool.ReadOnly);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        });

    /// <summary>An authoring or Wingman-only tool is reachable over HTTP only with the running job's token.</summary>
    private static bool HasJobAccess(HttpContext ctx, IMcpTool tool) =>
        tool switch
        {
            Nexus.Service.Wingman.IWingmanAuthoringTool authoring => authoring.AcceptsToken(JobToken(ctx)),
            Nexus.Service.Wingman.IWingmanOnlyTool only => only.AcceptsToken(JobToken(ctx)),
            _ => true,
        };

    private static string JobToken(HttpContext ctx) => ctx.Request.Headers[Nexus.Service.Wingman.WingmanAuthoringGate.JobHeader].ToString();

    private async Task HandleToolsCallAsync(HttpContext ctx, JsonElement id, JsonElement paramsElement, bool wingmanScope, CancellationToken ct)
    {
        if (paramsElement.ValueKind != JsonValueKind.Object
            || !paramsElement.TryGetProperty("name", out var nameElement)
            || nameElement.ValueKind != JsonValueKind.String)
        {
            await McpJsonRpc.WriteErrorAsync(ctx, id, -32602, "Invalid params: 'name' is required").ConfigureAwait(false);
            return;
        }

        var name = nameElement.GetString()!;
        if (!_registry.TryGetTool(name, out var tool)
            || (wingmanScope && !(Nexus.Service.Wingman.WingmanToolScope.Contains(name) && Nexus.Service.Wingman.WingmanToolScope.IsAvailable(tool) && HasJobAccess(ctx, tool)))
            || (!wingmanScope && tool is Nexus.Service.Wingman.IWingmanAuthoringTool or Nexus.Service.Wingman.IWingmanOnlyTool))
        {
            await McpJsonRpc.WriteErrorAsync(ctx, id, -32602, $"Unknown tool: {name}").ConfigureAwait(false);
            return;
        }

        JsonElement? args = paramsElement.TryGetProperty("arguments", out var argsElement)
            && argsElement.ValueKind == JsonValueKind.Object
            ? argsElement
            : null;

        McpToolExecutionResult result;
        try
        {
            result = await _registry.CallAsync(tool, args, ct, wingmanScope).ConfigureAwait(false);
        }
        catch (McpToolExecutionException ex)
        {
            await McpJsonRpc.WriteErrorAsync(ctx, id, -32603, ex.Message).ConfigureAwait(false);
            return;
        }

        var text = wingmanScope ? Nexus.Service.Wingman.WingmanToolResult.Compact(tool, result) : result.Text;
        await McpJsonRpc.WriteResultAsync(ctx, id, writer =>
        {
            writer.WriteStartObject();
            writer.WritePropertyName("content");
            writer.WriteStartArray();
            writer.WriteStartObject();
            writer.WriteString("type", "text");
            writer.WriteString("text", text);
            writer.WriteEndObject();
            foreach (var image in result.Images ?? Array.Empty<McpImage>())
            {
                writer.WriteStartObject();
                writer.WriteString("type", "image");
                writer.WriteBase64String("data", image.Data);
                writer.WriteString("mimeType", image.MimeType);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteBoolean("isError", result.IsError);
            writer.WriteEndObject();
        }).ConfigureAwait(false);
    }

    private static bool IsLoopbackOrigin(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
        {
            return false;
        }
        return (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && uri.IsLoopback;
    }

    private static string? ExtractBearerToken(HttpContext ctx)
    {
        var header = ctx.Request.Headers.Authorization.ToString();
        if (string.IsNullOrEmpty(header) || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return header["Bearer ".Length..].Trim();
    }

    /// <summary>
    /// Hashes both sides to a fixed width before the constant-time compare, so
    /// a length mismatch (the common case for a wrong guess) never takes a
    /// different code path than a same-length mismatch - unlike
    /// TokenService.Validate's direct byte compare, which this mirrors otherwise.
    /// </summary>
    private static bool TokensMatch(string? provided, string expected)
    {
        if (string.IsNullOrEmpty(expected))
        {
            return false;
        }
        var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(provided ?? string.Empty));
        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(providedHash, expectedHash);
    }
}
