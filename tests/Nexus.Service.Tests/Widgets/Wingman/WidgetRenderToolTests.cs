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
    private readonly AppRegistry _registry;
    private readonly WingmanWidgetStore _store;
    private readonly WingmanWidgetApprovals _approvals;
    private readonly FakeCapturer _capturer = new();
    private readonly CreateWidgetTool _create;
    private readonly UpdateWidgetTool _update;
    private readonly WingmanRenderLimits _limits = WingmanWidgetLimits.Current.Render with { MaxRendersPerJob = 4, Dpr = 2 };
    private readonly RenderWidgetTool _tool;

    public WidgetRenderToolTests()
    {
        _gate.Open();
        var wingmanRoot = _dir.Dir("apps-wingman");
        var config = new TestableConfigStore(Path.Combine(_dir.Root, "settings.json"));
        _registry = new AppRegistry(() => new List<AppInstallPaths.Root> { new(wingmanRoot, AppInstallPaths.Source.Wingman) });
        _approvals = new WingmanWidgetApprovals(config);
        _store = new WingmanWidgetStore(_registry, _approvals, new WingmanWidgetErrors(), new MultiplexHub(), null, () => wingmanRoot);
        _create = new CreateWidgetTool(_gate, _store, new WingmanWidgetPlacer(config, new MultiplexHub()));
        _update = new UpdateWidgetTool(_gate, _store);
        _tool = NewTool(_limits);
    }

    public void Dispose() => _dir.Dispose();

    private RenderWidgetTool NewTool(WingmanRenderLimits limits, IWidgetFrameCapturer? capturer = null) =>
        new(_gate, _store, new WidgetRenderService(capturer ?? _capturer, new WidgetCaptureSignals(limits.LiveActions, limits.StandIns), limits));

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

    private Task<McpToolExecutionResult> Render(object args, RenderWidgetTool? tool = null) =>
        (tool ?? _tool).ExecuteAsync(JsonSerializer.SerializeToElement(args), CancellationToken.None);

    private async Task CreateFetchWidget()
    {
        var args = new Dictionary<string, object?>
        {
            ["name"] = "CPU Chart",
            ["sizes"] = new[] { "2x2" },
            ["capabilities"] = new Dictionary<string, object> { ["net.fetch"] = new[] { "api.open-meteo.com" } },
            ["code"] = WingmanWidgetValidatorTests.GoodCode.Replace("useSensor('cpu.load')", "useFetch('https://api.open-meteo.com/v1/forecast')").Replace("useSensor }", "useFetch }"),
        };
        var result = await _create.ExecuteAsync(JsonSerializer.SerializeToElement(args), CancellationToken.None);
        Assert.False(result.IsError, result.Text);
    }

    [Fact]
    public async Task A_render_names_the_hosts_still_waiting_and_says_their_requests_were_held_until_the_user_approves_them()
    {
        await CreateFetchWidget();
        Assert.True(_store.TryGet(Id, out var entry));

        var before = JsonDocument.Parse((await Render(new { id = Id })).Text).RootElement;

        Assert.Equal("api.open-meteo.com", before.GetProperty("pendingHosts")[0].GetString());
        var note = before.GetProperty("approval").GetString()!;
        Assert.Contains("refuses every request", note);
        Assert.Contains("not an endless spinner", note);
        Assert.Contains("Widgets page", note);
        Assert.Contains("call render_widget again", note);
        // The widget cannot reach the host before approval, and can as soon as the user approves it, without a restart.
        Assert.Empty(_approvals.EffectiveHosts(entry));

        _approvals.Approve(entry, new[] { "api.open-meteo.com" }, all: false);

        var after = JsonDocument.Parse((await Render(new { id = Id })).Text).RootElement;
        Assert.False(after.TryGetProperty("pendingHosts", out _));
        Assert.False(after.TryGetProperty("approval", out _));
        Assert.Equal(new[] { "api.open-meteo.com" }, _approvals.EffectiveHosts(entry));
    }

    [Fact]
    public async Task A_render_returns_the_errors_the_widget_reported_on_the_users_tile_including_contract_issues()
    {
        await CreateWidget("2x2");
        _store.Errors.Add(Id, new Nexus.Service.Models.Widgets.WingmanWidgetErrorReport { Kind = "contract-issue", Message = "Stack basis expects a string, got 12 [bad-type]. Fix: write it as a string: \"12\"" });

        var root = JsonDocument.Parse((await Render(new { id = Id })).Text).RootElement;

        var recorded = root.GetProperty("recordedErrors");
        Assert.Equal("contract-issue", recorded[0].GetProperty("kind").GetString());
        Assert.Contains("Stack basis expects a string", recorded[0].GetProperty("message").GetString());
        Assert.Contains("update_widget", root.GetProperty("recordedErrorsNote").GetString());
    }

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
        Assert.Equal(2, doc.RootElement.GetProperty("renderBudget").GetProperty("used").GetInt32());
    }

    [Fact]
    public async Task A_widget_that_still_declares_a_withdrawn_size_renders_only_the_allowed_ones_and_refuses_the_withdrawn_one()
    {
        await CreateWidget("2x2", "4x2");
        Assert.True(_store.TryGet(Id, out var entry));
        var path = Path.Combine(entry.RootPath, "manifest.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        node["sizes"] = new System.Text.Json.Nodes.JsonArray("1x1", "2x2", "4x2");
        File.WriteAllText(path, node.ToJsonString());
        _registry.Refresh();
        Assert.True(_store.TryGet(Id, out entry));
        Assert.Contains("1x1", entry.Manifest.Sizes);

        var all = await Render(new { id = Id });
        Assert.False(all.IsError, all.Text);
        Assert.Equal(2, all.Images!.Count);

        var asked = await Render(new { id = Id, sizes = new[] { "1x1" } });
        Assert.True(asked.IsError);
        Assert.Contains("2x2, 4x2", asked.Text);
    }

    [Fact]
    public async Task The_page_is_addressed_by_widget_size_and_the_captures_own_id()
    {
        await CreateWidget("2x2");

        await Render(new { id = Id });

        var request = _capturer.Requests.Single();
        var parts = request.PanelDeviceId.Split('~');
        Assert.Equal(new[] { "widget-render", Id, "2x2" }, parts[..3]);
        Assert.Equal(request.Signal.CaptureId, parts[3]);
    }

    [Theory]
    [InlineData("1x1", 90, 90)]
    [InlineData("2x2", 189, 189)]
    [InlineData("4x2", 385, 189)]
    [InlineData("4x4", 385, 385)]
    public void The_viewport_holds_the_largest_tile_the_grid_draws_plus_a_margin_all_round(string size, int tileWidth, int tileHeight)
    {
        var margin = 2 * _limits.ViewportMarginPx;

        var viewport = WidgetRenderService.ViewportCssSize(size, _limits);

        Assert.Equal((tileWidth + margin, tileHeight + margin), viewport);
    }

    [Fact]
    public void Without_a_reported_tile_the_crop_still_leaves_out_the_marker_corner()
    {
        var reserve = (int)Math.Ceiling(WidgetRenderService.MarkerReservePx * 2.0);

        var region = WidgetRenderService.TileRegion(null, 2, 400, 300);

        Assert.Equal((0, 0, 400 - reserve, 300 - reserve), region);
    }

    [Fact]
    public void A_tile_that_reaches_the_frame_edge_is_trimmed_clear_of_the_marker_corner()
    {
        var reserve = (int)Math.Ceiling(WidgetRenderService.MarkerReservePx * 2.0);

        var (x, y, w, h) = WidgetRenderService.TileRegion(new WidgetTileRect(0, 0, 200, 150), 2, 400, 300);

        Assert.Equal((0, 0), (x, y));
        Assert.Equal(400 - reserve, x + w);
        Assert.Equal(300 - reserve, y + h);
    }

    [Fact]
    public void A_tile_clear_of_the_marker_corner_is_cropped_exactly()
    {
        Assert.Equal((20, 20, 100, 80), WidgetRenderService.TileRegion(new WidgetTileRect(10, 10, 50, 40), 2, 400, 300));
    }

    [Fact]
    public async Task The_image_is_the_tile_rectangle_the_page_reported_cropped_out_of_the_frame()
    {
        await CreateWidget("2x2");
        _capturer.Tile = new WidgetTileRect(16, 16, 188.1, 188.1);

        var result = await Render(new { id = Id });

        using var doc = JsonDocument.Parse(result.Text);
        var render = doc.RootElement.GetProperty("renders")[0];
        Assert.Equal(376, render.GetProperty("width").GetInt32());
        Assert.Equal(376, render.GetProperty("height").GetInt32());
        Assert.Equal(376, PngWidth(result.Images![0].Data));
    }

    [Fact]
    public async Task Without_a_reported_tile_the_whole_frame_less_the_marker_corner_is_returned()
    {
        await CreateWidget("2x2");

        var result = await Render(new { id = Id });

        var viewport = WidgetRenderService.ViewportCssSize("2x2", _limits)!.Value;
        Assert.Equal(StreamedPanelProfile.FramePixels(viewport.Width, 2) - (int)Math.Ceiling(WidgetRenderService.MarkerReservePx * 2.0), PngWidth(result.Images![0].Data));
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
    public void Only_the_open_jobs_token_is_accepted_over_http()
    {
        _gate.Close();
        var token = _gate.Open();

        Assert.True(_tool.AcceptsToken(token));
        Assert.False(_tool.AcceptsToken("not-the-token"));
        Assert.False(_tool.AcceptsToken(null));
    }

    [Fact]
    public async Task No_renderer_is_an_error_that_says_the_check_could_not_be_done_and_costs_no_render()
    {
        await CreateWidget("2x2");
        _capturer.Status = WidgetCaptureStatus.NoRenderer;

        var result = await Render(new { id = Id });

        Assert.True(result.IsError);
        Assert.Null(result.Images);
        Assert.Contains("No renderer available", result.Text);
        Assert.Contains("do not claim", result.Text);
        Assert.Equal(0, _gate.RendersUsed);
    }

    [Fact]
    public async Task A_refusal_carries_the_platforms_own_reason()
    {
        await CreateWidget("2x2");
        _capturer.Status = WidgetCaptureStatus.HostRefused;
        _capturer.Reason = "No user is signed in at the console.";

        var result = await Render(new { id = Id });

        Assert.Contains("No user is signed in at the console.", result.Text);
        Assert.Equal(0, _gate.RendersUsed);
    }

    [Fact]
    public async Task After_the_renderer_is_found_unavailable_the_other_sizes_are_skipped_and_refunded()
    {
        await CreateWidget("2x2", "4x2", "4x4");
        _capturer.Status = WidgetCaptureStatus.NoRenderer;

        var result = await Render(new { id = Id });

        Assert.Single(_capturer.Requests);
        Assert.Equal(0, _gate.RendersUsed);
        using var doc = JsonDocument.Parse(result.Text);
        Assert.Contains("Skipped", doc.RootElement.GetProperty("renders")[1].GetProperty("note").GetString());
    }

    [Fact]
    public async Task A_timeout_is_refunded_but_the_sizes_that_rendered_are_charged()
    {
        await CreateWidget("2x2", "4x2");
        _capturer.StatusFor = r => r.CssWidth > 250 ? WidgetCaptureStatus.TimedOut : WidgetCaptureStatus.Captured;

        var result = await Render(new { id = Id });

        Assert.False(result.IsError);
        Assert.Single(result.Images!);
        Assert.Equal(1, _gate.RendersUsed);
        using var doc = JsonDocument.Parse(result.Text);
        Assert.True(doc.RootElement.GetProperty("renders")[0].GetProperty("rendered").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("renders")[1].GetProperty("rendered").GetBoolean());
    }

    [Fact]
    public async Task A_widget_that_never_mounts_is_the_authors_problem_and_is_charged()
    {
        await CreateWidget("2x2");
        _capturer.Status = WidgetCaptureStatus.NeverMounted;

        var result = await Render(new { id = Id });

        Assert.True(result.IsError);
        Assert.Contains("never mounted", result.Text);
        Assert.Equal(1, _gate.RendersUsed);
    }

    [Fact]
    public async Task A_call_that_runs_past_its_time_limit_skips_the_sizes_and_refunds_them()
    {
        await CreateWidget("2x2", "4x2");
        var tool = NewTool(_limits with { MaxCallSeconds = 0 });

        var result = await Render(new { id = Id }, tool);

        Assert.True(result.IsError);
        Assert.Contains("limit", result.Text);
        Assert.Equal(0, _gate.RendersUsed);
    }

    [Fact]
    public async Task A_widget_that_failed_to_mount_still_returns_its_image_with_the_error()
    {
        await CreateWidget("2x2");
        _capturer.Ready = WidgetReadyKind.MountError;
        _capturer.ReadyDetail = "x is not defined";

        var result = await Render(new { id = Id });

        Assert.False(result.IsError);
        Assert.Single(result.Images!);
        Assert.Contains("failed to mount: x is not defined", result.Text);
    }

    [Fact]
    public async Task A_tile_with_nothing_drawn_is_flagged_empty_even_with_faint_noise()
    {
        await CreateWidget("2x2");
        _capturer.Painter = (x, y) => (byte)(0x30 + ((x * 7 + y * 13) % 3));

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
    public async Task Errors_of_this_capture_come_back_and_the_users_error_history_is_untouched()
    {
        await CreateWidget("2x2");
        _store.Errors.Add(Id, new Nexus.Service.Models.Widgets.WingmanWidgetErrorReport { Kind = "worker-error", Message = "an older error", Line = 1, Column = 1 });
        _capturer.OnCapture = r => r.Signal.AddError("worker-error", "x is not defined", 7);

        var result = await Render(new { id = Id });

        using var doc = JsonDocument.Parse(result.Text);
        var errors = doc.RootElement.GetProperty("errors");
        Assert.Equal(1, errors.GetArrayLength());
        Assert.Equal("x is not defined", errors[0].GetProperty("message").GetString());
        Assert.Equal(7, errors[0].GetProperty("line").GetInt32());
        Assert.Equal("an older error", _store.Errors.Get(Id).Single().Message);
    }

    [Fact]
    public async Task Contract_and_static_check_findings_come_back_apart_from_runtime_errors_with_a_count_of_what_was_dropped()
    {
        await CreateWidget("2x2");
        _capturer.OnCapture = r =>
        {
            r.Signal.AddError("worker-error", "x is not defined", 7);
            for (var i = 0; i < 15; i++)
            {
                r.Signal.AddError("contract-issue", $"Stack basis expects a string, got {i} (line 9) [bad-type]", null);
            }
            r.Signal.AddError("contract-issue", "static check unavailable: the TypeScript compiler could not load", null);
        };

        var root = JsonDocument.Parse((await Render(new { id = Id })).Text).RootElement;

        Assert.Equal(1, root.GetProperty("errors").GetArrayLength());
        // Twelve findings, plus the note that a check did not run, which the bound never counts or drops.
        Assert.Equal(13, root.GetProperty("contractIssues").GetArrayLength());
        Assert.Contains(root.GetProperty("contractIssues").EnumerateArray(), e => e.GetProperty("message").GetString()!.StartsWith("static check unavailable"));
        Assert.Equal(3, root.GetProperty("contractIssuesDropped").GetInt32());
        Assert.Contains("Fix them all before the widget is done", root.GetProperty("contractIssuesNote").GetString());
        Assert.Contains("static check unavailable", root.GetProperty("contractIssuesNote").GetString());
    }

    [Fact]
    public async Task The_dropped_count_of_a_source_rendered_at_two_sizes_is_counted_once()
    {
        await CreateWidget("2x2", "4x2");
        _capturer.OnCapture = r =>
        {
            for (var i = 0; i < 15; i++)
            {
                r.Signal.AddError("contract-issue", $"Stack basis expects a string, got {i} (line 9) [bad-type]", null);
            }
        };

        var root = JsonDocument.Parse((await Render(new { id = Id })).Text).RootElement;

        Assert.Equal(12, root.GetProperty("contractIssues").GetArrayLength());
        Assert.Equal(3, root.GetProperty("contractIssuesDropped").GetInt32());
    }

    [Fact]
    public async Task Host_actions_the_widget_tried_are_reported_as_not_run()
    {
        await CreateWidget("2x2");
        _capturer.OnCapture = r =>
        {
            r.Signal.NoteAttempted("lighting.setColor");
        };

        var result = await Render(new { id = Id });

        using var doc = JsonDocument.Parse(result.Text);
        Assert.Equal(new[] { "lighting.setColor" }, doc.RootElement.GetProperty("attemptedActions").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("did not run", doc.RootElement.GetProperty("attemptedActionsNote").GetString());
    }

    [Fact]
    public async Task Personal_data_reads_that_answered_with_sample_data_are_reported()
    {
        await CreateWidget("2x2");
        _capturer.OnCapture = r => r.Signal.NoteStandIn("system.specs");

        var result = await Render(new { id = Id });

        using var doc = JsonDocument.Parse(result.Text);
        Assert.Equal(new[] { "system.specs" }, doc.RootElement.GetProperty("sampleDataActions").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("sample data", doc.RootElement.GetProperty("sampleDataNote").GetString());
    }

    [Fact]
    public async Task A_render_that_throws_refunds_every_reserved_size()
    {
        await CreateWidget("2x2", "4x2");
        _capturer.OnCapture = _ => throw new InvalidOperationException("capture broke");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Render(new { id = Id }));

        Assert.Equal(0, _gate.RendersUsed);
    }

    [Fact]
    public async Task A_cancelled_call_charges_only_the_sizes_that_rendered()
    {
        await CreateWidget("2x2", "4x2");
        using var cts = new CancellationTokenSource();
        _capturer.OnCapture = r =>
        {
            if (r.CssWidth > 250) cts.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { id = Id }), cts.Token));

        Assert.Equal(1, _gate.RendersUsed);
    }

    [Fact]
    public async Task No_attempted_actions_means_no_attempted_actions_field()
    {
        await CreateWidget("2x2");

        var result = await Render(new { id = Id });

        using var doc = JsonDocument.Parse(result.Text);
        Assert.False(doc.RootElement.TryGetProperty("attemptedActions", out _));
    }

    [Fact]
    public async Task Only_a_clean_render_can_replace_the_working_fallback()
    {
        await CreateWidget("2x2", "4x2");
        Assert.True(_store.Update(Id, new WingmanWidgetSpec { Name = "Working" }).Ok);
        await Render(new { id = Id });
        var broken = _store.Update(Id, new WingmanWidgetSpec { Name = "Broken" });
        await Render(new { id = Id, sizes = new[] { "2x2" } });
        Assert.True(_store.RecordRender(Id, broken.Revision, working: true, capture: false));
        _capturer.Ready = WidgetReadyKind.MountError;
        await Render(new { id = Id, sizes = new[] { "4x2" } });
        Assert.False(_store.RecordRender(Id, broken.Revision, working: true, capture: false));
        Assert.True(_store.Update(Id, new WingmanWidgetSpec { Name = "Another repair" }).Ok);
        Assert.True(_store.Undo(Id, _store.Entries().Single().ContentHash!).Ok);
        Assert.Equal("Working", _store.Entries().Single().Manifest.Name);
    }

    [Fact]
    public async Task The_version_reported_is_the_one_after_the_render()
    {
        await CreateWidget("2x2");
        _capturer.OnCapture = _ =>
        {
            var update = _update.ExecuteAsync(JsonSerializer.SerializeToElement(new { id = Id, expected_revision = _store.Entries().Single().ContentHash, code = WingmanWidgetValidatorTests.GoodCode + "// edit\n" }), CancellationToken.None).GetAwaiter().GetResult();
            Assert.False(update.IsError, update.Text);
        };

        var result = await Render(new { id = Id });

        using var doc = JsonDocument.Parse(result.Text);
        Assert.Equal("1.0.1", doc.RootElement.GetProperty("version").GetString());
    }

    [Fact]
    public async Task An_image_over_the_byte_limit_is_not_returned()
    {
        await CreateWidget("2x2");
        var tool = NewTool(_limits with { MaxImageBytes = 100 });

        var result = await Render(new { id = Id }, tool);

        Assert.True(result.IsError);
        Assert.Contains("exceeded", result.Text);
    }

    [Fact]
    public async Task Without_a_capturer_the_result_is_no_renderer()
    {
        await CreateWidget("2x2");
        var tool = new RenderWidgetTool(_gate, _store, new WidgetRenderService(null, new WidgetCaptureSignals(_limits.LiveActions, _limits.StandIns), _limits));

        var result = await Render(new { id = Id }, tool);

        Assert.True(result.IsError);
        Assert.Contains("No renderer available", result.Text);
    }

    [Fact]
    public void The_tool_is_on_the_wingman_scope_with_a_short_description()
    {
        Assert.True(WingmanToolScope.Contains("render_widget"));
        Assert.StartsWith("Renders a widget", WingmanToolScope.DescriptionFor(_tool));
    }

    private static int PngWidth(byte[] png) => System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16));

    private sealed class FakeCapturer : IWidgetFrameCapturer
    {
        public List<WidgetCaptureRequest> Requests { get; } = new();
        public WidgetCaptureStatus Status { get; set; } = WidgetCaptureStatus.Captured;
        public string? Reason { get; set; }
        public Func<WidgetCaptureRequest, WidgetCaptureStatus>? StatusFor { get; set; }
        public Action<WidgetCaptureRequest>? OnCapture { get; set; }
        public WidgetReadyKind Ready { get; set; } = WidgetReadyKind.Ready;
        public string? ReadyDetail { get; set; }
        public WidgetTileRect? Tile { get; set; }
        public Func<int, int, byte> Painter { get; set; } = (x, y) => (byte)((x ^ y) & 0xFF);

        public Task<WidgetCaptureResult> CaptureAsync(WidgetCaptureRequest request, WidgetCaptureTiming timing, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Requests.Add(request);
            OnCapture?.Invoke(request);
            ct.ThrowIfCancellationRequested();
            var status = StatusFor?.Invoke(request) ?? Status;
            if (status != WidgetCaptureStatus.Captured)
            {
                return Task.FromResult(new WidgetCaptureResult { Status = status, Reason = Reason });
            }
            request.Signal.MarkReady(Ready, ReadyDetail, Tile);
            var w = StreamedPanelProfile.FramePixels(request.CssWidth, request.Dpr);
            var h = StreamedPanelProfile.FramePixels(request.CssHeight, request.Dpr);
            var bgra = new byte[w * h * 4];
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    var i = (y * w + x) * 4;
                    bgra[i] = bgra[i + 1] = bgra[i + 2] = Painter(x, y);
                    bgra[i + 3] = 255;
                }
            }
            return Task.FromResult(new WidgetCaptureResult { Status = status, Width = w, Height = h, Bgra = bgra, FramesSeen = 1 });
        }
    }
}
