using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Widgets;

namespace Nexus.Service.Tests.Integration;

/// <summary>Three installed apps behind the real dispatch route: a Wingman widget, a side-loaded app with an unapproved capability, and a store app.</summary>
public sealed class AppDispatchApprovalFactory : NexusAppFactory
{
    public const string WingmanId = "local.wingman.fx";
    public const string LocalId = "com.dev.pending";
    public const string StoreId = "com.store.plain";
    // A manifest edited by hand, or written under an older and wider ceiling: it declares an action Wingman widgets may no longer run.
    public const string WideId = "local.wingman.wide";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "nexus-dispatch-approval-" + Guid.NewGuid().ToString("N"));

    public AppDispatchApprovalFactory()
    {
        Write("wingman", WingmanId, "\"dispatch\": [\"system.specs\"]");
        Write("wingman", WideId, "\"dispatch\": [\"system.specs\", \"system.openUrl\"]");
        // appData is a grant the user has not approved, so the side-loaded app is still waiting.
        Write("local", LocalId, "\"dispatch\": [\"system.specs\"], \"appData\": true");
        Write("user", StoreId, "\"dispatch\": [\"system.specs\"]");
    }

    private void Write(string root, string id, string capabilities)
    {
        var dir = Path.Combine(_root, root, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"), $$"""
        { "schema": "nexus.app/1", "id": "{{id}}", "name": "Fixture", "version": "1.0.0", "runtime": "sdk",
          "surfaces": ["dashboard"], "sizes": ["2x2"], "default_size": "2x2", "capabilities": { {{capabilities}} } }
        """);
        File.WriteAllText(Path.Combine(dir, "widget.mjs"), "export const mount = () => {};");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<AppRegistry>();
            services.AddSingleton(new AppRegistry(() => new List<AppInstallPaths.Root>
            {
                new(Path.Combine(_root, "user"), AppInstallPaths.Source.User),
                new(Path.Combine(_root, "local"), AppInstallPaths.Source.Local),
                new(Path.Combine(_root, "wingman"), AppInstallPaths.Source.Wingman),
            }));
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) { try { Directory.Delete(_root, recursive: true); } catch { } }
    }
}

public sealed class AppDispatchApprovalRoutesTests : IClassFixture<AppDispatchApprovalFactory>
{
    private readonly AppDispatchApprovalFactory _factory;

    public AppDispatchApprovalRoutesTests(AppDispatchApprovalFactory factory) => _factory = factory;

    private async Task<(HttpStatusCode Status, string Error)> Dispatch(string appId, string action)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.Services.GetRequiredService<TokenService>().Token);
        var res = await client.PostAsJsonAsync("/apps-api/dispatch", new { appId, action, args = new { } });
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        return (res.StatusCode, body.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString()! : "");
    }

    [Fact]
    public async Task A_wingman_widget_runs_an_action_it_declares_without_any_approval()
    {
        var (status, error) = await Dispatch(AppDispatchApprovalFactory.WingmanId, "system.specs");

        Assert.NotEqual(HttpStatusCode.Forbidden, status);
        Assert.DoesNotContain("approval", error);
    }

    [Fact]
    public async Task A_wingman_widget_cannot_run_an_action_outside_the_ceiling_even_when_its_manifest_declares_it()
    {
        var outside = await Dispatch(AppDispatchApprovalFactory.WideId, "system.openUrl");
        var inside = await Dispatch(AppDispatchApprovalFactory.WideId, "system.specs");

        Assert.Equal(HttpStatusCode.Forbidden, outside.Status);
        Assert.Contains("allowlist", outside.Error);
        Assert.NotEqual(HttpStatusCode.Forbidden, inside.Status);
    }

    [Fact]
    public async Task A_wingman_widget_still_cannot_run_an_action_its_manifest_does_not_declare()
    {
        var (status, error) = await Dispatch(AppDispatchApprovalFactory.WingmanId, "lighting.setColor");

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains("allowlist", error);
    }

    [Fact]
    public async Task A_side_loaded_app_is_held_for_its_capability_consent_not_for_per_action_approval()
    {
        var (status, error) = await Dispatch(AppDispatchApprovalFactory.LocalId, "system.specs");

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal("consent_required", error);
    }

    [Fact]
    public async Task A_store_app_keeps_its_manifest_allowlist()
    {
        var allowed = await Dispatch(AppDispatchApprovalFactory.StoreId, "system.specs");
        var refused = await Dispatch(AppDispatchApprovalFactory.StoreId, "lighting.setColor");

        Assert.NotEqual(HttpStatusCode.Forbidden, allowed.Status);
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
    }
}
