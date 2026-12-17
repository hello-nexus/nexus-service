using Nexus.Service.Mcp;
using Nexus.Service.Models.Cloud;
using Nexus.Service.Persistence;
using Nexus.Service.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Wingman;

/// <summary>What WingmanService does with the parts of a job result only a cloud provider fills.</summary>
public sealed class WingmanCloudAskTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-wingman-cloud-" + Guid.NewGuid().ToString("N"));
    private readonly TestableConfigStore _store;
    private readonly WingmanStreamStore _stream;
    private readonly CloudProvider _cloud = new();

    public WingmanCloudAskTests()
    {
        _store = new TestableConfigStore(Path.Combine(_dir, "settings.json"));
        _store.Update(s =>
        {
            s.AiIntegration.Enabled = true;
            s.AiIntegration.WingmanProvider = _cloud.Id;
        });
        _stream = new WingmanStreamStore(Path.Combine(_dir, "stream.json"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private WingmanService Service(WingmanSessionStore? sessions = null) => new(
        new IWingmanProvider[] { _cloud }, _store, new McpToolRegistry(Array.Empty<IMcpTool>(), _store, new NullAudit()), _stream, sessions: sessions);

    [Theory]
    [InlineData(WingmanReasons.SignedOut)]
    [InlineData(WingmanReasons.NotEntitled)]
    [InlineData(WingmanReasons.AllowanceExhausted)]
    [InlineData(WingmanReasons.AiDisabled)]
    [InlineData(WingmanReasons.Offline)]
    public async Task A_job_refused_before_it_did_anything_ends_unavailable_and_stores_no_exchange(string reason)
    {
        _cloud.Result = new WingmanJobResult { UnavailableReason = reason };
        var service = Service();

        var outcome = await service.AskAsync("hello", CancellationToken.None);

        Assert.Equal(WingmanAskKind.Unavailable, outcome.Kind);
        Assert.Equal(reason, outcome.Code);
        Assert.Equal(WingmanReasons.Message(reason), outcome.Reason);
        Assert.NotEqual(WingmanReasons.Message(WingmanReasons.ProviderUnavailable), outcome.Reason);
        Assert.Null(outcome.Exchange);
        Assert.Empty(_stream.Recent(10));
        Assert.False((await service.GetStatusAsync()).Busy);
    }

    [Fact]
    public async Task A_reason_the_provider_reports_up_front_refuses_the_ask_with_that_code()
    {
        _cloud.Reason = WingmanReasons.AllowanceExhausted;
        _cloud.Allowance = new CloudWingmanAllowance { UsedPercent = 100, ResetsAt = "2027-01-10T00:00:00Z", Exhausted = true };
        var service = Service();

        var outcome = await service.AskAsync("hello", CancellationToken.None);
        var status = await service.GetStatusAsync();

        Assert.Equal(WingmanAskKind.Unavailable, outcome.Kind);
        Assert.Equal(WingmanReasons.AllowanceExhausted, outcome.Code);
        Assert.Equal("2027-01-10T00:00:00Z", outcome.ResetsAt);
        Assert.Equal(0, _cloud.Calls);
        Assert.False(status.Available);
        Assert.Equal(WingmanReasons.AllowanceExhausted, status.Reason);
        var allowance = Assert.Single(status.Providers).Allowance!;
        Assert.Equal((100, "2027-01-10T00:00:00Z", true), (allowance.UsedPercent, allowance.ResetsAt, allowance.Exhausted));
    }

    [Fact]
    public async Task A_refusal_that_states_when_the_allowance_resets_passes_the_time_on()
    {
        _cloud.Result = new WingmanJobResult { UnavailableReason = WingmanReasons.AllowanceExhausted, ResetsAt = "2027-02-01T00:00:00Z" };

        var outcome = await Service().AskAsync("hello", CancellationToken.None);

        Assert.Equal(WingmanReasons.AllowanceExhausted, outcome.Code);
        Assert.Equal("2027-02-01T00:00:00Z", outcome.ResetsAt);
    }

    [Fact]
    public async Task Other_refusals_carry_no_reset_time()
    {
        _cloud.Reason = WingmanReasons.NotEntitled;
        _cloud.Allowance = new CloudWingmanAllowance { UsedPercent = 10, ResetsAt = "2027-01-10T00:00:00Z" };

        var outcome = await Service().AskAsync("hello", CancellationToken.None);

        Assert.Equal(WingmanReasons.NotEntitled, outcome.Code);
        Assert.Null(outcome.ResetsAt);
    }

    [Theory]
    [InlineData("2027-02-01T00:00:00Z", "{\"reason\":\"allowance_exhausted\",\"resetsAt\":\"2027-02-01T00:00:00Z\",\"error\":true,\"msg\":\"m\"}")]
    [InlineData(null, "{\"reason\":\"signed_out\",\"error\":true,\"msg\":\"m\"}")]
    public void The_ask_refusal_wire_shape_carries_the_reset_time_only_when_there_is_one(string? resetsAt, string expected)
    {
        var body = new WingmanUnavailableResponse
        {
            Error = true, Msg = "m", Reason = resetsAt is null ? WingmanReasons.SignedOut : WingmanReasons.AllowanceExhausted, ResetsAt = resetsAt,
        };

        var json = System.Text.Json.JsonSerializer.Serialize(body, Nexus.Service.Serialization.AppJsonContext.Default.WingmanUnavailableResponse);

        Assert.Equal(expected, json);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_exchange_says_when_its_answer_was_cut_off(bool truncated)
    {
        _cloud.Result = new WingmanJobResult { Answer = "Half of", Truncated = truncated };

        var outcome = await Service().AskAsync("hello", CancellationToken.None);

        Assert.Equal(truncated, outcome.Exchange!.Truncated);
        Assert.Equal(truncated, _stream.Recent(1).Single().Truncated);
    }

    [Fact]
    public async Task The_status_wire_shape_carries_the_allowance_under_its_provider()
    {
        _cloud.Allowance = new CloudWingmanAllowance { UsedPercent = 42, ResetsAt = "2027-01-10T00:00:00Z" };

        var json = System.Text.Json.JsonSerializer.Serialize(
            await Service().GetStatusAsync(), Nexus.Service.Serialization.AppJsonContext.Default.WingmanStatusResponse);

        Assert.Contains("\"allowance\":{\"usedPercent\":42,\"resetsAt\":\"2027-01-10T00:00:00Z\",\"exhausted\":false}", json);
    }

    [Fact]
    public async Task The_exchange_records_and_prices_the_model_that_answered()
    {
        _cloud.Result = new WingmanJobResult
        {
            Answer = "ok",
            Model = "claude-opus-5-5",
            Usage = new WingmanUsage { InputTokens = 1_000_000, OutputTokens = 100_000 },
        };

        var outcome = await Service().AskAsync("hello", CancellationToken.None);

        Assert.Equal("claude-opus-5-5", outcome.Exchange!.Model);
        Assert.Equal(_cloud.Id, outcome.Exchange.Provider);
        Assert.Equal(WingmanPricing.CostUsd("claude-opus-5-5", outcome.Exchange.Usage!)!.Value, outcome.Exchange.Usage!.CostUsd, 6);
        Assert.True(outcome.Exchange.Usage.CostUsd > 0);
    }

    [Fact]
    public async Task Session_kind_distinguishes_main_chat_widget_sessions_and_effect_sessions()
    {
        var sessions = new WingmanSessionStore(Path.Combine(_dir, "sessions"), _stream);
        var service = Service(sessions);

        await service.AskAsync("main stream", CancellationToken.None);
        Assert.Equal(WingmanSessionKind.Chat, _cloud.LastJob!.SessionKind);

        var widget = await service.AskAsync("in a widget chat", CancellationToken.None, sessionId: "local.wingman.cpu");
        Assert.Equal(WingmanAskKind.Done, widget.Kind);
        Assert.Equal(WingmanSessionKind.Widget, _cloud.LastJob!.SessionKind);

        var widgetDraft = await service.AskAsync("new widget", CancellationToken.None, sessionId: "draft-abc12345");
        Assert.Equal(WingmanAskKind.Done, widgetDraft.Kind);
        Assert.Equal(WingmanSessionKind.Widget, _cloud.LastJob!.SessionKind);

        var effect = await service.AskAsync("in an effect chat", CancellationToken.None, sessionId: "effect-wmaurora");
        Assert.Equal(WingmanAskKind.Done, effect.Kind);
        Assert.Equal(WingmanSessionKind.Effect, _cloud.LastJob!.SessionKind);

        var effectDraft = await service.AskAsync("new effect", CancellationToken.None, sessionId: "draft-effect-abc12345");
        Assert.Equal(WingmanAskKind.Done, effectDraft.Kind);
        Assert.Equal(WingmanSessionKind.Effect, _cloud.LastJob!.SessionKind);
    }

    private sealed class NullAudit : IMcpAuditSink
    {
        public void Record(McpAuditEntry entry) { }
    }

    private sealed class CloudProvider : IWingmanProvider
    {
        public string Id => "nexus-cloud";
        public string Label => "Wingman Pro";
        public bool IsAvailable => Reason is null;
        public bool SupportsAuthoring => true;
        public string DefaultModel => "auto";
        public IReadOnlyList<WingmanModelDto> Models { get; } = new[] { new WingmanModelDto { Id = "auto", Label = "Automatic" } };
        public string? Reason { get; set; }
        public CloudWingmanAllowance? Allowance { get; set; }
        public WingmanJobResult Result { get; set; } = new() { Answer = "ok" };
        public int Calls { get; private set; }
        public WingmanJob? LastJob { get; private set; }

        public Task<string?> UnavailableReasonAsync(string model, CancellationToken ct) => Task.FromResult(Reason);

        public Task<WingmanJobResult> RunAsync(WingmanJob job, CancellationToken ct)
        {
            Calls++;
            LastJob = job;
            return Task.FromResult(Result);
        }
    }
}
