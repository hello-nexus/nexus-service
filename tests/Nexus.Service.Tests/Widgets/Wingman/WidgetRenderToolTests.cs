using System.Text.Json;
using Nexus.Service.Mcp;
using Nexus.Service.Mcp.Widgets;
using Nexus.Service.Panel.Streams;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.Wingman;
using Nexus.Service.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Widgets.Wingman;

public sealed class WidgetRenderToolTests : IDisposable
{
    private const string Id = "local.wingman.cpu-chart";

    private readonly TempDir _dir = new();
    private readonly WingmanAuthoringGate _gate = new();
    private readonly WingmanWidgetStore _store;
    private readonly FakeCapturer _capturer = new();
    private readonly RenderWidgetTool _tool;
    private readonly CreateWidgetTool _create;
    private readonly WingmanRenderLimits _limits = new() { MaxRendersPerJob = 4, Dpr = 2 };

    public WidgetRenderToolTests()
    {
        _gate.Open();
        var wingmanRoot = _dir.Dir("apps-wingman");
        var config = new TestableConfigStore(Path.Combine(_dir.Root, "settings.json"));
        var registry = new AppRegistry(() => new List<AppInstallPaths.Root> { new(wingmanRoot, AppInstallPaths.Source.Wingman) });
        _store = new WingmanWidgetStore(registry, new WingmanWidgetApprovals(config), new WingmanWidgetErrors(), new MultiplexHub(), null, () => wingmanRoot);
        _create = new CreateWidgetTool(_gate, _store);
        _tool = new RenderWidgetTool(_gate, _store, new WidgetRenderService(_capturer, _limits));
        _capturer.Store = _store;
    }

    public void Dispose() => _dir.Dispose();

    private async Task CreateWidget(params string[] sizes)
    {
        var args = new Dictionary<string, object?>
        {
            ["name"] = "CPU Chart",
            ["sizes"] = sizes,
            ["capabilities"] = new Dictionary<string, object> { ["sensors.read"] = new[] { "cpu.*" } },
            ["code"] = WingmanWidgetValidatorTests.GoodCode,
        };
        var result = await _create.ExecuteAsync(JsonSerializer.SerializeToElement(args), CancellationToken.None);
        Assert.False(result.IsError, result.Text);
    }

    private Task<McpToolExecutionResult> Render(object args) =>
        _tool.ExecuteAsync(JsonSerializer.SerializeToElement(args), CancellationToken.None);

    [Fact]
    public async Task Renders_every_declared_size_and_returns_one_png_each()
    {
        await CreateWidget("2x2", "4x2");

        var result = await Render(new { id = Id });

        Assert.False(result.IsError, result.Text);
        Assert.Equal(2, result.Images!.Count);
        Assert.All(result.Images, i => Assert.Equal("image/png", i.MimeType));
        Assert.All(result.Images, i => Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, i.Data[..4]));
        using var doc = JsonDocument.Parse(result.Text);
        var renders = doc.RootElement.GetProperty("renders");
        Assert.Equal("2x2", renders[0].GetProperty("size").GetString());
        Assert.Equal("4x2", renders[1].GetProperty("size").GetString());
        Assert.Equal(new[] { "widget-render~" + Id + "~2x2", "widget-render~" + Id + "~4x2" }, _capturer.Requests.Select(r => r.PanelDeviceId));
    }

    [Theory]
    [InlineData("1x1", 90, 90)]
    [InlineData("2x2", 189, 189)]
    [InlineData("4x2", 385, 189)]
    [InlineData("4x4", 385, 385)]
    public void A_tile_is_sized_from_the_dashboard_grid_cell_and_gap(string size, int width, int height)
    {
        var css = WidgetRenderService.TileCssSize(size, new WingmanRenderLimits());

        Assert.Equal((width, height), css);
    }

    [Fact]
    public async Task Renders_at_the_pixel_ratio_in_the_limits()
    {
        await CreateWidget("2x2");

        await Render(new { id = Id });

        Assert.Equal(2, _capturer.Requests.Single().Dpr);
    }

    [Fact]
    public async Task Renders_only_the_sizes_asked_for()
    {
        await CreateWidget("2x2", "4x2");

        var result = await Render(new { id = Id, sizes = new[] { "4x2" } });

        Assert.Single(result.Images!);
        Assert.Single(_capturer.Requests);
    }

    [Fact]
    public async Task A_size_the_widget_does_not_declare_is_rejected_before_rendering()
    {
        await CreateWidget("2x2");

        var result = await Render(new { id = Id, sizes = new[] { "4x4" } });

        Assert.True(result.IsError);
        Assert.Contains("2x2", result.Text);
        Assert.Empty(_capturer.Requests);
    }

    [Fact]
    public async Task An_unknown_widget_is_an_error()
    {
        var result = await Render(new { id = "local.wingman.nope" });

        Assert.True(result.IsError);
        Assert.Contains("list_widgets", result.Text);
    }

    [Fact]
    public async Task The_per_job_budget_stops_renders_and_a_new_job_resets_it()
    {
        await CreateWidget("2x2", "4x2");
        Assert.False((await Render(new { id = Id })).IsError);
        Assert.False((await Render(new { id = Id })).IsError);

        var over = await Render(new { id = Id });

        Assert.True(over.IsError);
        Assert.Contains("budget", over.Text);
        Assert.Equal(4, _capturer.Requests.Count);

        _gate.Close();
        _gate.Open();
        Assert.False((await Render(new { id = Id })).IsError);
    }

    [Fact]
    public async Task A_request_larger_than_the_remaining_budget_takes_nothing()
    {
        await CreateWidget("2x2", "4x2");
        await Render(new { id = Id });
        await Render(new { id = Id });
        var before = _gate.RendersUsed;

        await Render(new { id = Id });

        Assert.Equal(before, _gate.RendersUsed);
    }

    [Fact]
    public async Task Without_an_open_job_the_tool_is_refused_and_does_not_render()
    {
        await CreateWidget("2x2");
        _gate.Close();

        var result = await Render(new { id = Id });

        Assert.True(result.IsError);
        Assert.Empty(_capturer.Requests);
        Assert.False(_tool.Active);
    }

    [Fact]
    public async Task Only_the_open_jobs_token_is_accepted_over_http()
    {
        _gate.Close();
        var token = _gate.Open();

        Assert.True(_tool.AcceptsToken(token));
        Assert.False(_tool.AcceptsToken("not-the-token"));
        Assert.False(_tool.AcceptsToken(null));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task No_renderer_is_an_error_that_says_the_check_could_not_be_done()
    {
        await CreateWidget("2x2");
        _capturer.Status = WidgetCaptureStatus.NoRenderer;

        var result = await Render(new { id = Id });

        Assert.True(result.IsError);
        Assert.Null(result.Images);
        Assert.Contains("No renderer available", result.Text);
        Assert.Contains("do not claim", result.Text);
    }

    [Fact]
    public async Task A_renderer_with_no_frame_is_reported_as_timed_out()
    {
        await CreateWidget("2x2");
        _capturer.Status = WidgetCaptureStatus.TimedOut;

        var result = await Render(new { id = Id });

        Assert.True(result.IsError);
        Assert.Contains("no frame", result.Text);
    }

    [Fact]
    public async Task One_size_failing_still_returns_the_others()
    {
        await CreateWidget("2x2", "4x2");
        _capturer.StatusFor = r => r.CssWidth > 200 ? WidgetCaptureStatus.TimedOut : WidgetCaptureStatus.Captured;

        var result = await Render(new { id = Id });

        Assert.False(result.IsError);
        Assert.Single(result.Images!);
        using var doc = JsonDocument.Parse(result.Text);
        Assert.True(doc.RootElement.GetProperty("renders")[0].GetProperty("rendered").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("renders")[1].GetProperty("rendered").GetBoolean());
    }

    [Fact]
    public async Task A_tile_with_nothing_drawn_is_flagged_empty()
    {
        await CreateWidget("2x2");
        _capturer.Painter = (_, _, _) => 0x10;

        var result = await Render(new { id = Id });

        Assert.False(result.IsError);
        using var doc = JsonDocument.Parse(result.Text);
        Assert.Contains("rendered empty", doc.RootElement.GetProperty("renders")[0].GetProperty("note").GetString());
    }

    [Fact]
    public async Task A_tile_with_content_is_not_flagged_empty()
    {
        await CreateWidget("2x2");

        var result = await Render(new { id = Id });

        using var doc = JsonDocument.Parse(result.Text);
        Assert.False(doc.RootElement.GetProperty("renders")[0].TryGetProperty("note", out _));
    }

    [Fact]
    public async Task Runtime_errors_reported_during_the_render_come_back_and_older_ones_are_cleared()
    {
        await CreateWidget("2x2");
        _store.Errors.Add(Id, new Nexus.Service.Models.Widgets.WingmanWidgetErrorReport { Kind = "worker-error", Message = "stale", Line = 1, Column = 1 });
        _capturer.OnCapture = () => _store.Errors.Add(Id, new Nexus.Service.Models.Widgets.WingmanWidgetErrorReport { Kind = "worker-error", Message = "x is not defined", Line = 7, Column = 3 });

        var result = await Render(new { id = Id });

        using var doc = JsonDocument.Parse(result.Text);
        var errors = doc.RootElement.GetProperty("errors");
        Assert.Equal(1, errors.GetArrayLength());
        Assert.Equal("x is not defined", errors[0].GetProperty("message").GetString());
    }

    [Fact]
    public async Task An_image_over_the_byte_limit_is_not_returned()
    {
        await CreateWidget("2x2");
        var tool = new RenderWidgetTool(_gate, _store, new WidgetRenderService(_capturer, new WingmanRenderLimits { MaxImageBytes = 100, MaxRendersPerJob = 4 }));

        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { id = Id }), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("exceeded", result.Text);
    }

    [Fact]
    public async Task Without_a_capturer_the_result_is_no_renderer()
    {
        await CreateWidget("2x2");
        var tool = new RenderWidgetTool(_gate, _store, new WidgetRenderService(null, _limits));

        var result = await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { id = Id }), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("No renderer available", result.Text);
    }

    [Fact]
    public void The_tool_is_on_the_wingman_scope_with_a_short_description()
    {
        Assert.True(WingmanToolScope.Contains("render_widget"));
        Assert.StartsWith("Renders a widget", WingmanToolScope.DescriptionFor(_tool));
    }

    private sealed class FakeCapturer : IWidgetFrameCapturer
    {
        public WingmanWidgetStore? Store { get; set; }
        public List<WidgetCaptureRequest> Requests { get; } = new();
        public WidgetCaptureStatus Status { get; set; } = WidgetCaptureStatus.Captured;
        public Func<WidgetCaptureRequest, WidgetCaptureStatus>? StatusFor { get; set; }
        public Action? OnCapture { get; set; }
        public Func<int, int, int, byte> Painter { get; set; } = (x, y, _) => (byte)((x ^ y) & 0xFF);

        public Task<WidgetCaptureResult> CaptureAsync(WidgetCaptureRequest request, WidgetCaptureTiming timing, CancellationToken ct)
        {
            Requests.Add(request);
            OnCapture?.Invoke();
            var status = StatusFor?.Invoke(request) ?? Status;
            if (status != WidgetCaptureStatus.Captured)
            {
                return Task.FromResult(new WidgetCaptureResult { Status = status });
            }
            var w = StreamedPanelProfile.FramePixels(request.CssWidth, request.Dpr);
            var h = StreamedPanelProfile.FramePixels(request.CssHeight, request.Dpr);
            var bgra = new byte[w * h * 4];
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    var i = (y * w + x) * 4;
                    bgra[i] = bgra[i + 1] = bgra[i + 2] = Painter(x, y, 0);
                    bgra[i + 3] = 255;
                }
            }
            return Task.FromResult(new WidgetCaptureResult { Status = status, Width = w, Height = h, Bgra = bgra, FramesSeen = 1 });
        }
    }
}
