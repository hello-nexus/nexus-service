using System.Linq;
using Nexus.Service.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Wingman;

public sealed class ClaudeStreamParserTests
{
    private static readonly string[] Stream =
    {
        """{"type":"system","subtype":"init","tools":["mcp__nexus__set_brightness"]}""",
        """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t1","name":"mcp__nexus__set_brightness","input":{"percent":40}}]}}""",
        """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t1","name":"mcp__nexus__set_brightness","input":{"percent":40}}]}}""",
        """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t1","content":"{\"percent\":40}"}]}}""",
        """{"type":"assistant","message":{"content":[{"type":"text","text":"Brightness is 40%."}]}}""",
        """{"type":"rate_limit_event"}""",
        """{"type":"result","subtype":"success","is_error":false,"result":"Brightness is 40%.","total_cost_usd":0.001,"usage":{"input_tokens":4,"output_tokens":206,"cache_read_input_tokens":4536,"cache_creation_input_tokens":4997}}""",
    };

    [Fact]
    public void Maps_tool_calls_answer_and_usage_and_dedupes_repeated_tool_use_blocks()
    {
        var r = ClaudeStreamParser.Parse(Stream);

        Assert.Null(r.Error);
        Assert.Equal("Brightness is 40%.", r.Answer);
        var a = Assert.Single(r.Actions);
        Assert.Equal("set_brightness", a.Tool);
        Assert.True(a.Ok);
        Assert.Equal("""{"percent":40}""", a.Args.GetRawText());
        Assert.Equal("""{"percent":40}""", a.Summary);
        Assert.Equal(4, r.Usage!.InputTokens);
        Assert.Equal(206, r.Usage.OutputTokens);
        Assert.Equal(4536, r.Usage.CacheReadTokens);
        Assert.Equal(4997, r.Usage.CacheWriteTokens);
        Assert.Equal(0.001, r.Usage.ProviderCostUsd);
        Assert.Equal(0, r.Usage.CostUsd);
    }

    [Fact]
    public void Usage_is_summed_per_request_deduped_by_message_id_with_the_cache_write_split()
    {
        var lines = new[]
        {
            """{"type":"assistant","message":{"id":"msg_a","usage":{"input_tokens":2,"cache_creation_input_tokens":1000,"cache_read_input_tokens":0,"cache_creation":{"ephemeral_5m_input_tokens":400,"ephemeral_1h_input_tokens":600},"output_tokens":4}},"content":[]}""",
            """{"type":"assistant","message":{"id":"msg_a","usage":{"input_tokens":2,"cache_creation_input_tokens":1000,"cache_read_input_tokens":0,"cache_creation":{"ephemeral_5m_input_tokens":400,"ephemeral_1h_input_tokens":600},"output_tokens":30},"content":[]}}""",
            """{"type":"assistant","message":{"id":"msg_b","usage":{"input_tokens":3,"cache_creation_input_tokens":50,"cache_read_input_tokens":1000,"cache_creation":{"ephemeral_5m_input_tokens":50,"ephemeral_1h_input_tokens":0},"output_tokens":10},"content":[]}}""",
            """{"type":"result","subtype":"success","is_error":false,"result":"ok","total_cost_usd":0.5,"usage":{"input_tokens":5,"output_tokens":45,"cache_read_input_tokens":1000,"cache_creation_input_tokens":1050}}""",
        };

        var u = ClaudeStreamParser.Parse(lines).Usage!;

        Assert.Equal(3, u.Requests!.Count);
        Assert.Equal(5, u.InputTokens);
        Assert.Equal(1000, u.CacheReadTokens);
        Assert.Equal(1050, u.CacheWriteTokens);
        Assert.Equal(600, u.CacheWrite1hTokens);
        Assert.Equal(45, u.OutputTokens);
        Assert.Equal(0.5, u.ProviderCostUsd);
        Assert.Equal(30, u.Requests[0].OutputTokens);
        Assert.Equal(10, u.Requests[1].OutputTokens);
        Assert.Equal(5, u.Requests[2].OutputTokens);
        Assert.Equal(0, u.Requests[2].InputTokens);
    }

    [Fact]
    public void A_tool_error_marks_the_action_failed()
    {
        var lines = Stream.ToList();
        lines[3] = """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t1","is_error":true,"content":[{"type":"text","text":"cooling control is off"}]}]}}""";

        var r = ClaudeStreamParser.Parse(lines);

        Assert.False(r.Actions[0].Ok);
        Assert.Equal("cooling control is off", r.Actions[0].Summary);
    }

    [Fact]
    public void An_error_result_becomes_an_error_with_no_answer()
    {
        var r = ClaudeStreamParser.Parse(new[] { """{"type":"result","subtype":"error_max_budget_usd","is_error":true,"result":"","total_cost_usd":0.5}""" });

        Assert.NotNull(r.Error);
        Assert.Equal("", r.Answer);
    }

    [Fact]
    public void A_stream_with_no_result_event_is_an_error()
    {
        Assert.NotNull(ClaudeStreamParser.Parse(new[] { """{"type":"system"}""", "not json" }).Error);
    }

    [Fact]
    public void The_cli_is_pointed_at_the_wingman_scoped_endpoint_and_the_prompt_carries_the_snapshot()
    {
        Assert.Contains("\"url\":\"http://127.0.0.1:9420/mcp/wingman\"", ClaudeCliWingmanProvider.BuildMcpConfig(9420, "tok"));
        var job = new WingmanJob("how hot?", "SYS", Array.Empty<WingmanTurn>(), "claude-haiku-5-5", "low", null!, "CPU 60 C");
        Assert.Equal("PC snapshot:\nCPU 60 C\n\nRequest: how hot?", ClaudeCliWingmanProvider.BuildPrompt(job));
    }

    [Fact]
    public void Args_lock_down_tools_settings_and_allow_only_nexus_mcp_tools()
    {
        var job = new WingmanJob("q", "SYS", new[] { new WingmanTurn("a", "b") }, "claude-haiku-5-5", "low", null!);

        var args = ClaudeCliWingmanProvider.BuildArgs(job, "/x/mcp.json", "/x/sys.txt", new[] { "get_sensors", "set_brightness" });

        Assert.Equal("", args[args.ToList().IndexOf("--tools") + 1]);
        Assert.Equal("", args[args.ToList().IndexOf("--setting-sources") + 1]);
        Assert.Contains("--strict-mcp-config", args);
        Assert.Equal("/x/sys.txt", args[args.ToList().IndexOf("--system-prompt-file") + 1]);
        Assert.DoesNotContain("--system-prompt", args);
        Assert.DoesNotContain("SYS", args);
        Assert.Contains("--verbose", args);
        Assert.Equal("mcp__nexus__get_sensors mcp__nexus__set_brightness", args[args.ToList().IndexOf("--allowedTools") + 1]);
        Assert.DoesNotContain("q", args.Where(a => a == "q"));
        Assert.Contains("Earlier in this conversation", ClaudeCliWingmanProvider.BuildPrompt(job));
        Assert.Equal("-p", args[0]);
        Assert.StartsWith("--", args[1]);
    }

    [Fact]
    public async System.Threading.Tasks.Task Without_a_running_listener_the_provider_is_unavailable_refuses_and_never_writes_settings()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nexus-wm-cli-" + System.Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            var store = new TestableConfigStore(System.IO.Path.Combine(dir, "settings.json"));
            var registry = new Nexus.Service.Mcp.McpToolRegistry(System.Array.Empty<Nexus.Service.Mcp.IMcpTool>(), store, new Nexus.Service.Mcp.LoggingMcpAuditSink());
            await using var host = new Nexus.Service.Mcp.McpServerHost(store, registry);
            var fakeCli = System.IO.Path.Combine(dir, "claude");
            System.IO.File.WriteAllText(fakeCli, "");
            var provider = new ClaudeCliWingmanProvider(host, registry, store, fakeCli);
            var before = store.Load().AiIntegration.Enabled;

            var result = await provider.RunAsync(
                new WingmanJob("q", "SYS", System.Array.Empty<WingmanTurn>(), "claude-haiku-5-5", "low", registry), System.Threading.CancellationToken.None);

            Assert.False(provider.IsAvailable);
            Assert.NotNull(result.Error);
            Assert.Equal(before, store.Load().AiIntegration.Enabled);
                Assert.False(host.Running);
        }
        finally
        {
            try { System.IO.Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task A_cmd_shim_is_refused_with_a_clear_error()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nexus-wm-cli-" + System.Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            var store = new TestableConfigStore(System.IO.Path.Combine(dir, "settings.json"));
            var registry = new Nexus.Service.Mcp.McpToolRegistry(System.Array.Empty<Nexus.Service.Mcp.IMcpTool>(), store, new Nexus.Service.Mcp.LoggingMcpAuditSink());
            await using var host = new Nexus.Service.Mcp.McpServerHost(store, registry);
            var shim = System.IO.Path.Combine(dir, "claude.cmd");
            System.IO.File.WriteAllText(shim, "");
            var provider = new ClaudeCliWingmanProvider(host, registry, store, shim);

            var result = await provider.RunAsync(
                new WingmanJob("q", "SYS", System.Array.Empty<WingmanTurn>(), "claude-haiku-5-5", "low", registry), System.Threading.CancellationToken.None);

            Assert.Contains("claude.cmd", result.Error);
            Assert.False(provider.IsAvailable);
        }
        finally
        {
            try { System.IO.Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task A_cli_that_exits_before_reading_stdin_returns_its_stderr_not_a_broken_pipe()
    {
        if (System.OperatingSystem.IsWindows())
        {
            return;
        }
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nexus-wm-cli-" + System.Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            var store = new TestableConfigStore(System.IO.Path.Combine(dir, "settings.json"));
            store.Update(s =>
            {
                s.AiIntegration.Enabled = true;
                s.AiIntegration.Port = 0;
            });
            var registry = new Nexus.Service.Mcp.McpToolRegistry(System.Array.Empty<Nexus.Service.Mcp.IMcpTool>(), store, new Nexus.Service.Mcp.LoggingMcpAuditSink());
            await using var host = new Nexus.Service.Mcp.McpServerHost(store, registry);
            await host.ApplyConfiguredStateAsync();
            Assert.True(host.Running, host.LastError);
            var fakeCli = System.IO.Path.Combine(dir, "claude");
            System.IO.File.WriteAllText(fakeCli, "#!/bin/sh\necho 'Not logged in' >&2\nexit 1\n");
            System.IO.File.SetUnixFileMode(fakeCli, System.IO.UnixFileMode.UserRead | System.IO.UnixFileMode.UserWrite | System.IO.UnixFileMode.UserExecute);
            var provider = new ClaudeCliWingmanProvider(host, registry, store, fakeCli);
            var bigQuestion = new string('x', 2_000_000); // overflows the pipe buffer so the write meets the exited process

            var result = await provider.RunAsync(
                new WingmanJob(bigQuestion, "SYS", System.Array.Empty<WingmanTurn>(), "claude-haiku-5-5", "low", registry), System.Threading.CancellationToken.None);

            Assert.Contains("Not logged in", result.Error);
            Assert.DoesNotContain("pipe", result.Error, System.StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { System.IO.Directory.Delete(dir, true); } catch { }
        }
    }
}
