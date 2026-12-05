using System.Text.Json;
using Nexus.Service.Mcp;
using Nexus.Service.Mcp.Widgets;
using Nexus.Service.Panel.Streams;
using Nexus.Service.Sockets;
using Nexus.Service.Tests.Widgets.Wingman;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.Wingman;
using Nexus.Service.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Wingman;

/// <summary>render_widget through a real authoring job: the job opens the gate, the provider calls the tool the way a model would, and the gate closes when the job ends.</summary>
public sealed class WidgetRenderAuthoringJobTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly WingmanAuthoringGate _gate = new();
    private readonly WingmanRenderLimits _limits = WingmanWidgetLimits.Current.Render with { MaxRendersPerJob = 2 };
    private readonly CountingCapturer _capturer = new();
    private readonly WingmanService _service;
    private readonly WingmanWidgetStore _store;
    private readonly TestableConfigStore _config;

    public WidgetRenderAuthoringJobTests()
    {
        var wingmanRoot = _dir.Dir("apps-wingman");
        _config = new TestableConfigStore(Path.Combine(_dir.Root, "settings.json"));
        _config.Update(s =>
        {
            s.AiIntegration.Enabled = true;
            s.AiIntegration.AllowWidgets = true;
        });
        var registry = new AppRegistry(() => new List<AppInstallPaths.Root> { new(wingmanRoot, AppInstallPaths.Source.Wingman) });
        _store = new WingmanWidgetStore(registry, new WingmanWidgetApprovals(_config), new WingmanWidgetErrors(), new MultiplexHub(), null, () => wingmanRoot);
        var tools = new McpToolRegistry(new IMcpTool[]
        {
            new CreateWidgetTool(_gate, _store, new WingmanWidgetPlacer(_config, new MultiplexHub())),
            new RenderWidgetTool(_gate, _store, new WidgetRenderService(_capturer, new WidgetCaptureSignals(_limits.LiveActions, _limits.StandIns), _limits)),
        }, _config, new NullAudit());
        _provider = new ScriptedProvider(_store);
        _service = new WingmanService(new IWingmanProvider[] { _provider }, _config, tools, new WingmanStreamStore(Path.Combine(_dir.Root, "stream.json")), gate: _gate);
    }

    private readonly ScriptedProvider _provider;

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task The_tool_is_advertised_to_an_authoring_provider_and_works_inside_the_job()
    {
        var outcome = await _service.AskAsync("make a cpu widget", CancellationToken.None);

        Assert.Equal(WingmanAskKind.Done, outcome.Kind);
        Assert.Contains("render_widget", _provider.Advertised);
        Assert.False(_provider.FirstRender!.Value.IsError, _provider.FirstRender.Value.Text);
        Assert.Single(_provider.FirstRender.Value.Images!);
        Assert.Equal(2, _capturer.Calls);
    }

    [Fact]
    public async Task The_budget_is_per_job_and_the_gate_is_closed_when_the_job_ends()
    {
        await _service.AskAsync("make a cpu widget", CancellationToken.None);
        Assert.True(_provider.SecondRenderOverBudget);
        Assert.False(_gate.Active);
        var calls = _capturer.Calls;

        var after = await new RenderWidgetTool(_gate, _store, new WidgetRenderService(_capturer, new WidgetCaptureSignals(_limits.LiveActions, _limits.StandIns), _limits))
            .ExecuteAsync(JsonSerializer.SerializeToElement(new { id = "local.wingman.cpu" }), CancellationToken.None);

        Assert.True(after.IsError);
        Assert.Equal(calls, _capturer.Calls);

        await _service.AskAsync("again", CancellationToken.None);
        Assert.False(_provider.FirstRender!.Value.IsError);
    }

    [Fact]
    public async Task A_provider_without_authoring_is_never_offered_the_tool()
    {
        _provider.Authoring = false;

        await _service.AskAsync("hello", CancellationToken.None);

        Assert.DoesNotContain("render_widget", _provider.Advertised);
        Assert.Equal(0, _capturer.Calls);
    }

    private sealed class CountingCapturer : IWidgetFrameCapturer
    {
        public int Calls { get; private set; }

        public Task<WidgetCaptureResult> CaptureAsync(WidgetCaptureRequest request, WidgetCaptureTiming timing, CancellationToken ct)
        {
            Calls++;
            request.Signal.MarkReady(WidgetReadyKind.Ready, null, null);
            var w = StreamedPanelProfile.FramePixels(request.CssWidth, request.Dpr);
            var h = StreamedPanelProfile.FramePixels(request.CssHeight, request.Dpr);
            var bgra = new byte[w * h * 4];
            for (var i = 0; i < bgra.Length; i += 4)
            {
                bgra[i] = (byte)(i / 4 % 251);
                bgra[i + 3] = 255;
            }
            return Task.FromResult(new WidgetCaptureResult { Status = WidgetCaptureStatus.Captured, Width = w, Height = h, Bgra = bgra, FramesSeen = 1 });
        }
    }

    private sealed class ScriptedProvider : IWingmanProvider
    {
        private readonly WingmanWidgetStore _store;

        public ScriptedProvider(WingmanWidgetStore store) { _store = store; }

        public string Id => "scripted";
        public string Label => "Scripted";
        public bool IsAvailable => true;
        public bool Authoring { get; set; } = true;
        public bool SupportsAuthoring => Authoring;
        public string DefaultModel => "m";
        public IReadOnlyList<WingmanModelDto> Models { get; } = new[] { new WingmanModelDto { Id = "m", Label = "m" } };
        public IReadOnlyList<string> Advertised { get; private set; } = Array.Empty<string>();
        public McpToolExecutionResult? FirstRender { get; private set; }
        public bool SecondRenderOverBudget { get; private set; }

        public async Task<WingmanJobResult> RunAsync(WingmanJob job, CancellationToken ct)
        {
            Advertised = job.ToolsToAdvertise.Select(t => t.Name).ToList();
            if (!job.ToolsToAdvertise.Any(t => t.Name == "render_widget"))
            {
                return new WingmanJobResult { Answer = "ok" };
            }
            if (!_store.TryGet("local.wingman.cpu", out _))
            {
                job.Tools.TryGetTool("create_widget", out var create);
                var args = new Dictionary<string, object?>
                {
                    ["name"] = "cpu",
                    ["sizes"] = new[] { "2x2" },
                    ["capabilities"] = new Dictionary<string, object> { ["sensors.read"] = new[] { "cpu.*" } },
                    ["code"] = WingmanWidgetValidatorTests.GoodCode,
                };
                var created = await job.Tools.CallAsync(create!, JsonSerializer.SerializeToElement(args), ct);
                Assert.False(created.IsError, created.Text);
            }
            job.Tools.TryGetTool("render_widget", out var render);
            var call = JsonSerializer.SerializeToElement(new { id = "local.wingman.cpu" });
            FirstRender = await job.Tools.CallAsync(render!, call, ct);
            await job.Tools.CallAsync(render!, call, ct);
            var third = await job.Tools.CallAsync(render!, call, ct);
            SecondRenderOverBudget = third.IsError && third.Text.Contains("budget");
            return new WingmanJobResult { Answer = "done" };
        }
    }

    private sealed class NullAudit : IMcpAuditSink
    {
        public void Record(McpAuditEntry entry)
        {
        }
    }
}
