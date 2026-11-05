using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.Lighting.CustomEffects;
using Nexus.Service.Mcp;
using Nexus.Service.Sockets;
using Nexus.Service.Tests.Lighting.CustomEffects;

namespace Nexus.Service.Tests.Integration;

/// <summary>Host-wired path: the dashboard's reply route completes a request and the saved effect shows in the Studio's own list route.</summary>
public sealed class StudioCompileRoutesTests : IClassFixture<CustomEffectAppFactory>, IDisposable
{
    private readonly CustomEffectAppFactory _factory;
    private IDisposable? _sub;

    public StudioCompileRoutesTests(CustomEffectAppFactory factory)
    {
        _factory = factory;
        _factory.CompileError = null;
    }

    public void Dispose() => _sub?.Dispose();

    private HttpClient Desktop()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _factory.Services.GetRequiredService<TokenService>().Token);
        return client;
    }

    [Fact]
    public async Task Tools_are_registered_and_a_created_effect_appears_in_the_custom_effects_list()
    {
        var registry = _factory.Services.GetRequiredService<McpToolRegistry>();
        Assert.True(registry.TryGetTool("create_studio_effect", out var create));
        Assert.True(registry.TryGetTool("get_studio_authoring_guide", out _));

        var hub = _factory.Services.GetRequiredService<MultiplexHub>();
        _sub = hub.AddTestSubscription(StudioCompileBroker.Topic);
        var http = Desktop();
        hub.OnBroadcastForTest += (topic, bytes) =>
        {
            if (topic != StudioCompileBroker.Topic)
            {
                return;
            }
            using var doc = JsonDocument.Parse(bytes);
            var d = doc.RootElement.GetProperty("d");
            if (d.GetProperty("kind").GetString() != StudioCompileBroker.KindCompile)
            {
                return;
            }
            var id = d.GetProperty("requestId").GetString();
            var recipe = d.GetProperty("recipe").GetString();
            var body = "{\"frag\":" + JsonSerializer.Serialize(CustomFrags.Frag()) + ",\"recipe\":" + recipe + "}";
            _ = Task.Run(() => http.PostAsync($"/lighting/studio-compile/{id}", new StringContent(body, Encoding.UTF8, "application/json")));
        };

        var args = JsonSerializer.SerializeToElement(new
        {
            name = "Wired",
            recipe = JsonDocument.Parse("{\"blocks\":[{\"type\":\"plasma\"},{\"type\":\"wheelcolor\"}]}").RootElement,
        });
        var result = await create!.ExecuteAsync(args, CancellationToken.None);
        Assert.False(result.IsError, result.Text);
        var newId = JsonDocument.Parse(result.Text).RootElement.GetProperty("id").GetString();

        var list = JsonDocument.Parse(await http.GetStringAsync("/lighting/custom-effects")).RootElement;
        var entry = list.EnumerateArray().Single(e => e.GetProperty("id").GetString() == newId);
        Assert.Equal("Wired", entry.GetProperty("name").GetString());
        Assert.Contains("wheelcolor", entry.GetProperty("recipe").GetString());
    }

    [Fact]
    public async Task Reply_to_an_unknown_request_is_accepted_and_ignored()
    {
        var res = await Desktop().PostAsync("/lighting/studio-compile/nosuchrequest",
            new StringContent("{\"errors\":[\"x\"]}", Encoding.UTF8, "application/json"));
        Assert.True(res.IsSuccessStatusCode);
    }
}
