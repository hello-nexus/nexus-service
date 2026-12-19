using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Mcp;
using Nexus.Service.Mcp.DeviceSettings;
using Nexus.Service.Models.Mcp;
using Xunit;

namespace Nexus.Service.Tests.Integration;

/// <summary>
/// The dashboard's device-settings routes and the desktop Deck dispatch route: real request pipeline (auth,
/// source-gen JSON, JsonElement body binding) with the adapter registry swapped for a fake at the DI seam.
/// </summary>
public class DeviceSettingsRoutesTests
{
    private sealed class FakeAdapter : IDeviceSettingsAdapter
    {
        public string Family => "fake";
        public bool OwnsThrows { get; set; }
        public string? ApplyFailure { get; set; }
        public bool ScreenOn { get; set; } = true;
        public int Brightness { get; set; } = 40;
        public List<string> Applied { get; } = new();

        public bool Owns(string deviceId) => OwnsThrows ? throw new InvalidOperationException("helper down") : deviceId == "dev-1";

        public IReadOnlyList<McpDeviceSettingsDevice> Describe() => new[]
        {
            new McpDeviceSettingsDevice
            {
                Id = "dev-1", Name = "Fake Device", Family = Family,
                Fields =
                {
                    // Capability Devices on purpose: the dashboard path must not apply the AI consent filter.
                    new McpDeviceSettingField(McpCapability.Devices) { Name = "screen", Type = "bool", Value = ScreenOn ? "true" : "false" },
                    new McpDeviceSettingField(McpCapability.Devices) { Name = "brightness", Type = "int", Value = Brightness.ToString(), Min = 0, Max = 100 },
                    new McpDeviceSettingField(McpCapability.Devices) { Name = "mode", Type = "enum", Value = "Static", Options = new List<string> { "Static", "Wave" } },
                },
            },
        };

        public Task<string?> ApplyAsync(string deviceId, string field, string value, CancellationToken ct)
        {
            if (ApplyFailure is not null) return Task.FromResult<string?>(ApplyFailure);
            Applied.Add($"{field}={value}");
            if (field == "screen") ScreenOn = value == "true";
            if (field == "brightness") Brightness = int.Parse(value);
            return Task.FromResult<string?>(null);
        }
    }

    private readonly FakeAdapter _adapter = new();

    private (WebApplicationFactory<Program> Factory, HttpClient Client) Boot()
    {
        var factory = new NexusAppFactory().WithWebHostBuilder(b =>
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IDeviceSettingsAdapter>();
                s.AddSingleton<IDeviceSettingsAdapter>(_adapter);
            }));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", factory.Services.GetRequiredService<TokenService>().Token);
        return (factory, client);
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [Fact]
    public async Task Get_lists_present_devices_with_fields_and_current_values()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.GetAsync("/devices/settings");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var device = doc.RootElement.GetProperty("devices")[0];
            Assert.Equal("dev-1", device.GetProperty("id").GetString());
            Assert.Equal("fake", device.GetProperty("family").GetString());
            Assert.Equal(3, device.GetProperty("fields").GetArrayLength());
            Assert.Equal("true", device.GetProperty("fields")[0].GetProperty("value").GetString());
        }
    }

    [Fact]
    public async Task Post_binds_a_json_element_body_for_each_field_type()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/devices/settings/dev-1/brightness", Json("""{"value":70}"""))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/devices/settings/dev-1/screen", Json("""{"value":false}"""))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/devices/settings/dev-1/mode", Json("""{"value":"wave"}"""))).StatusCode);
            Assert.Equal(new[] { "brightness=70", "screen=false", "mode=Wave" }, _adapter.Applied);
        }
    }

    [Theory]
    [InlineData("/devices/settings/dev-1/brightness", """{"value":500}""", HttpStatusCode.BadRequest)]
    [InlineData("/devices/settings/dev-1/screen", """{"value":"yes"}""", HttpStatusCode.BadRequest)]
    [InlineData("/devices/settings/dev-1/nope", """{"value":1}""", HttpStatusCode.NotFound)]
    [InlineData("/devices/settings/missing/screen", """{"value":true}""", HttpStatusCode.NotFound)]
    public async Task Post_rejects_a_bad_value_field_or_device_without_writing(string url, string body, HttpStatusCode expected)
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PostAsync(url, Json(body));
            Assert.Equal(expected, res.StatusCode);
            Assert.Empty(_adapter.Applied);
        }
    }

    [Fact]
    public async Task Post_reports_a_family_that_could_not_be_checked_as_503()
    {
        _adapter.OwnsThrows = true;
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PostAsync("/devices/settings/dev-1/screen", Json("""{"value":true}"""));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
            Assert.DoesNotContain("list_device_settings", await res.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Routes_require_the_desktop_token()
    {
        var (factory, _) = Boot();
        using (factory)
        {
            var anon = factory.CreateClient();
            Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/devices/settings")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsync("/deck/nexus-action", Json("""{"op":"deviceSetting"}"""))).StatusCode);
        }
    }

    [Theory]
    [InlineData("GET", "/devices/settings")]
    [InlineData("POST", "/devices/settings/{deviceId}/{field}")]
    [InlineData("POST", "/deck/nexus-action")]
    public void Routes_are_not_reachable_from_a_panel_session(string method, string pattern)
    {
        var (factory, _) = Boot();
        using (factory)
        {
            var endpoint = factory.Services.GetServices<EndpointDataSource>()
                .SelectMany(static source => source.Endpoints)
                .OfType<RouteEndpoint>()
                .FirstOrDefault(e =>
                    string.Equals(e.RoutePattern.RawText, pattern, StringComparison.Ordinal)
                    && (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains(method) ?? false));

            Assert.NotNull(endpoint);
            Assert.Null(endpoint!.Metadata.GetMetadata<AllowPanelAccess>());
        }
    }

    [Fact]
    public async Task Deck_nexus_action_runs_a_device_setting_through_the_executor_without_consent()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PostAsync("/deck/nexus-action", Json(
                """{"op":"deviceSetting","deviceId":"dev-1","settingId":"screen","mode":"toggle"}"""));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.False(_adapter.ScreenOn);

            await client.PostAsync("/deck/nexus-action", Json(
                """{"op":"deviceSetting","deviceId":"dev-1","settingId":"brightness","mode":"step","value":15}"""));
            Assert.Equal(55, _adapter.Brightness);
        }
    }

    [Theory]
    [InlineData("""{"op":"deviceSetting","deviceId":"missing","settingId":"screen","mode":"toggle"}""", HttpStatusCode.NotFound)]
    [InlineData("""{"op":"deviceSetting","deviceId":"dev-1","settingId":"nope","mode":"toggle"}""", HttpStatusCode.NotFound)]
    [InlineData("""{"op":"deviceSetting","deviceId":"dev-1","settingId":"brightness","mode":"set"}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"op":"deviceSetting"}""", HttpStatusCode.NotFound)]
    [InlineData("""{"op":"tryxSource","mode":"gallery"}""", HttpStatusCode.ServiceUnavailable)]
    [InlineData("""{"op":"lightingPreset"}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"op":"y70Power"}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"op":""}""", HttpStatusCode.BadRequest)]
    public async Task Deck_nexus_action_answers_a_press_that_wrote_nothing_with_the_matching_status(string body, HttpStatusCode expected)
    {
        var (factory, client) = Boot();
        using (factory)
        {
            var res = await client.PostAsync("/deck/nexus-action", Json(body));
            Assert.Equal(expected, res.StatusCode);
            Assert.Contains("\"error\":true", await res.Content.ReadAsStringAsync());
            Assert.Empty(_adapter.Applied);
        }
    }

    [Fact]
    public async Task Deck_nexus_action_reports_a_device_that_could_not_be_checked_as_503_and_a_refused_write_as_502()
    {
        var (factory, client) = Boot();
        using (factory)
        {
            _adapter.OwnsThrows = true;
            var unavailable = await client.PostAsync("/deck/nexus-action", Json(
                """{"op":"deviceSetting","deviceId":"dev-1","settingId":"screen","mode":"toggle"}"""));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);

            _adapter.OwnsThrows = false;
            _adapter.ApplyFailure = "device busy";
            var refused = await client.PostAsync("/deck/nexus-action", Json(
                """{"op":"deviceSetting","deviceId":"dev-1","settingId":"screen","mode":"toggle"}"""));
            Assert.Equal(HttpStatusCode.BadGateway, refused.StatusCode);
            Assert.Contains("device busy", await refused.Content.ReadAsStringAsync());
        }
    }
}
