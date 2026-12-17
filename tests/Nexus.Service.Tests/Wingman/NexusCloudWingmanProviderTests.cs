using System.Net.Http;
using System.Text.Json;
using Nexus.Service.Cloud;
using Nexus.Service.Mcp;
using Nexus.Service.Models.Cloud;
using Nexus.Service.Persistence;
using Nexus.Service.Tests.Cloud;
using Nexus.Service.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Wingman;

/// <summary>The Wingman Pro loop against a loopback event-stream server, through the real HTTP client.</summary>
public sealed class NexusCloudWingmanProviderTests : IDisposable
{
    private const string EntitledMe =
        "{\"enabled\":true,\"features\":[\"wingman_cloud\"],\"wingmanCloud\":{\"usedPercent\":10,\"resetsAt\":\"2027-01-10T00:00:00Z\",\"exhausted\":false}}";

    private readonly StubAiServer _server = new();
    private readonly FakeCloudApiClient _api = new();
    private readonly InMemoryConfigStore _store = new();
    private readonly ManualTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private readonly CloudAccountService _accounts;
    private readonly CloudBillingService _billing;
    private readonly RecordingTool _lights = new() { Name = "set_static_color" };
    private readonly RecordingTool _sensors = new() { Name = "get_sensors", ReadOnly = true };

    public NexusCloudWingmanProviderTests()
    {
        _accounts = new CloudAccountService(_api, _store, _clock);
        _billing = new CloudBillingService(_api, _accounts, _clock);
        _store.Update(s =>
        {
            s.AiIntegration.Enabled = true;
            s.Auth ??= new AuthSettings();
            s.Auth.CloudAccounts.Add(new CloudAccountRecord { AccountId = "acct-1", RefreshToken = "refresh-1" });
            s.Auth.ActiveCloudAccountId = "acct-1";
        });
        _api.OnRefresh = _ => CloudApiResult<CloudAuthSession>.Ok(new CloudAuthSession
        {
            AccessToken = "access-" + _api.RefreshCalls,
            RefreshToken = "refresh-next",
            Account = new CloudAccountDto { Id = "acct-1", Email = "x@example.com", Username = "x", EmailVerified = true },
        });
        _api.OnSendRaw = (_, _, _, _) => CloudApiResult<CloudRawResponse>.Ok(new CloudRawResponse { Body = EntitledMe }, 200);
    }

    public void Dispose() => _server.Dispose();

    private readonly List<TimeSpan> _waits = new();

    private NexusCloudWingmanProvider Provider(TimeSpan? idle = null, string? baseUrl = null, TimeSpan? headers = null, int? maxBodyBytes = null) => new(
        new CloudAiClient(new PlainHttpClientFactory(), baseUrl ?? _server.BaseUrl, headers), _accounts, _billing, _clock, idle ?? TimeSpan.FromSeconds(30),
        maxBodyBytes ?? 7_500_000,
        (wait, _) =>
        {
            _waits.Add(wait);
            return Task.CompletedTask;
        });

    private WingmanJob Job(string question = "How hot is my CPU?", WingmanSessionKind sessionKind = WingmanSessionKind.Chat, IReadOnlyList<WingmanTurn>? history = null)
    {
        var registry = new McpToolRegistry(new IMcpTool[] { _lights, _sensors }, _store, new NullAudit());
        return new WingmanJob(
            question, "You are Wingman.", history ?? Array.Empty<WingmanTurn>(), NexusCloudWingmanProvider.ModelId, "medium", registry,
            Snapshot: "CPU 41 C", AdvertisedTools: new IMcpTool[] { _lights, _sensors }, SessionKind: sessionKind);
    }

    // ── event builders ──────────────────────────────────────────────────

    private static string Start(int input = 100, int cacheRead = 0, int cacheWrite = 0, int cacheWrite1h = 0) => StubAiServer.Event(
        "message_start",
        "{\"type\":\"message_start\",\"message\":{\"id\":\"msg_1\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"claude-opus-5-5\",\"content\":[]," +
        $"\"usage\":{{\"input_tokens\":{input},\"cache_read_input_tokens\":{cacheRead},\"cache_creation_input_tokens\":{cacheWrite}," +
        $"\"cache_creation\":{{\"ephemeral_5m_input_tokens\":{cacheWrite - cacheWrite1h},\"ephemeral_1h_input_tokens\":{cacheWrite1h}}},\"output_tokens\":1}}}}}}");

    private static string Text(int index, params string[] pieces)
    {
        var s = StubAiServer.Event("content_block_start", $"{{\"type\":\"content_block_start\",\"index\":{index},\"content_block\":{{\"type\":\"text\",\"text\":\"\"}}}}");
        foreach (var piece in pieces)
        {
            s += StubAiServer.Event("content_block_delta", $"{{\"type\":\"content_block_delta\",\"index\":{index},\"delta\":{{\"type\":\"text_delta\",\"text\":{JsonSerializer.Serialize(piece)}}}}}");
        }
        return s + Stop(index);
    }

    private static string Thinking(int index, string signature) =>
        StubAiServer.Event("content_block_start", $"{{\"type\":\"content_block_start\",\"index\":{index},\"content_block\":{{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"\"}}}}")
        + StubAiServer.Event("content_block_delta", $"{{\"type\":\"content_block_delta\",\"index\":{index},\"delta\":{{\"type\":\"signature_delta\",\"signature\":\"{signature}\"}}}}")
        + Stop(index);

    private static string ToolUse(int index, string id, string name, params string[] jsonPieces)
    {
        var s = StubAiServer.Event("content_block_start", $"{{\"type\":\"content_block_start\",\"index\":{index},\"content_block\":{{\"type\":\"tool_use\",\"id\":\"{id}\",\"name\":\"{name}\",\"input\":{{}}}}}}");
        foreach (var piece in jsonPieces)
        {
            s += StubAiServer.Event("content_block_delta", $"{{\"type\":\"content_block_delta\",\"index\":{index},\"delta\":{{\"type\":\"input_json_delta\",\"partial_json\":{JsonSerializer.Serialize(piece)}}}}}");
        }
        return s + Stop(index);
    }

    private static string Stop(int index) => StubAiServer.Event("content_block_stop", $"{{\"type\":\"content_block_stop\",\"index\":{index}}}");

    private static string End(string stopReason, int output = 20) =>
        StubAiServer.Event("message_delta", $"{{\"type\":\"message_delta\",\"delta\":{{\"stop_reason\":\"{stopReason}\",\"stop_sequence\":null}},\"usage\":{{\"output_tokens\":{output}}}}}")
        + StubAiServer.Event("message_stop", "{\"type\":\"message_stop\"}");

    private static string Ping => StubAiServer.Event("ping", "{\"type\":\"ping\"}");

    private static string Allowance(int usedPercent, bool exhausted = false) => StubAiServer.Event(
        AnthropicTurnReader.UsageEvent, $"{{\"usedPercent\":{usedPercent},\"resetsAt\":\"2027-01-10T00:00:00Z\",\"exhausted\":{(exhausted ? "true" : "false")}}}");

    private JsonElement Body(int request)
    {
        using var doc = JsonDocument.Parse(_server.Requests[request].Body);
        return doc.RootElement.Clone();
    }

    // ── text ────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_text_answer_takes_one_request_and_fills_usage_and_model()
    {
        _server.EnqueueStream(Start(input: 120, cacheRead: 900, cacheWrite: 300, cacheWrite1h: 100), Ping, Text(0, "Your CPU is ", "at 41 C."), End("end_turn", output: 33), Allowance(42));

        var result = await Provider().RunAsync(Job(), CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Null(result.UnavailableReason);
        Assert.Equal("Your CPU is at 41 C.", result.Answer);
        Assert.Equal("claude-opus-5-5", result.Model);
        Assert.Equal(120, result.Usage!.InputTokens);
        Assert.Equal(33, result.Usage.OutputTokens);
        Assert.Equal(900, result.Usage.CacheReadTokens);
        Assert.Equal(300, result.Usage.CacheWriteTokens);
        Assert.Equal(100, result.Usage.CacheWrite1hTokens);
        Assert.Single(result.Usage.Requests!);
        Assert.Single(_server.Requests);
    }

    [Fact]
    public async Task The_request_is_the_contract_body_sent_as_the_account()
    {
        _server.EnqueueStream(Start(), Text(0, "ok"), End("end_turn"));
        var history = new[] { new WingmanTurn("Earlier question", "Earlier answer") };

        await Provider().RunAsync(Job(history: history), CancellationToken.None);

        var request = _server.Requests[0];
        Assert.StartsWith("POST /ai/v1/messages ", request.Line);
        Assert.Contains("Authorization: Bearer access-1", request.Headers);
        var body = Body(0);
        Assert.Equal("wingman.chat", body.GetProperty("feature").GetString());
        // The cloud sets these per feature and refuses a client that chooses them.
        foreach (var serverOwned in new[] { "model", "max_tokens", "stream", "thinking", "output_config" })
        {
            Assert.False(body.TryGetProperty(serverOwned, out _), serverOwned);
        }
        var system = Assert.Single(body.GetProperty("system").EnumerateArray());
        Assert.Equal("You are Wingman.", system.GetProperty("text").GetString());
        Assert.Equal("ephemeral", system.GetProperty("cache_control").GetProperty("type").GetString());
        var tools = body.GetProperty("tools").EnumerateArray().ToList();
        Assert.Equal(new[] { "set_static_color", "get_sensors" }, tools.Select(t => t.GetProperty("name").GetString()));
        Assert.Equal("object", tools[0].GetProperty("input_schema").GetProperty("type").GetString());
        Assert.True(tools[0].GetProperty("eager_input_streaming").GetBoolean());
        var messages = body.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(new[] { "user", "assistant", "user" }, messages.Select(m => m.GetProperty("role").GetString()));
        Assert.Equal("Earlier question", messages[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.False(messages[0].GetProperty("content")[0].TryGetProperty("cache_control", out _));
        var last = messages[2].GetProperty("content")[0];
        Assert.Equal("PC snapshot:\nCPU 41 C\n\nRequest: How hot is my CPU?", last.GetProperty("text").GetString());
        Assert.Equal("ephemeral", last.GetProperty("cache_control").GetProperty("type").GetString());
    }

    [Fact]
    public async Task A_widget_session_asks_under_the_widget_feature()
    {
        _server.EnqueueStream(Start(), Text(0, "ok"), End("end_turn"));

        await Provider().RunAsync(Job(sessionKind: WingmanSessionKind.Widget), CancellationToken.None);

        Assert.Equal("wingman.widget", Body(0).GetProperty("feature").GetString());
    }

    [Fact]
    public async Task An_effect_session_asks_under_the_effect_feature()
    {
        _server.EnqueueStream(Start(), Text(0, "ok"), End("end_turn"));

        await Provider().RunAsync(Job(sessionKind: WingmanSessionKind.Effect), CancellationToken.None);

        Assert.Equal("wingman.effect", Body(0).GetProperty("feature").GetString());
    }

    // ── tools ───────────────────────────────────────────────────────────

    [Fact]
    public async Task A_tool_call_runs_locally_and_its_result_goes_back_with_the_turn_unchanged()
    {
        _server.EnqueueStream(
            Start(input: 100), Thinking(0, "sig-abc"), Text(1, "Setting it."),
            ToolUse(2, "toolu_1", "set_static_color", "{\"col", "or\":\"#ff", "0000\"}"), End("tool_use", output: 40));
        _server.EnqueueStream(Start(input: 10, cacheRead: 150), Text(0, "Done, everything is red."), End("end_turn", output: 12), Allowance(55));

        var result = await Provider().RunAsync(Job("Make it red"), CancellationToken.None);

        Assert.Equal("Done, everything is red.", result.Answer);
        Assert.Equal("{\"color\":\"#ff0000\"}", Assert.Single(_lights.SeenArgs));
        var action = Assert.Single(result.Actions);
        Assert.Equal("set_static_color", action.Tool);
        Assert.True(action.Ok);
        Assert.Equal("done", action.Summary);
        Assert.Equal("#ff0000", action.Args.GetProperty("color").GetString());
        Assert.Equal(110, result.Usage!.InputTokens);
        Assert.Equal(52, result.Usage.OutputTokens);
        Assert.Equal(150, result.Usage.CacheReadTokens);
        Assert.Equal(2, result.Usage.Requests!.Count);

        var messages = Body(1).GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(new[] { "user", "assistant", "user" }, messages.Select(m => m.GetProperty("role").GetString()));
        Assert.False(messages[0].GetProperty("content")[0].TryGetProperty("cache_control", out _));
        var echoed = messages[1].GetProperty("content").EnumerateArray().ToList();
        Assert.Equal(new[] { "thinking", "text", "tool_use" }, echoed.Select(b => b.GetProperty("type").GetString()));
        Assert.Equal("sig-abc", echoed[0].GetProperty("signature").GetString());
        Assert.Equal("", echoed[0].GetProperty("thinking").GetString());
        Assert.Equal("Setting it.", echoed[1].GetProperty("text").GetString());
        Assert.Equal("toolu_1", echoed[2].GetProperty("id").GetString());
        Assert.Equal("#ff0000", echoed[2].GetProperty("input").GetProperty("color").GetString());
        var toolResult = Assert.Single(messages[2].GetProperty("content").EnumerateArray());
        Assert.Equal("tool_result", toolResult.GetProperty("type").GetString());
        Assert.Equal("toolu_1", toolResult.GetProperty("tool_use_id").GetString());
        Assert.Equal("done", toolResult.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.False(toolResult.TryGetProperty("is_error", out _));
        Assert.Equal("ephemeral", toolResult.GetProperty("cache_control").GetProperty("type").GetString());
        // Tools and system are the bytes of the first request: the cached prefix and any thinking signature depend on it.
        Assert.Equal(Body(0).GetProperty("tools").GetRawText(), Body(1).GetProperty("tools").GetRawText());
        Assert.Equal(Body(0).GetProperty("system").GetRawText(), Body(1).GetProperty("system").GetRawText());
    }

    [Fact]
    public async Task Several_tool_calls_in_one_turn_run_in_order_and_answer_in_one_message()
    {
        _server.EnqueueStream(
            Start(), ToolUse(0, "toolu_a", "get_sensors", "{\"device\":\"cpu\"}"), ToolUse(1, "toolu_b", "set_static_color"), End("tool_use"));
        _server.EnqueueStream(Start(), Text(0, "Both done."), End("end_turn"));

        var result = await Provider().RunAsync(Job(), CancellationToken.None);

        Assert.Equal(new[] { "get_sensors", "set_static_color" }, result.Actions.Select(a => a.Tool));
        Assert.Equal("{}", Assert.Single(_lights.SeenArgs));
        var results = Body(1).GetProperty("messages")[2].GetProperty("content").EnumerateArray().ToList();
        Assert.Equal(new[] { "toolu_a", "toolu_b" }, results.Select(r => r.GetProperty("tool_use_id").GetString()));
        Assert.False(results[0].TryGetProperty("cache_control", out _));
        Assert.True(results[1].TryGetProperty("cache_control", out _));
    }

    [Fact]
    public async Task A_failed_unknown_or_malformed_call_goes_back_as_an_error_and_the_job_continues()
    {
        _lights.Next = McpToolExecutionResult.Error("No RGB devices are synced.");
        _server.EnqueueStream(
            Start(),
            ToolUse(0, "toolu_a", "set_static_color", "{\"color\":\"red\"}"),
            ToolUse(1, "toolu_b", "format_disk", "{}"),
            ToolUse(2, "toolu_c", "get_sensors", "{\"device\":"),
            End("tool_use"));
        _server.EnqueueStream(Start(), Text(0, "I could not change the lights."), End("end_turn"));

        var result = await Provider().RunAsync(Job(), CancellationToken.None);

        Assert.Equal("I could not change the lights.", result.Answer);
        Assert.All(result.Actions, a => Assert.False(a.Ok));
        Assert.Empty(_sensors.SeenArgs);
        var body = Body(1).GetProperty("messages");
        // An input that never became valid JSON goes back as an empty object, or the next request would not parse.
        Assert.Equal("{}", body[1].GetProperty("content")[2].GetProperty("input").GetRawText());
        var results = body[2].GetProperty("content").EnumerateArray().ToList();
        Assert.All(results, r => Assert.True(r.GetProperty("is_error").GetBoolean()));
        Assert.Equal("No RGB devices are synced.", results[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Contains("Unknown tool 'format_disk'", results[1].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Contains("not a JSON object", results[2].GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task A_tool_outside_the_advertised_set_is_not_run()
    {
        var registry = new McpToolRegistry(new IMcpTool[] { _lights, _sensors }, _store, new NullAudit());
        var job = new WingmanJob("q", "s", Array.Empty<WingmanTurn>(), "auto", "medium", registry, AdvertisedTools: new IMcpTool[] { _sensors });
        _server.EnqueueStream(Start(), ToolUse(0, "toolu_a", "set_static_color", "{}"), End("tool_use"));
        _server.EnqueueStream(Start(), Text(0, "ok"), End("end_turn"));

        var result = await Provider().RunAsync(job, CancellationToken.None);

        Assert.Empty(_lights.SeenArgs);
        Assert.False(Assert.Single(result.Actions).Ok);
    }

    [Fact]
    public async Task Images_a_tool_returns_are_sent_as_image_blocks()
    {
        _sensors.Next = McpToolExecutionResult.Ok("rendered", new[] { new McpImage("image/png", new byte[] { 1, 2, 3 }) });
        _server.EnqueueStream(Start(), ToolUse(0, "toolu_a", "get_sensors", "{}"), End("tool_use"));
        _server.EnqueueStream(Start(), Text(0, "ok"), End("end_turn"));

        await Provider().RunAsync(Job(), CancellationToken.None);

        var content = Body(1).GetProperty("messages")[2].GetProperty("content")[0].GetProperty("content");
        Assert.Equal("text", content[0].GetProperty("type").GetString());
        var source = content[1].GetProperty("source");
        Assert.Equal("image", content[1].GetProperty("type").GetString());
        Assert.Equal("base64", source.GetProperty("type").GetString());
        Assert.Equal("image/png", source.GetProperty("media_type").GetString());
        Assert.Equal("AQID", source.GetProperty("data").GetString());
    }

    [Fact]
    public async Task A_paused_turn_is_sent_back_to_resume_without_a_new_user_message()
    {
        _server.EnqueueStream(
            Start(),
            StubAiServer.Event("content_block_start", "{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"server_tool_use\",\"id\":\"srvtoolu_1\",\"name\":\"kb_search\",\"input\":{}}}"),
            StubAiServer.Event("content_block_delta", "{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"q\\\":\\\"fan curve\\\"}\"}}"),
            Stop(0), End("pause_turn"));
        _server.EnqueueStream(Start(), Text(0, "Here is how."), End("end_turn"));

        var result = await Provider().RunAsync(Job(), CancellationToken.None);

        Assert.Equal("Here is how.", result.Answer);
        Assert.Empty(result.Actions);
        var messages = Body(1).GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal("assistant", messages[^1].GetProperty("role").GetString());
        var resumed = messages[^1].GetProperty("content")[0];
        Assert.Equal("fan curve", resumed.GetProperty("input").GetProperty("q").GetString());
        Assert.False(resumed.TryGetProperty("cache_control", out _));
    }

    [Fact]
    public async Task A_model_that_never_stops_calling_tools_ends_at_the_round_limit()
    {
        _server.Fallback = new StubAiServer.Reply(200, "text/event-stream", Start() + ToolUse(0, "toolu_a", "get_sensors", "{}") + End("tool_use"));

        var result = await Provider().RunAsync(Job(), CancellationToken.None);

        Assert.Equal(NexusCloudWingmanProvider.MaxRounds, _server.Requests.Count);
        Assert.Contains("tool-call limit", result.Answer);
    }

    // ── allowance ───────────────────────────────────────────────────────

    [Fact]
    public async Task The_trailing_usage_event_moves_the_allowance_the_status_reports()
    {
        var provider = Provider();
        Assert.Null(await provider.UnavailableReasonAsync("auto", CancellationToken.None));
        Assert.Equal(10, provider.Allowance!.UsedPercent);
        _server.EnqueueStream(Start(), Text(0, "ok"), End("end_turn"), Allowance(73));

        await provider.RunAsync(Job(), CancellationToken.None);

        Assert.Equal(73, provider.Allowance!.UsedPercent);
        Assert.Equal("2027-01-10T00:00:00Z", provider.Allowance.ResetsAt);
        Assert.False(provider.Allowance.Exhausted);
        Assert.True(provider.IsAvailable);
    }

    [Fact]
    public async Task An_allowance_used_up_by_the_answer_makes_the_next_ask_unavailable()
    {
        var provider = Provider();
        await provider.UnavailableReasonAsync("auto", CancellationToken.None);
        _server.EnqueueStream(Start(), Text(0, "ok"), End("end_turn"), Allowance(100, exhausted: true));

        var result = await provider.RunAsync(Job(), CancellationToken.None);

        Assert.Equal("ok", result.Answer);
        Assert.Equal(WingmanReasons.AllowanceExhausted, await provider.UnavailableReasonAsync("auto", CancellationToken.None));
        Assert.False(provider.IsAvailable);
    }

    // ── refused before the stream ───────────────────────────────────────

    [Theory]
    [InlineData(403, "{\"code\":\"not_entitled\",\"message\":\"No subscription.\"}", WingmanReasons.NotEntitled)]
    [InlineData(402, "{\"code\":\"allowance_exhausted\",\"message\":\"Used up.\",\"resetsAt\":\"2027-01-10T00:00:00Z\"}", WingmanReasons.AllowanceExhausted)]
    [InlineData(503, "{\"code\":\"ai_disabled\",\"message\":\"Off.\"}", WingmanReasons.AiDisabled)]
    [InlineData(403, "{\"statusCode\":403,\"message\":\"client credential required\"}", WingmanReasons.AiDisabled)]
    public async Task A_refusal_before_anything_ran_is_an_unavailable_reason_not_an_error(int status, string errorBody, string reason)
    {
        _server.EnqueueError(status, errorBody);

        var result = await Provider().RunAsync(Job(), CancellationToken.None);

        Assert.Equal(reason, result.UnavailableReason);
        Assert.Null(result.Error);
        Assert.Empty(result.Actions);
        Assert.Single(_server.Requests);
        // Only a used-up allowance carries a reset time, and only when the refusal states one.
        Assert.Equal(reason == WingmanReasons.AllowanceExhausted ? "2027-01-10T00:00:00Z" : null, result.ResetsAt);
    }

    // ── rate limits, timeouts and request size ──────────────────────────

    [Theory]
    [InlineData("{\"code\":\"rate_limited\",\"message\":\"Slow down.\",\"retryAfterSec\":2}", 2)]
    [InlineData("{\"code\":\"rate_limited\",\"message\":\"Too many at once.\",\"concurrencyRetryAfterSec\":1.5}", 1.5)]
    [InlineData("{\"code\":\"rate_limited\",\"message\":\"Both.\",\"retryAfterSec\":4,\"concurrencyRetryAfterSec\":1}", 4)]
    [InlineData("{\"code\":\"rate_limited\",\"message\":\"Edge.\",\"retryAfterSec\":5}", 5)]
    public async Task A_rate_limit_with_a_short_wait_is_waited_out_once_and_the_round_sent_again(string errorBody, double seconds)
    {
        _server.EnqueueStream(Start(), ToolUse(0, "toolu_a", "set_static_color", "{}"), End("tool_use"));
        _server.EnqueueError(429, errorBody);
        _server.EnqueueStream(Start(), Text(0, "Done."), End("end_turn"));

        var result = await Provider().RunAsync(Job(), CancellationToken.None);

        Assert.Equal("Done.", result.Answer);
        Assert.Null(result.Error);
        Assert.Single(result.Actions);
        Assert.Equal(new[] { TimeSpan.FromSeconds(seconds) }, _waits);
        Assert.Equal(3, _server.Requests.Count);
        // The same round, byte for byte: the tool is not run a second time.
        Assert.Equal(_server.Requests[1].Body, _server.Requests[2].Body);
        Assert.Single(_lights.SeenArgs);
    }

    [Theory]
    [InlineData("{\"code\":\"rate_limited\",\"message\":\"Slow down.\",\"retryAfterSec\":6}", "Try again in 6 seconds")]
    [InlineData("{\"code\":\"rate_limited\",\"message\":\"Slow down.\",\"concurrencyRetryAfterSec\":30}", "Try again shortly")]
    [InlineData("{\"code\":\"rate_limited\",\"message\":\"Slow down.\"}", "Try again shortly")]
    public async Task A_rate_limit_with_a_long_or_no_wait_ends_the_job_without_waiting(string errorBody, string expected)
    {
        _server.EnqueueError(429, errorBody);

        var result = await Provider().RunAsync(Job(), CancellationToken.None);

        Assert.Contains(expected, result.Error);
        Assert.Empty(_waits);
        Assert.Single(_server.Requests);
    }

    [Fact]
    public async Task A_second_rate_limit_after_the_wait_ends_the_job()
    {
        _server.EnqueueError(429, "{\"code\":\"rate_limited\",\"message\":\"Slow down.\",\"retryAfterSec\":1}");
        _server.EnqueueError(429, "{\"code\":\"rate_limited\",\"message\":\"Slow down.\",\"retryAfterSec\":1}");

        var result = await Provider().RunAsync(Job(), CancellationToken.None);

        Assert.Contains("Wingman Pro is busy", result.Error);
        Assert.Single(_waits);
        Assert.Equal(2, _server.Requests.Count);
    }

    [Fact]
    public async Task A_cloud_that_accepts_the_request_and_never_answers_is_a_timeout_not_a_dead_network()
    {
        _server.Enqueue(new StubAiServer.Reply(200, "text/event-stream", "", Silent: true));

        var result = await Provider(headers: TimeSpan.FromMilliseconds(300)).RunAsync(Job(), CancellationToken.None);

        Assert.Null(result.UnavailableReason);
        Assert.Contains("took too long to answer", result.Error);
        Assert.False(result.Stopped);
    }

    [Fact]
    public async Task A_history_too_large_to_send_loses_its_oldest_images_first_and_every_thinking_block()
    {
        var png = new byte[6000];
        Random.Shared.NextBytes(png);
        _sensors.Next = McpToolExecutionResult.Ok("rendered", new[] { new McpImage("image/png", png) });
        _server.EnqueueStream(Start(), Thinking(0, "sig-1"), ToolUse(1, "toolu_a", "get_sensors", "{}"), End("tool_use"));
        _server.EnqueueStream(Start(), Thinking(0, "sig-2"), ToolUse(1, "toolu_b", "get_sensors", "{}"), End("tool_use"));
        _server.EnqueueStream(Start(), Text(0, "Looks right."), End("end_turn"));

        // Room for one rendered image and no more.
        var result = await Provider(maxBodyBytes: 13_000).RunAsync(Job(), CancellationToken.None);

        Assert.Equal("Looks right.", result.Answer);
        Assert.True(_server.Requests[1].Body.Length <= 13_000);
        Assert.True(_server.Requests[2].Body.Length <= 13_000);
        var second = Body(1).GetProperty("messages");
        Assert.Equal("image", second[2].GetProperty("content")[0].GetProperty("content")[1].GetProperty("type").GetString());
        Assert.Equal("thinking", second[1].GetProperty("content")[0].GetProperty("type").GetString());

        var third = Body(2).GetProperty("messages").EnumerateArray().ToList();
        var oldest = third[2].GetProperty("content")[0];
        Assert.Equal("toolu_a", oldest.GetProperty("tool_use_id").GetString());
        Assert.Equal("rendered", oldest.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(NexusCloudWingmanProvider.ImagePlaceholder, oldest.GetProperty("content")[1].GetProperty("text").GetString());
        var newest = third[4].GetProperty("content")[0];
        Assert.Equal("toolu_b", newest.GetProperty("tool_use_id").GetString());
        Assert.Equal("image", newest.GetProperty("content")[1].GetProperty("type").GetString());
        Assert.All(Enumerable.Range(0, 3), i =>
            Assert.Equal(new[] { "feature", "system", "tools", "messages" }, Body(i).EnumerateObject().Select(p => p.Name)));
        // Rewriting a turn already sent ends the validity of thinking signed over it, so none goes back.
        Assert.All(new[] { third[1], third[3] }, turn =>
            Assert.Equal("tool_use", Assert.Single(turn.GetProperty("content").EnumerateArray()).GetProperty("type").GetString()));
    }

    [Fact]
    public void A_trimmed_round_carries_no_thinking_effort_or_output_setting_and_no_thinking_block()
    {
        var image = Convert.ToBase64String(new byte[3000]);
        var messages = new List<NexusCloudWingmanProvider.Message>
        {
            new("user", new[] { "{\"type\":\"text\",\"text\":\"Build a clock widget\"}" }),
            new("assistant", new[]
            {
                "{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"sig-1\"}",
                "{\"type\":\"tool_use\",\"id\":\"toolu_a\",\"name\":\"get_sensors\",\"input\":{}}",
            }),
            new("user", new[]
            {
                "{\"type\":\"tool_result\",\"tool_use_id\":\"toolu_a\",\"content\":[{\"type\":\"text\",\"text\":\"rendered\"},"
                + "{\"type\":\"image\",\"source\":{\"type\":\"base64\",\"media_type\":\"image/png\",\"data\":\"" + image + "\"}}]}",
            }),
            new("assistant", new[]
            {
                "{\"type\":\"redacted_thinking\",\"data\":\"b3BhcXVl\"}",
                "{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"sig-2\"}",
                "{\"type\":\"text\",\"text\":\"Checking the render.\"}",
                "{\"type\":\"tool_use\",\"id\":\"toolu_b\",\"name\":\"get_sensors\",\"input\":{}}",
            }),
            new("user", new[] { "{\"type\":\"tool_result\",\"tool_use_id\":\"toolu_b\",\"content\":[{\"type\":\"text\",\"text\":\"ok\"}]}" }),
        };

        var trimmed = NexusCloudWingmanProvider.FitBody("wingman.widget", "You are Wingman.", new IMcpTool[] { _sensors }, messages, 2000);
        var again = NexusCloudWingmanProvider.FitBody("wingman.widget", "You are Wingman.", new IMcpTool[] { _sensors }, messages, 2000);

        using var doc = JsonDocument.Parse(trimmed);
        // The whole request: the cloud sets model, output ceiling, thinking and effort itself and refuses any other field.
        Assert.Equal(new[] { "feature", "system", "tools", "messages" }, doc.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.DoesNotContain("\"thinking\"", trimmed);
        Assert.DoesNotContain("redacted_thinking", trimmed);
        Assert.DoesNotContain("output_config", trimmed);
        Assert.DoesNotContain("effort", trimmed);
        Assert.DoesNotContain(image, trimmed);
        var sent = doc.RootElement.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(new[] { "user", "assistant", "user", "assistant", "user" }, sent.Select(m => m.GetProperty("role").GetString()));
        Assert.Equal(new[] { "tool_use" }, sent[1].GetProperty("content").EnumerateArray().Select(b => b.GetProperty("type").GetString()));
        Assert.Equal(new[] { "text", "tool_use" }, sent[3].GetProperty("content").EnumerateArray().Select(b => b.GetProperty("type").GetString()));
        // Every tool call still has its result, in the same place.
        Assert.Equal("toolu_a", sent[2].GetProperty("content")[0].GetProperty("tool_use_id").GetString());
        Assert.Equal(NexusCloudWingmanProvider.ImagePlaceholder, sent[2].GetProperty("content")[0].GetProperty("content")[1].GetProperty("text").GetString());
        Assert.Equal("toolu_b", sent[4].GetProperty("content")[0].GetProperty("tool_use_id").GetString());
        // The history stays trimmed for the rest of the job: a later round sends the same bytes.
        Assert.Equal(trimmed, again);
    }

    [Fact]
    public async Task A_history_that_fits_is_sent_untouched()
    {
        _sensors.Next = McpToolExecutionResult.Ok("rendered", new[] { new McpImage("image/png", new byte[] { 1, 2, 3 }) });
        _server.EnqueueStream(Start(), Thinking(0, "sig-1"), ToolUse(1, "toolu_a", "get_sensors", "{}"), End("tool_use"));
        _server.EnqueueStream(Start(), Text(0, "ok"), End("end_turn"));

        await Provider().RunAsync(Job(), CancellationToken.None);

        var messages = Body(1).GetProperty("messages");
        Assert.Equal("thinking", messages[1].GetProperty("content")[0].GetProperty("type").GetString());
        Assert.Equal("image", messages[2].GetProperty("content")[0].GetProperty("content")[1].GetProperty("type").GetString());
    }

    [Fact]
    public void A_body_that_cannot_be_made_to_fit_is_returned_as_it_is()
    {
        var messages = new List<NexusCloudWingmanProvider.Message>
        {
            new("user", new[] { "{\"type\":\"text\",\"text\":\"" + new string('x', 5000) + "\"}" }),
        };

        var body = NexusCloudWingmanProvider.FitBody("wingman.chat", "s", Array.Empty<IMcpTool>(), messages, 1000);

        Assert.Contains(new string('x', 5000), body);
        Assert.Single(messages);
    }

    [Fact]
    public async Task A_401_refreshes_the_session_once_then_reads_as_signed_out()
    {
        _server.EnqueueError(401, "{\"code\":\"unauthorized\",\"message\":\"expired\"}");
        _server.EnqueueError(401, "{\"code\":\"unauthorized\",\"message\":\"expired\"}");

        var result = await Provider().RunAsync(Job(), CancellationToken.None);

        Assert.Equal(WingmanReasons.SignedOut, result.UnavailableReason);
        Assert.Equal(2, _server.Requests.Count);
        Assert.Contains("Bearer access-1", _server.Requests[0].Headers);
        Assert.Contains("Bearer access-2", _server.Requests[1].Headers);
    }

    [Fact]
    public async Task A_401_that_a_refresh_fixes_is_invisible()
    {
        _server.EnqueueError(401, "{\"code\":\"unauthorized\",\"message\":\"expired\"}");
        _server.EnqueueStream(Start(), Text(0, "ok"), End("end_turn"));

        var result = await Provider().RunAsync(Job(), CancellationToken.None);

        Assert.Equal("ok", result.Answer);
        Assert.Null(result.UnavailableReason);
    }

    [Theory]
    [InlineData(429, "{\"code\":\"rate_limited\",\"message\":\"Slow down.\",\"retryAfterSec\":12}", "Try again in 12 seconds")]
    [InlineData(429, "{\"code\":\"rate_limited\",\"message\":\"Slow down.\"}", "Try again shortly")]
    [InlineData(502, "{\"code\":\"upstream_error\",\"message\":\"Bad gateway.\"}", "could not reach its model")]
    [InlineData(503, "<html>service unavailable</html>", "could not reach its model")]
    [InlineData(400, "{\"code\":\"invalid_request\",\"message\":\"messages.0 is malformed\"}", "messages.0 is malformed")]
    public async Task A_failure_worth_retrying_is_the_jobs_error(int status, string errorBody, string expected)
    {
        _server.EnqueueError(status, errorBody);

        var result = await Provider().RunAsync(Job(), CancellationToken.None);

        Assert.Null(result.UnavailableReason);
        Assert.Contains(expected, result.Error);
    }

    [Fact]
    public async Task A_refusal_after_tools_ran_keeps_the_actions_and_says_why()
    {
        _server.EnqueueStream(Start(), ToolUse(0, "toolu_a", "set_static_color", "{}"), End("tool_use"));
        _server.EnqueueError(402, "{\"code\":\"allowance_exhausted\",\"message\":\"Used up.\",\"resetsAt\":\"2027-01-10T00:00:00Z\"}");

        var result = await Provider().RunAsync(Job(), CancellationToken.None);

        Assert.Null(result.UnavailableReason);
        Assert.Equal(WingmanReasons.Message(WingmanReasons.AllowanceExhausted), result.Error);
        Assert.Single(result.Actions);
    }

    [Fact]
    public async Task A_disabled_answer_holds_for_a_while_then_the_cloud_is_asked_again()
    {
        var provider = Provider();
        _server.EnqueueError(503, "{\"code\":\"ai_disabled\",\"message\":\"Off.\"}");
        await provider.RunAsync(Job(), CancellationToken.None);

        Assert.Equal(WingmanReasons.AiDisabled, await provider.UnavailableReasonAsync("auto", CancellationToken.None));
        Assert.False(provider.IsAvailable);

        _clock.Advance(TimeSpan.FromMinutes(5));

        Assert.Null(await provider.UnavailableReasonAsync("auto", CancellationToken.None));
    }

    [Fact]
    public async Task A_used_up_refusal_drops_the_kept_summary_so_status_reads_the_reset_date()
    {
        var provider = Provider();
        await provider.UnavailableReasonAsync("auto", CancellationToken.None);
        _server.EnqueueError(402, "{\"code\":\"allowance_exhausted\",\"message\":\"Used up.\",\"resetsAt\":\"2027-02-01T00:00:00Z\"}");
        await provider.RunAsync(Job(), CancellationToken.None);
        _api.OnSendRaw = (_, _, _, _) => CloudApiResult<CloudRawResponse>.Ok(new CloudRawResponse
        {
            Body = "{\"enabled\":true,\"features\":[\"wingman_cloud\"],\"wingmanCloud\":{\"usedPercent\":100,\"resetsAt\":\"2027-02-01T00:00:00Z\",\"exhausted\":true}}",
        }, 200);

        Assert.Equal(WingmanReasons.AllowanceExhausted, await provider.UnavailableReasonAsync("auto", CancellationToken.None));
        Assert.Equal("2027-02-01T00:00:00Z", provider.Allowance!.ResetsAt);
    }

    [Fact]
    public async Task An_unreachable_cloud_is_offline()
    {
        string deadUrl;
        using (var gone = new StubAiServer())
        {
            deadUrl = gone.BaseUrl;
        }

        var result = await Provider(baseUrl: deadUrl).RunAsync(Job(), CancellationToken.None);

        Assert.Equal(WingmanReasons.Offline, result.UnavailableReason);
    }

    [Fact]
    public async Task Without_an_account_nothing_is_sent()
    {
        _store.Update(s => s.Auth!.ActiveCloudAccountId = null);
        var provider = Provider();

        var result = await provider.RunAsync(Job(), CancellationToken.None);

        Assert.Equal(WingmanReasons.SignedOut, result.UnavailableReason);
        Assert.Equal(WingmanReasons.SignedOut, await provider.UnavailableReasonAsync("auto", CancellationToken.None));
        Assert.False(provider.IsAvailable);
        Assert.Empty(_server.Requests);
        Assert.Equal(0, _api.SendRawCalls);
    }

    // ── failed mid-stream ───────────────────────────────────────────────

    [Fact]
    public async Task An_error_event_mid_stream_fails_the_job_and_keeps_what_already_ran()
    {
        _server.EnqueueStream(Start(), ToolUse(0, "toolu_a", "set_static_color", "{}"), End("tool_use"));
        _server.EnqueueStream(
            Start(), Text(0, "Working on"),
            StubAiServer.Event("error", "{\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"Overloaded\"}}"));

        var result = await Provider().RunAsync(Job(), CancellationToken.None);

        Assert.Equal("Wingman Pro failed: Overloaded", result.Error);
        Assert.Equal("", result.Answer);
        Assert.Single(result.Actions);
        Assert.Null(result.UnavailableReason);
    }

    [Fact]
    public async Task A_stream_that_ends_before_message_stop_is_a_lost_connection()
    {
        _server.EnqueueStream(Start(), Text(0, "Half an ans"));

        var result = await Provider().RunAsync(Job(), CancellationToken.None);

        Assert.Equal("The connection to Wingman Pro was lost.", result.Error);
    }

    [Fact]
    public async Task A_stream_that_stops_sending_fails_after_the_idle_limit()
    {
        _server.Enqueue(new StubAiServer.Reply(200, "text/event-stream", Start() + Text(0, "Half"), HoldOpen: true));

        var result = await Provider(idle: TimeSpan.FromMilliseconds(200)).RunAsync(Job(), CancellationToken.None);

        Assert.Contains("stalled", result.Error);
        Assert.False(result.Stopped);
    }

    [Fact]
    public async Task A_completed_turn_does_not_wait_for_a_server_that_keeps_the_connection_open()
    {
        _server.Enqueue(new StubAiServer.Reply(200, "text/event-stream", Start() + Text(0, "ok") + End("end_turn") + Allowance(5), HoldOpen: true));

        var result = await Provider().RunAsync(Job(), CancellationToken.None);

        Assert.Equal("ok", result.Answer);
    }

    [Fact]
    public async Task Cancelling_mid_stream_stops_the_job()
    {
        _server.Enqueue(new StubAiServer.Reply(200, "text/event-stream", Start() + Text(0, "Half"), HoldOpen: true));
        using var cts = new CancellationTokenSource();
        var running = Provider().RunAsync(Job(), cts.Token);
        await _server.FirstRequest.WaitAsync(TimeSpan.FromSeconds(30));

        await cts.CancelAsync();
        var result = await running;

        Assert.True(result.Stopped);
        Assert.Null(result.Error);
    }

    [Theory]
    [InlineData("refusal", "declined")]
    [InlineData("max_tokens", "cut off")]
    public async Task A_turn_that_ends_without_an_answer_says_why(string stopReason, string expected)
    {
        _server.EnqueueStream(Start(), End(stopReason));

        var result = await Provider().RunAsync(Job(), CancellationToken.None);

        Assert.Contains(expected, result.Error);
    }

    [Fact]
    public async Task A_truncated_tool_call_is_not_run()
    {
        _server.EnqueueStream(Start(), Text(0, "Let me set"), ToolUse(1, "toolu_a", "set_static_color", "{\"color\":\"re"), End("max_tokens"));

        var result = await Provider().RunAsync(Job(), CancellationToken.None);

        Assert.Empty(_lights.SeenArgs);
        Assert.Empty(result.Actions);
        Assert.Equal("Let me set", result.Answer);
        Assert.True(result.Truncated);
        Assert.Single(_server.Requests);
    }

    [Fact]
    public async Task An_answer_cut_off_at_the_output_limit_is_marked_truncated_and_a_complete_one_is_not()
    {
        _server.EnqueueStream(Start(), Text(0, "The first half of a long"), End("max_tokens"));
        _server.EnqueueStream(Start(), Text(0, "A whole answer."), End("end_turn"));

        var cut = await Provider().RunAsync(Job(), CancellationToken.None);
        var whole = await Provider().RunAsync(Job(), CancellationToken.None);

        Assert.Equal("The first half of a long", cut.Answer);
        Assert.True(cut.Truncated);
        Assert.Null(cut.Error);
        Assert.False(whole.Truncated);
    }

    // ── availability ────────────────────────────────────────────────────

    [Theory]
    [InlineData(200, "{\"enabled\":true,\"features\":[\"wingman_cloud\"],\"wingmanCloud\":{\"usedPercent\":3,\"resetsAt\":\"2027-01-10T00:00:00Z\",\"exhausted\":false}}", null)]
    [InlineData(200, "{\"enabled\":true,\"features\":[\"wingman_cloud\"],\"wingmanCloud\":null}", null)]
    [InlineData(200, "{\"enabled\":true,\"access\":\"none\",\"features\":[]}", WingmanReasons.NotEntitled)]
    [InlineData(200, "{\"enabled\":true,\"features\":[\"something_else\"]}", WingmanReasons.NotEntitled)]
    [InlineData(200, "{\"enabled\":false,\"features\":[\"wingman_cloud\"],\"wingmanCloud\":{\"usedPercent\":3,\"resetsAt\":\"2027-01-10T00:00:00Z\",\"exhausted\":false}}", WingmanReasons.NotEntitled)]
    [InlineData(200, "{\"features\":[\"wingman_cloud\"]}", WingmanReasons.NotEntitled)]
    [InlineData(200, "{\"enabled\":true,\"features\":[\"wingman_cloud\"],\"wingmanCloud\":{\"usedPercent\":100,\"resetsAt\":\"2027-01-10T00:00:00Z\",\"exhausted\":true}}", WingmanReasons.AllowanceExhausted)]
    [InlineData(404, "{\"message\":\"Cannot GET /billing/me\"}", WingmanReasons.AiDisabled)]
    [InlineData(500, "{}", WingmanReasons.Offline)]
    public async Task Availability_follows_the_accounts_billing_summary(int status, string me, string? reason)
    {
        _api.OnSendRaw = (_, path, _, _) =>
        {
            Assert.Equal("/billing/me", path);
            return CloudApiResult<CloudRawResponse>.Ok(new CloudRawResponse { Body = me }, status);
        };
        var provider = Provider();

        Assert.Equal(reason, await provider.UnavailableReasonAsync("auto", CancellationToken.None));
        Assert.Equal(reason is null, provider.IsAvailable);
    }

    [Fact]
    public async Task Availability_is_offline_when_the_cloud_cannot_be_reached()
    {
        _api.OnSendRaw = (_, _, _, _) => CloudApiResult<CloudRawResponse>.NetworkError("dns");

        Assert.Equal(WingmanReasons.Offline, await Provider().UnavailableReasonAsync("auto", CancellationToken.None));
    }

    [Fact]
    public void The_provider_is_the_cloud_one_and_may_author_widgets()
    {
        var provider = Provider();

        Assert.Equal("nexus-cloud", provider.Id);
        Assert.Equal("Wingman Pro", provider.Label);
        Assert.True(provider.SupportsAuthoring);
        Assert.Equal(provider.DefaultModel, Assert.Single(provider.Models).Id);
        Assert.True(provider.IsAvailable);
        Assert.Null(provider.Allowance);
    }

    private sealed class NullAudit : IMcpAuditSink
    {
        public void Record(McpAuditEntry entry) { }
    }

    // ── repeated brightness ask ─────────────────────────────────────────

    private const string RepeatQuestion = "Set my RGB brightness to 40%";

    /// <summary>A repeat ask: a read, then a write and a read in one turn; returns the request body sent right before the final text.</summary>
    private async Task<string> RepeatAskFinalRequestAsync(bool legacy)
    {
        var at = new DateTimeOffset(2026, 12, 16, 19, 34, 0, TimeSpan.Zero);
        var earlier = new WingmanExchange
        {
            Question = RepeatQuestion,
            Answer = "Your RGB brightness is now 40%. The master cap applies to all synced devices, and the cap is set without scaling each device's own brightness.",
            Ts = at.AddMinutes(-61),
            Actions = { new WingmanAction { Tool = "set_brightness", Ok = true } },
        };
        // legacy: history unstamped and unlimited, prompt without the outside-change sentence.
        var history = legacy
            ? new List<WingmanTurn> { new(earlier.Question, earlier.Answer + "\n[actions: set_brightness ok]") }
            : WingmanPrompt.BuildContext(new[] { earlier }, at);
        var system = WingmanPrompt.For(true);
        if (legacy)
        {
            system = system.Replace("Settings can change outside Wingman between turns: a difference from an earlier answer is not a failed action. ", "");
        }
        _store.Update(s => s.Lighting.GlobalBrightness = 1f);
        var read = new StateReadTool(_store);
        var write = new Nexus.Service.Mcp.Tools.SetBrightnessTool(_store, new Nexus.Service.Sockets.MultiplexHub());
        var tools = new IMcpTool[] { read, write };
        var snapshot = "Time: " + at.ToLocalTime().ToString("yyyy-MM-dd'T'HH:mm:ssK (dddd)", System.Globalization.CultureInfo.InvariantCulture) + " PC local\nLighting: sync lavalamp, effect lavalamp, brightness 100%, static color #ff0000";
        var job = new WingmanJob(
            RepeatQuestion, system, history, NexusCloudWingmanProvider.ModelId, "medium",
            new McpToolRegistry(tools, _store, new NullAudit()), Snapshot: snapshot, AdvertisedTools: tools);

        _server.EnqueueStream(Start(), ToolUse(0, "toolu_1", "get_lighting_state", "{}"), End("tool_use"));
        _server.EnqueueStream(
            Start(), ToolUse(0, "toolu_2", "set_brightness", "{\"percent\":40,\"masterScalesDevices\":false}"), ToolUse(1, "toolu_3", "get_lighting_state", "{}"), End("tool_use"));
        _server.EnqueueStream(Start(), Text(0, "Done."), End("end_turn"));

        var result = await Provider().RunAsync(job, CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal(new[] { "get_lighting_state", "set_brightness", "get_lighting_state" }, result.Actions.Select(a => a.Tool).ToArray());
        Assert.Contains("\"globalBrightness\":1", result.Actions[0].Summary);
        Assert.Contains("\"globalBrightness\":0.4", result.Actions[2].Summary);
        Assert.Equal(3, _server.Requests.Count);
        return _server.Requests[2].Body;
    }

    [Fact]
    public async Task A_repeat_ask_an_hour_later_sends_no_stale_history_and_tells_the_model_settings_change_outside_wingman()
    {
        var before = await RepeatAskFinalRequestAsync(legacy: true);
        using var legacyDoc = JsonDocument.Parse(before);
        Assert.Contains("brightness is now", legacyDoc.RootElement.GetProperty("messages")[1].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.DoesNotContain("Settings can change outside Wingman", before);

        using var fresh = new NexusCloudWingmanProviderTests();
        var after = await fresh.RepeatAskFinalRequestAsync(legacy: false);
        using var afterDoc = JsonDocument.Parse(after);
        var first = afterDoc.RootElement.GetProperty("messages")[0];
        Assert.StartsWith("PC snapshot:", first.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.DoesNotContain("brightness is now", after);
        Assert.Contains("Settings can change outside Wingman", after);

        if (Environment.GetEnvironmentVariable("NEXUS_DUMP_REQ_DIR") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "brightness-req-before.json"), before);
            File.WriteAllText(Path.Combine(dir, "brightness-req-after.json"), after);
        }
    }

    /// <summary>Reads the master level the way get_lighting_state reports it (fraction, empty fields omitted).</summary>
    private sealed class StateReadTool : IMcpTool
    {
        private readonly IConfigStore _store;

        public StateReadTool(IConfigStore store) => _store = store;

        public string Name => "get_lighting_state";
        public string Title => "Lighting State";
        public string Description => "Returns the current lighting sync mode, active effect, global brightness, static color, saved presets with the active one, and every lighting device.";
        public McpCapability Capability => McpCapability.Telemetry;
        public bool ReadOnly => true;
        public string InputSchemaJson => "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}";

        public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct) =>
            Task.FromResult(McpToolExecutionResult.Ok(
                "{\"sync\":\"lavalamp\",\"currentEffect\":\"lavalamp\",\"globalBrightness\":" +
                _store.Load().Lighting.GlobalBrightness.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) +
                ",\"staticColor\":\"#ff0000\"}"));
    }

    private sealed class RecordingTool : IMcpTool
    {
        public string Name { get; init; } = "";
        public string Title => "t";
        public string Description => "d";
        public McpCapability Capability => McpCapability.Lighting;
        public bool ReadOnly { get; init; }
        public string InputSchemaJson => "{\"type\":\"object\",\"properties\":{\"color\":{\"type\":\"string\"}}}";
        public List<string> SeenArgs { get; } = new();
        public McpToolExecutionResult Next { get; set; } = McpToolExecutionResult.Ok("done");

        public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
        {
            SeenArgs.Add(args?.GetRawText() ?? "{}");
            return Task.FromResult(Next);
        }
    }
}
