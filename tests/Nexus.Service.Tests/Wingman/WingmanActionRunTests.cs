using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp;
using Nexus.Service.Persistence;
using Nexus.Service.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Wingman;

/// <summary>
/// Re-running a stored Actions-panel entry. Layer: WingmanService + McpToolRegistry + the
/// stream store against a fake tool; no HTTP, no real device tools.
/// </summary>
public sealed class WingmanActionRunTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-wingman-run-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private (WingmanService Service, RecordingTool Tool, TestableConfigStore Store) Build(string toolName, bool enabled = true)
    {
        Directory.CreateDirectory(_dir);
        var store = new TestableConfigStore(Path.Combine(_dir, "settings.json"));
        store.Update(s => s.AiIntegration.Enabled = enabled);
        var tool = new RecordingTool { Name = toolName };
        var registry = new McpToolRegistry(new IMcpTool[] { tool }, store, new NullAudit());
        var service = new WingmanService(
            new IWingmanProvider[] { new NoProvider() },
            store, registry, new WingmanStreamStore(Path.Combine(_dir, "stream.json")));
        return (service, tool, store);
    }

    private static string Seed(WingmanService service, string tool, string argsJson, bool ok = true)
    {
        using var doc = JsonDocument.Parse(argsJson);
        var exchange = new WingmanExchange
        {
            Id = Guid.NewGuid().ToString("N"),
            Actions = { new WingmanAction { Tool = tool, Args = doc.RootElement.Clone(), Ok = ok } },
        };
        service.Stream.Append(exchange);
        return exchange.Id;
    }

    [Fact]
    public async Task Run_executes_the_stored_args_and_does_not_touch_the_stream()
    {
        var (service, tool, _) = Build("set_brightness");
        var id = Seed(service, "set_brightness", "{\"level\":42}");

        var outcome = await service.RunActionAsync(id, 0, CancellationToken.None);

        Assert.Equal(WingmanRunKind.Done, outcome.Kind);
        Assert.True(outcome.Ok);
        Assert.Equal("done", outcome.Summary);
        Assert.Equal("{\"level\":42}", Assert.Single(tool.SeenArgs));
        Assert.Single(service.Stream.Page(10, null).Exchanges);
    }

    [Theory]
    [InlineData("nope", 0)]
    [InlineData(null, 5)]
    [InlineData(null, -1)]
    public async Task Unknown_exchange_or_index_is_not_found(string? exchangeId, int index)
    {
        var (service, tool, _) = Build("set_brightness");
        var id = Seed(service, "set_brightness", "{}");

        var outcome = await service.RunActionAsync(exchangeId ?? id, index, CancellationToken.None);

        Assert.Equal(WingmanRunKind.NotFound, outcome.Kind);
        Assert.Empty(tool.SeenArgs);
    }

    [Theory]
    [InlineData("get_system_overview")]
    [InlineData("rm_rf")]
    public async Task A_tool_outside_the_mutating_set_is_not_allowed_and_never_runs(string toolName)
    {
        var (service, tool, _) = Build(toolName);
        var id = Seed(service, toolName, "{}");

        var outcome = await service.RunActionAsync(id, 0, CancellationToken.None);

        Assert.Equal(WingmanRunKind.NotAllowed, outcome.Kind);
        Assert.Empty(tool.SeenArgs);
    }

    [Fact]
    public async Task A_stored_action_that_did_not_succeed_is_not_allowed_and_never_runs()
    {
        var (service, tool, _) = Build("set_brightness");
        var id = Seed(service, "set_brightness", "{\"percent\":40}", ok: false);

        var outcome = await service.RunActionAsync(id, 0, CancellationToken.None);

        Assert.Equal(WingmanRunKind.NotAllowed, outcome.Kind);
        Assert.Empty(tool.SeenArgs);
    }

    [Fact]
    public async Task Disabled_ai_integration_refuses_before_any_lookup_or_run()
    {
        var (service, tool, _) = Build("set_brightness", enabled: false);
        var id = Seed(service, "set_brightness", "{}");

        var outcome = await service.RunActionAsync(id, 0, CancellationToken.None);

        Assert.Equal(WingmanRunKind.Disabled, outcome.Kind);
        Assert.Empty(tool.SeenArgs);
    }

    [Fact]
    public async Task A_run_while_another_run_holds_the_job_lock_is_busy()
    {
        var (service, tool, _) = Build("set_brightness");
        var gate = new TaskCompletionSource();
        tool.Gate = gate.Task;
        var id = Seed(service, "set_brightness", "{}");

        var first = service.RunActionAsync(id, 0, CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (tool.SeenArgs.Count == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the first run never reached the tool");
            await Task.Delay(5);
        }
        var second = await service.RunActionAsync(id, 0, CancellationToken.None);
        gate.SetResult();
        await first;

        Assert.Equal(WingmanRunKind.Busy, second.Kind);
    }

    [Fact]
    public async Task A_consent_refusal_is_reported_as_not_ok_with_its_message()
    {
        var (service, tool, store) = Build("set_brightness");
        store.Update(s => s.AiIntegration.AllowLighting = false);
        var id = Seed(service, "set_brightness", "{}");

        var outcome = await service.RunActionAsync(id, 0, CancellationToken.None);

        Assert.Equal(WingmanRunKind.Done, outcome.Kind);
        Assert.False(outcome.Ok);
        Assert.Empty(tool.SeenArgs);
    }

    private sealed class NoProvider : IWingmanProvider
    {
        public string Id => "ollama";
        public string Label => "x";
        public bool IsAvailable => true;
        public string DefaultModel => "m";
        public IReadOnlyList<WingmanModelDto> Models { get; } = Array.Empty<WingmanModelDto>();
        public Task<WingmanJobResult> RunAsync(WingmanJob job, CancellationToken ct) => Task.FromResult(new WingmanJobResult());
    }

    private sealed class NullAudit : IMcpAuditSink
    {
        public void Record(McpAuditEntry entry) { }
    }

    private sealed class RecordingTool : IMcpTool
    {
        public string Name { get; init; } = "";
        public string Title => "t";
        public string Description => "d";
        public McpCapability Capability => McpCapability.Lighting;
        public bool ReadOnly => false;
        public string InputSchemaJson => "{\"type\":\"object\",\"properties\":{}}";
        public List<string> SeenArgs { get; } = new();
        public Task? Gate { get; set; }

        public async Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
        {
            SeenArgs.Add(args?.GetRawText() ?? "{}");
            if (Gate is not null)
            {
                await Gate;
            }
            return McpToolExecutionResult.Ok("done");
        }
    }
}
