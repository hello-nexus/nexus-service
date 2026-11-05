using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Nexus.Service.Persistence;
using Nexus.Service.Mcp.Assistant;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Sockets;
using Nexus.Service.Wingman;

namespace Nexus.Service.Tests.Mcp.Assistant;

/// <summary>
/// Model load/unload, the no-early-select rule during a pull, the Wingman reason
/// codes and the used-memory sensor pick. Layer: OllamaRuntimeManager,
/// OllamaWingmanProvider and the probe's static readers against a fake IOllamaClient;
/// no HTTP, no real Ollama, no real sensors.
/// </summary>
public sealed class OllamaModelLoadTests : IDisposable
{
    private const string Small = AssistantModelCatalog.Gemma4SmallId;
    private const string Qwen = AssistantModelCatalog.Qwen35Id;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-model-load-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private TestableConfigStore NewStore()
    {
        Directory.CreateDirectory(_dir);
        return new TestableConfigStore(Path.Combine(_dir, "settings.json"));
    }

    private OllamaRuntimeManager Running(FakeRuntimeClient client, IConfigStore store, bool attach = true)
    {
        var manager = new OllamaRuntimeManager(
            new HttpClient(new ThrowingHandler()), new ThrowingProcessHost(), _ => client, store, new MultiplexHub(), _dir);
        if (attach)
        {
            manager.AttachRunningClientForTest(client);
        }
        return manager;
    }

    [Fact]
    public async Task Load_evicts_the_other_loaded_model_first_then_warm_loads_the_requested_one()
    {
        var client = new FakeRuntimeClient { Installed = { Small, Qwen }, Loaded = { Qwen } };
        var manager = Running(client, NewStore());

        var result = await manager.LoadModelAsync(Small, CancellationToken.None);

        Assert.Equal(LoadModelResult.Loaded, result);
        Assert.Equal(new[] { "unload:" + Qwen, "load:" + Small }, client.Calls);
        Assert.Equal(new[] { Small }, client.Loaded);
        Assert.Null(manager.BusyKind);
    }

    [Fact]
    public async Task Load_of_the_already_loaded_model_evicts_nothing()
    {
        var client = new FakeRuntimeClient { Installed = { Small }, Loaded = { Small } };

        var result = await Running(client, NewStore()).LoadModelAsync(Small, CancellationToken.None);

        Assert.Equal(LoadModelResult.Loaded, result);
        Assert.Equal(new[] { "load:" + Small }, client.Calls);
    }

    [Fact]
    public async Task Load_of_a_model_that_is_not_installed_touches_nothing()
    {
        var client = new FakeRuntimeClient { Installed = { Qwen }, Loaded = { Qwen } };

        var result = await Running(client, NewStore()).LoadModelAsync(Small, CancellationToken.None);

        Assert.Equal(LoadModelResult.NotInstalled, result);
        Assert.Empty(client.Calls);
        Assert.Equal(new[] { Qwen }, client.Loaded);
    }

    [Fact]
    public async Task Load_without_a_running_runtime_is_reported_and_calls_nothing()
    {
        var client = new FakeRuntimeClient { Installed = { Small } };

        var result = await Running(client, NewStore(), attach: false).LoadModelAsync(Small, CancellationToken.None);

        Assert.Equal(LoadModelResult.RuntimeNotRunning, result);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Load_while_a_pull_holds_the_runtime_is_busy()
    {
        var gate = new TaskCompletionSource();
        var client = new FakeRuntimeClient { Installed = { Small }, PullGate = gate.Task };
        var manager = Running(client, NewStore());
        Assert.Null(manager.StartPull(Qwen));
        await WaitUntilAsync(() => manager.BusyKind == OllamaRuntimeManager.BusyKindPullingModel);

        var result = await manager.LoadModelAsync(Small, CancellationToken.None);

        Assert.Equal(LoadModelResult.Busy, result);
        Assert.Empty(client.Calls);
        gate.SetResult();
        await WaitUntilAsync(() => manager.QueuedPullModel is null);
    }

    [Fact]
    public async Task A_failing_runtime_call_reports_failed_and_releases_the_busy_gate()
    {
        var client = new FakeRuntimeClient { Installed = { Small }, FailLoad = true };
        var manager = Running(client, NewStore());

        Assert.Equal(LoadModelResult.Failed, await manager.LoadModelAsync(Small, CancellationToken.None));
        Assert.Null(manager.BusyKind);
        client.FailLoad = false;
        Assert.Equal(LoadModelResult.Loaded, await manager.LoadModelAsync(Small, CancellationToken.None));
    }

    [Fact]
    public async Task Unload_evicts_every_loaded_model_and_is_a_no_op_when_none_is_loaded()
    {
        var client = new FakeRuntimeClient { Installed = { Small, Qwen }, Loaded = { Small, Qwen } };
        var manager = Running(client, NewStore());

        await manager.UnloadAllModelsAsync(CancellationToken.None);
        Assert.Empty(client.Loaded);
        Assert.Equal(new[] { "unload:" + Small, "unload:" + Qwen }, client.Calls);

        client.Calls.Clear();
        await manager.UnloadAllModelsAsync(CancellationToken.None);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Shutdown_evicts_every_loaded_model_before_the_runtime_goes_away()
    {
        var client = new FakeRuntimeClient { Loaded = { Small, Qwen } };
        var manager = Running(client, NewStore());

        manager.StopChildForShutdown();

        Assert.Empty(client.Loaded);
        Assert.Equal(new[] { "unload:" + Small, "unload:" + Qwen }, client.Calls);

        client.Loaded.Add(Small);
        client.Calls.Clear();
        await manager.StopAsync(CancellationToken.None);
        Assert.Equal(new[] { "unload:" + Small }, client.Calls);
    }

    [Fact]
    public void Shutdown_with_nothing_loaded_or_no_runtime_does_nothing()
    {
        var client = new FakeRuntimeClient();
        Running(client, NewStore()).StopChildForShutdown();
        Running(client, NewStore(), attach: false).StopChildForShutdown();

        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Loaded_listing_reports_only_catalog_models()
    {
        var client = new FakeRuntimeClient { Loaded = { "someone-elses-model:7b", Small } };

        var loaded = await Running(client, NewStore()).ListLoadedCatalogModelsAsync(CancellationToken.None);

        Assert.Equal(new[] { Small }, loaded.Select(OllamaRuntimeManager.LoadedId).ToArray());
    }

    [Fact]
    public async Task The_pulled_model_is_not_selected_until_the_pull_finishes()
    {
        var gate = new TaskCompletionSource();
        var client = new FakeRuntimeClient { PullGate = gate.Task };
        var store = NewStore();
        var manager = Running(client, store);

        Assert.Null(manager.StartPull(Small));
        await WaitUntilAsync(() => manager.BusyKind == OllamaRuntimeManager.BusyKindPullingModel);

        var during = store.Load().AiIntegration;
        Assert.Equal("", during.AssistantActiveModel);
        Assert.Equal("", during.WingmanModel);
        Assert.Equal("", during.WingmanProvider);

        client.Installed.Add(Small);
        gate.SetResult();
        await WaitUntilAsync(() => manager.QueuedPullModel is null);

        var after = store.Load().AiIntegration;
        Assert.Equal(Small, after.AssistantActiveModel);
        Assert.Equal(Small, after.WingmanModel);
        Assert.Equal("ollama", after.WingmanProvider);
    }

    [Fact]
    public async Task A_failed_pull_selects_nothing()
    {
        var client = new FakeRuntimeClient { FailPull = true };
        var store = NewStore();
        var manager = Running(client, store);

        Assert.Null(manager.StartPull(Small));
        await WaitUntilAsync(() => manager.QueuedPullModel is null);

        Assert.Equal("", store.Load().AiIntegration.AssistantActiveModel);
        Assert.NotNull(manager.PullError);
    }

    [Fact]
    public async Task Reason_is_runtime_not_installed_without_a_runtime()
    {
        var store = NewStore();
        var manager = Running(new FakeRuntimeClient(), store, attach: false);
        var provider = new OllamaWingmanProvider(manager, store);

        Assert.Equal(WingmanReasons.RuntimeNotInstalled, await provider.UnavailableReasonAsync(Small, CancellationToken.None));
    }

    [Fact]
    public async Task Reason_is_no_model_then_model_downloading_then_null_as_the_model_arrives()
    {
        var gate = new TaskCompletionSource();
        var client = new FakeRuntimeClient { PullGate = gate.Task };
        var store = NewStore();
        var manager = Running(client, store);
        var provider = new OllamaWingmanProvider(manager, store);

        Assert.Equal(WingmanReasons.NoModel, await provider.UnavailableReasonAsync(Small, CancellationToken.None));

        Assert.Null(manager.StartPull(Small));
        Assert.Equal(WingmanReasons.ModelDownloading, await provider.UnavailableReasonAsync(Small, CancellationToken.None));
        await WaitUntilAsync(() => manager.BusyKind == OllamaRuntimeManager.BusyKindPullingModel);
        Assert.Equal(WingmanReasons.ModelDownloading, await provider.UnavailableReasonAsync(Small, CancellationToken.None));

        client.Installed.Add(Small);
        gate.SetResult();
        await WaitUntilAsync(() => manager.QueuedPullModel is null);
        Assert.Null(await provider.UnavailableReasonAsync(Small, CancellationToken.None));
    }

    [Fact]
    public async Task Service_status_carries_the_reason_and_an_ask_gets_it_back_instead_of_a_generic_failure()
    {
        var store = NewStore();
        store.Update(s => s.AiIntegration.Enabled = true);
        var manager = Running(new FakeRuntimeClient(), store);
        var service = new WingmanService(
            new IWingmanProvider[] { new OllamaWingmanProvider(manager, store) },
            store,
            new Nexus.Service.Mcp.McpToolRegistry(Array.Empty<Nexus.Service.Mcp.IMcpTool>(), store, new NullAudit()),
            new WingmanStreamStore(Path.Combine(_dir, "stream.json")));

        var status = await service.GetStatusAsync();
        Assert.False(status.Available);
        Assert.Equal(WingmanReasons.NoModel, status.Reason);

        var ask = await service.AskAsync("hello", CancellationToken.None);
        Assert.Equal(WingmanAskKind.Unavailable, ask.Kind);
        Assert.Equal(WingmanReasons.NoModel, ask.Code);
    }

    [Fact]
    public async Task Status_is_available_with_a_null_reason_once_the_resolved_model_is_installed()
    {
        var store = NewStore();
        store.Update(s =>
        {
            s.AiIntegration.Enabled = true;
            s.AiIntegration.AssistantActiveModel = Qwen;
        });
        var manager = Running(new FakeRuntimeClient { Installed = { Qwen } }, store);
        var service = new WingmanService(
            new IWingmanProvider[] { new OllamaWingmanProvider(manager, store) },
            store,
            new Nexus.Service.Mcp.McpToolRegistry(Array.Empty<Nexus.Service.Mcp.IMcpTool>(), store, new NullAudit()),
            new WingmanStreamStore(Path.Combine(_dir, "stream.json")));

        var status = await service.GetStatusAsync();

        Assert.True(status.Available);
        Assert.Null(status.Reason);
    }

    [Theory]
    [InlineData(false, "GPU Memory Used", "SmallData", 4096f, "MB", 4.0)]
    [InlineData(false, "GPU Memory Used", "SmallData", 3.5f, "GB", 3.5)]
    [InlineData(true, "D3D Dedicated Memory Used", "SmallData", 2048f, "MB", 2.0)]
    // An integrated GPU is counted by its dedicated figure, so the discrete family name must not match it.
    [InlineData(true, "GPU Memory Used", "SmallData", 2048f, "MB", null)]
    [InlineData(false, "D3D Dedicated Memory Used", "SmallData", 2048f, "MB", null)]
    [InlineData(false, "GPU Memory Used", "Load", 50f, "%", null)]
    public void Used_memory_reads_the_sensor_family_that_matches_the_gpu_kind(
        bool integrated, string name, string type, float value, string units, double? expected)
    {
        var gpu = new GpuReadout
        {
            Integrated = integrated,
            Sensors = { new HardwareSensor { Name = name, Type = type, Value = value, Units = units } },
        };

        var used = SensorGpuMemoryProbe.UsedGb(gpu);

        Assert.Equal(expected, used);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition was not met in time.");
            }
            await Task.Delay(10);
        }
    }

    private sealed class NullAudit : Nexus.Service.Mcp.IMcpAuditSink
    {
        public void Record(Nexus.Service.Mcp.McpAuditEntry entry) { }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("HTTP should not be used with a fake IOllamaClient.");
    }

    private sealed class ThrowingProcessHost : IOllamaProcessHost
    {
        public IOllamaProcessHandle Start(string exePath, string workingDirectory, IReadOnlyDictionary<string, string> environment) =>
            throw new InvalidOperationException("No process should start in these tests.");
    }

    /// <summary>In-memory runtime: tracks installed and loaded models and records load/unload calls in order.</summary>
    internal sealed class FakeRuntimeClient : IOllamaClient
    {
        public List<string> Installed { get; } = new();
        public List<string> Loaded { get; } = new();
        public List<string> Calls { get; } = new();
        public Task? PullGate { get; set; }
        public bool FailLoad { get; set; }
        public bool FailPull { get; set; }

        public int Port => OllamaRuntimeManager.DefaultPort;

        public Task<string?> TryGetVersionAsync(CancellationToken ct) => Task.FromResult<string?>("0.32.1");

        public Task<IReadOnlyList<OllamaModelInfo>> ListModelsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<OllamaModelInfo>>(Installed.ConvertAll(id => new OllamaModelInfo { Name = id, Model = id }));

        public Task<IReadOnlyList<OllamaModelInfo>> ListLoadedModelsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<OllamaModelInfo>>(
                Loaded.ConvertAll(id => new OllamaModelInfo { Name = id, Model = id, Size = 10L << 30, SizeVram = 8L << 30 }));

        public async Task PullModelAsync(string model, Action<OllamaPullStatus> onProgress, CancellationToken ct)
        {
            onProgress(new OllamaPullStatus { Status = "pulling", Completed = 5, Total = 10 });
            if (PullGate is not null)
            {
                await PullGate;
            }
            if (FailPull)
            {
                throw new InvalidOperationException("disk full");
            }
        }

        public Task<bool> DeleteModelAsync(string model, CancellationToken ct) => Task.FromResult(true);

        public Task LoadModelAsync(string model, CancellationToken ct)
        {
            if (FailLoad)
            {
                throw new HttpRequestException("boom");
            }
            Calls.Add("load:" + model);
            if (!Loaded.Contains(model))
            {
                Loaded.Add(model);
            }
            return Task.CompletedTask;
        }

        public Task UnloadModelAsync(string model, CancellationToken ct)
        {
            Calls.Add("unload:" + model);
            Loaded.Remove(model);
            return Task.CompletedTask;
        }

        public Task<OllamaChatResponse> ChatAsync(
            string model, IReadOnlyList<OllamaChatMessage> messages, IReadOnlyList<OllamaToolDef>? tools, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
