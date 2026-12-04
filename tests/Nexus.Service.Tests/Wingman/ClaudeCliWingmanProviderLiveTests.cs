using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Tests.Mcp;
using Nexus.Service.Wingman;
using Xunit;
using Xunit.Abstractions;

namespace Nexus.Service.Tests.Wingman;

/// <summary>Manual: spends real tokens on the developer's Claude subscription.
/// Real claude CLI -> real MCP listener on an ephemeral loopback port -> real
/// MCP tools over stub hardware, in a temp store. Run with:
///   dotnet test --filter "FullyQualifiedName~ClaudeCliWingmanProviderLive"</summary>
[Trait("Category", "Manual")]
public class ClaudeCliWingmanProviderLiveTests
{
    private readonly ITestOutputHelper _out;

    public ClaudeCliWingmanProviderLiveTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public async Task Real_cli_reads_a_sensor_and_changes_brightness_through_the_nexus_mcp_server()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nexus-wingman-cli-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var store = new TestableConfigStore(Path.Combine(dir, "settings.json"));
        store.Update(s =>
        {
            s.AiIntegration.Port = 0;
            s.AiIntegration.Enabled = true;
            s.AiIntegration.Token = "live-test-token";
            s.AiIntegration.AllowCooling = false;
        });

        var tools = McpTestHarness.BuildRealTools(store, out var sensors, out _);
        sensors.Cpu = new List<HardwareSensor>
        {
            new() { Id = "cpu/temp", Name = "CPU Package", Type = "Temperature", Value = 58f, Units = "C" },
        };
        var registry = new McpToolRegistry(tools, store, new LoggingMcpAuditSink());
        await using var host = new McpServerHost(store, registry);
        await host.ApplyConfiguredStateAsync();
        var provider = new ClaudeCliWingmanProvider(host, registry, store);
        var before = System.Text.Json.JsonSerializer.Serialize(store.Load().AiIntegration, new System.Text.Json.JsonSerializerOptions { IncludeFields = true });
        Assert.True(provider.IsAvailable, "claude CLI not on PATH");

        var job = new WingmanJob(
            "What is my CPU package temperature right now? Then set lighting brightness to 40 percent.",
            WingmanPrompt.System, Array.Empty<WingmanTurn>(), "claude-haiku-5-5", "low", registry);
        var result = await provider.RunAsync(job, CancellationToken.None);

        _out.WriteLine("answer: " + result.Answer);
        _out.WriteLine("error: " + result.Error);
        foreach (var a in result.Actions)
        {
            _out.WriteLine($"action: {a.Tool} {a.Args.GetRawText()} ok={a.Ok} {a.Summary}");
        }
        _out.WriteLine($"usage: in={result.Usage?.InputTokens} out={result.Usage?.OutputTokens} cr={result.Usage?.CacheReadTokens} cw={result.Usage?.CacheWriteTokens} cost={result.Usage?.CostUsd}");

        Assert.Null(result.Error);
        Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(store.Load().AiIntegration, new System.Text.Json.JsonSerializerOptions { IncludeFields = true }));
        Assert.True(host.Running);
        Assert.Contains(result.Actions, a => a.Tool == "get_sensors" || a.Tool == "get_system_overview");
        Assert.NotNull(result.Usage);
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}
