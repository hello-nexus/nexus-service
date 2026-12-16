using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Lighting.Engine.Gpu;
using Nexus.Service.Models.Panel;
using Nexus.Service.Models.Profiles;
using Nexus.Service.Persistence;
using Nexus.Service.Profiles.Sessions;
using Nexus.Service.Tests.Profiles.Sessions;

namespace Nexus.Service.Tests.Integration;

/// <summary>The support lane through the real Program.cs pipeline: session gate, denylist, LocalhostOnly and redaction.</summary>
public sealed class SupportPipelineIntegrationTests : IClassFixture<NexusAppFactory>, IDisposable
{
    private readonly NexusAppFactory _factory;
    private readonly SupportSessionManager _manager;
    private static readonly SupportSessionPrincipal TestPrincipal =
        new("support-pipe-1", "ibuypower", "rep-99");

    public SupportPipelineIntegrationTests(NexusAppFactory factory)
    {
        _factory = factory;
        _manager = _factory.Services.GetRequiredService<SupportSessionManager>();
        _manager.ResetToOff();
    }

    public void Dispose()
    {
        _manager.ResetToOff();
    }

    [Theory]
    [InlineData("GET", "/preferences")]
    [InlineData("GET", "/monitoring/events")]
    [InlineData("GET", "/keeb/state")]
    [InlineData("GET", "/system/report")]
    [InlineData("POST", "/cooling/guard/config")]
    [InlineData("PUT", "/devices/qseries/control-mode")]
    public async Task Inactive_session_is_denied_on_every_route(string method, string path)
    {
        var ctx = await SendSupportAsync(method, path, method == "GET" ? null : "{}");

        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
    }

    [Theory]
    [InlineData("GET", "/preferences")]
    [InlineData("GET", "/monitoring/events")]
    [InlineData("GET", "/keeb/state")]
    [InlineData("GET", "/system/report")]
    [InlineData("POST", "/cooling/guard/config")]
    [InlineData("PUT", "/devices/qseries/control-mode")]
    [InlineData("POST", "/profiles/create")]
    public async Task Active_session_reaches_routes_outside_nexus_denylist(string method, string path)
    {
        _manager.Activate(TestPrincipal.SessionId);

        var ctx = await SendSupportAsync(method, path, method == "GET" ? null : "{}");

        Assert.NotEqual(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
    }

    [Theory]
    [InlineData("POST", "/system/open-path")]
    [InlineData("POST", "/system/pick-path")]
    [InlineData("POST", "/gallery/pick")]
    [InlineData("POST", "/system/input/keys")]
    [InlineData("POST", "/system/screen-capture")]
    [InlineData("POST", "/system/power/shutdown")]
    [InlineData("POST", "/devices/firmware/flash")]
    [InlineData("POST", "/monitoring/process-kill")]
    [InlineData("POST", "/webcam/start")]
    [InlineData("POST", "/cloud/login")]
    [InlineData("POST", "/panel/phone/pair-code/start")]
    [InlineData("GET", "/assist/status")]
    [InlineData("POST", "/service/stop")]
    public async Task Active_session_cannot_reach_denylisted_routes(string method, string path)
    {
        _manager.Activate(TestPrincipal.SessionId);

        var ctx = await SendSupportAsync(method, path, method == "GET" ? null : "{}");

        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
    }

    [Fact]
    public async Task Diagnostics_report_is_reachable_and_redacts_machine_name()
    {
        _manager.Activate(TestPrincipal.SessionId);
        var machineName = Environment.MachineName;

        var ctx = await SendSupportAsync("GET", "/diagnostics/report.pdf");

        Assert.Equal(StatusCodes.Status200OK, ctx.Response.StatusCode);
        if (!string.IsNullOrWhiteSpace(machineName) && machineName.Length >= 3)
        {
            Assert.DoesNotContain(machineName, ctx.Response.Headers.ContentDisposition.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        Assert.StartsWith("%PDF-", Encoding.Latin1.GetString(ReadResponseBytes(ctx)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task System_specs_and_ping_redact_hostname_for_support_sessions()
    {
        _manager.Activate(TestPrincipal.SessionId);

        var specsCtx = await SendSupportAsync("GET", "/system/specs");
        Assert.Equal(StatusCodes.Status200OK, specsCtx.Response.StatusCode);
        using (var doc = JsonDocument.Parse(ReadResponseString(specsCtx)))
        {
            Assert.Equal("<pc>", doc.RootElement.GetProperty("pcName").GetString());
        }

        var pingCtx = await SendSupportAsync("GET", "/ping");
        Assert.Equal(StatusCodes.Status200OK, pingCtx.Response.StatusCode);
        using (var doc = JsonDocument.Parse(ReadResponseString(pingCtx)))
        {
            if (doc.RootElement.TryGetProperty("machineName", out var mn))
            {
                Assert.Equal(JsonValueKind.Null, mn.ValueKind);
            }
        }
    }

    [Theory]
    [InlineData("GET", "/index.html")]
    [InlineData("GET", "/.well-known/apple-app-site-association")]
    [InlineData("GET", "/assets/nonexistent.js")]
    [InlineData("OPTIONS", "/cooling/status")]
    [InlineData("OPTIONS", "/ping")]
    public async Task Static_files_and_options_are_gated_by_support_lane(string method, string path)
    {
        var offCtx = await SendSupportAsync(method, path, extraHeaders: ctx =>
        {
            ctx.Request.Headers.Origin = "https://my.hellonexus.com";
            ctx.Request.Headers["Access-Control-Request-Method"] = "GET";
        });
        Assert.Equal(StatusCodes.Status403Forbidden, offCtx.Response.StatusCode);

        _manager.Activate(TestPrincipal.SessionId);
        var activeCtx = await SendSupportAsync(method, path, extraHeaders: ctx =>
        {
            ctx.Request.Headers.Origin = "https://my.hellonexus.com";
            ctx.Request.Headers["Access-Control-Request-Method"] = "GET";
        });
        Assert.Equal(StatusCodes.Status403Forbidden, activeCtx.Response.StatusCode);
    }

    [Fact]
    public async Task Non_support_options_preflight_behavior_is_unchanged()
    {
        var ctx = await _factory.Server.SendAsync(c =>
        {
            c.Request.Method = "OPTIONS";
            c.Request.Path = "/ping";
            c.Request.Host = new HostString("localhost", 9400);
            c.Request.Headers.Origin = "https://my.hellonexus.com";
            c.Request.Headers["Access-Control-Request-Method"] = "GET";
            c.Connection.RemoteIpAddress = IPAddress.Loopback;
        });

        Assert.NotEqual(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
    }

    [Fact]
    public async Task Partial_support_dispatch_marker_returns_403_through_real_pipeline()
    {
        _manager.Activate(TestPrincipal.SessionId);

        var ctx = await _factory.Server.SendAsync(c =>
        {
            c.Request.Method = "GET";
            c.Request.Path = "/ping";
            c.Request.Host = new HostString("localhost", 9400);
            c.Connection.RemoteIpAddress = IPAddress.Loopback;
            c.Items[SupportSessionContext.DispatchMarkerItem] = SupportSessionContext.TrustedDispatchMarker;
        });

        Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
    }

    [Fact]
    public async Task Ws_endpoint_is_denied_when_support_session_inactive_and_gated_when_active()
    {
        var offCtx = await SendSupportAsync("GET", "/ws");
        Assert.Equal(StatusCodes.Status403Forbidden, offCtx.Response.StatusCode);

        _manager.Activate(TestPrincipal.SessionId);
        var activeCtx = await SendSupportAsync("GET", "/ws");
        Assert.Equal(StatusCodes.Status400BadRequest, activeCtx.Response.StatusCode);
    }

    private Task<HttpContext> SendSupportAsync(
        string method,
        string path,
        string? jsonBody = null,
        string? query = null,
        Action<HttpContext>? extraHeaders = null)
        => SendSupportAsync(_factory.Server, method, path, jsonBody, query, extraHeaders);

    private static Task<HttpContext> SendSupportAsync(
        TestServer server,
        string method,
        string path,
        string? jsonBody = null,
        string? query = null,
        Action<HttpContext>? extraHeaders = null)
    {
        return server.SendAsync(c =>
        {
            c.Request.Method = method;
            c.Request.Path = path;
            if (!string.IsNullOrEmpty(query))
                c.Request.QueryString = new QueryString(query);
            c.Request.Host = new HostString("localhost", 9400);
            c.Connection.RemoteIpAddress = IPAddress.Loopback;
            if (jsonBody is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(jsonBody);
                var ms = new MemoryStream(bytes);
                c.Request.Body = ms;
                c.Features.Set<IRequestBodyPipeFeature>(new StreamBodyPipeFeature(ms));
                c.Features.Set<IHttpRequestBodyDetectionFeature>(new TestBodyDetectionFeature());
                c.Request.ContentType = "application/json";
                c.Request.ContentLength = bytes.Length;
            }
            extraHeaders?.Invoke(c);
            SupportSessionContext.AttachPrincipal(c, TestPrincipal);
        });
    }

    private static byte[] ReadResponseBytes(HttpContext ctx)
    {
        if (ctx.Response.Body.CanSeek)
            ctx.Response.Body.Seek(0, SeekOrigin.Begin);
        using var ms = new MemoryStream();
        ctx.Response.Body.CopyTo(ms);
        return ms.ToArray();
    }

    private static string ReadResponseString(HttpContext ctx)
        => Encoding.UTF8.GetString(ReadResponseBytes(ctx));

    private sealed class StreamBodyPipeFeature(Stream stream) : IRequestBodyPipeFeature
    {
        public PipeReader Reader { get; } = PipeReader.Create(stream);
    }

    private sealed class TestBodyDetectionFeature : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }
}
