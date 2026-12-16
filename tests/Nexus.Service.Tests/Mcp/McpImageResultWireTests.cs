using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Nexus.Service.Mcp;
using Nexus.Service.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Mcp;

/// <summary>An image result over real HTTP reaches the model as an image content block after the text block.</summary>
public sealed class McpImageResultWireTests : IAsyncLifetime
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
        var registry = new McpToolRegistry(new IMcpTool[] { new ImageStub(_gate) }, store, new LoggingMcpAuditSink());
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

    [Fact]
    public async Task A_tool_result_with_an_image_is_sent_as_a_base64_image_block_after_the_text()
    {
        var token = _gate.Open();
        using var call = await PostAsync("mcp/wingman", new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = "render_widget", arguments = new { } } }, token);

        var content = call.RootElement.GetProperty("result").GetProperty("content");
        Assert.Equal(2, content.GetArrayLength());
        Assert.Equal("text", content[0].GetProperty("type").GetString());
        Assert.Equal("image", content[1].GetProperty("type").GetString());
        Assert.Equal("image/png", content[1].GetProperty("mimeType").GetString());
        Assert.Equal(ImageStub.Bytes, Convert.FromBase64String(content[1].GetProperty("data").GetString()!));
    }

    private sealed class ImageStub : IWingmanAuthoringTool
    {
        public static readonly byte[] Bytes = { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 };
        private readonly WingmanAuthoringGate _gate;
        public ImageStub(WingmanAuthoringGate gate) { _gate = gate; }
        public string Name => "render_widget";
        public string Title => "t";
        public string Description => "d";
        public McpCapability Capability => McpCapability.Widgets;
        public bool ReadOnly => true;
        public string InputSchemaJson => "{\"type\":\"object\"}";
        public bool Active => _gate.Active;
        public bool AcceptsToken(string? jobToken) => _gate.Accepts(jobToken);
        public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct) =>
            Task.FromResult(McpToolExecutionResult.Ok("{}", new[] { new McpImage("image/png", Bytes) }));
    }
}
