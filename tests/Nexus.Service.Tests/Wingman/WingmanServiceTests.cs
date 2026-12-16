using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp;
using Nexus.Service.Persistence;
using Nexus.Service.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Wingman;

public sealed class WingmanServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-wingman-svc-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private TestableConfigStore NewStore(bool enabled = true)
    {
        var store = new TestableConfigStore(Path.Combine(_dir, "settings.json"));
        store.Update(s => s.AiIntegration.Enabled = enabled);
        return store;
    }

    private WingmanService NewService(IConfigStore store, params IWingmanProvider[] providers) =>
        new(providers, store, new McpToolRegistry(Array.Empty<IMcpTool>(), store, new NullAudit()),
            new WingmanStreamStore(Path.Combine(_dir, "stream.json")));

    [Fact]
    public async Task Defaults_to_the_first_ollama_provider_at_medium_with_its_default_model()
    {
        var store = NewStore();
        var service = NewService(store, new FakeProvider("cloud", "claude-haiku-5-5"), new FakeProvider("ollama", "qwen3.5:4b"));

        var status = (await service.GetStatusAsync());

        Assert.Equal("ollama", status.Provider);
        Assert.Equal("qwen3.5:4b", status.Model);
        Assert.Equal("medium", status.Effort);
        Assert.Equal(2, status.Providers.Count);
    }

    [Fact]
    public async Task Status_reports_which_providers_can_author_widgets()
    {
        var service = NewService(NewStore(), new FakeProvider("cloud", "m") { Authoring = true }, new FakeProvider("ollama", "q"));

        var status = await service.GetStatusAsync();

        Assert.True(status.Providers.Single(p => p.Id == "cloud").SupportsAuthoring);
        Assert.False(status.Providers.Single(p => p.Id == "ollama").SupportsAuthoring);
    }

    [Fact]
    public async Task Switching_provider_selects_that_providers_default_model_and_persists()
    {
        var store = NewStore();
        var service = NewService(store, new FakeProvider("ollama", "qwen3.5:4b"), new FakeProvider("claude-cli", "claude-haiku-5-5"));

        Assert.Null(service.SetConfig(new WingmanConfigRequest { Provider = "claude-cli", Effort = "low" }));

        var status = await NewService(store, new FakeProvider("ollama", "qwen3.5:4b"), new FakeProvider("claude-cli", "claude-haiku-5-5")).GetStatusAsync();
        Assert.Equal("claude-cli", status.Provider);
        Assert.Equal("claude-haiku-5-5", status.Model);
        Assert.Equal("low", status.Effort);
    }

    [Theory]
    [InlineData("nope", null, null)]
    [InlineData(null, "not-a-model", null)]
    [InlineData(null, null, "extreme")]
    public void Invalid_config_is_rejected_and_changes_nothing(string? provider, string? model, string? effort)
    {
        var store = NewStore();
        var service = NewService(store, new FakeProvider("ollama", "qwen3.5:4b"));

        var error = service.SetConfig(new WingmanConfigRequest { Provider = provider, Model = model, Effort = effort });

        Assert.NotNull(error);
        Assert.Equal("", store.Load().AiIntegration.WingmanProvider);
    }

    [Fact]
    public async Task Ask_uses_the_selected_provider_records_the_exchange_and_prices_usage()
    {
        var store = NewStore();
        var cloud = new FakeProvider("cloud", "claude-haiku-5-5")
        {
            Result = new WingmanJobResult
            {
                Answer = "Fans set to quiet.",
                Usage = new WingmanUsage { InputTokens = 1_000_000, OutputTokens = 1_000_000 },
            },
        };
        var local = new FakeProvider("ollama", "qwen3.5:4b");
        var service = NewService(store, local, cloud);
        service.SetConfig(new WingmanConfigRequest { Provider = "cloud" });

        var outcome = await service.AskAsync("make it quiet", CancellationToken.None);

        Assert.Equal(WingmanAskKind.Done, outcome.Kind);
        Assert.Equal(0, local.Calls);
        Assert.Equal(1, cloud.Calls);
        Assert.Equal(3.0, outcome.Exchange!.Usage!.CostUsd, 6);
        Assert.Equal("cloud", outcome.Exchange.Provider);
        Assert.Equal(outcome.Exchange.Id, Assert.Single(service.Stream.Page(10, null).Exchanges).Id);
    }

    [Fact]
    public async Task Ask_sends_recent_stream_as_context_and_skips_failed_exchanges()
    {
        var store = NewStore();
        var provider = new FakeProvider("ollama", "m") { Result = new WingmanJobResult { Answer = "ok" } };
        var service = NewService(store, provider);
        provider.Result = new WingmanJobResult { Answer = "first answer" };
        await service.AskAsync("first", CancellationToken.None);
        provider.Result = new WingmanJobResult { Error = "boom" };
        await service.AskAsync("broken", CancellationToken.None);
        provider.Result = new WingmanJobResult { Answer = "x" };

        await service.AskAsync("third", CancellationToken.None);

        var turn = Assert.Single(provider.LastJob!.History);
        Assert.Matches(@"^\[\d{4}-\d{2}-\d{2} \d{2}:\d{2}\] first$", turn.Question);
        Assert.Equal("first answer", turn.Answer);
        Assert.Equal(WingmanPrompt.For(false), provider.LastJob.SystemPrompt);
    }

    [Fact]
    public async Task Ask_while_a_job_runs_is_busy_and_the_flag_clears_afterward()
    {
        var store = NewStore();
        var gate = new TaskCompletionSource();
        var provider = new FakeProvider("ollama", "m") { Gate = gate.Task };
        var service = NewService(store, provider);

        var first = service.AskAsync("one", CancellationToken.None);
        await provider.Started.Task;
        Assert.True((await service.GetStatusAsync()).Busy);
        var second = await service.AskAsync("two", CancellationToken.None);
        gate.SetResult();
        await first;

        Assert.Equal(WingmanAskKind.Busy, second.Kind);
        Assert.False((await service.GetStatusAsync()).Busy);
        Assert.Equal(1, provider.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_stops_the_ask_releases_the_lock_and_records_a_stopped_exchange(bool providerReturnsStopped)
    {
        var store = NewStore();
        var provider = new FakeProvider("ollama", "m") { WaitForCancel = true, ReturnStoppedOnCancel = providerReturnsStopped };
        provider.Result.Actions.Add(new WingmanAction { Tool = "set_brightness", Ok = true, Summary = "done" });
        provider.Result.Error = "should be cleared";
        provider.Result.Answer = "partial";
        var service = NewService(store, provider);

        var first = service.AskAsync("one", CancellationToken.None, "ask-1");
        await provider.Started.Task;
        await service.CancelAskAsync("ask-1");
        var outcome = await first.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(WingmanAskKind.Done, outcome.Kind);
        var exchange = outcome.Exchange!;
        Assert.True(exchange.Stopped);
        Assert.Null(exchange.Error);
        Assert.Equal("", exchange.Answer);
        Assert.Equal(providerReturnsStopped ? 1 : 0, exchange.Actions.Count);
        Assert.Single(service.Stream.Recent(10));
        Assert.False((await service.GetStatusAsync()).Busy);
        Assert.Null((await service.GetStatusAsync()).Pending);

        provider.WaitForCancel = false;
        provider.Result = new WingmanJobResult { Answer = "ok" };
        var second = await service.AskAsync("two", CancellationToken.None);
        Assert.Equal(WingmanAskKind.Done, second.Kind);
        Assert.False(second.Exchange!.Stopped);
    }

    [Fact]
    public async Task Cancel_with_nothing_running_is_a_noop_and_does_not_poison_the_next_ask()
    {
        var service = NewService(NewStore(), new FakeProvider("ollama", "m"));

        await service.CancelAskAsync("ask-1");
        var outcome = await service.AskAsync("one", CancellationToken.None);

        Assert.Equal(WingmanAskKind.Done, outcome.Kind);
        Assert.False(outcome.Exchange!.Stopped);
    }

    [Theory]
    [InlineData("other-ask")]
    [InlineData("")]
    [InlineData(null)]
    public async Task Cancel_naming_another_ask_or_no_ask_leaves_the_running_ask_alone(string? askId)
    {
        var provider = new FakeProvider("ollama", "m") { WaitForCancel = true };
        var service = NewService(NewStore(), provider);

        var running = service.AskAsync("one", CancellationToken.None, "ask-1");
        await provider.Started.Task;
        await service.CancelAskAsync(askId);

        Assert.False(running.IsCompleted);
        Assert.Equal("ask-1", (await service.GetStatusAsync()).Pending!.Id);
        await service.CancelAskAsync("ask-1");
        Assert.True((await running.WaitAsync(TimeSpan.FromSeconds(5))).Exchange!.Stopped);
    }

    [Fact]
    public async Task A_late_cancel_for_a_finished_ask_does_not_stop_the_next_ask()
    {
        var provider = new FakeProvider("ollama", "m");
        var service = NewService(NewStore(), provider);
        await service.AskAsync("one", CancellationToken.None, "ask-1");

        provider.WaitForCancel = true;
        var next = service.AskAsync("two", CancellationToken.None, "ask-2");
        for (var i = 0; i < 500 && provider.Calls < 2; i++)
        {
            await Task.Delay(10);
        }
        Assert.Equal(2, provider.Calls);
        await service.CancelAskAsync("ask-1");

        Assert.False(next.IsCompleted);
        await service.CancelAskAsync("ask-2");
        Assert.True((await next.WaitAsync(TimeSpan.FromSeconds(5))).Exchange!.Stopped);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("has space", false)]
    [InlineData("abc-123_X", true)]
    public void ResolveAskId_keeps_only_short_plain_client_ids(string? requested, bool kept)
    {
        var id = WingmanService.ResolveAskId(requested);
        Assert.Equal(kept, id == requested);
        Assert.NotEmpty(id);
    }

    [Fact]
    public async Task Ask_text_over_the_prompt_limit_is_refused_before_any_provider_call()
    {
        var provider = new FakeProvider("ollama", "m");
        var service = NewService(NewStore(), provider);

        var tooLong = await service.AskAsync(new string('a', WingmanPrompt.MaxPromptChars + 1), CancellationToken.None);
        Assert.Equal(WingmanAskKind.Invalid, tooLong.Kind);
        Assert.Contains("too long", tooLong.Reason);
        Assert.Equal(0, provider.Calls);

        var atLimit = await service.AskAsync(new string('a', WingmanPrompt.MaxPromptChars), CancellationToken.None);
        Assert.Equal(WingmanAskKind.Done, atLimit.Kind);
    }

    [Fact]
    public async Task Ask_is_refused_when_text_is_blank_ai_is_off_or_the_provider_is_unavailable()
    {
        var provider = new FakeProvider("ollama", "m");
        Assert.Equal(WingmanAskKind.Invalid, (await NewService(NewStore(), provider).AskAsync("  ", CancellationToken.None)).Kind);
        Assert.Equal(WingmanAskKind.Invalid, (await NewService(NewStore(enabled: false), provider).AskAsync("hi", CancellationToken.None)).Kind);
        provider.Available = false;
        var unavailable = await NewService(NewStore(), provider).AskAsync("hi", CancellationToken.None);
        Assert.Equal(WingmanAskKind.Unavailable, unavailable.Kind);
        Assert.Equal(WingmanReasons.ProviderUnavailable, unavailable.Code);
        Assert.Equal(0, provider.Calls);
    }

    [Fact]
    public async Task Status_reports_enabled_and_available_is_false_while_the_master_switch_is_off()
    {
        var store = NewStore(enabled: false);
        var providers = new[] { new FakeProvider("ollama", "m"), new FakeProvider("cloud", "c") };
        var service = NewService(store, providers);

        var off = (await service.GetStatusAsync());
        Assert.False(off.Enabled);
        Assert.False(off.Available);
        Assert.All(off.Providers, p => Assert.True(p.Available));

        foreach (var p in providers)
        {
            service.SetConfig(new WingmanConfigRequest { Provider = p.Id });
            Assert.Equal(WingmanAskKind.Invalid, (await service.AskAsync("hi", CancellationToken.None)).Kind);
            Assert.Equal(0, p.Calls);
        }

        store.Update(s => s.AiIntegration.Enabled = true);
        var on = (await service.GetStatusAsync());
        Assert.True(on.Enabled);
        Assert.True(on.Available);
    }

    [Fact]
    public async Task A_throwing_provider_becomes_an_error_exchange_not_an_exception()
    {
        var provider = new FakeProvider("ollama", "m") { Throw = true };
        var service = NewService(NewStore(), provider);

        var outcome = await service.AskAsync("hi", CancellationToken.None);

        Assert.Equal(WingmanAskKind.Done, outcome.Kind);
        Assert.Contains("boom", outcome.Exchange!.Error);
        Assert.False((await service.GetStatusAsync()).Busy);
    }

    [Fact]
    public void Context_is_bounded_by_count_and_characters_and_keeps_the_newest()
    {
        var many = Enumerable.Range(1, 30).Select(i => new WingmanExchange { Question = "q" + i, Answer = "a" + i }).ToList();
        var byCount = WingmanPrompt.BuildContext(many);
        Assert.Equal(WingmanPrompt.MaxContextExchanges, byCount.Count);
        Assert.Equal("q30", byCount[^1].Question);
        Assert.Equal("q28", byCount[0].Question);

        var big = Enumerable.Range(1, 5).Select(i => new WingmanExchange { Question = "q" + i, Answer = new string('x', 700) }).ToList();
        big.AddRange(Enumerable.Range(6, 5).Select(i => new WingmanExchange { Question = new string('y', 3000) + i, Answer = "a" }));
        var byChars = WingmanPrompt.BuildContext(big);
        Assert.True(byChars.Sum(t => t.Question.Length + t.Answer.Length) <= WingmanPrompt.ContextCharBudget + 3100);
        Assert.Single(byChars);
    }

    [Fact]
    public void Context_stamps_the_question_not_the_answer_and_drops_turns_past_the_age_limit()
    {
        // A past answer beside a live state that differs must not read as a failed action: the answer stays unmarked, the age limit drops stale turns.
        var ts = new DateTimeOffset(2026, 12, 16, 18, 33, 0, TimeSpan.Zero);
        var ex = new WingmanExchange
        {
            Question = "Set my RGB brightness to 40%",
            Answer = "Done.",
            Ts = ts,
            Actions = { new WingmanAction { Tool = "set_brightness", Ok = true } },
        };

        var turn = Assert.Single(WingmanPrompt.BuildContext(new[] { ex }, ts.AddMinutes(5)));

        var local = ts.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal($"[{local}] Set my RGB brightness to 40%", turn.Question);
        Assert.Equal("Done.\n[actions: set_brightness ok]", turn.Answer);
        Assert.DoesNotContain("answered", turn.Answer);
        Assert.Empty(WingmanPrompt.BuildContext(new[] { ex }, ts.Add(WingmanPrompt.MaxContextAge).AddMinutes(1)));
        Assert.Single(WingmanPrompt.BuildContext(new[] { ex }, ts.Add(WingmanPrompt.MaxContextAge).AddMinutes(1), limitAge: false));
        Assert.Contains("a difference from an earlier answer is not a failed action", WingmanPrompt.System);
    }

    [Fact]
    public void A_bracket_line_copied_after_the_options_block_is_stripped_not_a_failure()
    {
        var block = "<options>[{\"label\":\"A\",\"prompt\":\"pa\"}]</options>";
        foreach (var tail in new[] { "\n[actions: set_brightness ok]", "\n[actions: a ok, b failed]\n" })
        {
            var r = WingmanPrompt.ExtractOptions("Done. " + block + tail);
            Assert.Equal("Done.", r.Answer);
            Assert.Single(r.Options);
        }
        var prose = WingmanPrompt.ExtractOptions("Done. " + block + " thanks");
        Assert.Contains("thanks", prose.Answer);
        Assert.Empty(prose.Options);
    }

    [Fact]
    public void The_system_prompt_shows_with_as_an_object_of_several_keys()
    {
        Assert.Contains("\"with\":{\"metric\":\"cpu\",\"range\":\"7d\"}", WingmanPrompt.System);
    }

    [Fact]
    public void Context_annotates_actions_and_truncates_long_answers()
    {
        var ex = new WingmanExchange
        {
            Question = "q",
            Answer = new string('z', 5000),
            Actions = { new WingmanAction { Tool = "apply_cooling_preset", Ok = true } },
        };

        var turn = Assert.Single(WingmanPrompt.BuildContext(new[] { ex }));

        Assert.EndsWith("[actions: apply_cooling_preset ok]", turn.Answer);
        Assert.True(turn.Answer.Length < 400);
    }

    [Theory]
    [InlineData("claude-haiku-5-5", 100_000, 100_000, 0, 0, 0, 0.06)]
    [InlineData("claude-sonnet-5-5", 1_000_000, 1_000_000, 1_000_000, 0, 0, 12.10)]
    [InlineData("claude-sonnet-5-5", 0, 0, 0, 1_000_000, 0, 2.50)]
    [InlineData("claude-sonnet-5-5", 0, 0, 0, 1_000_000, 1_000_000, 4.00)]
    [InlineData("claude-opus-5-5", 500_000, 100_000, 0, 0, 0, 4.00)]
    [InlineData("claude-opus-5-5", 0, 0, 0, 1_000_000, 400_000, 6.20)]
    [InlineData("claude-sonnet-5", 0, 0, 1_000_000, 0, 0, 0.20)]
    [InlineData("claude-opus-5", 1_000_000, 1_000_000, 1_000_000, 1_000_000, 1_000_000, 40.50)]
    [InlineData("claude-haiku-4-5", 1_000_000, 1_000_000, 0, 0, 0, 6.00)]
    [InlineData("claude-fable-5-1", 1_000_000, 0, 1_000_000, 1_000_000, 0, 22.75)]
    [InlineData("claude-haiku-5-5", 50_000, 0, 50_000, 0, 0, 0.0055)]
    public void Pricing_follows_the_per_million_table(string model, long inTok, long outTok, long cacheRead, long cacheWrite, long cacheWrite1h, double expected)
    {
        var usage = new WingmanUsage { InputTokens = inTok, OutputTokens = outTok, CacheReadTokens = cacheRead, CacheWriteTokens = cacheWrite, CacheWrite1hTokens = cacheWrite1h };

        Assert.Equal(expected, WingmanPricing.CostUsd(model, usage)!.Value, 6);
    }

    [Theory]
    [InlineData("qwen3.5:4b")]
    [InlineData("claude-future-9")]
    public void Pricing_is_null_for_an_unknown_model(string model)
    {
        Assert.Null(WingmanPricing.CostUsd(model, new WingmanUsage { InputTokens = 9_999, OutputTokens = 9_999 }));
    }

    [Fact]
    public void Pricing_matches_the_measured_haiku_ask()
    {
        var usage = new WingmanUsage { InputTokens = 6, CacheReadTokens = 40_335, CacheWriteTokens = 9_447, OutputTokens = 783 };

        Assert.Equal(0.0020, WingmanPricing.CostUsd("claude-haiku-5-5", usage)!.Value, 4);
    }

    [Fact]
    public void Haiku_5_5_long_prompt_tier_counts_cache_tokens_and_applies_per_request()
    {
        var shortReq = new WingmanUsage { InputTokens = 1_000, CacheReadTokens = 99_000, OutputTokens = 1_000 };
        var longReq = new WingmanUsage { InputTokens = 1_000, CacheReadTokens = 99_001, OutputTokens = 1_000 };

        Assert.Equal(0.0001 + 0.00099 + 0.0005, WingmanPricing.CostUsd("claude-haiku-5-5", shortReq)!.Value, 8);
        Assert.Equal(0.0005 + 0.00495005 + 0.0025, WingmanPricing.CostUsd("claude-haiku-5-5", longReq)!.Value, 8);

        var total = new WingmanUsage
        {
            InputTokens = 2_000, CacheReadTokens = 198_001, OutputTokens = 2_000,
            Requests = new() { shortReq, longReq },
        };
        var perRequest = WingmanPricing.CostUsd("claude-haiku-5-5", shortReq)!.Value + WingmanPricing.CostUsd("claude-haiku-5-5", longReq)!.Value;

        Assert.Equal(perRequest, WingmanPricing.CostUsd("claude-haiku-5-5", total)!.Value, 8);
    }

    [Fact]
    public void Stored_usage_without_the_new_fields_still_loads()
    {
        var usage = System.Text.Json.JsonSerializer.Deserialize("""{"inputTokens":5,"outputTokens":6,"cacheReadTokens":7,"cacheWriteTokens":8,"costUsd":0.1}""", Nexus.Service.Serialization.AppJsonContext.Default.WingmanUsage)!;

        Assert.Equal(8, usage.CacheWriteTokens);
        Assert.Equal(0, usage.CacheWrite1hTokens);
        Assert.Null(usage.ProviderCostUsd);
    }

    [Fact]
    public async Task Status_pending_is_set_while_a_job_runs_and_cleared_when_it_finishes()
    {
        var gate = new TaskCompletionSource();
        var provider = new FakeProvider("ollama", "m") { Gate = gate.Task };
        var service = NewService(NewStore(), provider);
        Assert.Null((await service.GetStatusAsync()).Pending);

        var running = service.AskAsync(" fix my fans ", CancellationToken.None);
        await provider.Started.Task;
        var pending = (await service.GetStatusAsync()).Pending;
        gate.SetResult();
        await running;

        Assert.Equal("fix my fans", pending!.Question);
        Assert.True(pending.StartedAt <= DateTimeOffset.UtcNow);
        Assert.Null((await service.GetStatusAsync()).Pending);
        Assert.Single(service.Stream.Page(10, null).Exchanges);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Status_pending_clears_after_a_provider_error_or_throw(bool throws)
    {
        var provider = new FakeProvider("ollama", "m") { Throw = throws, Result = new WingmanJobResult { Error = "The assistant timed out." } };
        var service = NewService(NewStore(), provider);

        var outcome = await service.AskAsync("hi", CancellationToken.None);

        Assert.NotNull(outcome.Exchange!.Error);
        Assert.Null((await service.GetStatusAsync()).Pending);
        Assert.False((await service.GetStatusAsync()).Busy);
    }

    [Fact]
    public async Task Ask_parses_the_options_block_into_options_and_strips_it_from_the_answer()
    {
        var provider = new FakeProvider("ollama", "m")
        {
            Result = new WingmanJobResult
            {
                Answer = "Fans are loud.\n<options>[{\"label\":\"Quieter curve\",\"prompt\":\"Apply a quieter curve\"}]</options>",
            },
        };
        var service = NewService(NewStore(), provider);

        var ex = (await service.AskAsync("hi", CancellationToken.None)).Exchange!;

        Assert.Equal("Fans are loud.", ex.Answer);
        var o = Assert.Single(ex.Options);
        Assert.Equal("Quieter curve", o.Label);
        Assert.Equal("Apply a quieter curve", o.Prompt);
    }

    [Fact]
    public void Options_extraction_handles_valid_malformed_overflow_and_absent_blocks()
    {
        var valid = WingmanPrompt.ExtractOptions("Done. <options>[{\"label\":\"A\",\"prompt\":\"pa\"},{\"label\":\"B\",\"prompt\":\"pb\"}]</options>  ");
        Assert.Equal("Done.", valid.Answer);
        Assert.Equal(new[] { "A", "B" }, valid.Options.Select(o => o.Label).ToArray());

        var many = string.Join(",", Enumerable.Range(1, 7).Select(i => $"{{\"label\":\"L{i}\",\"prompt\":\"p{i}\"}}"));
        var capped = WingmanPrompt.ExtractOptions($"x <options>[{many}]</options>");
        Assert.Equal(WingmanPrompt.MaxOptions, capped.Options.Count);
        Assert.Equal("L1", capped.Options[0].Label);

        foreach (var bad in new[] { "<options>not json</options>", "<options>[{\"label\":\"A\"}]</options>", "<options>{\"label\":\"A\"}</options>", "<options>[{\"label\":\"\",\"prompt\":\"p\"}]</options>" })
        {
            var r = WingmanPrompt.ExtractOptions("Keep this. " + bad);
            Assert.Equal("Keep this.", r.Answer);
            Assert.Empty(r.Options);
        }

        var plain = WingmanPrompt.ExtractOptions("No block here.");
        Assert.Equal("No block here.", plain.Answer);
        Assert.Empty(plain.Options);

        var notTrailing = WingmanPrompt.ExtractOptions("a <options>[]</options> then more");
        Assert.Equal("a <options>[]</options> then more", notTrailing.Answer);

        var longLabel = WingmanPrompt.ExtractOptions($"x <options>[{{\"label\":\"{new string('z', 200)}\",\"prompt\":\"p\"}}]</options>");
        Assert.True(longLabel.Options[0].Label.Length <= 40);
    }

    [Fact]
    public void A_valid_open_option_is_parsed_with_no_prompt()
    {
        var r = WingmanPrompt.ExtractOptions("Try the studio. <options>[{\"label\":\"Open studio\",\"open\":\"lighting.studio\"},{\"label\":\"Temps\",\"prompt\":\"Show temps\"}]</options>");

        Assert.Equal("Try the studio.", r.Answer);
        Assert.Equal(2, r.Options.Count);
        Assert.Equal("lighting.studio", r.Options[0].Open);
        Assert.Null(r.Options[0].Prompt);
        Assert.Null(r.Options[1].Open);
        Assert.Equal("Show temps", r.Options[1].Prompt);
    }

    [Fact]
    public void An_unknown_open_id_drops_only_that_option()
    {
        var r = WingmanPrompt.ExtractOptions("x <options>[{\"label\":\"A\",\"prompt\":\"pa\"},{\"label\":\"B\",\"open\":\"http://evil\"},{\"label\":\"C\",\"open\":\"cooling\"}]</options>");

        Assert.Equal(new[] { "A", "C" }, r.Options.Select(o => o.Label).ToArray());
    }

    [Theory]
    [InlineData("{\"label\":\"B\"}")]
    [InlineData("{\"label\":\"B\",\"open\":\"\"}")]
    [InlineData("{\"label\":\"B\",\"open\":5}")]
    public void An_option_with_neither_a_prompt_nor_a_known_open_is_dropped_and_the_others_kept(string bad)
    {
        var r = WingmanPrompt.ExtractOptions("x <options>[{\"label\":\"A\",\"prompt\":\"pa\"}," + bad + "]</options>");

        Assert.Equal("x", r.Answer);
        Assert.Equal("A", Assert.Single(r.Options).Label);
    }

    [Fact]
    public void An_option_naming_a_known_place_navigates_even_when_it_also_carries_a_prompt_and_ignores_id_case()
    {
        var r = WingmanPrompt.ExtractOptions("x <options>[{\"label\":\"Open Cooling\",\"prompt\":\"Open cooling\",\"open\":\"Cooling\"},{\"label\":\"Temps\",\"prompt\":\"p\",\"open\":\"nowhere\"}]</options>");

        Assert.Equal("cooling", r.Options[0].Open);
        Assert.Null(r.Options[0].Prompt);
        Assert.Equal("p", r.Options[1].Prompt);
        Assert.Null(r.Options[1].Open);
    }

    [Fact]
    public void The_system_prompt_requires_open_for_choices_that_name_a_place()
    {
        Assert.Contains("Always use open, never prompt", WingmanPrompt.System);
    }

    [Fact]
    public void The_open_options_serialize_and_round_trip_through_the_wire_and_persistence_contexts()
    {
        var exchange = new WingmanExchange { Id = "e", Options = { new WingmanOption { Label = "L", Open = "cooling" }, new WingmanOption { Label = "P", Prompt = "go" } } };

        var wire = System.Text.Json.JsonSerializer.Serialize(new WingmanAskResponse { Exchange = exchange }, Nexus.Service.Serialization.AppJsonContext.Default.WingmanAskResponse);
        Assert.Contains("{\"label\":\"L\",\"open\":\"cooling\"}", wire);
        Assert.Contains("{\"label\":\"P\",\"prompt\":\"go\"}", wire);

        var persisted = System.Text.Json.JsonSerializer.Serialize(
            new List<WingmanExchange> { exchange }, Nexus.Service.Serialization.PersistenceJsonContext.Default.ListWingmanExchange);
        var back = System.Text.Json.JsonSerializer.Deserialize(persisted, Nexus.Service.Serialization.PersistenceJsonContext.Default.ListWingmanExchange)!;
        Assert.Equal("cooling", back[0].Options[0].Open);
        Assert.Equal("go", back[0].Options[1].Prompt);
    }

    [Fact]
    public void The_system_prompt_lists_every_open_destination_and_the_scope_line()
    {
        foreach (var id in WingmanPrompt.OpenDestinations)
        {
            Assert.Contains(id, WingmanPrompt.System);
        }
        Assert.Contains("Only help with this PC and Nexus; decline anything else in one sentence.", WingmanPrompt.System);
    }

    [Fact]
    public void The_system_prompt_stays_within_its_size_budget_and_teaches_the_options_format()
    {
        Assert.True(WingmanPrompt.System.Length <= WingmanPrompt.MaxSystemPromptChars, $"{WingmanPrompt.System.Length} chars");
        Assert.Contains("<options>", WingmanPrompt.System);
        Assert.DoesNotContain("\u2014", WingmanPrompt.System);
    }

    private sealed class NullAudit : IMcpAuditSink
    {
        public void Record(McpAuditEntry entry)
        {
        }
    }

    private sealed class FakeProvider : IWingmanProvider
    {
        public FakeProvider(string id, string defaultModel)
        {
            Id = id;
            DefaultModel = defaultModel;
            Models = new[] { new WingmanModelDto { Id = defaultModel, Label = defaultModel } };
        }

        public string Id { get; }
        public string Label => Id;
        public bool Available { get; set; } = true;
        public bool IsAvailable => Available;
        public bool Authoring { get; set; }
        public bool SupportsAuthoring => Authoring;
        public string DefaultModel { get; }
        public IReadOnlyList<WingmanModelDto> Models { get; }
        public WingmanJobResult Result { get; set; } = new() { Answer = "ok" };
        public Task? Gate { get; set; }
        public bool Throw { get; set; }
        public bool WaitForCancel { get; set; }
        public bool ReturnStoppedOnCancel { get; set; }
        public int Calls { get; private set; }
        public WingmanJob? LastJob { get; private set; }
        public TaskCompletionSource Started { get; } = new();

        public async Task<WingmanJobResult> RunAsync(WingmanJob job, CancellationToken ct)
        {
            Calls++;
            LastJob = job;
            Started.TrySetResult();
            if (Throw)
            {
                throw new InvalidOperationException("boom");
            }
            if (Gate is not null)
            {
                await Gate;
            }
            if (WaitForCancel)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException) when (ReturnStoppedOnCancel)
                {
                    Result.Stopped = true;
                    return Result;
                }
            }
            return Result;
        }
    }
}
