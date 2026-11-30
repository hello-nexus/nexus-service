using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp;
using Nexus.Service.Mcp.Assistant;
using Nexus.Service.Wingman;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Sockets;
using Nexus.Service.Tests.Mcp;
using Xunit;

namespace Nexus.Service.Tests.Wingman;

/// <summary>Live end-to-end check of the agentic loop against a real Ollama
/// runtime and a real model. Excluded from the default suite (Manual) because
/// it needs a running Ollama on the default port with a tool-capable model.
/// Run with an Ollama serving qwen3.5:0.8b on 127.0.0.1:11434:
///   dotnet test --filter "FullyQualifiedName~OllamaWingmanProviderLive"
/// The model tag is overridable via OLLAMA_LIVE_MODEL.</summary>
[Trait("Category", "Manual")]
public class OllamaWingmanProviderLiveTests
{
    [Fact]
    public async Task Real_model_drives_a_real_mcp_tool_and_answers()
    {
        var model = Environment.GetEnvironmentVariable("OLLAMA_LIVE_MODEL") ?? "qwen3.5:0.8b";
        var tempDir = Path.Combine(Path.GetTempPath(), "nexus-assistant-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var store = new TestableConfigStore(Path.Combine(tempDir, "settings.json"));
        store.Update(s =>
        {
            s.AiIntegration.Enabled = true;
            s.AiIntegration.AssistantActiveModel = model;
        });

        var hub = new MultiplexHub();
        var runtime = new OllamaRuntimeManager(
            http, new SystemOllamaProcessHost(), port => new OllamaClient(http, port),
            store, hub, tempDir, testHost: false);

        // Attach to the already-running Ollama on the default port.
        runtime.AttachRunningClientForTest(new OllamaClient(http, OllamaRuntimeManager.DefaultPort));
        Assert.True(runtime.State == AssistantRuntimeState.Running,
            $"No running Ollama detected on the default port (state={runtime.State}). Start one and pull {model}.");

        var tools = McpTestHarness.BuildRealTools(store, out var sensors, out _);
        sensors.Cpu = new List<HardwareSensor>
        {
            new() { Id = "cpu/temp", Name = "CPU Package", Type = "Temperature", Value = 58f, Units = "C" },
        };
        var registry = new McpToolRegistry(tools, store, new LoggingMcpAuditSink());
        var provider = new OllamaWingmanProvider(runtime, store);

        var outcome = await provider.RunAsync(
            new WingmanJob("What is my CPU temperature right now? Use a tool to find out.", WingmanPrompt.System,
                Array.Empty<WingmanTurn>(), model, "medium", registry),
            CancellationToken.None);

        Assert.Null(outcome.Error);
        Assert.NotEmpty(outcome.Actions);
        Assert.False(string.IsNullOrWhiteSpace(outcome.Answer));
    }
}
