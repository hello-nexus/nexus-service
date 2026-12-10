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
#if DEV_TOOLS || INTERNAL_ALPHA
using Nexus.Service.Persistence;
#endif

namespace Nexus.Service.Tests.Integration;

#if DEV_TOOLS || INTERNAL_ALPHA
/// <summary>
/// GET /ai/assistant/status and POST /ai/assistant/query over the real
/// request pipeline. Compiles under -p:DevTools=true or -p:InternalAlpha=true only, like the routes. NexusAppFactory sets NEXUS_TEST_HOST=1, which the
/// DI-wired OllamaRuntimeManager reads to refuse the runtime install,
/// so status stays "notInstalled" and no
/// real loopback connection or download ever happens under this factory.
/// The manager's download/extract/launch pipeline is covered against fakes
/// in OllamaRuntimeManagerTests; this class is scoped to the REST contract.
/// </summary>
public sealed class AiAssistantRoutesIntegrationTests : IDisposable
{
    private sealed class FakeGpuMemoryProbe : IGpuMemoryProbe
    {
        public double? Gb { get; set; }
        public double? LargestGpuMemoryGb() => Gb;
    }

    private sealed class AssistantFactory : NexusAppFactory
    {
        public FakeGpuMemoryProbe Probe { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IGpuMemoryProbe>();
                services.AddSingleton<IGpuMemoryProbe>(Probe);
            });
        }
    }

    private readonly AssistantFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private HttpClient AuthedClient()
    {
        var client = _factory.CreateClient();
        var token = _factory.Services.GetRequiredService<TokenService>().Token;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [Fact]
    public async Task Status_without_auth_is_401()
    {
        var client = _factory.CreateClient();
        var res = await client.GetAsync("/ai/assistant/status");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Status_defaults_to_not_installed_with_the_full_catalog_and_no_active_model()
    {
        var client = AuthedClient();
        var res = await client.GetAsync("/ai/assistant/status");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("notInstalled", body.GetProperty("runtimeState").GetString());
        Assert.Equal("", body.GetProperty("activeModel").GetString());
        Assert.False(body.TryGetProperty("busy", out _)); // DefaultIgnoreCondition=WhenWritingNull omits it
        Assert.Equal(3, body.GetProperty("catalog").GetArrayLength());
        Assert.Empty(body.GetProperty("installedModels").EnumerateArray());
    }

    [Fact]
    public async Task Ask_is_refused_with_400_when_the_master_toggle_is_off()
    {
        var client = AuthedClient();
        var res = await client.PostAsJsonAsync("/wingman/ask", new { text = "what's my cpu temp" });

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("error").GetBoolean());
        Assert.Contains("turned off", body.GetProperty("msg").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Ask_is_refused_with_409_and_a_reason_code_when_no_provider_is_ready()
    {
        _factory.Services.GetRequiredService<IConfigStore>().Update(s => s.AiIntegration.Enabled = true);
        var client = AuthedClient();

        var res = await client.PostAsJsonAsync("/wingman/ask", new { text = "what's my cpu temp" });

        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("error").GetBoolean());
        Assert.Equal("runtime_not_installed", body.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Wingman_status_reports_ollama_defaults_and_its_catalog()
    {
        var client = AuthedClient();
        var body = await client.GetFromJsonAsync<JsonElement>("/wingman/status");

        Assert.Equal("ollama", body.GetProperty("provider").GetString());
        Assert.Equal("medium", body.GetProperty("effort").GetString());
        Assert.False(body.GetProperty("available").GetBoolean());
        Assert.Equal("disabled", body.GetProperty("reason").GetString());
        Assert.False(body.GetProperty("busy").GetBoolean());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("pending").ValueKind);
        // A build carrying the build credential lists Wingman Cloud as well.
        var provider = body.GetProperty("providers").EnumerateArray().First(p => p.GetProperty("id").GetString() == "ollama");
        Assert.Equal(3, provider.GetProperty("models").GetArrayLength());
    }

    [Fact]
    public async Task Wingman_config_persists_effort_and_rejects_unknown_values()
    {
        var client = AuthedClient();
        var ok = await client.PostAsJsonAsync("/wingman/config", new { effort = "high" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("high", (await ok.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("effort").GetString());

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/wingman/config", new { effort = "max" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/wingman/config", new { provider = "nope" })).StatusCode);
    }

    [Fact]
    public async Task Wingman_ask_cancel_with_nothing_running_is_a_200_noop()
    {
        var client = AuthedClient();
        var res = await client.PostAsync("/wingman/ask/cancel", null);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(body.GetProperty("error").GetBoolean());
    }

    [Fact]
    public async Task Wingman_stream_is_empty_and_delete_returns_204()
    {
        var client = AuthedClient();
        var body = await client.GetFromJsonAsync<JsonElement>("/wingman/stream?limit=10");
        Assert.Equal(0, body.GetProperty("exchanges").GetArrayLength());
        Assert.False(body.GetProperty("hasMore").GetBoolean());

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/wingman/stream")).StatusCode);
    }

    [Fact]
    public async Task Status_has_no_pull_fields_when_idle()
    {
        var client = AuthedClient();
        var body = await client.GetFromJsonAsync<JsonElement>("/ai/assistant/status");

        Assert.False(body.TryGetProperty("systemOllamaState", out _));
        Assert.False(body.TryGetProperty("useSystemOllama", out _));
        Assert.False(body.TryGetProperty("pull", out _));
        Assert.False(body.TryGetProperty("pullError", out _));
    }

    [Fact]
    public async Task Pull_rejects_unknown_models_and_is_refused_clearly_under_the_test_host()
    {
        var client = AuthedClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/ai/assistant/model/pull", new { model = "nope" })).StatusCode);

        var res = await client.PostAsJsonAsync("/ai/assistant/model/pull", new { model = AssistantModelCatalog.Gemma4Id });
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Contains("unavailable", (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("msg").GetString());
    }

    [Fact]
    public async Task Model_select_rejects_an_unknown_model_id()
    {
        var client = AuthedClient();
        var res = await client.PostAsJsonAsync("/ai/assistant/model/select", new { model = "not-a-real-model" });

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Model_select_persists_a_known_catalog_model_as_active()
    {
        var client = AuthedClient();
        var res = await client.PostAsJsonAsync("/ai/assistant/model/select", new { model = AssistantModelCatalog.Gemma4Id });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(AssistantModelCatalog.Gemma4Id, body.GetProperty("activeModel").GetString());
    }

    [Fact]
    public async Task Model_remove_that_fails_does_not_clear_the_active_model()
    {
        // No runtime is installed under this factory (NEXUS_TEST_HOST skips
        // detection), so RemoveModelAsync always returns false here - the
        // active-model clear must be conditioned on that result, not fire
        // unconditionally.
        var client = AuthedClient();
        await client.PostAsJsonAsync("/ai/assistant/model/select", new { model = AssistantModelCatalog.Gemma4Id });

        var res = await client.PostAsJsonAsync("/ai/assistant/model/remove", new { model = AssistantModelCatalog.Gemma4Id });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(AssistantModelCatalog.Gemma4Id, body.GetProperty("activeModel").GetString());
    }

    [Fact]
    public async Task Model_remove_rejects_a_name_outside_the_catalog()
    {
        var res = await AuthedClient().PostAsJsonAsync("/ai/assistant/model/remove", new { model = "not-a-catalog-model" });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Status_with_unknown_gpu_memory_reports_nulls_and_recommends_nothing()
    {
        _factory.Probe.Gb = null;
        var body = await AuthedClient().GetFromJsonAsync<JsonElement>("/ai/assistant/status");

        Assert.Equal(JsonValueKind.Null, body.GetProperty("gpuMemoryGb").ValueKind);
        foreach (var m in body.GetProperty("catalog").EnumerateArray())
        {
            Assert.Equal(JsonValueKind.Null, m.GetProperty("fitsGpu").ValueKind);
            Assert.False(m.GetProperty("recommended").GetBoolean());
            Assert.True(m.GetProperty("requiredGpuMemoryGb").GetInt32() > 0);
        }
    }

    [Theory]
    [InlineData(7, "", "")]
    [InlineData(12, AssistantModelCatalog.Gemma4SmallId, AssistantModelCatalog.Gemma4SmallId + "," + AssistantModelCatalog.Qwen35Id)]
    [InlineData(16, AssistantModelCatalog.Gemma4SmallId, AssistantModelCatalog.Gemma4SmallId + "," + AssistantModelCatalog.Qwen35Id)]
    [InlineData(24, AssistantModelCatalog.Gemma4Id, AssistantModelCatalog.Gemma4SmallId + "," + AssistantModelCatalog.Qwen35Id + "," + AssistantModelCatalog.Gemma4Id)]
    public async Task Status_marks_fit_and_the_single_recommended_model(double gpuGb, string recommended, string fitting)
    {
        _factory.Probe.Gb = gpuGb;
        var body = await AuthedClient().GetFromJsonAsync<JsonElement>("/ai/assistant/status");

        Assert.Equal(gpuGb, body.GetProperty("gpuMemoryGb").GetDouble());
        var fits = new List<string>();
        var recs = new List<string>();
        foreach (var m in body.GetProperty("catalog").EnumerateArray())
        {
            var id = m.GetProperty("id").GetString()!;
            if (m.GetProperty("fitsGpu").GetBoolean())
            {
                fits.Add(id);
            }
            if (m.GetProperty("recommended").GetBoolean())
            {
                recs.Add(id);
            }
        }
        Assert.Equal(fitting, string.Join(",", fits));
        Assert.Equal(recommended, string.Join(",", recs));
    }

    [Fact]
    public async Task Pull_of_a_model_that_does_not_fit_is_refused_409_and_starts_nothing()
    {
        _factory.Probe.Gb = 12;
        var client = AuthedClient();

        var res = await client.PostAsJsonAsync("/ai/assistant/model/pull", new { model = AssistantModelCatalog.Gemma4Id });

        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("needs_more_gpu_memory", body.GetProperty("error").GetString());
        var status = await client.GetFromJsonAsync<JsonElement>("/ai/assistant/status");
        Assert.False(status.TryGetProperty("busy", out _));
        Assert.Equal("notInstalled", status.GetProperty("runtimeState").GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(96.0)]
    public async Task Pull_passes_the_fit_gate_when_memory_is_unknown_or_enough(double? gpuGb)
    {
        _factory.Probe.Gb = gpuGb;

        var res = await AuthedClient().PostAsJsonAsync("/ai/assistant/model/pull", new { model = AssistantModelCatalog.Gemma4Id });

        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Contains("unavailable", (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("msg").GetString());
    }

    [Fact]
    public async Task A_paired_phone_session_cannot_reach_assistant_routes()
    {
        var phoneClient = TestPhoneSession.CreateClient(_factory);

        var res = await phoneClient.GetAsync("/ai/assistant/status");

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }
}
#else
/// <summary>
/// Release contract: a build with neither DEV_TOOLS nor INTERNAL_ALPHA maps no /ai/assistant/* route,
/// so the assistant (Ollama download, model pulls, query) is unreachable and
/// the MCP surface at /ai/* is all a public build exposes.
/// </summary>
public sealed class AiAssistantRoutesIntegrationTests : IDisposable
{
    private readonly NexusAppFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private HttpClient AuthedClient()
    {
        var client = _factory.CreateClient();
        var token = _factory.Services.GetRequiredService<TokenService>().Token;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [Theory]
    [InlineData("GET", "/ai/assistant/status")]
    [InlineData("POST", "/ai/assistant/runtime/install")]
    [InlineData("POST", "/ai/assistant/model/pull")]
    [InlineData("POST", "/ai/assistant/model/load")]
    [InlineData("POST", "/ai/assistant/model/unload")]
    [InlineData("POST", "/wingman/ask")]
    [InlineData("POST", "/wingman/ask/cancel")]
    [InlineData("POST", "/wingman/actions/run")]
    [InlineData("GET", "/wingman/status")]
    public async Task Assistant_routes_are_absent_in_a_release_build(string method, string path)
    {
        var client = AuthedClient();
        using var req = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            req.Content = JsonContent.Create(new { model = AssistantModelCatalog.Gemma4Id, prompt = "what's my cpu temp" });
        }

        var res = await client.SendAsync(req);

        // 405 for POST, 404 for GET; either means no handler owns the route.
        Assert.Contains(res.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
    }

    [Fact]
    public async Task Mcp_status_route_still_answers_in_a_release_build()
    {
        var client = AuthedClient();
        var res = await client.GetAsync("/ai/status");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(body.GetProperty("enabled").GetBoolean());
    }
}
#endif
