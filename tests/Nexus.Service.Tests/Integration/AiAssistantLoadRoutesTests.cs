#if DEV_TOOLS || INTERNAL_ALPHA
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Mcp.Assistant;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;
using Nexus.Service.Tests.Mcp.Assistant;

namespace Nexus.Service.Tests.Integration;

/// <summary>
/// POST /ai/assistant/model/load and /unload, the status fields they feed, and the in-progress
/// pull view over the real request pipeline. Layer: routes + status builder + OllamaRuntimeManager
/// against an in-memory fake runtime attached as the running client; no real Ollama or GPU.
/// Compiled under -p:DevTools=true only, like the routes.
/// </summary>
public sealed class AiAssistantLoadRoutesTests : IDisposable
{
    private const string Small = AssistantModelCatalog.Gemma4SmallId;
    private const string Qwen = AssistantModelCatalog.Qwen35Id;

    private sealed class FakeProbe : IGpuMemoryProbe
    {
        public double? Used { get; set; }
        public double? LargestGpuMemoryGb() => 16.0;
        public double? LargestGpuMemoryUsedGb() => Used;
    }

    private sealed class LoadFactory : NexusAppFactory
    {
        public OllamaModelLoadTests.FakeRuntimeClient Client { get; } = new();
        public FakeProbe Probe { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IGpuMemoryProbe>();
                services.AddSingleton<IGpuMemoryProbe>(Probe);
                services.RemoveAll<OllamaRuntimeManager>();
                services.AddSingleton(sp =>
                {
                    var manager = new OllamaRuntimeManager(
                        new HttpClient(), new NoProcessHost(), _ => Client,
                        sp.GetRequiredService<IConfigStore>(), sp.GetRequiredService<MultiplexHub>(),
                        Path.Combine(Path.GetTempPath(), "nexus-load-routes-" + Guid.NewGuid().ToString("N")));
                    manager.AttachRunningClientForTest(Client);
                    return manager;
                });
            });
        }
    }

    private sealed class NoProcessHost : IOllamaProcessHost
    {
        public IOllamaProcessHandle Start(string exePath, string workingDirectory, IReadOnlyDictionary<string, string> environment) =>
            throw new InvalidOperationException("No process should start in these tests.");
    }

    private readonly LoadFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private HttpClient AuthedClient()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", _factory.Services.GetRequiredService<TokenService>().Token);
        return client;
    }

    [Fact]
    public async Task Status_reports_no_loaded_model_and_null_used_memory_when_unknown()
    {
        _factory.Probe.Used = null;
        var body = await AuthedClient().GetFromJsonAsync<JsonElement>("/ai/assistant/status");

        Assert.Equal(JsonValueKind.Null, body.GetProperty("loadedModel").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("gpuMemoryUsedGb").ValueKind);
    }

    [Fact]
    public async Task Status_reports_the_loaded_catalog_model_and_the_used_memory()
    {
        _factory.Client.Loaded.Add(Small);
        _factory.Client.Loaded.Add("someone-elses-model:7b");
        _factory.Probe.Used = 11.5;

        var body = await AuthedClient().GetFromJsonAsync<JsonElement>("/ai/assistant/status");

        var loaded = body.GetProperty("loadedModel");
        Assert.Equal(Small, loaded.GetProperty("id").GetString());
        Assert.Equal(8.0, loaded.GetProperty("vramGb").GetDouble());
        Assert.Equal(10.0, loaded.GetProperty("sizeGb").GetDouble());
        Assert.Equal(11.5, body.GetProperty("gpuMemoryUsedGb").GetDouble());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-model")]
    public async Task Load_of_an_unknown_model_is_400(string model)
    {
        var res = await AuthedClient().PostAsJsonAsync("/ai/assistant/model/load", new { model });

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Empty(_factory.Client.Calls);
    }

    [Fact]
    public async Task Load_of_a_catalog_model_that_is_not_installed_is_400()
    {
        _factory.Client.Installed.Add(Qwen);

        var res = await AuthedClient().PostAsJsonAsync("/ai/assistant/model/load", new { model = Small });

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Empty(_factory.Client.Calls);
    }

    [Fact]
    public async Task Load_evicts_the_other_model_and_returns_the_updated_status()
    {
        _factory.Client.Installed.AddRange(new[] { Small, Qwen });
        _factory.Client.Loaded.Add(Qwen);

        var res = await AuthedClient().PostAsJsonAsync("/ai/assistant/model/load", new { model = Small });

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(Small, body.GetProperty("loadedModel").GetProperty("id").GetString());
        Assert.Equal(new[] { "unload:" + Qwen, "load:" + Small }, _factory.Client.Calls);
    }

    [Fact]
    public async Task Load_while_a_download_is_running_is_409()
    {
        var gate = new TaskCompletionSource();
        _factory.Client.PullGate = gate.Task;
        _factory.Client.Installed.Add(Small);
        var client = AuthedClient();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/ai/assistant/model/pull", new { model = Qwen })).StatusCode);

        var res = await client.PostAsJsonAsync("/ai/assistant/model/load", new { model = Small });

        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Empty(_factory.Client.Calls);
        gate.SetResult();
    }

    [Fact]
    public async Task Status_exposes_the_in_progress_pull_after_a_remount_and_selects_nothing_early()
    {
        var gate = new TaskCompletionSource();
        _factory.Client.PullGate = gate.Task;
        _factory.Services.GetRequiredService<IConfigStore>().Update(s => s.AiIntegration.Enabled = true);
        var client = AuthedClient();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/ai/assistant/model/pull", new { model = Small })).StatusCode);

        JsonElement body = default;
        for (var i = 0; i < 500; i++)
        {
            body = await client.GetFromJsonAsync<JsonElement>("/ai/assistant/status");
            if (body.TryGetProperty("pull", out _))
            {
                break;
            }
            await Task.Delay(10);
        }

        var pull = body.GetProperty("pull");
        Assert.Equal(Small, pull.GetProperty("model").GetString());
        Assert.Equal(5, pull.GetProperty("received").GetInt64());
        Assert.Equal(10, pull.GetProperty("total").GetInt64());
        Assert.Equal("pullingModel", body.GetProperty("busy").GetProperty("kind").GetString());
        Assert.Equal("", body.GetProperty("activeModel").GetString());
        var wingman = await client.GetFromJsonAsync<JsonElement>("/wingman/status");
        Assert.Equal("model_downloading", wingman.GetProperty("reason").GetString());
        Assert.False(wingman.GetProperty("available").GetBoolean());
        gate.SetResult();
    }

    [Fact]
    public async Task Unload_evicts_everything_and_succeeds_with_no_change_when_nothing_is_loaded()
    {
        _factory.Client.Loaded.AddRange(new[] { Small, Qwen });
        var client = AuthedClient();

        var first = await client.PostAsync("/ai/assistant/model/unload", null);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("loadedModel").ValueKind);
        Assert.Empty(_factory.Client.Loaded);

        var second = await client.PostAsync("/ai/assistant/model/unload", null);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
    }

    [Fact]
    public async Task Select_moves_the_model_wingman_actually_uses()
    {
        var store = _factory.Services.GetRequiredService<IConfigStore>();
        store.Update(s => s.AiIntegration.WingmanModel = Qwen);

        var res = await AuthedClient().PostAsJsonAsync("/ai/assistant/model/select", new { model = Small });

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(Small, store.Load().AiIntegration.WingmanModel);
        Assert.Equal(Small, store.Load().AiIntegration.AssistantActiveModel);
    }

    private string SeedExchange(string tool)
    {
        var exchange = new Nexus.Service.Wingman.WingmanExchange
        {
            Id = Guid.NewGuid().ToString("N"),
            Actions = { new Nexus.Service.Wingman.WingmanAction { Tool = tool, Ok = true } },
        };
        _factory.Services.GetRequiredService<Nexus.Service.Wingman.WingmanStreamStore>().Append(exchange);
        return exchange.Id;
    }

    [Fact]
    public async Task Action_run_is_refused_409_with_the_disabled_reason_when_ai_integration_is_off()
    {
        var id = SeedExchange("set_brightness");

        var res = await AuthedClient().PostAsJsonAsync("/wingman/actions/run", new { exchangeId = id, index = 0 });

        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Equal("disabled", (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Action_run_returns_404_for_an_unknown_entry_and_400_for_a_tool_outside_the_set()
    {
        _factory.Services.GetRequiredService<IConfigStore>().Update(s => s.AiIntegration.Enabled = true);
        var client = AuthedClient();
        var readOnly = SeedExchange("get_system_overview");

        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/wingman/actions/run", new { exchangeId = "nope", index = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/wingman/actions/run", new { exchangeId = readOnly, index = 3 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/wingman/actions/run", new { exchangeId = readOnly, index = 0 })).StatusCode);
    }

    private async Task<TaskCompletionSource> HoldTheJobLockAsync()
    {
        var gate = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        var service = _factory.Services.GetRequiredService<Nexus.Service.Wingman.WingmanService>();
        _ = service.TryRunExclusiveAsync(async () =>
        {
            entered.SetResult();
            await gate.Task;
            return true;
        });
        await entered.Task;
        return gate;
    }

    [Fact]
    public async Task Load_unload_and_select_are_409_while_an_ask_holds_the_job_lock()
    {
        _factory.Client.Installed.Add(Small);
        _factory.Client.Loaded.Add(Qwen);
        var gate = await HoldTheJobLockAsync();
        var client = AuthedClient();

        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/ai/assistant/model/load", new { model = Small })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync("/ai/assistant/model/unload", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/ai/assistant/model/select", new { model = Small })).StatusCode);

        Assert.Empty(_factory.Client.Calls);
        Assert.Equal("", _factory.Services.GetRequiredService<IConfigStore>().Load().AiIntegration.AssistantActiveModel);
        gate.SetResult();
    }

    [Fact]
    public async Task An_ask_during_a_load_is_busy()
    {
        _factory.Services.GetRequiredService<IConfigStore>().Update(s => s.AiIntegration.Enabled = true);
        _factory.Client.Installed.Add(Small);
        var gate = new TaskCompletionSource();
        _factory.Client.LoadGate = gate.Task;
        var client = AuthedClient();
        var load = client.PostAsJsonAsync("/ai/assistant/model/load", new { model = Small });
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_factory.Services.GetRequiredService<OllamaRuntimeManager>().BusyKind is null)
        {
            Assert.True(DateTime.UtcNow < deadline, "the load never started");
            await Task.Delay(10);
        }

        var ask = await client.PostAsJsonAsync("/wingman/ask", new { text = "hi" });

        Assert.Equal(HttpStatusCode.Conflict, ask.StatusCode);
        // Busy carries no reason; an unavailable refusal would.
        Assert.False((await ask.Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("reason", out _));
        gate.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await load).StatusCode);
    }

    [Fact]
    public async Task Loading_a_model_that_is_not_active_makes_it_active_first()
    {
        var store = _factory.Services.GetRequiredService<IConfigStore>();
        store.Update(s =>
        {
            s.AiIntegration.AssistantActiveModel = Qwen;
            s.AiIntegration.WingmanModel = Qwen;
        });
        _factory.Client.Installed.AddRange(new[] { Small, Qwen });
        _factory.Client.Loaded.Add(Qwen);

        var res = await AuthedClient().PostAsJsonAsync("/ai/assistant/model/load", new { model = Small });

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(Small, body.GetProperty("activeModel").GetString());
        Assert.Equal(Small, body.GetProperty("loadedModel").GetProperty("id").GetString());
        Assert.Equal(Small, store.Load().AiIntegration.WingmanModel);
        Assert.Equal(new[] { Small }, _factory.Client.Loaded);
    }

    [Fact]
    public async Task Loading_a_model_that_is_not_installed_leaves_the_active_model_alone()
    {
        var store = _factory.Services.GetRequiredService<IConfigStore>();
        store.Update(s => s.AiIntegration.AssistantActiveModel = Qwen);
        _factory.Client.Installed.Add(Qwen);

        var res = await AuthedClient().PostAsJsonAsync("/ai/assistant/model/load", new { model = Small });

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal(Qwen, store.Load().AiIntegration.AssistantActiveModel);
    }

    [Fact]
    public async Task Select_unloads_a_different_loaded_model_but_does_not_load()
    {
        _factory.Client.Installed.AddRange(new[] { Small, Qwen });
        _factory.Client.Loaded.Add(Qwen);

        var res = await AuthedClient().PostAsJsonAsync("/ai/assistant/model/select", new { model = Small });

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Empty(_factory.Client.Loaded);
        Assert.Equal(new[] { "unload:" + Qwen }, _factory.Client.Calls);
        Assert.Equal(JsonValueKind.Null, (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("loadedModel").ValueKind);
    }

    [Fact]
    public async Task Select_of_the_already_loaded_model_evicts_nothing()
    {
        _factory.Client.Loaded.Add(Small);

        var res = await AuthedClient().PostAsJsonAsync("/ai/assistant/model/select", new { model = Small });

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Empty(_factory.Client.Calls);
    }

    [Fact]
    public async Task A_failing_tags_call_is_503_on_load_and_runtime_unreachable_in_wingman_status()
    {
        _factory.Services.GetRequiredService<IConfigStore>().Update(s => s.AiIntegration.Enabled = true);
        _factory.Client.Installed.Add(Small);
        _factory.Client.FailTags = true;
        var client = AuthedClient();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.PostAsJsonAsync("/ai/assistant/model/load", new { model = Small })).StatusCode);

        var status = await client.GetFromJsonAsync<JsonElement>("/wingman/status");
        Assert.Equal("runtime_unreachable", status.GetProperty("reason").GetString());
    }
}
#endif
