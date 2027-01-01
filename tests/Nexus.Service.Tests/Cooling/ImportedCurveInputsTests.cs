using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Cloud;
using Nexus.Service.Cooling;
using Nexus.Service.Models.Cloud;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Models.Profiles;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Nexus.Service.Tests.Cloud;
using Nexus.Service.Tests.Integration;
using Xunit;

namespace Nexus.Service.Tests.Cooling;

public sealed class ImportedCurveInputsTests : IDisposable
{
    private const string IntelId = "/intelcpu/0/temperature/18";
    private const string AmdId = "/amdcpu/0/temperature/2";

    private static readonly TemperatureSource IntelPackage = Source(IntelId, "CPU Package", "CPU");
    private static readonly TemperatureSource AmdTctl = Source(AmdId, "Core (Tctl/Tdie)", "CPU");
    private static readonly TemperatureSource Gpu = Source("/gpu-nvidia/0/temperature/0", "GPU Core", "GPU");

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "nexus-rebind-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static TemperatureSource Source(string id, string name, string category) =>
        new() { Id = id, Name = name, Category = category };

    private static CurveDocument Curve(string inputId, string id = "preset-balanced") => new()
    {
        Id = id,
        Name = "Balanced",
        Type = "Graph",
        Input = new CurveInputDocument { Id = inputId, Type = "Temperature", Device = "CPU" },
    };

    private static NexusSettings SettingsWithCurve(string inputId)
    {
        var settings = new NexusSettings();
        settings.Cooling.CurvesSeeded = true;
        settings.Cooling.Curves.Add(Curve(inputId));
        return settings;
    }

    [Theory]
    [InlineData(IntelId, AmdId)]
    [InlineData(AmdId, IntelId)]
    public void A_missing_source_moves_to_this_pcs_cpu_temperature(string importedId, string localId)
    {
        var curve = Curve(importedId);
        var local = localId == AmdId ? AmdTctl : IntelPackage;

        var changed = ImportedCurveInputs.Rebind(new[] { curve }, new[] { Gpu, local });

        Assert.Equal(importedId, Assert.Single(changed).PreviousId);
        Assert.Equal(localId, curve.Input.Id);
        Assert.Equal("Temperature", curve.Input.Type);
        Assert.Equal("CPU", curve.Input.Device);
    }

    [Fact]
    public void The_package_sensor_wins_over_an_earlier_cpu_source()
    {
        var curve = Curve(AmdId);

        ImportedCurveInputs.Rebind(new[] { curve }, new[] { Source("/intelcpu/0/temperature/0", "CPU Core #1", "CPU"), IntelPackage });

        Assert.Equal(IntelId, curve.Input.Id);
    }

    [Theory]
    [InlineData("/gpu-nvidia/0/temperature/0")]
    [InlineData("")]
    public void A_present_or_empty_source_is_left_alone(string inputId)
    {
        var curve = Curve(inputId);

        Assert.Empty(ImportedCurveInputs.Rebind(new[] { curve }, new[] { AmdTctl, Gpu }));

        Assert.Equal(inputId, curve.Input.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Without_a_cpu_sensor_nothing_changes(bool gpuOnly)
    {
        var curve = Curve(IntelId);

        Assert.Empty(ImportedCurveInputs.Rebind(new[] { curve }, gpuOnly ? new[] { Gpu } : Array.Empty<TemperatureSource>()));

        Assert.Equal(IntelId, curve.Input.Id);
    }

    [Fact]
    public async Task File_import_saves_the_profile_with_this_pcs_cpu_temperature()
    {
        var (factory, client) = Boot(new SourceFans(AmdTctl));
        using (factory)
        {
            var settings = SettingsWithCurve(IntelId);
            settings.Cooling.HealSnapshot = new List<CurveDocument> { Curve(IntelId) };

            var saved = await ImportFile(factory, client, settings);

            Assert.Equal(AmdId, Assert.Single(saved.Curves).Input.Id);
            Assert.Equal(AmdId, Assert.Single(saved.HealSnapshot!).Input.Id);
        }
    }

    [Fact]
    public async Task File_import_rebinds_the_guard_curve()
    {
        var (factory, client) = Boot(new SourceFans(AmdTctl));
        using (factory)
        {
            var settings = SettingsWithCurve(IntelId);
            settings.Cooling.Curves.Add(Curve(IntelId, "guard-cpu"));

            var saved = await ImportFile(factory, client, settings);

            Assert.Equal(AmdId, Assert.Single(saved.Curves, c => c.Id == "guard-cpu").Input.Id);
        }
    }

    [Fact]
    public async Task File_import_that_replaces_a_profile_of_the_same_name_rebinds()
    {
        var (factory, client) = Boot(new SourceFans(AmdTctl));
        using (factory)
        {
            await ImportFile(factory, client, new NexusSettings());

            var saved = await ImportFile(factory, client, SettingsWithCurve(IntelId), "?replace=true");

            Assert.Equal(AmdId, Assert.Single(saved.Curves).Input.Id);
            Assert.Single(factory.Services.GetRequiredService<ProfileManager>().GetManifest().Profiles, p => p.Name == "From Intel");
        }
    }

    [Fact]
    public async Task File_import_survives_a_sensor_read_that_throws()
    {
        var (factory, client) = Boot(new SourceFans(AmdTctl) { Throws = true });
        using (factory)
        {
            var saved = await ImportFile(factory, client, SettingsWithCurve(IntelId));

            Assert.Equal(IntelId, Assert.Single(saved.Curves).Input.Id);
        }
    }

    [Fact]
    public async Task Cooling_preset_import_adds_its_curves_with_this_pcs_cpu_temperature()
    {
        var (factory, client) = Boot(new SourceFans(AmdTctl));
        using (factory)
        {
            var preset = new CoolingPreset { Id = "p1", Name = "Src", FanCurveAssignments = { ["fan1"] = "curve-1" } };
            var file = Nexus.Service.Profiles.PresetPackage.WriteCooling(preset, new[] { Curve(IntelId, "curve-1") });

            var response = await client.PostAsync("/cooling/presets/import", new ByteArrayContent(file));

            Assert.True(response.IsSuccessStatusCode);
            var curves = factory.Services.GetRequiredService<IConfigStore>().Load().Cooling.Curves;
            Assert.Equal(AmdId, Assert.Single(curves, c => c.Id == "curve-1").Input.Id);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cloud_library_restore_saves_this_pcs_cpu_temperature(bool ownMachine)
    {
        using var pc = new CloudPc(_tempDir);
        var installId = ownMachine ? pc.Accounts.ResolveStableInstallId() : "other-install";
        pc.Serve(installId, "p-remote", SettingsWithCurve(IntelId));
        var library = new CloudProfileLibraryService(pc.Api, pc.Accounts, pc.Profiles, pc.Store, pc.AppData, fans: new SourceFans(AmdTctl));

        var result = await library.ImportAsync(new CloudImportRequest { InstallId = installId, ProfileId = "p-remote" }, CancellationToken.None);

        Assert.True(result.Success);
        var restored = Assert.Single(pc.Profiles.GetManifest().Profiles, p => p.Id != pc.DefaultProfileId);
        var saved = pc.Profiles.ExportProfileForSync(restored.Id)!.Settings!;
        Assert.Equal(AmdId, Assert.Single(saved.Cooling.Curves).Input.Id);
    }

    [Fact]
    public async Task Live_sync_pull_keeps_the_other_pcs_source()
    {
        using var pc = new CloudPc(_tempDir);
        var sync = new CloudProfileSyncService(pc.Api, pc.Accounts, pc.Profiles, pc.Store, new SourceFans(AmdTctl), pc.AppData);
        var profileId = pc.DefaultProfileId;
        var baseHash = CloudProfileSyncService.HashPayload(pc.Profiles.ExportProfileForSync(profileId)!);
        pc.Store.Update(s => s.Auth!.CloudAccounts[0].ProfileSync[profileId] = new CloudProfileSyncRecord { Revision = 1, LastSyncedHash = baseHash });
        pc.Store.Update(s => s.Lighting.GlobalBrightness = 0.3f);
        pc.Store.FlushNow();
        pc.Serve(pc.Accounts.ResolveStableInstallId(), profileId, SettingsWithCurve(IntelId));
        await sync.RunSyncPassAsync("acct-1", CancellationToken.None);

        var result = await sync.ResolveConflictAsync(profileId, "cloud", CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(IntelId, Assert.Single(pc.Store.Load().Cooling.Curves).Input.Id);
    }

    private static async Task<CoolingSettings> ImportFile(
        WebApplicationFactory<Program> factory, HttpClient client, NexusSettings settings, string query = "")
    {
        var body = JsonSerializer.Serialize(
            new ProfileExport { Name = "From Intel", Settings = settings }, PersistenceJsonContext.Default.ProfileExport);

        var response = await client.PostAsync("/profiles/import" + query, new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var profileId = result.RootElement.GetProperty("profile").GetProperty("id").GetString()!;
        return factory.Services.GetRequiredService<ProfileManager>().ExportProfileForSync(profileId)!.Settings!.Cooling;
    }

    private static (WebApplicationFactory<Program> Factory, HttpClient Client) Boot(IFanControlProvider fans)
    {
        var factory = new NexusAppFactory().WithWebHostBuilder(b =>
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IFanControlProvider>();
                s.AddSingleton(fans);
            }));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", factory.Services.GetRequiredService<TokenService>().Token);
        factory.Services.GetRequiredService<ProfileManager>().Initialize();
        return (factory, client);
    }

    /// <summary>A signed-in PC with real stores under a temp dir and a fake cloud.</summary>
    private sealed class CloudPc : IDisposable
    {
        public JsonConfigStore Store { get; }
        public ProfileManager Profiles { get; }
        public FakeCloudApiClient Api { get; } = new();
        public CloudAccountService Accounts { get; }
        public Nexus.Service.Widgets.AppDataStore AppData { get; }
        public string DefaultProfileId { get; }

        public CloudPc(string dir)
        {
            Directory.CreateDirectory(dir);
            Store = new JsonConfigStore(Path.Combine(dir, "settings.json"));
            Profiles = new ProfileManager(Store, autosave: false);
            Profiles.Initialize();
            DefaultProfileId = Profiles.GetActiveEntry()!.Id;
            Accounts = new CloudAccountService(Api, Store, TimeProvider.System);
            AppData = new Nexus.Service.Widgets.AppDataStore(() => Path.Combine(dir, "app-data"), () => Profiles.ActiveProfileId);
            Store.Update(s =>
            {
                s.Auth ??= new AuthSettings();
                s.Auth.CloudAccounts.Add(new CloudAccountRecord { AccountId = "acct-1", RefreshToken = "refresh-1" });
                s.Auth.ActiveCloudAccountId = "acct-1";
            });
            Api.OnRefresh = _ => CloudApiResult<CloudAuthSession>.Ok(new CloudAuthSession
            {
                AccessToken = "access-1",
                RefreshToken = "refresh-1",
                Account = new CloudAccountDto { Id = "acct-1", Email = "x@example.com", Username = "x", EmailVerified = true },
            });
        }

        public void Serve(string installId, string profileId, NexusSettings payload)
        {
            Api.OnListDevices = _ => CloudApiResult<List<CloudDeviceDto>>.Ok(new List<CloudDeviceDto>
            {
                new() { InstallId = installId, Hostname = "OTHER-PC", LastSeenAt = "t" },
            });
            Api.OnListProfiles = _ => CloudApiResult<List<CloudProfileSummaryDto>>.Ok(new List<CloudProfileSummaryDto>
            {
                new() { InstallId = installId, ProfileId = profileId, Name = "Default", Revision = 2, UpdatedAt = "t", UpdatedByInstallId = "other" },
            });
            Api.OnGetProfile = (_, _, _) => CloudApiResult<CloudProfileDto>.Ok(new CloudProfileDto
            {
                InstallId = installId,
                ProfileId = profileId,
                Name = "Default",
                Revision = 2,
                Payload = new ProfileExport { Name = "Default", Settings = payload },
            });
        }

        public void Dispose()
        {
            Profiles.Dispose();
            Store.Dispose();
        }
    }

    private sealed class SourceFans(params TemperatureSource[] sources) : IFanControlProvider
    {
        public IReadOnlyList<FanChannel> GetFanChannels() => Array.Empty<FanChannel>();
        public bool Throws { get; init; }
        public IReadOnlyList<TemperatureSource> GetTemperatureSources() =>
            Throws ? throw new InvalidOperationException("sensor library unavailable") : sources;
        public float? ReadTemperature(string sensorId) => null;
        public int SetFanSpeed(string channelId, int dutyPercent) => dutyPercent;
        public void DriveFanSpeed(string channelId, int dutyPercent) { }
        public void ReleaseFan(string channelId) { }
        public void ReleaseAll() { }
        public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
            IReadOnlyList<string> fanIds, IProgress<FanCalibrationProgress> progress, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());
    }
}
