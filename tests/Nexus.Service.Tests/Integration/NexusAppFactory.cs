using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Persistence;

namespace Nexus.Service.Tests.Integration;

/// <summary>
/// In-process integration host. Boots the real <c>Program.cs</c> request
/// pipeline - middleware order, CORS, SecurityHeaders, PathAuth, every mapped
/// route, the source-generated JSON, and the WebSocket hubs - against an
/// in-memory TestServer. No Kestrel, no hardware, and no machine-mutating boot
/// side effects (single-instance mutex, HTTPS cert provisioning, GPU/profile
/// init, orphan-process cleanup, OS protocol-handler registration, GUI/service
/// host) - all gated by <c>NEXUS_TEST_HOST</c> in Program.cs.
///
/// Background <see cref="IHostedService"/>s (mDNS advertiser, curve engine,
/// device/serial/USB watchers, monitoring broadcaster) are stripped so request
/// handling is deterministic; a test that needs one re-adds it through
/// <see cref="WebApplicationFactory{TEntryPoint}.WithWebHostBuilder"/>.
/// </summary>
public class NexusAppFactory : WebApplicationFactory<Program>
{
    private readonly string _configDir;
    private System.Security.Cryptography.X509Certificates.X509Certificate2? _httpsCert;
    public string ConfigDir => _configDir;

    /// <summary>Per-factory settings.json path (temp). Survives for the host's lifetime.</summary>
    public string SettingsPath { get; }

    /// <summary>False for a host that must start with the features onboarding step undecided, which reads Lighting and Cooling as off.</summary>
    protected virtual bool FeaturesDecided => true;

    public NexusAppFactory()
    {
        // Must be set before the base class lazily starts the host (on first
        // CreateClient / Services access) so Program.cs's pre-build gates -
        // single-instance mutex and cert provisioning - observe it.
        Environment.SetEnvironmentVariable("NEXUS_TEST_HOST", "1");

        _configDir = Path.Combine(Path.GetTempPath(), "nexus-itest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_configDir);
        SettingsPath = Path.Combine(_configDir, "settings.json");
    }

    /// <summary>
    /// Drops every persisted setting back to first-run defaults, so ONE host can
    /// serve a whole test class rather than the class booting a fresh one per
    /// test method. Call it from the constructor, which xUnit runs per test.
    ///
    /// Only the settings FILE is reset. Anything a singleton already cached in
    /// memory survives - including <see cref="Nexus.Service.Auth.TokenService"/>'s
    /// token, which is what keeps a shared host's bearer valid across the reset.
    /// A class whose tests depend on a singleton's in-memory state being fresh
    /// must keep booting its own host, or reset that singleton itself - the
    /// deck route classes do the latter for their worker and image cache.
    /// </summary>
    public void ResetSettings()
    {
        var store = Services.GetRequiredService<IConfigStore>();
        // Flush first: Update() queues an async write, and one landing after the
        // delete would restore the previous test's document.
        store.FlushNow();
        try { File.Delete(SettingsPath); } catch { /* already gone */ }
        try { File.Delete(Nexus.Service.Persistence.AtomicJsonFile.BackupPathFor(SettingsPath)); } catch { /* already gone */ }
        store.Reload();
        if (FeaturesDecided)
        {
            store.Update(s => s.FeaturesOnboardingCompleted = true);
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureTestServices(services =>
        {
            // A CreateClient() request models the LOCAL desktop client, which in
            // production always reaches the service over loopback. TestServer's
            // HttpClient path leaves Connection.RemoteIpAddress null, so default
            // it to loopback - otherwise the loopback-gated auth (desktop token,
            // dashboard shell) would 401/404 every CreateClient test. Tests that
            // exercise a LAN caller set an explicit non-loopback RemoteIpAddress
            // via Server.SendAsync (which runs before the pipeline), so the ??=
            // below leaves those untouched.
            services.AddSingleton<IStartupFilter, LoopbackRemoteDefaultStartupFilter>();

            // TestServer has no real TCP socket (RemotePort/LocalPort are 0), so
            // supply a deterministic loopback peer resolver for in-memory tests.
            // Tests that exercise specific caller identities override ILoopbackPeerResolver.
            services.RemoveAll<Nexus.Service.Auth.ILoopbackPeerResolver>();
            services.AddSingleton<Nexus.Service.Auth.ILoopbackPeerResolver, TestServerLoopbackPeerResolver>();

            // The request pipeline under test does not depend on any hosted
            // service being started, and they touch hardware/network and add
            // timing nondeterminism - so strip them all.
            services.RemoveAll<IHostedService>();

            // A test build carries no build credential, which hides every /assist route.
            if (services.Any(d => d.ServiceType == typeof(Nexus.Service.Assist.Session.AssistBuildCredential)))
            {
                services.RemoveAll<Nexus.Service.Assist.Session.AssistBuildCredential>();
                services.AddSingleton(new Nexus.Service.Assist.Session.AssistBuildCredential("test-build-credential"));
            }

#if LINUX
            // Disposing the kiosk host hands the Y70 digitizer back through xinput, on the developer's own desktop.
            services.RemoveAll<Nexus.Service.Platform.Linux.LinuxX11TouchMap>();
            services.AddSingleton(Platform.LinuxX11TouchMapTests.Inert());
#endif

            // The IP location lookup would otherwise reach the network from a route.
            services.RemoveAll<Nexus.Service.Platform.Weather.IWeatherProvider>();
            services.AddSingleton<FakeWeatherProvider>();
            services.AddSingleton<Nexus.Service.Platform.Weather.IWeatherProvider>(sp => sp.GetRequiredService<FakeWeatherProvider>());

            // Calendar sources and cache live under the data root and its sync would reach the network.
            services.RemoveAll<Nexus.Service.Calendar.ICalendarFetcher>();
            services.RemoveAll<Nexus.Service.Calendar.CalendarService>();
            services.AddSingleton<Calendar.FakeCalendarFetcher>();
            services.AddSingleton<Nexus.Service.Calendar.ICalendarFetcher>(sp => sp.GetRequiredService<Calendar.FakeCalendarFetcher>());
            services.AddSingleton(sp => new Nexus.Service.Calendar.CalendarService(_configDir, sp.GetRequiredService<Nexus.Service.Calendar.ICalendarFetcher>()));

            // Reminders persist under the data root.
            services.RemoveAll<Nexus.Service.Reminders.ReminderService>();
            Nexus.Service.DependencyInjection.NexusServiceCollectionExtensions.AddNexusReminders(services, _configDir);

            // Isolate config (the auth token + all settings) to a per-factory
            // temp file so integration tests never read or mutate the
            // developer's real settings.json.
            services.RemoveAll<IConfigStore>();
            var configStore = new JsonConfigStore(SettingsPath);
            if (FeaturesDecided)
            {
                configStore.Update(s => s.FeaturesOnboardingCompleted = true);
            }
            services.AddSingleton<IConfigStore>(configStore);

            // IMcpAuditSink resolves McpServerHost -> McpToolRegistry ->
            // IAiEventLog even with hosted services stripped, since /ai/*
            // route handlers take McpServerHost as a DI param. Isolate its
            // data directory to the same per-factory temp dir so an AI-route
            // test never touches the developer's real machine data directory.
            services.RemoveAll<Nexus.Service.Mcp.History.IAiEventLog>();
            services.AddSingleton<Nexus.Service.Mcp.History.IAiEventLog>(
                new Nexus.Service.Mcp.History.Binary.BinaryAiEventLog(Path.Combine(_configDir, "ai-history")));

            // Provide an isolated per-factory HTTPS cert so remote MCP tests
            // exercise real TLS binding without touching the user's data dir.
            services.RemoveAll<Nexus.Service.Security.LocalHttpsCertificateHolder>();
            _httpsCert?.Dispose();
            _httpsCert = Nexus.Service.Security.LocalHttpsCertificate.LoadOrCreate(Path.Combine(_configDir, "local-https.pfx"));
            services.AddSingleton(new Nexus.Service.Security.LocalHttpsCertificateHolder(_httpsCert));

            // GetGameSessionsTool pulls the fps session store through the same
            // chain; its default location is the real machine database dir,
            // whose games.dict a running service holds open.
            services.RemoveAll<Nexus.Service.Games.BinaryFpsSessionStore>();
            services.AddSingleton(_ => new Nexus.Service.Games.BinaryFpsSessionStore(Path.Combine(_configDir, "fps")));
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            _httpsCert?.Dispose();
            _httpsCert = null;
            try { Directory.Delete(_configDir, recursive: true); }
            catch { /* best-effort temp cleanup */ }
        }
    }

    /// <summary>
    /// Front-of-pipeline middleware that defaults a null RemoteIpAddress to
    /// loopback (see the note at the registration site). Explicit non-loopback
    /// addresses set via <c>Server.SendAsync</c> are preserved.
    ///
    /// Consequence for test authors: a <c>CreateClient()</c> request is ALWAYS
    /// treated as loopback, so it cannot exercise a LAN-caller gate. A test that
    /// must act as a LAN caller MUST set a non-loopback RemoteIpAddress via
    /// <c>Server.SendAsync</c>, or it will false-pass the loopback-gated auth.
    /// </summary>
    private sealed class LoopbackRemoteDefaultStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                app.Use(async (ctx, n) =>
                {
                    ctx.Connection.RemoteIpAddress ??= IPAddress.Loopback;
                    await n(ctx);
                });
                next(app);
            };
    }

    private sealed class TestServerLoopbackPeerResolver : Nexus.Service.Auth.ILoopbackPeerResolver
    {
        private static readonly Nexus.Service.Auth.LoopbackPeerInfo DefaultPeer = new(
            Pid: Environment.ProcessId,
            UserId: OperatingSystem.IsWindows() ? "S-1-5-18" : "0",
            SessionId: OperatingSystem.IsWindows() ? 0 : -1,
            IsAdmin: true,
            IsServiceUser: true,
            ExecutablePath: Environment.ProcessPath);

        public bool TryResolve(Microsoft.AspNetCore.Http.HttpContext ctx, out Nexus.Service.Auth.LoopbackPeerInfo? peer)
        {
            var remote = ctx.Connection.RemoteIpAddress;
            if (remote is not null && IPAddress.IsLoopback(remote))
            {
                peer = DefaultPeer;
                return true;
            }
            peer = null;
            return false;
        }
    }
}
