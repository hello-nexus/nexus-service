using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Models.Clipboard;
using Nexus.Service.Platform.Clipboard;
using Nexus.Service.Platform.Clipboard.History;

namespace Nexus.Service.Tests.Integration;

/// <summary>
/// Clipboard history is local to this PC: the dashboard and the panels this PC
/// renders (kiosks, the USB-glass stream host) reach every route on loopback with
/// the desktop token; a LAN caller, a paired phone session or a Q-series cooler's
/// panel-only page never reaches one.
/// </summary>
public sealed class ClipboardHistoryAccessTests : IClassFixture<ClipboardHistoryAccessTests.RecordingHostFactory>
{
    private readonly RecordingHostFactory _factory;

    public ClipboardHistoryAccessTests(RecordingHostFactory factory)
    {
        _factory = factory;
        _factory.History.Calls.Clear();
    }

    private string Token => _factory.Services.GetRequiredService<TokenService>().Token;

    public static TheoryData<string, string, string> Routes => new()
    {
        { "GET", "/clipboard/history", "get" },
        { "GET", "/clipboard/history/abc/thumbnail", "thumbnail abc" },
        { "POST", "/clipboard/history/abc/copy", "copy abc" },
        { "DELETE", "/clipboard/history/abc", "remove abc" },
        { "DELETE", "/clipboard/history", "clear" },
        { "PUT", "/clipboard/history/paused", "paused True" },
        { "POST", "/clipboard/text", "text 1200" },
    };

    private static HttpRequestMessage Request(string method, string path)
    {
        var req = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "PUT")
        {
            req.Content = new StringContent("""{"paused":true}""", System.Text.Encoding.UTF8, "application/json");
        }
        if (path == "/clipboard/text")
        {
            req.Content = new StringContent("""{"text":"1200"}""", System.Text.Encoding.UTF8, "application/json");
        }
        return req;
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_lan_caller_with_the_desktop_token_gets_404_and_never_reaches_the_history(string method, string path, string _)
    {
        // A raw context: the HttpClient path cannot set the remote address.
        var ctx = await _factory.Server.SendAsync(c =>
        {
            c.Request.Method = method;
            c.Request.Path = path;
            c.Request.Headers.Authorization = "Bearer " + Token;
            c.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.50");
        });

        Assert.Equal(StatusCodes.Status404NotFound, ctx.Response.StatusCode);
        Assert.Empty(_factory.History.Calls);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_paired_phone_session_is_refused_and_never_reaches_the_history(string method, string path, string _)
    {
        using var phone = TestPhoneSession.CreateClient(_factory);

        using var req = Request(method, path);
        var res = await phone.SendAsync(req);

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Empty(_factory.History.Calls);
    }

    [Fact]
    public async Task A_q_series_cooler_page_with_its_panel_only_token_is_refused_and_never_reaches_the_history()
    {
        // The cooler's page reaches loopback through the service's own adb, which pairs PanelOnly.
        using var cooler = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<ILoopbackPeerResolver>();
            services.AddSingleton<ILoopbackPeerResolver>(new FixedPeerResolver(
                new LoopbackPeerInfo(99999, "user-1", 1, IsAdmin: false, IsServiceUser: true, ExecutablePath: "/usr/bin/adb")));
        }));
        using var client = cooler.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", cooler.Services.GetRequiredService<TokenService>().Token);

        foreach (var route in Routes)
        {
            var (method, path) = ((string)route[0], (string)route[1]);
            using var req = Request(method, path);
            var res = await client.SendAsync(req);
            Assert.True(res.StatusCode == HttpStatusCode.Forbidden, $"{method} {path}: {(int)res.StatusCode}");
        }
        Assert.Empty(_factory.History.Calls);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_loopback_caller_without_the_desktop_token_never_reaches_the_history(string method, string path, string _)
    {
        using var anon = _factory.CreateClient();

        using var req = Request(method, path);
        var res = await anon.SendAsync(req);

        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        Assert.Empty(_factory.History.Calls);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_panel_this_pc_renders_reaches_every_route_on_loopback(string method, string path, string call)
    {
        using var desktop = _factory.CreateClient();
        desktop.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token);

        using var req = Request(method, path);
        var res = await desktop.SendAsync(req);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(new[] { call }, _factory.History.Calls.ToArray());
    }

    private sealed class FixedPeerResolver(LoopbackPeerInfo peer) : ILoopbackPeerResolver
    {
        public bool TryResolve(HttpContext ctx, out LoopbackPeerInfo? resolved)
        {
            resolved = peer;
            return true;
        }
    }

    /// <summary>The app host with <see cref="IClipboardHistory"/> swapped for a recorder.</summary>
    public sealed class RecordingHostFactory : NexusAppFactory
    {
        public RecordingClipboardHistory History { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IClipboardHistory>();
                services.AddSingleton<IClipboardHistory>(History);
                services.RemoveAll<IClipboardProvider>();
                services.AddSingleton<IClipboardProvider>(History);
            });
        }
    }

    /// <summary>Records each call the routes make and answers success.</summary>
    public sealed class RecordingClipboardHistory : IClipboardHistory, IClipboardProvider
    {
        public bool SetText(string text)
        {
            Calls.Enqueue("text " + text);
            return true;
        }

        public ConcurrentQueue<string> Calls { get; } = new();

        public event Action? Changed { add { } remove { } }

        private static ClipboardHistoryPayload Payload => new() { Supported = true };

        private Task<ClipboardHistoryOutcome> Record(string call)
        {
            Calls.Enqueue(call);
            return Task.FromResult(new ClipboardHistoryOutcome(Payload));
        }

        public Task<ClipboardHistoryPayload> GetAsync()
        {
            Calls.Enqueue("get");
            return Task.FromResult(Payload);
        }

        public Task<byte[]?> GetThumbnailAsync(string id)
        {
            Calls.Enqueue("thumbnail " + id);
            return Task.FromResult<byte[]?>(new byte[] { 0x89, 0x50, 0x4E, 0x47 });
        }

        public Task<ClipboardHistoryOutcome> CopyAsync(string id) => Record("copy " + id);

        public Task<ClipboardHistoryOutcome> RemoveAsync(string id) => Record("remove " + id);

        public Task<ClipboardHistoryOutcome> ClearAsync() => Record("clear");

        public Task<ClipboardHistoryOutcome> SetPausedAsync(bool paused) => Record("paused " + paused);
    }
}
