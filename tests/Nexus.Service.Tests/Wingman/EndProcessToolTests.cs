using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Activity;
using Nexus.Service.Mcp;
using Nexus.Service.Mcp.Tools;
using Nexus.Service.Sockets;
using Nexus.Service.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Wingman;

/// <summary>end_process: the Monitoring End task path behind a confirm the user answers every call.</summary>
public sealed class EndProcessToolTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "nexus-end-process-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private sealed class FakeActions : IProcessActionsProvider
    {
        public bool Available = true;
        public (int Killed, int Failed) KillResult = (2, 0);
        public List<string> Killed = new();
        public bool IsAvailable => Available;

        public Task<(int Killed, int Failed)> KillAsync(string processName)
        {
            Killed.Add(processName);
            return Task.FromResult(KillResult);
        }

        public Task<bool> OpenLocationAsync(string exePath) => Task.FromResult(false);
        public Task<bool> ActivateWindowAsync(int pid) => Task.FromResult(false);
    }

    private sealed class FakeDetail : IProcessDetailProvider
    {
        public ProcessFileDetail GetFileDetail(string path) => new("Chrome Browser", null, null, "unknown", null, null, null);
        public Task<string?> ComputeSha256Async(string path, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class RecordingAudit : IMcpAuditSink
    {
        public List<McpAuditEntry> Entries = new();
        public void Record(McpAuditEntry entry) => Entries.Add(entry);
    }

    private sealed class Rig
    {
        public FakeActions Actions = new();
        public WingmanConfirmGate Gate;
        public EndProcessTool Tool;
        public WingmanAuthoringGate Jobs = new();
        public SemaphoreSlim Opened = new(0);

        public Rig(TimeSpan? timeout = null, params ProcessInfo[] running)
        {
            Gate = new WingmanConfirmGate(() => { if (Gate!.Current is not null) Opened.Release(); }, timeout ?? TimeSpan.FromSeconds(30));
            var processes = new ProcessMonitor(new MultiplexHub());
            processes.SetProcessesForTest(running);
            Tool = new EndProcessTool(processes, Actions, new FakeDetail(), Gate, Jobs);
        }

        /// <summary>Waits for the prompt to open.</summary>
        public async Task<WingmanConfirmRequest> NextPromptAsync()
        {
            Assert.True(await Opened.WaitAsync(TimeSpan.FromSeconds(10)));
            return Assert.IsType<WingmanConfirmRequest>(Gate.Current);
        }
    }

    private static ProcessInfo Chrome(int pid, double mb, double cpu) => new() { Pid = pid, Name = "chrome", MemoryMb = mb, CpuPercent = cpu };

    private static JsonElement Args(string name) => JsonSerializer.SerializeToElement(new { name });

    [Theory]
    [InlineData("Nexus")]
    [InlineData("nexus-overlay")]
    [InlineData("lsass")]
    [InlineData("SVCHOST")]
    public async Task Protected_process_is_refused_without_a_prompt_or_a_kill(string name)
    {
        var rig = new Rig(null, new ProcessInfo { Pid = 4, Name = name, MemoryMb = 50 });

        var result = await rig.Tool.ExecuteAsync(Args(name), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("protected", result.Text);
        Assert.Null(rig.Gate.Current);
        Assert.Equal(0, rig.Opened.CurrentCount);
        Assert.Empty(rig.Actions.Killed);
    }

    [Fact]
    public async Task Missing_name_and_unknown_process_are_errors_without_a_prompt()
    {
        var rig = new Rig(null, Chrome(1, 100, 1));

        Assert.True((await rig.Tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { }), CancellationToken.None)).IsError);
        Assert.True((await rig.Tool.ExecuteAsync(Args("nope"), CancellationToken.None)).IsError);

        Assert.Equal(0, rig.Opened.CurrentCount);
        Assert.Empty(rig.Actions.Killed);
    }

    [Fact]
    public async Task No_user_session_is_an_error_without_a_prompt()
    {
        var rig = new Rig(null, Chrome(1, 100, 1));
        rig.Actions.Available = false;

        var result = await rig.Tool.ExecuteAsync(Args("chrome"), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal(0, rig.Opened.CurrentCount);
    }

    [Fact]
    public async Task Prompt_carries_the_end_process_kind()
    {
        var rig = new Rig(null, Chrome(1, 600, 2));
        var run = rig.Tool.ExecuteAsync(Args("chrome"), CancellationToken.None);

        var prompt = await rig.NextPromptAsync();

        Assert.Equal("end-process", prompt.Kind);
        rig.Gate.Answer(prompt.Id, approve: false);
        await run;
    }

    [Fact]
    public async Task Declined_confirm_ends_nothing_and_tells_the_model_the_user_declined()
    {
        var rig = new Rig(null, Chrome(1, 600, 2), Chrome(2, 400.04, 1));
        var run = rig.Tool.ExecuteAsync(Args("chrome"), CancellationToken.None);

        var prompt = await rig.NextPromptAsync();
        Assert.True(rig.Gate.Answer(prompt.Id, approve: false));
        var result = await run;

        Assert.True(result.IsError);
        Assert.Contains("user declined", result.Text);
        Assert.Empty(rig.Actions.Killed);
        Assert.Null(rig.Gate.Current);
    }

    [Fact]
    public async Task Approved_confirm_ends_the_process_and_the_prompt_names_app_and_usage()
    {
        var rig = new Rig(null, Chrome(1, 600, 2), Chrome(2, 400, 1.5));
        var run = rig.Tool.ExecuteAsync(Args("chrome"), CancellationToken.None);

        var prompt = await rig.NextPromptAsync();
        Assert.Equal("chrome", prompt.Name);
        Assert.Equal("Chrome Browser", prompt.DisplayName);
        Assert.Equal(2, prompt.Instances);
        Assert.Equal(1000, prompt.MemoryMb);
        Assert.Equal(3.5, prompt.CpuPercent);
        Assert.Empty(rig.Actions.Killed);

        Assert.True(rig.Gate.Answer(prompt.Id, approve: true));
        var result = await run;

        Assert.False(result.IsError);
        Assert.Equal("chrome", Assert.Single(rig.Actions.Killed));
        using var doc = JsonDocument.Parse(result.Text);
        Assert.Equal(2, doc.RootElement.GetProperty("ended").GetInt32());
    }

    [Fact]
    public async Task Every_call_prompts_again()
    {
        var rig = new Rig(null, Chrome(1, 600, 2));
        for (var i = 0; i < 2; i++)
        {
            var run = rig.Tool.ExecuteAsync(Args("chrome"), CancellationToken.None);
            var prompt = await rig.NextPromptAsync();
            rig.Gate.Answer(prompt.Id, approve: true);
            await run;
        }

        Assert.Equal(2, rig.Actions.Killed.Count);
    }

    [Fact]
    public async Task No_answer_in_time_counts_as_declined()
    {
        var rig = new Rig(TimeSpan.FromMilliseconds(50), Chrome(1, 600, 2));

        var result = await rig.Tool.ExecuteAsync(Args("chrome"), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("counts as declined", result.Text);
        Assert.Empty(rig.Actions.Killed);
        Assert.Null(rig.Gate.Current);
    }

    [Fact]
    public async Task A_stopped_ask_closes_the_prompt_and_ends_nothing()
    {
        var rig = new Rig(null, Chrome(1, 600, 2));
        using var cts = new CancellationTokenSource();
        var run = rig.Tool.ExecuteAsync(Args("chrome"), cts.Token);
        await rig.NextPromptAsync();

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Empty(rig.Actions.Killed);
        Assert.Null(rig.Gate.Current);
    }

    [Fact]
    public async Task A_stale_or_wrong_answer_does_not_decide_the_open_prompt()
    {
        var rig = new Rig(null, Chrome(1, 600, 2));
        var run = rig.Tool.ExecuteAsync(Args("chrome"), CancellationToken.None);
        var prompt = await rig.NextPromptAsync();

        Assert.False(rig.Gate.Answer("not-the-id", approve: true));
        Assert.Empty(rig.Actions.Killed);
        Assert.True(rig.Gate.Answer(prompt.Id, approve: false));
        await run;
        Assert.False(rig.Gate.Answer(prompt.Id, approve: true));
    }

    [Fact]
    public async Task A_decline_is_audited_through_the_registry_and_never_bypasses_it()
    {
        var rig = new Rig(null, Chrome(1, 600, 2));
        var audit = new RecordingAudit();
        var store = new TestableConfigStore(Path.Combine(_tempDir, "settings.json"));
        var registry = new McpToolRegistry(new IMcpTool[] { rig.Tool }, store, audit);
        var run = registry.CallAsync(rig.Tool, Args("chrome"), CancellationToken.None);
        var prompt = await rig.NextPromptAsync();

        rig.Gate.Answer(prompt.Id, approve: false);
        var result = await run;

        Assert.True(result.IsError);
        var entry = Assert.Single(audit.Entries);
        Assert.Equal("end_process", entry.ToolName);
        Assert.False(entry.Success);
        Assert.Contains("declined", entry.ErrorText);
    }

    [Fact]
    public void The_tool_is_wingman_only_and_macos_session_processes_are_protected()
    {
        Assert.IsAssignableFrom<IWingmanOnlyTool>(new Rig().Tool);
        Assert.True(ProcessActionGuards.IsDenylisted("WindowServer"));
        Assert.True(ProcessActionGuards.IsDenylisted("loginwindow"));
    }

    [Fact]
    public void Over_http_only_the_running_jobs_token_reaches_the_tool()
    {
        var rig = new Rig();
        Assert.False(rig.Tool.AcceptsToken(null));
        Assert.False(rig.Tool.AcceptsToken("guess"));

        var token = rig.Jobs.Open();

        Assert.True(rig.Tool.AcceptsToken(token));
        Assert.False(rig.Tool.AcceptsToken("guess"));
        rig.Jobs.Close();
        Assert.False(rig.Tool.AcceptsToken(token));
    }

    [Fact]
    public async Task A_second_caller_waiting_behind_an_open_prompt_times_out_instead_of_queueing_forever()
    {
        var rig = new Rig(TimeSpan.FromMilliseconds(100), Chrome(1, 600, 2));
        var first = rig.Tool.ExecuteAsync(Args("chrome"), CancellationToken.None);
        await rig.NextPromptAsync();

        var second = await rig.Tool.ExecuteAsync(Args("chrome"), CancellationToken.None);

        Assert.True(second.IsError);
        await first;
        Assert.Empty(rig.Actions.Killed);
    }

    [Fact]
    public void Wingman_advertises_end_process_and_it_is_a_write_tool()
    {
        Assert.Contains("end_process", WingmanToolScope.Names);
        Assert.DoesNotContain("end_process", WingmanService.RerunnableTools);
        var rig = new Rig();
        Assert.False(rig.Tool.ReadOnly);
        Assert.Contains("get_top_apps", WingmanToolScope.DescriptionFor(rig.Tool));
    }

    [Fact]
    public void Wingman_prompt_no_longer_claims_it_cannot_close_apps()
    {
        Assert.Contains("end_process", WingmanPrompt.System);
        Assert.Contains("Close apps via end_process", WingmanPrompt.System);
    }
}
