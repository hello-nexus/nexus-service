using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Deck;
using Nexus.Service.Hotkeys;
using Nexus.Service.Persistence;
using Nexus.Service.Tests.Hotkeys;

namespace Nexus.Service.Tests.Integration;

/// <summary>
/// A route that binds a persisted type from the body keeps the stored record's unknown fields and never stores the
/// ones a client sent.
/// </summary>
public sealed class SensorAlertUnknownFieldRoutesTests : IClassFixture<SensorAlertFactory>
{
    private readonly NexusAppFactory _factory;

    public SensorAlertUnknownFieldRoutesTests(SensorAlertFactory factory)
    {
        _factory = factory;
        _factory.ResetSettings();
    }

    private HttpClient Client()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _factory.Services.GetRequiredService<TokenService>().Token);
        return client;
    }

    private static Dictionary<string, JsonElement> Extras(string key) =>
        new() { [key] = JsonDocument.Parse("1").RootElement.Clone() };

    private static StringContent Body(string clientKey) => new($$"""
        {
          "enabled": true,
          "{{clientKey}}": 7,
          "sensor": { "category": "cpu", "id": "cpu/unknown", "name": "CPU", "type": "Temperature", "parentName": "CPU", "{{clientKey}}Sensor": 8 },
          "high": 80, "raiseAfterSeconds": 5, "severity": "watch", "notifyDesktop": true
        }
        """, Encoding.UTF8, "application/json");

    [Fact]
    public async Task Create_does_not_store_fields_the_client_sent()
    {
        var client = Client();

        var created = await client.PostAsync("/diagnostics/alerts", Body("clientExtra"));
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        var stored = _factory.Services.GetRequiredService<IConfigStore>().Load().Diagnostics.SensorAlerts!.Single(r => r.Id == id);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Null(stored.ExtensionData);
        Assert.Null(stored.Sensor.ExtensionData);
    }

    [Fact]
    public async Task Update_keeps_the_stored_rules_fields_and_drops_the_clients()
    {
        var client = Client();
        var created = await client.PostAsync("/diagnostics/alerts", Body("first"));
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var store = _factory.Services.GetRequiredService<IConfigStore>();
        store.Update(s =>
        {
            var rule = s.Diagnostics.SensorAlerts!.Single(r => r.Id == id);
            rule.ExtensionData = Extras("storedRule");
            rule.Sensor.ExtensionData = Extras("storedSensor");
        });

        var updated = await client.PutAsync($"/diagnostics/alerts/{id}", Body("clientExtra"));

        var stored = store.Load().Diagnostics.SensorAlerts!.Single(r => r.Id == id);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal(["storedRule"], stored.ExtensionData!.Keys);
        Assert.Equal(["storedSensor"], stored.Sensor.ExtensionData!.Keys);
    }
}

public sealed class HotkeyUnknownFieldRoutesTests : IDisposable
{
    private readonly NexusAppFactory _baseFactory;
    private readonly Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> _factory;

    public HotkeyUnknownFieldRoutesTests()
    {
        _baseFactory = new NexusAppFactory();
        _factory = _baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHotkeyRegistrar>();
                services.AddSingleton<IHotkeyRegistrar>(new FakeHotkeyRegistrar());
                services.RemoveAll<IDeckActionExecutor>();
                services.AddSingleton<IDeckActionExecutor>(new SpyDeckExecutor());
            }));
        _factory.Services.GetRequiredService<HotkeyService>().SeedDefaults();
    }

    public void Dispose()
    {
        _factory.Dispose();
        _baseFactory.Dispose();
    }

    private HttpClient Client()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _factory.Services.GetRequiredService<TokenService>().Token);
        return client;
    }

    private static StringContent Body(string clientKey) => new($$"""
        {
          "combo": "Ctrl+Alt+k", "enabled": true, "label": "Probe", "{{clientKey}}": 7,
          "target": { "kind": "action", "{{clientKey}}Target": 8, "action": { "type": "hotkey", "keys": "ctrl+c", "{{clientKey}}Action": 9 } }
        }
        """, Encoding.UTF8, "application/json");

    private HotkeyBinding Stored(string id) =>
        _factory.Services.GetRequiredService<IConfigStore>().Load().Hotkeys.Bindings.Single(b => b.Id == id);

    [Fact]
    public async Task Create_does_not_store_fields_the_client_sent()
    {
        var res = await Client().PutAsync("/hotkeys/custom:probe", Body("clientExtra"));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Null(Stored("custom:probe").ExtensionData);
        Assert.Null(Stored("custom:probe").Target.ExtensionData);
        Assert.Null(Stored("custom:probe").Target.Action!.ExtensionData);
    }

    [Fact]
    public async Task Update_keeps_the_stored_bindings_fields_and_drops_the_clients()
    {
        var client = Client();
        await client.PutAsync("/hotkeys/custom:probe", Body("first"));
        _factory.Services.GetRequiredService<IConfigStore>().Update(s =>
        {
            var binding = s.Hotkeys.Bindings.Single(b => b.Id == "custom:probe");
            binding.ExtensionData = new() { ["storedBinding"] = JsonDocument.Parse("1").RootElement.Clone() };
            binding.Target.ExtensionData = new() { ["storedTarget"] = JsonDocument.Parse("2").RootElement.Clone() };
            binding.Target.Action!.ExtensionData = new() { ["storedAction"] = JsonDocument.Parse("3").RootElement.Clone() };
        });

        var res = await client.PutAsync("/hotkeys/custom:probe", Body("clientExtra"));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(["storedBinding"], Stored("custom:probe").ExtensionData!.Keys);
        Assert.Equal(["storedTarget"], Stored("custom:probe").Target.ExtensionData!.Keys);
        Assert.Equal(["storedAction"], Stored("custom:probe").Target.Action!.ExtensionData!.Keys);
    }
}
