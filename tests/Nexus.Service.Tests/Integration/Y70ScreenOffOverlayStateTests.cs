using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;

namespace Nexus.Service.Tests.Integration;

public sealed class Y70ScreenOffOverlayStateTests : IClassFixture<NexusAppFactory>
{
    private readonly NexusAppFactory _factory;

    public Y70ScreenOffOverlayStateTests(NexusAppFactory factory) => _factory = factory;

    private async Task<bool> PanelScreenOff(HttpClient client)
    {
        using var doc = JsonDocument.Parse(await client.GetStringAsync("/overlay/state"));
        return doc.RootElement.GetProperty("panelScreenOff").GetBoolean();
    }

    [Fact]
    public async Task Toggle_reaches_the_overlay_state_and_back()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", _factory.Services.GetRequiredService<TokenService>().Token);

        var off = await client.PostAsync("/y70/toggle",
            new StringContent("{\"toggle\":true}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        Assert.True(await PanelScreenOff(client));

        await client.PostAsync("/y70/toggle",
            new StringContent("{\"toggle\":false}", Encoding.UTF8, "application/json"));
        Assert.False(await PanelScreenOff(client));
    }
}
