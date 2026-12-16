using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Nexus.Service.Mcp;
using Nexus.Service.Mcp.DeviceSettings;
using Nexus.Service.Mcp.Tools;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Sockets;
using Xunit;

namespace Nexus.Service.Tests.Mcp;

/// <summary>set_device_setting over the real HTTP host: /mcp keeps the original value shape, /mcp/wingman advertises and runs the typed fields.</summary>
public sealed class McpDeviceSettingRoutesTests : IAsyncLifetime
{
    private const string Token = "test-mcp-token-0123456789abcdef";

    private TempDir _tempDir = null!;
    private McpServerHost _host = null!;
    private HttpClient _client = null!;
    private readonly Adapter _adapter = new();

    private sealed class Adapter : IDeviceSettingsAdapter
    {
        public string Family => "fake";
        public List<(string Field, string Value)> Applied { get; } = new();
        public bool Owns(string deviceId) => deviceId == "dev-1";

        public IReadOnlyList<McpDeviceSettingsDevice> Describe() => new[]
        {
            new McpDeviceSettingsDevice
            {
                Id = "dev-1", Name = "Fake", Family = Family,
                Fields = { new McpDeviceSettingField(McpCapability.Lighting) { Name = "brightness", Type = "int", Value = "40", Min = 0, Max = 100 } },
            },
        };

        public Task<string?> ApplyAsync(string deviceId, string field, string value, CancellationToken ct)
        {
            Applied.Add((field, value));
            return Task.FromResult<string?>(null);
        }
    }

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
        var tool = new SetDeviceSettingTool(new IDeviceSettingsAdapter[] { _adapter }, new MultiplexHub(), store);
        _host = new McpServerHost(store, new McpToolRegistry(new IMcpTool[] { tool }, store, new LoggingMcpAuditSink()), mapWingmanScope: true);
        await _host.ApplyConfiguredStateAsync();
        _client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_host.BoundPort}/"), Timeout = TimeSpan.FromSeconds(30) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _host.DisposeAsync();
        _tempDir.Dispose();
    }

    private async Task<JsonElement> PostAsync(string path, object body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        var res = await _client.SendAsync(req);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    private async Task<JsonElement> SchemaAsync(string path)
    {
        var list = await PostAsync(path, new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        var tool = list.GetProperty("result").GetProperty("tools").EnumerateArray().Single(t => t.GetProperty("name").GetString() == "set_device_setting");
        return tool.GetProperty("inputSchema");
    }

    private async Task<bool> CallIsErrorAsync(string path, object arguments)
    {
        var res = await PostAsync(path, new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = "set_device_setting", arguments } });
        return res.GetProperty("result").GetProperty("isError").GetBoolean();
    }

    [Fact]
    public async Task The_external_route_advertises_the_value_schema_and_accepts_value()
    {
        var schema = await SchemaAsync("mcp");
        var props = schema.GetProperty("properties");
        Assert.True(props.TryGetProperty("value", out var value));
        Assert.Equal(new[] { "number", "string", "boolean" }, value.GetProperty("type").EnumerateArray().Select(t => t.GetString()).ToArray());
        Assert.False(props.TryGetProperty("on", out _));
        Assert.Equal(new[] { "device", "field", "value" }, schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()).ToArray());

        Assert.False(await CallIsErrorAsync("mcp", new { device = "dev-1", field = "brightness", value = 25 }));
        Assert.True(await CallIsErrorAsync("mcp", new { device = "dev-1", field = "brightness", number = 26 }));
        Assert.Equal(("brightness", "25"), Assert.Single(_adapter.Applied));
    }

    [Fact]
    public async Task The_wingman_route_advertises_the_typed_schema_accepts_the_typed_field_and_refuses_value()
    {
        var schema = await SchemaAsync("mcp/wingman");
        var props = schema.GetProperty("properties");
        Assert.False(props.TryGetProperty("value", out _));
        Assert.Equal("boolean", props.GetProperty("on").GetProperty("type").GetString());
        Assert.Equal("integer", props.GetProperty("number").GetProperty("type").GetString());
        Assert.Equal("string", props.GetProperty("option").GetProperty("type").GetString());

        Assert.False(await CallIsErrorAsync("mcp/wingman", new { device = "dev-1", field = "brightness", number = 30 }));
        Assert.True(await CallIsErrorAsync("mcp/wingman", new { device = "dev-1", field = "brightness", value = 31 }));
        Assert.Equal(("brightness", "30"), Assert.Single(_adapter.Applied));
    }
}
