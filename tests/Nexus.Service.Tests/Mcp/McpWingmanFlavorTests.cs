using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.DependencyInjection;
using Nexus.Service.Lifecycle;
using Nexus.Service.Mcp;
using Nexus.Service.Mcp.Tools;
using Nexus.Service.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Mcp;

/// <summary>What the Wingman build flavor (BuildFlavor.Wingman, from the WINGMAN define) controls on the
/// MCP surface. The shared CI run builds the public flavor only, so the flavor-specific host behavior is
/// driven through the host's flavor seam and covers both; the registration checks pin the compiled flavor.</summary>
public sealed class McpWingmanFlavorTests
{
    private const string Token = "test-mcp-token-0123456789abcdef";

    private static async Task<(McpServerHost Host, HttpClient Client, TempDir Dir)> StartAsync(bool? mapWingmanScope)
    {
        var dir = new TempDir();
        var store = new TestableConfigStore(Path.Combine(dir.Root, "settings.json"));
        store.Update(s =>
        {
            s.AiIntegration.Enabled = true;
            s.AiIntegration.Token = Token;
            s.AiIntegration.Port = 0;
        });
        var registry = new McpToolRegistry(new IMcpTool[] { new Stub() }, store, new LoggingMcpAuditSink());
        var host = mapWingmanScope is { } map ? new McpServerHost(store, registry, map) : new McpServerHost(store, registry);
        await host.ApplyConfiguredStateAsync();
        var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{host.BoundPort}/"), Timeout = TimeSpan.FromSeconds(30) };
        return (host, client, dir);
    }

    private static async Task<HttpResponseMessage> ListAsync(HttpClient client, string path)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}", Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return await client.SendAsync(req);
    }

    [Theory]
    [InlineData(false, HttpStatusCode.NotFound)]
    [InlineData(true, HttpStatusCode.OK)]
    public async Task The_wingman_scope_route_exists_only_when_the_flavor_maps_it(bool map, HttpStatusCode expected)
    {
        var (host, client, dir) = await StartAsync(map);
        try
        {
            using var res = await ListAsync(client, "mcp/wingman");
            Assert.Equal(expected, res.StatusCode);
        }
        finally
        {
            client.Dispose();
            await host.DisposeAsync();
            dir.Dispose();
        }
    }

    [Fact]
    public async Task Without_the_scope_route_plain_mcp_serves_the_tools_own_wording()
    {
        var (host, client, dir) = await StartAsync(false);
        try
        {
            using var res = await ListAsync(client, "mcp");
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var tool = doc.RootElement.GetProperty("result").GetProperty("tools")[0];
            Assert.Equal("get_sensors", tool.GetProperty("name").GetString());
            Assert.Equal("stub description", tool.GetProperty("description").GetString());
        }
        finally
        {
            client.Dispose();
            await host.DisposeAsync();
            dir.Dispose();
        }
    }

    [Fact]
    public async Task The_default_host_follows_the_build_flavor()
    {
        var (host, client, dir) = await StartAsync(null);
        try
        {
            using var res = await ListAsync(client, "mcp/wingman");
            Assert.Equal(BuildFlavor.Wingman ? HttpStatusCode.OK : HttpStatusCode.NotFound, res.StatusCode);
        }
        finally
        {
            client.Dispose();
            await host.DisposeAsync();
            dir.Dispose();
        }
    }

    [Fact]
    public void Wingman_only_tools_and_gates_follow_the_build_flavor()
    {
        var services = new ServiceCollection();
        services.AddNexusMcp();

        bool Has(Type impl) => services.Any(d => d.ImplementationType == impl);

        Assert.True(Has(typeof(SetBrightnessTool)), "the regular MCP tools stay in every build");
#if WINGMAN
        Assert.True(BuildFlavor.Wingman);
        Assert.True(Has(typeof(NexusActionTool)));
        Assert.True(Has(typeof(CreateLightingEffectTool)));
        Assert.True(Has(typeof(ListNexusSettingsTool)));
        Assert.True(Has(typeof(SetNexusSettingTool)));
        Assert.True(Has(typeof(WingmanConfirmGate)));
        Assert.True(Has(typeof(EndProcessTool)));
        Assert.True(Has(typeof(SetThermalGuardTool)));
        Assert.True(Has(typeof(GetScanFindingsTool)));
#else
        Assert.False(BuildFlavor.Wingman);
        Assert.False(Has(typeof(NexusActionTool)));
        Assert.False(Has(typeof(CreateLightingEffectTool)));
        Assert.False(Has(typeof(ListNexusSettingsTool)));
        Assert.False(Has(typeof(SetNexusSettingTool)));
        Assert.False(Has(typeof(WingmanConfirmGate)));
        Assert.False(Has(typeof(EndProcessTool)));
        Assert.False(Has(typeof(SetThermalGuardTool)));
        Assert.False(Has(typeof(GetScanFindingsTool)));
#endif
    }

    [Fact]
    public void Wingman_widget_services_follow_the_build_flavor()
    {
        var services = new ServiceCollection();
        services.AddNexusWidgets();

        bool Has(Type impl) => services.Any(d => d.ImplementationType == impl);

        Assert.True(Has(typeof(Nexus.Service.Widgets.Wingman.WingmanWidgetPlacer)), "public routes use the placer");
#if WINGMAN
        Assert.True(Has(typeof(WingmanAuthoringGate)));
        Assert.True(Has(typeof(Nexus.Service.Widgets.Wingman.WingmanWidgetStore)));
        Assert.True(Has(typeof(Nexus.Service.Widgets.Wingman.WingmanWidgetErrors)));
        Assert.True(Has(typeof(Nexus.Service.Widgets.Wingman.BuiltinWidgetNames)));
#else
        Assert.False(Has(typeof(WingmanAuthoringGate)));
        Assert.False(Has(typeof(Nexus.Service.Widgets.Wingman.WingmanWidgetStore)));
        Assert.False(Has(typeof(Nexus.Service.Widgets.Wingman.WingmanWidgetErrors)));
        Assert.False(Has(typeof(Nexus.Service.Widgets.Wingman.BuiltinWidgetNames)));
#endif
    }

    private sealed class Stub : IMcpTool
    {
        public string Name => "get_sensors";
        public string Title => Name;
        public string Description => "stub description";
        public McpCapability Capability => McpCapability.Telemetry;
        public bool ReadOnly => true;
        public string InputSchemaJson => "{\"type\":\"object\",\"properties\":{}}";
        public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct) => Task.FromResult(McpToolExecutionResult.Ok("{}"));
    }
}
