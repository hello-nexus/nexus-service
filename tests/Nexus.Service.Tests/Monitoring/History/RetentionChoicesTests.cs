using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.Monitoring.History;
using Nexus.Service.Monitoring.History.Binary;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Nexus.Service.Tests.Integration;
using Xunit;

namespace Nexus.Service.Tests.Monitoring.History;

public sealed class RetentionChoicesTests
{
    public static TheoryData<int> Choices => new() { 7, 30, 90, 182, 365 };

    [Theory]
    [MemberData(nameof(Choices))]
    public void NormalizeRetentionDays_KeepsEveryOfferedChoice(int days) =>
        Assert.Equal(days, MetricsHistory.NormalizeRetentionDays(days));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-90)]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(29)]
    [InlineData(89)]
    [InlineData(91)]
    [InlineData(183)]
    [InlineData(366)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void NormalizeRetentionDays_MapsAnythingElseToTheDefault(int days) =>
        Assert.Equal(MetricsHistory.DefaultRetentionDays, MetricsHistory.NormalizeRetentionDays(days));

    [Fact]
    public void DefaultRetention_IsNinetyDays_AndOneOfTheChoices()
    {
        Assert.Equal(90, MetricsHistory.DefaultRetentionDays);
        Assert.Contains(MetricsHistory.DefaultRetentionDays, MetricsHistory.RetentionChoicesDays);
        Assert.Equal(new[] { 7, 30, 90, 182, 365 }, MetricsHistory.RetentionChoicesDays);
    }

    [Fact]
    public void MonitoringSettings_DefaultsToNinetyDays_AndMissingKeyDeserializesToIt()
    {
        Assert.Equal(90, new MonitoringSettings().HistoryRetentionDays);
        var parsed = JsonSerializer.Deserialize("{\"monitoring\":{\"eventsEnabled\":false}}", PersistenceJsonContext.Default.NexusSettings)!;
        Assert.Equal(90, parsed.Monitoring.HistoryRetentionDays);
    }

    [Fact]
    public void MonitoringSettings_RetentionRoundTripsThroughPersistence()
    {
        var settings = new NexusSettings();
        settings.Monitoring.HistoryRetentionDays = 365;

        var json = JsonSerializer.Serialize(settings, PersistenceJsonContext.Default.NexusSettings);
        var back = JsonSerializer.Deserialize(json, PersistenceJsonContext.Default.NexusSettings)!;

        Assert.Equal(365, back.Monitoring.HistoryRetentionDays);
    }

    [Fact]
    public void WithMachineFieldsFrom_CarriesTheRetention()
    {
        var machine = new MonitoringSettings { HistoryRetentionDays = 30 };

        var profile = new MonitoringSettings { HistoryRetentionDays = 365 }.WithMachineFieldsFrom(machine);

        Assert.Equal(30, profile.HistoryRetentionDays);
    }

    [Theory]
    [InlineData(7, 83)]
    [InlineData(30, 60)]
    [InlineData(90, 0)]
    [InlineData(182, 0)]
    [InlineData(365, 0)]
    public void LongTierExtraDays_FillsTheGapToTheTemperatureRetention(int retention, int extra) =>
        Assert.Equal(extra, BinaryMetricsHistoryStore.LongTierExtraDays(retention));

    [Fact]
    public void StoreWithInjectedRetention_OpensAndAcceptsEveryChoice()
    {
        foreach (var days in MetricsHistory.RetentionChoicesDays)
        {
            var dir = Path.Combine(Path.GetTempPath(), "nexus-retention-" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                using var store = new BinaryMetricsHistoryStore(dir, () => days);
                store.Append(new[] { new MetricSample(1_000, 12.5, 30, null, null, null, Array.Empty<GpuReading>(), Array.Empty<FanReading>()) }, null);
                Assert.Equal(12.5, Assert.Single(store.Query(0, 10_000)).CpuPercent);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
    }
}

public sealed class RetentionPreferencesRouteTests : IClassFixture<NexusAppFactory>
{
    private readonly NexusAppFactory _factory;

    public RetentionPreferencesRouteTests(NexusAppFactory factory)
    {
        _factory = factory;
        _factory.ResetSettings();
    }

    private HttpClient AuthedClient()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", _factory.Services.GetRequiredService<TokenService>().Token);
        return client;
    }

    private static Task<HttpResponseMessage> Post(HttpClient client, string monitoringJson) =>
        client.PostAsync("/preferences", new StringContent("{\"monitoring\":{" + monitoringJson + "}}", Encoding.UTF8, "application/json"));

    private static async Task<int> Read(HttpClient client)
    {
        using var doc = JsonDocument.Parse(await client.GetStringAsync("/preferences"));
        return doc.RootElement.GetProperty("monitoring").GetProperty("historyRetentionDays").GetInt32();
    }

    [Theory]
    [InlineData(7, 7)]
    [InlineData(30, 30)]
    [InlineData(182, 182)]
    [InlineData(365, 365)]
    [InlineData(45, 90)]
    [InlineData(0, 90)]
    [InlineData(-30, 90)]
    [InlineData(100000, 90)]
    public async Task Patch_StoresTheNormalizedRetention(int sent, int stored)
    {
        var client = AuthedClient();

        var res = await Post(client, $"\"historyRetentionDays\":{sent}");

        Assert.Equal(System.Net.HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(stored, await Read(client));
        Assert.Equal(stored, _factory.Services.GetRequiredService<IConfigStore>().Load().Monitoring.HistoryRetentionDays);
    }

    [Fact]
    public async Task Patch_WithoutTheField_LeavesRetentionAlone()
    {
        var client = AuthedClient();
        await Post(client, "\"historyRetentionDays\":30");

        await Post(client, "\"eventsEnabled\":false");

        Assert.Equal(30, await Read(client));
    }

    [Fact]
    public async Task FreshSettings_ReportNinetyDays() =>
        Assert.Equal(90, await Read(AuthedClient()));
}
