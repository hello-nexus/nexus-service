using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Devices;
using Nexus.Service.Lighting.Mappings;
using Nexus.Service.Models.Devices;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Nexus.Service.Tests.Integration;

namespace Nexus.Service.Tests.Profiles;

/// <summary>Shared fixtures: an MS-7E56 board as a real install stores it, with the header wiring a user builds on top.</summary>
internal static class WiringFixture
{
    public const string Board = "openrgb-s-7E5600000001";
    public const string Serial = "7E5600000001";
    public const string Header = Board + "-1";
    public const string AbsentHeader = "openrgb-s-0BSENT000002-0";
    public const string Keyboard = "keeb:hub-K1";

    /// <summary>The fixture's settings.json: four headers seeded at the 60 default, nothing wired, as a fresh install leaves them.</summary>
    public static NexusSettings PriorState()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "msi761-ms7e56-four-zone", "settings.json");
        return JsonSerializer.Deserialize(File.ReadAllText(path), PersistenceJsonContext.Default.NexusSettings)!;
    }

    /// <summary>The same board with two fans chained on header 1, a mapping on the first fan's card, a resized header 2, and a header on a board this PC lacks.</summary>
    public static NexusSettings Wired()
    {
        var s = PriorState();
        var d = s.Devices;
        d.PortChains[Header + ":seg0"] = [new ChainEntry { Key = "generic:fan", LedCount = 24 }, new ChainEntry { Key = "generic:fan", LedCount = 24 }];
        d.ZoneLedCounts[Header] = 48;
        d.ZonePartitions[Header] =
        [
            new ZoneDef { Name = "Fan 1", Slices = [new ZoneSlice { Segment = 0, Start = 0, Count = 24 }] },
            new ZoneDef { Name = "Fan 2", Slices = [new ZoneSlice { Segment = 0, Start = 24, Count = 24 }] },
        ];
        d.AppliedMappings[Header + ":z0"] = new AppliedMappingRef { Source = "file", Name = "Ring fan", ContentHash = "abc" };
        d.LedGroups[Header + ":z1"] = [new MappingGroup { Name = "Outer" }];
        d.DeviceLedOverrides[Header] = [new SegmentLedOverride { Segment = 0, LedIndex = 3, Disabled = true }];
        d.DeviceAspectRatios[Header] = 1.5f;
        d.ZoneLedCounts[Board + "-2"] = 30;
        d.ZoneLedCounts[AbsentHeader] = 90;
        d.PortChains[AbsentHeader + ":seg0"] = [new ChainEntry { Key = "generic:strip", LedCount = 90 }];
        return s;
    }

    public static readonly string[] LiveCards = [Board + "-0", Header, Board + "-2", Board + "-3", Keyboard];

    public static void AddKeyboardWiring(DevicesSettings d)
    {
        d.DeviceLedOverrides[Keyboard] = [new SegmentLedOverride { Segment = 0, LedIndex = 7, U = 0.5f, V = 0.5f }];
        d.LedGroups[Keyboard] = [new MappingGroup { Name = "WASD" }];
    }
}

public class DeviceWiringBackupTests
{
    private static DeviceWiring CaptureOf(NexusSettings s)
    {
        return DeviceWiringBackup.Capture(new FixedStore(s))!;
    }

    [Theory]
    [InlineData("openrgb-s-7E5600000001-1:seg0", "openrgb-s-7E5600000001-1")]
    [InlineData("openrgb-s-7E5600000001-1:z3", "openrgb-s-7E5600000001-1")]
    [InlineData("openrgb-s-7E5600000001-1", "openrgb-s-7E5600000001-1")]
    [InlineData("smarthub:ABC:port2", "smarthub:ABC:port2")]
    public void OwnerOf_strips_only_chain_and_partition_suffixes(string key, string owner)
    {
        Assert.Equal(owner, DeviceWiringBackup.OwnerOf(key));
    }

    [Fact]
    public void Capture_copies_every_wiring_field_detached_from_the_live_settings()
    {
        var wired = WiringFixture.Wired();

        var w = CaptureOf(wired);

        Assert.Equal(48, w.ZoneLedCounts[WiringFixture.Header]);
        Assert.Equal(2, w.PortChains[WiringFixture.Header + ":seg0"].Count);
        Assert.Equal(2, w.ZonePartitions[WiringFixture.Header].Count);
        Assert.Equal("Ring fan", w.AppliedMappings[WiringFixture.Header + ":z0"].Name);
        Assert.Single(w.LedGroups[WiringFixture.Header + ":z1"]);
        Assert.Single(w.DeviceLedOverrides[WiringFixture.Header]);
        Assert.Equal(1.5f, w.DeviceAspectRatios[WiringFixture.Header]);
        w.PortChains[WiringFixture.Header + ":seg0"].Clear();
        Assert.Equal(2, wired.Devices.PortChains[WiringFixture.Header + ":seg0"].Count);
    }

    [Fact]
    public void Capture_of_an_unwired_install_is_null_so_the_file_gains_no_field()
    {
        var s = WiringFixture.PriorState();
        s.Devices.ZoneLedCounts.Clear();
        Assert.Null(DeviceWiringBackup.Capture(new FixedStore(s)));
    }

    [Fact]
    public void Restore_wires_present_devices_skips_absent_ones_and_keeps_every_other_devices_wiring()
    {
        var file = CaptureOf(WiringFixture.Wired());
        var live = WiringFixture.PriorState();
        WiringFixture.AddKeyboardWiring(live.Devices);
        // A header the file covers takes the file's state, even one rewired here since.
        live.Devices.ZoneLedCounts[WiringFixture.Board + "-3"] = 72;

        var result = DeviceWiringBackup.Restore(live, file, WiringFixture.LiveCards);

        var d = live.Devices;
        Assert.Equal(48, d.ZoneLedCounts[WiringFixture.Header]);
        Assert.Equal(2, d.PortChains[WiringFixture.Header + ":seg0"].Count);
        Assert.Equal(2, d.ZonePartitions[WiringFixture.Header].Count);
        Assert.Equal("Ring fan", d.AppliedMappings[WiringFixture.Header + ":z0"].Name);
        Assert.Single(d.LedGroups[WiringFixture.Header + ":z1"]);
        Assert.Single(d.DeviceLedOverrides[WiringFixture.Header]);
        Assert.Equal(30, d.ZoneLedCounts[WiringFixture.Board + "-2"]);
        Assert.Equal(60, d.ZoneLedCounts[WiringFixture.Board + "-0"]);

        Assert.False(d.ZoneLedCounts.ContainsKey(WiringFixture.AbsentHeader));
        Assert.False(d.PortChains.ContainsKey(WiringFixture.AbsentHeader + ":seg0"));
        Assert.DoesNotContain(WiringFixture.AbsentHeader, result.RestoredIds);
        Assert.Equal([WiringFixture.AbsentHeader], result.Absent);
        Assert.Equal(4, result.Restored);
        Assert.Equal(1.5f, d.DeviceAspectRatios[WiringFixture.Header]);

        Assert.Equal(60, d.ZoneLedCounts[WiringFixture.Board + "-3"]);
        Assert.Equal(7, Assert.Single(d.DeviceLedOverrides[WiringFixture.Keyboard]).LedIndex);
        Assert.Equal("WASD", Assert.Single(d.LedGroups[WiringFixture.Keyboard]).Name);
    }

    [Fact]
    public void Restore_finds_a_device_whose_live_cards_are_already_partitioned()
    {
        var file = CaptureOf(WiringFixture.Wired());
        var live = WiringFixture.PriorState();
        live.Devices.PortChains[WiringFixture.Header + ":seg0"] = [new ChainEntry { Key = "generic:strip", LedCount = 10 }];
        live.Devices.ZonePartitions[WiringFixture.Header] = [new ZoneDef { Name = "Strip" }];
        live.Devices.AppliedMappings[WiringFixture.Header + ":z0"] = new AppliedMappingRef { Name = "Stale" };

        DeviceWiringBackup.Restore(live, file, [WiringFixture.Header + ":z0"]);

        Assert.Equal("generic:fan", live.Devices.PortChains[WiringFixture.Header + ":seg0"][0].Key);
        Assert.Equal(2, live.Devices.ZonePartitions[WiringFixture.Header].Count);
        Assert.Equal("Ring fan", live.Devices.AppliedMappings[WiringFixture.Header + ":z0"].Name);
    }

    [Fact]
    public void Restore_drops_a_negative_count_but_still_clears_the_devices_old_one()
    {
        var file = CaptureOf(WiringFixture.Wired());
        file.ZoneLedCounts[WiringFixture.Board + "-2"] = -5;
        var live = WiringFixture.PriorState();

        DeviceWiringBackup.Restore(live, file, WiringFixture.LiveCards);

        Assert.False(live.Devices.ZoneLedCounts.ContainsKey(WiringFixture.Board + "-2"));
    }

    private static DeviceWiring Parse(string json) =>
        JsonSerializer.Deserialize(json, PersistenceJsonContext.Default.DeviceWiring)!;

    [Theory]
    [InlineData("""{"zonePartitions":{"H":[null]}}""")]
    [InlineData("""{"zonePartitions":{"H":[{"name":"A","slices":[null]}]}}""")]
    [InlineData("""{"portChains":{"H:seg0":[null]}}""")]
    [InlineData("""{"deviceLedOverrides":{"H":[null]}}""")]
    [InlineData("""{"ledGroups":{"H:z0":[{"name":"G","ranges":[null]}]}}""")]
    [InlineData("""{"appliedMappings":{"H:z0":{"name":"M","artifact":{"zones":[null]}}}}""")]
    [InlineData("""{"zonePartitions":{"H":null},"zoneLedCounts":{"H":40}}""")]
    public void A_device_with_a_null_element_in_the_file_keeps_its_live_wiring(string json)
    {
        var file = Parse(json.Replace("\"H", "\"" + WiringFixture.Header));
        var live = WiringFixture.PriorState();
        live.Devices.ZonePartitions[WiringFixture.Header] = [new ZoneDef { Name = "Live", Slices = [new ZoneSlice { Count = 60 }] }];
        var before = JsonSerializer.Serialize(live.Devices, PersistenceJsonContext.Default.DevicesSettings);

        var result = DeviceWiringBackup.Restore(live, file, WiringFixture.LiveCards);

        Assert.Equal([WiringFixture.Header], result.Invalid);
        Assert.Equal(0, result.Restored);
        Assert.Equal(before, JsonSerializer.Serialize(live.Devices, PersistenceJsonContext.Default.DevicesSettings));
    }

    [Fact]
    public void A_null_property_in_the_file_restores_as_its_default_and_never_as_null()
    {
        var file = Parse("""{"zonePartitions":{"H":[{"name":null,"slices":null}]},"ledGroups":{"H:z0":[{"name":null,"ranges":null}]}}""".Replace("\"H", "\"" + WiringFixture.Header));
        var live = WiringFixture.PriorState();

        var result = DeviceWiringBackup.Restore(live, file, WiringFixture.LiveCards);

        Assert.Equal(1, result.Restored);
        var def = Assert.Single(live.Devices.ZonePartitions[WiringFixture.Header]);
        Assert.Equal("", def.Name);
        Assert.NotNull(def.Slices);
        var group = Assert.Single(live.Devices.LedGroups[WiringFixture.Header + ":z0"]);
        Assert.Equal("", group.Name);
        Assert.NotNull(group.Ranges);
    }

    [Fact]
    public void A_restore_that_changes_a_partition_drops_the_old_cards_per_zone_state_but_keeps_their_layouts()
    {
        var file = CaptureOf(WiringFixture.Wired());
        var live = WiringFixture.PriorState();
        var oldCard = WiringFixture.Header + ":z0";
        live.Devices.ZonePartitions[WiringFixture.Header] = [new ZoneDef { Name = "Strip", Slices = [new ZoneSlice { Count = 60 }] }];
        live.Devices.LightingDevicePrefs[oldCard] = new LightingDevicePreference { Brightness = 10 };
        live.Devices.DisabledLightingDevices = [oldCard, WiringFixture.Board + "-0"];
        live.Lighting.DeviceLayouts[oldCard] = new DeviceLayout();
        live.Devices.LightingDevicePrefs[WiringFixture.Board + "-2"] = new LightingDevicePreference { Brightness = 20 };

        DeviceWiringBackup.Restore(live, file, [oldCard, WiringFixture.Board + "-0", WiringFixture.Board + "-2"]);

        Assert.False(live.Devices.LightingDevicePrefs.ContainsKey(oldCard));
        Assert.Equal([WiringFixture.Board + "-0"], live.Devices.DisabledLightingDevices);
        Assert.True(live.Lighting.DeviceLayouts.ContainsKey(oldCard));
        Assert.Equal("Ring fan", live.Devices.AppliedMappings[oldCard].Name);
        // Header 2's partition is unchanged, so its card keeps its state.
        Assert.Equal(20, live.Devices.LightingDevicePrefs[WiringFixture.Board + "-2"].Brightness);
    }

    [Fact]
    public void Restore_with_no_present_device_changes_nothing()
    {
        var file = CaptureOf(WiringFixture.Wired());
        var live = WiringFixture.PriorState();
        var before = JsonSerializer.Serialize(live.Devices, PersistenceJsonContext.Default.DevicesSettings);

        Assert.Equal(0, DeviceWiringBackup.Restore(live, file, ["corsair-something"]).Restored);
        Assert.Equal(before, JsonSerializer.Serialize(live.Devices, PersistenceJsonContext.Default.DevicesSettings));
    }

    [Fact]
    public void The_shareable_extract_used_by_cloud_sync_carries_no_wiring_and_no_device_serial()
    {
        var extract = ProfileSharing.ExtractShareable(WiringFixture.Wired());

        var d = extract.Devices;
        Assert.Empty(d.ZoneLedCounts);
        Assert.Empty(d.PortChains);
        Assert.Empty(d.ZonePartitions);
        Assert.Empty(d.DeviceLedOverrides);
        Assert.Empty(d.AppliedMappings);
        Assert.Empty(d.LedGroups);
        Assert.DoesNotContain(WiringFixture.Serial, JsonSerializer.Serialize(d, PersistenceJsonContext.Default.DevicesSettings));
        // The Lighting category names cards by id on its own; the wiring adds nothing to the payload.
        var unwired = WiringFixture.Wired();
        unwired.Devices = new DevicesSettings();
        Assert.Equal(
            JsonSerializer.Serialize(ProfileSharing.ExtractShareable(unwired), PersistenceJsonContext.Default.NexusSettings),
            JsonSerializer.Serialize(extract, PersistenceJsonContext.Default.NexusSettings));
    }
}

internal sealed class FixedStore(NexusSettings settings) : IConfigStore
{
    public string SettingsPath => ":memory:";
    public NexusSettings Load() => settings;
    public void Update(Action<NexusSettings> mutator) => mutator(settings);
    public void FlushNow() { }
    public void Reload() { }
    public event Action? OnChanged { add { } remove { } }
}

public sealed class WiringHostFactory : NexusAppFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ILightingDeviceProvider>();
            services.AddSingleton<ILightingDeviceProvider>(sp =>
                new WiringCardsProvider(new StubDeviceProvider(sp.GetRequiredService<IConfigStore>())));
        });
    }
}

/// <summary>Shows the fixture board's header cards and a keyboard, as this PC's lighting device list.</summary>
internal sealed class WiringCardsProvider(StubDeviceProvider inner) : ILightingDeviceProvider
{
    public bool IsConnected => true;

    public GetLightingDevicesResponse GetAll() => new()
    {
        IsInit = true,
        Devices = WiringFixture.LiveCards.Select(id => new LightingDevice { Id = id, Name = id, LedCount = 60 }).ToList(),
    };

    public void SetDisabled(IReadOnlyList<string> ids) => inner.SetDisabled(ids);
    public void SetPower(string id, bool on) => inner.SetPower(id, on);
    public void SetBrightness(string id, int brightness) => inner.SetBrightness(id, brightness);
    public void SetHue(string id, float hue) => inner.SetHue(id, hue);
    public void SetSaturation(string id, float saturation) => inner.SetSaturation(id, saturation);
    public void SetZoneLedCount(string id, int count) => inner.SetZoneLedCount(id, count);
    public void Identify(string id, int durationMs) => inner.Identify(id, durationMs);
}

/// <summary>The local profile file through the real routes: it carries and restores the wiring; cloud sync and a rep's export never see it.</summary>
public sealed class DeviceWiringRoutesTests : IClassFixture<WiringHostFactory>
{
    private readonly WiringHostFactory _factory;

    public DeviceWiringRoutesTests(WiringHostFactory factory)
    {
        _factory = factory;
        _factory.ResetSettings();
        Store.Update(s => s.Devices = WiringFixture.Wired().Devices);
    }

    private IConfigStore Store => _factory.Services.GetRequiredService<IConfigStore>();
    private ProfileManager Profiles => _factory.Services.GetRequiredService<ProfileManager>();

    private HttpClient Desktop(bool rep = false)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _factory.Services.GetRequiredService<TokenService>().Token);
        if (rep)
        {
            client.DefaultRequestHeaders.Add(RemoteAssistDenylist.ActorHeader, RemoteAssistDenylist.ActorRep);
        }
        return client;
    }

    /// <summary>Exports a fresh profile; the caller deletes it.</summary>
    private async Task<(string Json, string Id)> Export(bool rep = false)
    {
        var created = await Desktop().PostAsync("/profiles/create", new StringContent($$"""{"name":"Wiring{{Guid.NewGuid():N}}"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using var made = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = made.RootElement.GetProperty("profile").GetProperty("id").GetString()!;
        return (await Desktop(rep).GetStringAsync($"/profiles/{id}/export"), id);
    }

    private async Task<string> ExportAndDelete(bool rep = false)
    {
        var (json, id) = await Export(rep);
        await Desktop().DeleteAsync("/profiles/" + id);
        return json;
    }

    /// <summary>The response's wiring outcome.</summary>
    private async Task<JsonElement> Import(string json, bool replace)
    {
        var res = await Desktop().PostAsync("/profiles/import" + (replace ? "?replace=true" : ""), new StringContent(json, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        // The shared host caps the profile library, so each import cleans up after itself.
        await Desktop().DeleteAsync("/profiles/" + doc.RootElement.GetProperty("profile").GetProperty("id").GetString());
        return doc.RootElement.GetProperty("wiring").Clone();
    }

    /// <summary>The importing PC: the fixture's fresh-install headers plus a keyboard wired here.</summary>
    private void ReinstalledPc() => Store.Update(s =>
    {
        s.Devices = WiringFixture.PriorState().Devices;
        WiringFixture.AddKeyboardWiring(s.Devices);
    });

    [Fact]
    public async Task The_file_carries_the_wiring_and_a_replace_import_restores_it_for_devices_on_this_pc()
    {
        var json = await ExportAndDelete();
        using (var doc = JsonDocument.Parse(json))
        {
            var wiring = doc.RootElement.GetProperty("deviceWiring");
            Assert.Equal(48, wiring.GetProperty("zoneLedCounts").GetProperty(WiringFixture.Header).GetInt32());
            Assert.True(wiring.GetProperty("portChains").TryGetProperty(WiringFixture.Header + ":seg0", out _));
        }
        ReinstalledPc();

        var outcome = await Import(json, replace: true);

        Assert.Equal("applied", outcome.GetProperty("outcome").GetString());
        Assert.Equal(4, outcome.GetProperty("restored").GetInt32());
        Assert.Equal(WiringFixture.AbsentHeader, Assert.Single(outcome.GetProperty("absent").EnumerateArray()).GetString());
        Assert.Empty(outcome.GetProperty("invalid").EnumerateArray());
        var d = Store.Load().Devices;
        Assert.Equal(48, d.ZoneLedCounts[WiringFixture.Header]);
        Assert.Equal(2, d.PortChains[WiringFixture.Header + ":seg0"].Count);
        Assert.Equal(2, d.ZonePartitions[WiringFixture.Header].Count);
        Assert.Equal("Ring fan", d.AppliedMappings[WiringFixture.Header + ":z0"].Name);
        Assert.Equal(30, d.ZoneLedCounts[WiringFixture.Board + "-2"]);
        Assert.False(d.ZoneLedCounts.ContainsKey(WiringFixture.AbsentHeader));
        Assert.False(d.PortChains.ContainsKey(WiringFixture.AbsentHeader + ":seg0"));
        Assert.Equal("WASD", Assert.Single(d.LedGroups[WiringFixture.Keyboard]).Name);
    }

    [Fact]
    public async Task A_file_imported_as_a_new_profile_leaves_the_wiring_alone()
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(await ExportAndDelete())!.AsObject();
        node["name"] = "Fresh" + Guid.NewGuid().ToString("N");
        ReinstalledPc();

        var outcome = await Import(node.ToJsonString(), replace: false);

        Assert.Equal("skipped_new_profile", outcome.GetProperty("outcome").GetString());

        var d = Store.Load().Devices;
        Assert.Equal(60, d.ZoneLedCounts[WiringFixture.Header]);
        Assert.Empty(d.PortChains);
    }

    [Fact]
    public async Task A_reps_export_and_the_cloud_sync_payload_carry_no_wiring_and_no_device_serial()
    {
        var repJson = await ExportAndDelete(rep: true);
        using (var doc = JsonDocument.Parse(repJson))
        {
            Assert.False(doc.RootElement.TryGetProperty("deviceWiring", out _));
            Assert.DoesNotContain(WiringFixture.Serial, doc.RootElement.GetProperty("settings").GetProperty("devices").GetRawText());
        }

        var (_, id) = await Export();
        var sync = Profiles.ExportProfileForSync(id);
        await Desktop().DeleteAsync("/profiles/" + id);
        Assert.NotNull(sync);
        Assert.Null(sync.DeviceWiring);
        Assert.DoesNotContain("deviceWiring", JsonSerializer.Serialize(sync, PersistenceJsonContext.Default.ProfileExport));
        Assert.DoesNotContain("deviceWiring", JsonSerializer.Serialize(sync, AppJsonContext.Default.ProfileExport));
        Assert.DoesNotContain(WiringFixture.Serial, JsonSerializer.Serialize(sync.Settings!.Devices, PersistenceJsonContext.Default.DevicesSettings));
    }
}
