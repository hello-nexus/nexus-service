using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Nexus.Service.Mcp;
using Nexus.Service.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Mcp;

/// <summary>An authoring tool over real HTTP: the AI Integration token alone must not reach it, only the running job's token does.</summary>
public sealed class McpAuthoringJobTokenTests : IAsyncLifetime
{
    private const string Token = "test-mcp-token-0123456789abcdef";

    private TempDir _tempDir = null!;
    private McpServerHost _host = null!;
    private HttpClient _client = null!;
    private readonly WingmanAuthoringGate _gate = new();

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
        var registry = new McpToolRegistry(new IMcpTool[] { new AuthoringStub(_gate) }, store, new LoggingMcpAuditSink());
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

    private async Task<JsonDocument> PostAsync(string path, object body, string? jobToken)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        if (jobToken is not null)
        {
            req.Headers.Add(WingmanAuthoringGate.JobHeader, jobToken);
        }
        var res = await _client.SendAsync(req);
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync());
    }

    private static int ToolCount(JsonDocument doc) => doc.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength();

    private static object List() => new { jsonrpc = "2.0", id = 1, method = "tools/list" };

    private static object Call() => new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = "create_widget", arguments = new { } } };

    [Fact]
    public async Task Without_the_job_token_the_tool_is_neither_listed_nor_callable()
    {
        var token = _gate.Open();
        using var list = await PostAsync("mcp/wingman", List(), null);
        Assert.Equal(0, ToolCount(list));
        using var call = await PostAsync("mcp/wingman", Call(), null);
        Assert.True(call.RootElement.TryGetProperty("error", out _));
        using var wrong = await PostAsync("mcp/wingman", Call(), "not-the-token");
        Assert.True(wrong.RootElement.TryGetProperty("error", out _));
        Assert.NotNull(token);
    }

    [Fact]
    public async Task With_the_running_jobs_token_it_is_listed_and_callable_and_plain_mcp_still_hides_it()
    {
        var token = _gate.Open();
        using var list = await PostAsync("mcp/wingman", List(), token);
        Assert.Equal(1, ToolCount(list));
        using var call = await PostAsync("mcp/wingman", Call(), token);
        Assert.True(call.RootElement.TryGetProperty("result", out _));
        using var plain = await PostAsync("mcp", List(), token);
        Assert.Equal(0, ToolCount(plain));
    }

    [Fact]
    public async Task After_the_job_ends_even_its_own_token_stops_working()
    {
        var token = _gate.Open();
        _gate.Close();
        using var list = await PostAsync("mcp/wingman", List(), token);
        Assert.Equal(0, ToolCount(list));
    }

    private sealed class AuthoringStub : IWingmanAuthoringTool
    {
        private readonly WingmanAuthoringGate _gate;
        public AuthoringStub(WingmanAuthoringGate gate) { _gate = gate; }
        public string Name => "create_widget";
        public string Title => "t";
        public string Description => "d";
        public McpCapability Capability => McpCapability.Widgets;
        public bool ReadOnly => false;
        public string InputSchemaJson => "{\"type\":\"object\"}";
        public bool Active => _gate.Active;
        public bool AcceptsToken(string? jobToken) => _gate.Accepts(jobToken);
        public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct) => Task.FromResult(McpToolExecutionResult.Ok("{}"));
    }
}
