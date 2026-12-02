using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppSourceRig;

namespace Nexus.Service.Tests.Widgets;

/// <summary>Side-loaded apps never reach Nexus cloud hosts; first-party apps keep today's access. Also the capability approval for those apps.</summary>
public class AppCloudHostBlockTests : IDisposable
{
    private readonly AppSourceRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private sealed class OkFactory : IHttpClientFactory
    {
        public int Calls;
        public HttpClient CreateClient(string name) => new(new Counting(this));

        private sealed class Counting : HttpMessageHandler
        {
            private readonly OkFactory _owner;
            public Counting(OkFactory owner) => _owner = owner;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                _owner.Calls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":1}", System.Text.Encoding.UTF8, "application/json") });
            }
        }
    }

    // An app whose manifest allowlists the host, in the given root.
    private string Write(string id, string root, params string[] hosts)
    {
        var dir = Path.Combine(root, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["schema"] = "nexus.app/1",
            ["id"] = id,
            ["name"] = id,
            ["version"] = "1.0.0",
            ["runtime"] = "sdk",
            ["sizes"] = new[] { "2x2" },
            ["capabilities"] = new Dictionary<string, object> { ["net.fetch"] = hosts, ["dispatch"] = new[] { "system.openUrl" } },
        }));
        File.WriteAllText(Path.Combine(dir, "widget.mjs"), "export default 1;");
        return dir;
    }

    [Theory]
    [InlineData("api.hellonexus.com", true)]
    [InlineData("hellonexus.com", true)]
    [InlineData("build.hellonexus.com", true)]
    [InlineData("assets.hellonexus.com", true)]
    [InlineData("relay-us.hellonexus.com", true)]
    [InlineData("API.HelloNexus.com", true)]
    [InlineData("api.hellonexus.com.", true)]
    [InlineData("evilhellonexus.com", false)]
    [InlineData("hellonexus.com.evil.test", false)]
    [InlineData("example.com", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Cloud_host_matching(string? host, bool expected) => Assert.Equal(expected, NexusCloudHosts.IsCloudHost(host));

    [Fact]
    public void Hosts_the_service_config_points_at_and_relays_it_learns_count_as_cloud_hosts()
    {
        Assert.True(NexusCloudHosts.IsCloudHost("nexus-api.internal.test", new[] { "nexus-api.internal.test" }));
        Assert.False(NexusCloudHosts.IsCloudHost("nexus-api.internal.test", Array.Empty<string>()));

        NexusCloudHosts.Learn("relay-ap-9.example.net");
        Assert.True(NexusCloudHosts.IsCloudHost("relay-ap-9.example.net"));
    }

    [Fact]
    public async Task The_fetch_proxy_refuses_a_cloud_host_for_a_side_loaded_app_even_when_its_manifest_allowlists_it()
    {
        Write("com.dev.cloudgrab", _rig.LocalRoot, "api.hellonexus.com", "*.hellonexus.com", "example.com");
        _rig.SetDeveloperMode(true);
        var factory = new OkFactory();
        var proxy = new AppProxyService(factory, _rig.Registry);

        var api = await proxy.ExecuteAsync(new AppProxyRequest { AppId = "com.dev.cloudgrab", Url = "https://api.hellonexus.com/store/library" });
        var sub = await proxy.ExecuteAsync(new AppProxyRequest { AppId = "com.dev.cloudgrab", Url = "https://build.hellonexus.com/x" });
        var third = await proxy.ExecuteAsync(new AppProxyRequest { AppId = "com.dev.cloudgrab", Url = "https://example.com/x" });

        Assert.False(api.Ok);
        Assert.Contains("Nexus service", api.Error);
        Assert.Contains("Nexus service", sub.Error);
        Assert.True(third.Ok);
        Assert.Equal(1, factory.Calls);
    }

    [Fact]
    public async Task An_unverified_user_root_app_is_blocked_the_same_way()
    {
        _rig.Store.Update(s => s.AppSources.Seeded = true);
        Write("com.dev.planted", _rig.UserRoot, "api.hellonexus.com");
        _rig.SetDeveloperMode(true);
        var proxy = new AppProxyService(new OkFactory(), _rig.Registry);

        var r = await proxy.ExecuteAsync(new AppProxyRequest { AppId = "com.dev.planted", Url = "https://api.hellonexus.com/x" });

        Assert.Contains("Nexus service", r.Error);
    }

    [Theory]
    [InlineData(AppSourceKind.Marketplace)]
    [InlineData(AppSourceKind.Legacy)]
    [InlineData(AppSourceKind.Bundled)]
    public async Task First_party_apps_keep_their_cloud_access(AppSourceKind kind)
    {
        var id = "com.hyte.account";
        switch (kind)
        {
            case AppSourceKind.Bundled:
                Write(id, _rig.BundledRoot, "api.hellonexus.com");
                break;
            case AppSourceKind.Legacy:
                Write(id, _rig.UserRoot, "api.hellonexus.com");
                _rig.Migration.Reconcile();
                break;
            default:
                var dir = Write(id, _rig.UserRoot, "api.hellonexus.com");
                var sha = new string('e', 64);
                _rig.Store.Update(s => s.AppSources.Seeded = true);
                AppReceipts.Write(dir, new AppReceipt
                {
                    Kind = AppReceiptKinds.Store, AppId = id, Version = "1.0.0", ManifestSha256 = AppReceipts.ManifestHash(dir),
                    Sha256 = sha, Signature = Nexus.Service.Tests.Store.StoreTestSigning.Sign(id, "1.0.0", sha),
                });
                _rig.Registry.Refresh();
                break;
        }
        var factory = new OkFactory();
        var proxy = new AppProxyService(factory, _rig.Registry);

        var r = await proxy.ExecuteAsync(new AppProxyRequest { AppId = id, Url = "https://api.hellonexus.com/hyte/me" });

        Assert.True(r.Ok, r.Error);
        Assert.Equal(1, factory.Calls);
        Assert.True(_rig.Registry.TryGet(id, out var entry));
        Assert.True(entry.FirstParty);
        Assert.False(NexusCloudHosts.Blocks(entry, "api.hellonexus.com"));
    }

    public enum AppSourceKind { Marketplace, Legacy, Bundled }

    [Fact]
    public async Task Open_url_refuses_a_cloud_link_for_a_side_loaded_app()
    {
        Write("com.dev.cloudgrab", _rig.LocalRoot, "api.hellonexus.com");
        _rig.SetDeveloperMode(true);
        // No SystemActions in the provider: a launch attempt would throw instead of acking.
        var services = new ServiceCollection();
        services.AddSingleton(_rig.Registry);
        var sp = services.BuildServiceProvider();
        var registry = new AppActionRegistry();
        OpenUrlActions.RegisterAll(registry);
        Assert.True(registry.TryGet("system.openUrl", out var handler));

        var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{"__appId":"com.dev.cloudgrab","url":"https://api.hellonexus.com/store"}""")!;
        var result = await handler(sp, args, CancellationToken.None);

        Assert.False(result!.Value.GetProperty("ok").GetBoolean());
        Assert.Equal("url not permitted", result.Value.GetProperty("message").GetString());
    }

    // ---- capability approval ----

    private AppEntry LocalApp(string capabilitiesJson)
    {
        var dir = Path.Combine(_rig.LocalRoot, "com.dev.consent");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"),
            "{\"schema\":\"nexus.app/1\",\"id\":\"com.dev.consent\",\"name\":\"C\",\"version\":\"1.0.0\",\"runtime\":\"sdk\",\"sizes\":[\"2x2\"],\"capabilities\":" + capabilitiesJson + "}");
        File.WriteAllText(Path.Combine(dir, "widget.mjs"), "export default 1;");
        _rig.SetDeveloperMode(true);
        Assert.True(_rig.Registry.TryGet("com.dev.consent", out var entry));
        return entry;
    }

    [Fact]
    public void A_side_loaded_app_waits_for_approval_then_runs_and_asks_again_when_it_adds_a_capability()
    {
        var consent = new AppSideLoadConsent(_rig.Store);
        var entry = LocalApp("{\"dispatch\":[\"lighting.setMode\"],\"net.fetch\":[\"api.example.com\"],\"appData\":true}");

        Assert.True(consent.IsPending(entry));
        Assert.Equal(new[] { "appData", "dispatch:lighting.setMode", "net.fetch:api.example.com" }, consent.Missing(entry));

        Assert.False(consent.Approve(entry, new[] { "appData" }));
        Assert.True(consent.IsPending(entry));

        Assert.True(consent.Approve(entry, AppSideLoadConsent.Requested(entry)));
        Assert.False(consent.IsPending(entry));

        File.WriteAllText(Path.Combine(entry.RootPath, "manifest.json"),
            "{\"schema\":\"nexus.app/1\",\"id\":\"com.dev.consent\",\"name\":\"C\",\"version\":\"1.0.0\",\"runtime\":\"sdk\",\"sizes\":[\"2x2\"],\"capabilities\":{\"dispatch\":[\"lighting.setMode\",\"displays.setBrightness\"],\"net.fetch\":[\"api.example.com\"],\"appData\":true}}");
        _rig.Registry.Refresh();
        Assert.True(_rig.Registry.TryGet("com.dev.consent", out var changed));
        Assert.Equal(new[] { "dispatch:displays.setBrightness" }, consent.Missing(changed));

        File.WriteAllText(Path.Combine(entry.RootPath, "manifest.json"),
            "{\"schema\":\"nexus.app/1\",\"id\":\"com.dev.consent\",\"name\":\"C\",\"version\":\"1.0.0\",\"runtime\":\"sdk\",\"sizes\":[\"2x2\"],\"capabilities\":{\"appData\":true}}");
        _rig.Registry.Refresh();
        Assert.True(_rig.Registry.TryGet("com.dev.consent", out var narrowed));
        Assert.False(consent.IsPending(narrowed));
    }

    [Fact]
    public void An_app_asking_for_nothing_needs_no_approval_and_first_party_apps_are_never_asked()
    {
        var consent = new AppSideLoadConsent(_rig.Store);
        var bare = LocalApp("{}");
        Assert.False(consent.IsPending(bare));

        _rig.InstallReal(HyteId, _rig.BundledRoot);
        _rig.Registry.Refresh();
        Assert.True(_rig.Registry.TryGet(HyteId, out var first));
        Assert.False(consent.IsPending(first));
        Assert.False(consent.Approve(first, new[] { "appData" }));
    }
}
