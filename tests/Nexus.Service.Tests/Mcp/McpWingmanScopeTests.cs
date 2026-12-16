using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Nexus.Service.Mcp;
using Xunit;

namespace Nexus.Service.Tests.Mcp;

/// <summary>/mcp/wingman over real HTTP: the same server narrowed to the Wingman tool scope, with compact
/// read results. /mcp itself must stay unfiltered for external MCP clients.</summary>
public sealed class McpWingmanScopeTests : IAsyncLifetime
{
    private const string Token = "test-mcp-token-0123456789abcdef";
    private const string Padded = "{\"sensors\":[{\"name\":\"CPU\",\"formatted\":\"60 C\",\"value\":60,\"min\":0,\"formattedMax\":\"\",\"pinned\":false}]}";

    private TempDir _tempDir = null!;
    private McpServerHost _host = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _tempDir = new TempDir();
        var store = new TestableConfigStore(Path.Combine(_tempDir.Root, "settings.json"));
        store.Update(s =>
        {
            s.AiIntegration.Enabled = true;
            s.AiIntegration.Token = Token;
            s.AiIntegration.Port = 0;
        });
        var registry = new McpToolRegistry(new IMcpTool[]
        {
            new Stub("get_sensors", true, Padded),
            new Stub("add_monitoring_event", false, "{}"),
            new Stub("set_brightness", false, "{\"applied\":false}"),
        }, store, new LoggingMcpAuditSink());
        _host = new McpServerHost(store, registry, mapWingmanScope: true);
        await _host.ApplyConfiguredStateAsync();
        _client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_host.BoundPort}/"), Timeout = TimeSpan.FromSeconds(30) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _host.DisposeAsync();
        _tempDir.Dispose();
    }

    private async Task<JsonDocument> PostAsync(string path, object body, string? token = Token)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        if (token is not null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        var res = await _client.SendAsync(req);
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync());
    }

    private static object List() => new { jsonrpc = "2.0", id = 1, method = "tools/list" };

    private static object Call(string name) => new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name, arguments = new { } } };

    private static string[] Names(JsonDocument doc) =>
        doc.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()!).ToArray();

    [Fact]
    public async Task Wingman_scope_lists_only_scoped_tools_while_plain_mcp_lists_all()
    {
        using var scoped = await PostAsync("mcp/wingman", List());
        using var plain = await PostAsync("mcp", List());

        Assert.Equal(new[] { "get_sensors", "set_brightness" }, Names(scoped));
        Assert.Equal(3, Names(plain).Length);
    }

    [Fact]
    public async Task Wingman_scope_refuses_unscoped_tools_but_plain_mcp_runs_them()
    {
        using var scoped = await PostAsync("mcp/wingman", Call("add_monitoring_event"));
        using var plain = await PostAsync("mcp", Call("add_monitoring_event"));

        Assert.Equal(-32602, scoped.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(plain.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
    }

    [Fact]
    public async Task Wingman_scope_compacts_read_results_only()
    {
        using var read = await PostAsync("mcp/wingman", Call("get_sensors"));
        using var write = await PostAsync("mcp/wingman", Call("set_brightness"));
        using var plainRead = await PostAsync("mcp", Call("get_sensors"));

        var readText = read.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.DoesNotContain("pinned", readText);
        Assert.DoesNotContain("\"value\"", readText);
        Assert.Contains("60 C", readText);
        Assert.Equal("{\"applied\":false}", write.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(Padded, plainRead.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Wingman_scope_requires_the_token()
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "mcp/wingman")
        {
            Content = new StringContent(JsonSerializer.Serialize(List()), Encoding.UTF8, "application/json"),
        };
        var res = await _client.SendAsync(req);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, res.StatusCode);
    }

    private sealed class Stub : IMcpTool
    {
        private readonly string _text;

        public Stub(string name, bool readOnly, string text)
        {
            Name = name;
            ReadOnly = readOnly;
            _text = text;
        }

        public string Name { get; }
        public string Title => Name;
        public string Description => "stub";
        public McpCapability Capability => McpCapability.Telemetry;
        public bool ReadOnly { get; }
        public string InputSchemaJson => "{\"type\":\"object\",\"properties\":{}}";
        public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct) => Task.FromResult(McpToolExecutionResult.Ok(_text));
    }
}
