using System.Text.Json;
using Nexus.Service.Mcp;
using Nexus.Service.Mcp.Widgets;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.Wingman;
using Nexus.Service.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Widgets.Wingman;

public sealed class WingmanWidgetToolsTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly WingmanAuthoringGate _gate = new();
    private readonly WingmanWidgetStore _store;
    private readonly WingmanWidgetPlacer _placer;
    private readonly TestableConfigStore _config;
    private readonly IMcpTool[] _tools;
    private readonly string _jobToken;

    public WingmanWidgetToolsTests()
    {
        _jobToken = _gate.Open();
        var wingmanRoot = _dir.Dir("apps-wingman");
        var config = _config = new TestableConfigStore(Path.Combine(_dir.Root, "settings.json"));
        var registry = new AppRegistry(() => new List<AppInstallPaths.Root> { new(wingmanRoot, AppInstallPaths.Source.Wingman) });
        _store = new WingmanWidgetStore(registry, new WingmanWidgetApprovals(config), new WingmanWidgetErrors(), new MultiplexHub(), null, () => wingmanRoot);
        _placer = new WingmanWidgetPlacer(config, new MultiplexHub());
        _tools = new IMcpTool[]
        {
            new GetWidgetAuthoringGuideTool(_gate), new CreateWidgetTool(_gate, _store, _placer), new UpdateWidgetTool(_gate, _store),
            new ListWidgetsTool(_gate, _store), new GetWidgetErrorsTool(_gate, _store), new DeleteWidgetTool(_gate, _store), new PlaceWidgetTool(_gate, _store, _placer),
        };
    }

    public void Dispose() => _dir.Dispose();

    private IMcpTool Tool(string name) => _tools.Single(t => t.Name == name);

    private Task<McpToolExecutionResult> Call(string name, object args) =>
        Tool(name).ExecuteAsync(JsonSerializer.SerializeToElement(args), CancellationToken.None);

    private static object CreateArgs(object? capabilities = null, string? code = null) => new Dictionary<string, object?>
    {
        ["name"] = "CPU Chart",
        ["sizes"] = new[] { "2x2" },
        ["capabilities"] = capabilities ?? new Dictionary<string, object> { ["sensors.read"] = new[] { "cpu.*" } },
        ["code"] = code ?? WingmanWidgetValidatorTests.GoodCode,
    };

    [Fact]
    public async Task The_guide_tool_returns_the_core_by_default_and_a_named_section_on_request()
    {
        var core = await Call("get_widget_authoring_guide", new { });
        Assert.False(core.IsError);
        Assert.Equal(WingmanWidgetLimits.Guide, core.Text);
        foreach (var s in WingmanWidgetLimits.GuideSections)
        {
            var r = await Call("get_widget_authoring_guide", new { section = s.Name });
            Assert.False(r.IsError);
            Assert.Equal(s.Text, r.Text);
        }
        Assert.Contains("\"actions-lighting\"", Tool("get_widget_authoring_guide").InputSchemaJson);
    }

    [Fact]
    public async Task The_guide_tool_rejects_an_unknown_section_and_names_the_valid_ones()
    {
        var r = await Call("get_widget_authoring_guide", new { section = "nope" });
        Assert.True(r.IsError);
        Assert.Contains("actions-system", r.Text);
    }

    [Fact]
    public async Task Create_and_update_refuse_a_single_cell_size_and_never_offer_it()
    {
        var args = (Dictionary<string, object?>)CreateArgs();
        args["sizes"] = new[] { "1x1", "2x2" };
        var refused = await Call("create_widget", args);
        Assert.True(refused.IsError);
        Assert.Contains("1x1", refused.Text);
        Assert.Contains("2x2, 4x2, 4x4", refused.Text);
        Assert.Empty(_store.Entries());

        Assert.False((await Call("create_widget", CreateArgs())).IsError);
        var update = await Call("update_widget", new { id = "local.wingman.cpu-chart", sizes = new[] { "1x1" } });
        Assert.True(update.IsError);
        Assert.Contains("1x1", update.Text);

        Assert.DoesNotContain("1x1", Tool("create_widget").InputSchemaJson);
        Assert.DoesNotContain("1x1", Tool("update_widget").InputSchemaJson);
    }

    [Fact]
    public async Task Create_installs_without_placing_and_reports_the_id_first()
    {
        var result = await Call("create_widget", CreateArgs());
        Assert.False(result.IsError, result.Text);
        using var doc = JsonDocument.Parse(result.Text);
        Assert.Equal("local.wingman.cpu-chart", doc.RootElement.GetProperty("id").GetString());
        Assert.Equal("1.0.0", doc.RootElement.GetProperty("version").GetString());
        Assert.False(doc.RootElement.TryGetProperty("placement", out _));
        // The web reads the id from the start of the persisted, truncated action summary.
        Assert.StartsWith("{\"ok\":true,\"id\":\"local.wingman.cpu-chart\"", result.Text);
    }

    [Fact]
    public async Task Create_with_place_true_writes_the_placement_into_the_saved_dashboard()
    {
        var args = (Dictionary<string, object?>)CreateArgs();
        args["place"] = true;
        using var doc = JsonDocument.Parse((await Call("create_widget", args)).Text);
        Assert.Equal("placed", doc.RootElement.GetProperty("placement").GetString());
        Assert.Contains(_config.Load().Panel.DashboardLayout!.Pages[0].Widgets, w => w.Type == "app:local.wingman.cpu-chart");
    }

    [Fact]
    public async Task Place_reports_the_position_and_refuses_an_unknown_widget_or_size()
    {
        Assert.False((await Call("create_widget", CreateArgs())).IsError);
        var placed = await Call("place_widget", new { id = "local.wingman.cpu-chart" });
        Assert.False(placed.IsError, placed.Text);
        using (var doc = JsonDocument.Parse(placed.Text))
        {
            Assert.Equal("placed", doc.RootElement.GetProperty("placement").GetString());
            Assert.Equal("2x2", doc.RootElement.GetProperty("size").GetString());
            Assert.True(doc.RootElement.TryGetProperty("col", out _));
        }
        var badSize = await Call("place_widget", new { id = "local.wingman.cpu-chart", size = "1x1" });
        Assert.True(badSize.IsError);
        Assert.Contains("\"placement\":\"refused\"", badSize.Text);
        var unknown = await Call("place_widget", new { id = "local.wingman.nope" });
        Assert.True(unknown.IsError);
        Assert.Contains("refused", unknown.Text);
    }

    [Theory]
    [InlineData("rgb.write")]
    [InlineData("audio")]
    [InlineData("telemetry")]
    [InlineData("mediaImport")]
    [InlineData("code")]
    public async Task Create_rejects_capabilities_beyond_the_ceiling(string key)
    {
        var caps = new Dictionary<string, object> { [key] = true };
        var result = await Call("create_widget", CreateArgs(caps));
        Assert.True(result.IsError);
        Assert.Contains(key, result.Text);
        Assert.Empty(_store.Entries());
    }

    [Fact]
    public async Task Create_reports_pending_approval_for_hosts_only()
    {
        var caps = new Dictionary<string, object>
        {
            ["net.fetch"] = new[] { "api.open-meteo.com" },
            ["dispatch"] = new[] { "lighting.setColor" },
        };
        var code = WingmanWidgetValidatorTests.GoodCode.Replace("useSensor", "useFetch") + "useDispatch();";
        var result = await Call("create_widget", CreateArgs(caps, code));
        Assert.False(result.IsError, result.Text);
        using var doc = JsonDocument.Parse(result.Text);
        Assert.Equal("api.open-meteo.com", doc.RootElement.GetProperty("pending").GetProperty("hosts")[0].GetString());
        Assert.False(doc.RootElement.GetProperty("pending").TryGetProperty("actions", out _));
    }

    [Fact]
    public async Task Validation_errors_come_back_as_an_actionable_list()
    {
        var result = await Call("create_widget", CreateArgs(code: "import x from 'y';"));
        Assert.True(result.IsError);
        using var doc = JsonDocument.Parse(result.Text);
        Assert.True(doc.RootElement.GetProperty("errors").GetArrayLength() >= 1);
        Assert.Contains("hint", result.Text);
    }

    [Fact]
    public async Task Update_bumps_the_version_and_list_returns_the_source_for_one_id()
    {
        await Call("create_widget", CreateArgs());
        var updated = await Call("update_widget", new { id = "local.wingman.cpu-chart", code = WingmanWidgetValidatorTests.GoodCode + "// edit\n" });
        Assert.False(updated.IsError, updated.Text);
        Assert.Contains("1.0.1", updated.Text);
        using var one = JsonDocument.Parse((await Call("list_widgets", new { id = "local.wingman.cpu-chart" })).Text);
        Assert.Contains("// edit", one.RootElement.GetProperty("code").GetString());
        using var all = JsonDocument.Parse((await Call("list_widgets", new { })).Text);
        Assert.Equal(1, all.RootElement.GetProperty("widgets").GetArrayLength());
    }

    [Fact]
    public async Task Errors_reported_by_the_host_are_readable_back_by_the_model()
    {
        await Call("create_widget", CreateArgs());
        _store.Errors.Add("local.wingman.cpu-chart", new Nexus.Service.Models.Widgets.WingmanWidgetErrorReport { Kind = "worker-error", Message = "x is not defined", Line = 7, Column = 3 });
        using var doc = JsonDocument.Parse((await Call("get_widget_errors", new { id = "local.wingman.cpu-chart" })).Text);
        var first = doc.RootElement.GetProperty("errors")[0];
        Assert.Equal("x is not defined", first.GetProperty("message").GetString());
        Assert.Equal(7, first.GetProperty("line").GetInt32());
    }

    [Fact]
    public async Task Delete_removes_the_widget()
    {
        await Call("create_widget", CreateArgs());
        Assert.False((await Call("delete_widget", new { id = "local.wingman.cpu-chart" })).IsError);
        Assert.True((await Call("delete_widget", new { id = "local.wingman.cpu-chart" })).IsError);
    }

    [Fact]
    public async Task Tools_refuse_to_run_while_the_provider_does_not_support_authoring()
    {
        _gate.Close();
        var result = await Call("create_widget", CreateArgs());
        Assert.True(result.IsError);
        Assert.Contains("Wingman Cloud", result.Text);
        Assert.Empty(_store.Entries());
    }

    [Fact]
    public void Authoring_tools_are_advertised_only_while_the_gate_is_open()
    {
        var registry = new McpToolRegistry(
            _tools.Append(new StubReadTool()).ToArray(),
            new TestableConfigStore(Path.Combine(_dir.Root, "scope.json")), new LoggingMcpAuditSink());

        _gate.Close();
        Assert.Equal(new[] { "get_sensors" }, WingmanToolScope.Select(registry).Select(t => t.Name).ToArray());

        _gate.Open();
        var open = WingmanToolScope.Select(registry).Select(t => t.Name).ToHashSet();
        Assert.Contains("create_widget", open);
        Assert.Contains("get_widget_authoring_guide", open);
        Assert.Contains("get_sensors", open);
    }

    [Fact]
    public void Http_callers_need_the_running_jobs_token()
    {
        var tool = (IWingmanAuthoringTool)Tool("create_widget");
        Assert.True(tool.AcceptsToken(_jobToken));
        Assert.False(tool.AcceptsToken(null));
        Assert.False(tool.AcceptsToken("the-ai-integration-token"));
        _gate.Close();
        Assert.False(tool.AcceptsToken(_jobToken));
        var next = _gate.Open();
        Assert.NotEqual(_jobToken, next);
        Assert.False(tool.AcceptsToken(_jobToken));
    }

    [Fact]
    public void Audit_args_replace_the_widget_source_with_its_length_and_hash()
    {
        var args = JsonSerializer.SerializeToElement(CreateArgs());
        var audit = ((IMcpTool)Tool("create_widget")).AuditArgsJson(args);
        Assert.DoesNotContain("__nexusRuntime", audit);
        Assert.Contains("chars, sha256", audit);
        Assert.Contains("CPU Chart", audit);
        // A tool with no override records its arguments unchanged.
        Assert.Contains("__nexusRuntime", ((IMcpTool)new StubReadTool()).AuditArgsJson(args));
    }

    [Fact]
    public void Every_widget_tool_is_in_the_wingman_scope_and_gated()
    {
        foreach (var tool in _tools)
        {
            Assert.True(WingmanToolScope.Contains(tool.Name), tool.Name);
            Assert.IsAssignableFrom<IWingmanAuthoringTool>(tool);
        }
    }

    [Fact]
    public void A_provider_does_not_support_authoring_unless_it_says_so()
    {
        Assert.False(((IWingmanProvider)new NoFlagProvider()).SupportsAuthoring);
        Assert.Contains("Wingman Cloud", WingmanPrompt.For(false));
        Assert.Contains("get_widget_authoring_guide", WingmanPrompt.For(true));
        Assert.DoesNotContain("get_widget_authoring_guide", WingmanPrompt.For(false));
    }

    private sealed class NoFlagProvider : IWingmanProvider
    {
        public string Id => "x";
        public string Label => "x";
        public bool IsAvailable => true;
        public string DefaultModel => "m";
        public IReadOnlyList<WingmanModelDto> Models => Array.Empty<WingmanModelDto>();
        public Task<WingmanJobResult> RunAsync(WingmanJob job, CancellationToken ct) => Task.FromResult(new WingmanJobResult());
    }

    private sealed class StubReadTool : IMcpTool
    {
        public string Name => "get_sensors";
        public string Title => "t";
        public string Description => "d";
        public McpCapability Capability => McpCapability.Telemetry;
        public bool ReadOnly => true;
        public string InputSchemaJson => "{\"type\":\"object\"}";
        public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct) => Task.FromResult(McpToolExecutionResult.Ok("{}"));
    }
}
