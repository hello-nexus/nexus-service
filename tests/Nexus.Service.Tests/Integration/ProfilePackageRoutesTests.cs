using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Deck;
using Nexus.Service.Media;
using Nexus.Service.Models.Panel;
using Nexus.Service.Models.Profiles;
using Nexus.Service.Panel;
using Nexus.Service.Peripherals.CorsairLink;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Persistence;
using Nexus.Service.Profiles;
using Nexus.Service.Serialization;
using Nexus.Service.Widgets;

namespace Nexus.Service.Tests.Integration;

public sealed class ProfilePackageFactory : NexusAppFactory
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "nexus-profile-package-" + Guid.NewGuid().ToString("N"));

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<DeckImageStore>();
            services.AddSingleton(new DeckImageStore(Path.Combine(Root, "deck-images")));
            services.RemoveAll<PanelBgLibrary>();
            services.AddSingleton(new PanelBgLibrary(Path.Combine(Root, "panel-bg")));
            services.RemoveAll<MediaLibrary>();
            services.AddSingleton(new MediaLibrary(Path.Combine(Root, "media")));
            services.RemoveAll<Slv3LcdMediaLibrary>();
            services.AddSingleton(new Slv3LcdMediaLibrary(Path.Combine(Root, "slv3")));
            services.RemoveAll<CorsairLinkLcdMediaLibrary>();
            services.AddSingleton(new CorsairLinkLcdMediaLibrary(Path.Combine(Root, "corsair")));
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            try { Directory.Delete(Root, recursive: true); } catch { /* best effort */ }
        }
    }
}

public sealed class ProfilePackageRoutesTests : IDisposable
{
    private const string PanelId = "profile-package-panel";

    private readonly ProfilePackageFactory _factory = new();

    public ProfilePackageRoutesTests()
    {
        Profiles.Initialize();
    }

    public void Dispose() => _factory.Dispose();

    private IConfigStore Store => _factory.Services.GetRequiredService<IConfigStore>();
    private ProfileManager Profiles => _factory.Services.GetRequiredService<ProfileManager>();
    private string Dir(string name) => Path.Combine(_factory.Root, name);

    [Fact]
    public async Task RoundTrip_RestoresDeletedAssets_AndRewritesTheIds()
    {
        var imageId = Seed();
        var file = await Export();

        DeleteLibraries();

        var res = await Desktop().PostAsync("/profiles/import?replace=true", new ByteArrayContent(file));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var s = Store.Load();
        var record = s.PanelDevices[PanelId];
        var background = record.BackgroundMediaId!;
        Assert.NotEqual("bg-live", background);
        Assert.True(File.Exists(Path.Combine(Dir("panel-bg"), PanelId, background, "media.png")));
        var presetBackground = record.Presets!.Single().BackgroundMediaOrder!.Single();
        Assert.NotEqual("bg-preset", presetBackground);
        Assert.True(File.Exists(Path.Combine(Dir("panel-bg"), PanelId, presetBackground, "media.png")));

        Assert.NotEqual("light-live", s.Lighting.LastMediaId);
        Assert.True(File.Exists(Path.Combine(Dir("media"), s.Lighting.LastMediaId, "frames.bin")));
        var lookMedia = s.Lighting.LayoutPresets.Single().Look!.LastMediaId;
        Assert.NotEqual("light-preset", lookMedia);
        Assert.True(File.Exists(Path.Combine(Dir("media"), lookMedia, "frames.bin")));

        var slv3 = s.Devices.TlLcdScreens["screen-1"].MediaId!;
        Assert.NotEqual("tl-media", slv3);
        Assert.True(File.Exists(Path.Combine(Dir("slv3"), slv3, "frame-0001.jpg")));
        var corsair = s.Devices.Corsair.LcdSelectedMediaId!;
        Assert.NotEqual("corsair-media", corsair);
        Assert.True(File.Exists(Path.Combine(Dir("corsair"), corsair, "frame-0000.jpg")));

        Assert.NotNull(_factory.Services.GetRequiredService<DeckImageStore>().TryLoad(imageId));
    }

    [Fact]
    public async Task Export_CarriesOnlyReferencedAssets_EachOnce()
    {
        var imageId = Seed();
        var images = _factory.Services.GetRequiredService<DeckImageStore>();
        var unreferenced = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            unreferenced.Add(images.Store(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, (byte)(100 + i) })!);
            Item($"panel-bg/{PanelId}/bg-spare-{i}", ("meta.json", $$"""{"id":"bg-spare-{{i}}"}"""), ("media.png", "spare"));
            Item($"media/light-spare-{i}", ("meta.json", $$"""{"id":"light-spare-{{i}}","width":1,"height":1,"fps":1}"""), ("thumb.jpg", "s"), ("frames.bin", "s"));
            Item($"slv3/tl-spare-{i}", ("meta.json", $$"""{"id":"tl-spare-{{i}}","delays":[10]}"""), ("frame-0000.jpg", "s"));
            Item($"corsair/corsair-spare-{i}", ("meta.json", $$"""{"id":"corsair-spare-{{i}}"}"""), ("frame-0000.jpg", "s"));
        }
        // A second reference to every packed item.
        Store.Update(s =>
        {
            s.PanelDevices[PanelId].Presets!.Add(new PanelPreset { Id = "look-2", Name = "Look 2", BackgroundMediaId = "bg-live", BackgroundMediaOrder = ["bg-preset"] });
            s.Lighting.LayoutPresets.Add(new LayoutPreset { Id = "lp-2", Name = "Desk 2", Look = new LightingPresetLook { LastMediaId = "light-live" } });
            s.Devices.FlexLcdScreens["screen-2"] = new LianLiWirelessScreenSettings { MediaId = "tl-media" };
            s.StreamDeck.Presets.Add(new DeckPreset
            {
                Id = "p2", Name = "Keys 2", Cols = 1, Rows = 1,
                Deck = new DeckConfig { Pages = [new DeckPage { Slots = [new DeckSlot { Icon = new DeckIcon { Kind = "image", Value = imageId } }] }] },
            });
        });

        using var zip = new ZipArchive(new MemoryStream(await Export()), ZipArchiveMode.Read);
        var entries = zip.Entries.Select(e => e.FullName).ToList();

        Assert.Equal(entries.Count, entries.Distinct(StringComparer.Ordinal).Count());
        var deckImage = Assert.Single(entries, e => e.StartsWith("assets/deck-images/", StringComparison.Ordinal));
        Assert.StartsWith("assets/deck-images/" + imageId + ".", deckImage, StringComparison.Ordinal);
        Assert.Equal(
            new[]
            {
                "assets/lcd-media/corsair/corsair-media/frame-0000.jpg",
                "assets/lcd-media/corsair/corsair-media/meta.json",
                "assets/lcd-media/slv3/tl-media/frame-0000.jpg",
                "assets/lcd-media/slv3/tl-media/frame-0001.jpg",
                "assets/lcd-media/slv3/tl-media/meta.json",
                "assets/lighting-media/light-live/frames.bin",
                "assets/lighting-media/light-live/meta.json",
                "assets/lighting-media/light-live/thumb.jpg",
                "assets/lighting-media/light-preset/frames.bin",
                "assets/lighting-media/light-preset/meta.json",
                "assets/lighting-media/light-preset/thumb.jpg",
                "assets/panel-bg/bg-live/media.png",
                "assets/panel-bg/bg-live/meta.json",
                "assets/panel-bg/bg-preset/media.png",
                "assets/panel-bg/bg-preset/meta.json",
                "profile.json",
            },
            entries.Where(e => e != deckImage).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(entries, e => e.Contains("spare", StringComparison.Ordinal) || unreferenced.Any(id => e.Contains(id, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task NewProfile_CarriesItsDecksImagesAndRemappedIds_WhenDeviceIsPerProfile()
    {
        var imageId = Seed();
        Profiles.SetCategoryShared(ProfileSharing.Device, false);
        var original = Profiles.ActiveProfileId;
        var file = await Export();
        Profiles.RenameProfile(original, "Original");
        Store.Update(s => s.StreamDeck.Presets = []);
        DeleteLibraries();

        var id = await ImportAsNew(file);
        Profiles.SwitchProfile(id);

        var s = Store.Load();
        var preset = Assert.Single(s.StreamDeck.Presets);
        Assert.Equal(imageId, preset.Deck.Pages[0].Slots[0].Icon!.Value);
        Assert.NotNull(_factory.Services.GetRequiredService<DeckImageStore>().TryLoad(imageId));
        var background = s.PanelDevices[PanelId].BackgroundMediaId!;
        Assert.NotEqual("bg-live", background);
        Assert.True(File.Exists(Path.Combine(Dir("panel-bg"), PanelId, background, "media.png")));
        Assert.NotEqual("light-live", s.Lighting.LastMediaId);
        Assert.True(File.Exists(Path.Combine(Dir("media"), s.Lighting.LastMediaId, "frames.bin")));
    }

    // Device is shared by default; a client that sends no deviceKeys answer gets the live shared keys.
    [Fact]
    public async Task NewProfile_TakesTheLiveDecks_WhenDeviceIsShared()
    {
        Seed();
        var original = Profiles.ActiveProfileId;
        var file = await Export();
        Profiles.RenameProfile(original, "Original");
        Store.Update(s => s.StreamDeck.Presets = [new DeckPreset { Id = "mine", Name = "Mine" }]);

        var id = await ImportAsNew(file);
        Profiles.SwitchProfile(id);

        Assert.Equal("mine", Assert.Single(Store.Load().StreamDeck.Presets).Id);
    }

    [Fact]
    public async Task SharedDevice_EqualFile_AsksNothing_AndStaysShared()
    {
        Seed();
        var file = await Export();
        Profiles.RenameProfile(Profiles.ActiveProfileId, "Original");

        var res = await Desktop().PostAsync("/profiles/import?deviceKeys=ask&privileged=ask", new ByteArrayContent(file));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.True(Profiles.IsCategoryShared(ProfileSharing.Device));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedDevice_DifferentFile_AsksBeforeThePrivilegedQuestion_AndWritesNothing(bool replace)
    {
        Store.Update(s => s.StreamDeck.Presets = [new DeckPreset { Id = "mine", Name = "Mine" }]);
        var before = Profiles.GetManifest().Profiles.Count;

        var res = await Desktop().PostAsync($"/profiles/import?replace={replace}&deviceKeys=ask&privileged=ask",
            new ByteArrayContent(Privileged(package: true, out var imageId)));

        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal("device_keys_shared", doc.RootElement.GetProperty("msg").GetString());
        Assert.Equal(before, Profiles.GetManifest().Profiles.Count);
        Assert.Equal("mine", Assert.Single(Store.Load().StreamDeck.Presets).Id);
        Assert.True(Profiles.IsCategoryShared(ProfileSharing.Device));
        Assert.Null(_factory.Services.GetRequiredService<DeckImageStore>().TryLoad(imageId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedDevice_Keep_MakesDevicePerProfile_AndLeavesOtherProfilesAlone(bool replace)
    {
        var (original, other) = TwoProfilesSharingMine();
        var untouched = replace ? new[] { other } : new[] { original, other };
        var bytes = untouched.ToDictionary(id => id, ProfileFileBytes);
        var file = Privileged(package: true, out var imageId, replace ? "Original" : "Imported");

        var res = await Desktop().PostAsync($"/profiles/import?replace={replace}&deviceKeys=keep&privileged=keep", new ByteArrayContent(file));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.False(Profiles.IsCategoryShared(ProfileSharing.Device));
        Profiles.FlushNow();
        foreach (var id in untouched)
        {
            Assert.Equal(bytes[id], ProfileFileBytes(id));
        }
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Profiles.SwitchProfile(doc.RootElement.GetProperty("profile").GetProperty("id").GetString()!);
        Assert.Equal(["hotkey", "text", "openUrl"], LiveKeys("Keys"));
        Assert.NotNull(_factory.Services.GetRequiredService<DeckImageStore>().TryLoad(imageId));
        Profiles.SwitchProfile(other);
        Assert.Equal("mine", Assert.Single(Store.Load().StreamDeck.Presets).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedDevice_Drop_KeepsTheSharedKeys_AndSkipsThePrivilegedQuestion(bool replace)
    {
        var (_, other) = TwoProfilesSharingMine();
        var file = Privileged(package: true, out var imageId, replace ? "Original" : "Imported");

        var res = await Desktop().PostAsync($"/profiles/import?replace={replace}&deviceKeys=drop&privileged=ask", new ByteArrayContent(file));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.True(Profiles.IsCategoryShared(ProfileSharing.Device));
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Profiles.SwitchProfile(doc.RootElement.GetProperty("profile").GetProperty("id").GetString()!);
        Assert.Equal("mine", Assert.Single(Store.Load().StreamDeck.Presets).Id);
        Profiles.SwitchProfile(other);
        Assert.Equal("mine", Assert.Single(Store.Load().StreamDeck.Presets).Id);
        Assert.Null(_factory.Services.GetRequiredService<DeckImageStore>().TryLoad(imageId));
    }

    /// <summary>The active profile renamed Original plus a second profile, both holding the shared deck preset "mine" on disk.</summary>
    private (string Original, string Other) TwoProfilesSharingMine()
    {
        var original = Profiles.ActiveProfileId;
        Profiles.RenameProfile(original, "Original");
        Store.Update(s => s.StreamDeck.Presets = [new DeckPreset { Id = "mine", Name = "Mine" }]);
        var other = Profiles.CreateProfile("Other").Id;
        Profiles.FlushNow();
        Assert.Contains("\"mine\"", Encoding.UTF8.GetString(ProfileFileBytes(other)));
        return (original, other);
    }

    private byte[] ProfileFileBytes(string id) => File.ReadAllBytes(Path.Combine(_factory.ConfigDir, $"profile-{id}.json"));

    [Fact]
    public async Task SamePcImport_AddsNoCopies_AndKeepsTheIds()
    {
        Seed();
        var file = await Export();
        var before = Items();

        var res = await Desktop().PostAsync("/profiles/import?replace=true", new ByteArrayContent(file));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(before, Items());
        var s = Store.Load();
        Assert.Equal("bg-live", s.PanelDevices[PanelId].BackgroundMediaId);
        Assert.Equal("light-live", s.Lighting.LastMediaId);
        Assert.Equal("tl-media", s.Devices.TlLcdScreens["screen-1"].MediaId);
        Assert.Equal("corsair-media", s.Devices.Corsair.LcdSelectedMediaId);
    }

    [Fact]
    public async Task NameConflict_WritesNoAssets()
    {
        Seed();
        var file = await Export();
        Directory.Delete(Dir("media"), recursive: true);

        var res = await Desktop().PostAsync("/profiles/import", new ByteArrayContent(file));

        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.False(Directory.Exists(Dir("media")));
    }

    [Fact]
    public async Task RepExport_CarriesNoAssets()
    {
        Seed();
        var client = Desktop();
        client.DefaultRequestHeaders.Add(RemoteAssistDenylist.ActorHeader, RemoteAssistDenylist.ActorRep);

        var res = await client.GetAsync($"/profiles/{Profiles.ActiveProfileId}/export");

        Assert.Equal("application/zip", res.Content.Headers.ContentType!.MediaType);
        using var zip = new ZipArchive(new MemoryStream(await res.Content.ReadAsByteArrayAsync()));
        Assert.Equal(["profile.json"], zip.Entries.Select(e => e.FullName));
    }

    [Theory]
    [InlineData("""null""")]
    [InlineData("""{"gone":null}""")]
    [InlineData("""{"p":{"id":"p","presets":[null],"backgroundMediaOrder":[null]}}""")]
    public async Task NullPanelEntries_ImportWithoutThem(string panelDevices)
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 3 };
        var imageId = PackageAssets.Sha256Hex(png);
        var node = JsonNode.Parse(Json(PrivilegedSettings(imageId), "Nulls"))!;
        node["settings"]!["hasPanelsData"] = true;
        node["settings"]!["panelDevices"] = JsonNode.Parse(panelDevices);
        var file = Zip(("profile.json", Encoding.UTF8.GetBytes(node.ToJsonString())), ($"assets/deck-images/{imageId}.png", png));

        var id = await ImportAsNew(file, "?deviceKeys=keep&privileged=keep");
        Profiles.SwitchProfile(id);

        Assert.Equal(id, Profiles.ActiveProfileId);
        Assert.NotNull(_factory.Services.GetRequiredService<DeckImageStore>().TryLoad(imageId));
    }

    public static TheoryData<bool> Shapes => new() { true, false };

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task Ask_ListsTheKinds_AndWritesNothing(bool package)
    {
        var before = Profiles.GetManifest().Profiles.Count;

        var res = await Desktop().PostAsync("/profiles/import?privileged=ask&deviceKeys=keep", new ByteArrayContent(Privileged(package, out var imageId)));

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal("deck_action_requires_desktop", doc.RootElement.GetProperty("msg").GetString());
        Assert.Equal(["hotkey", "text"], doc.RootElement.GetProperty("privileged").EnumerateArray().Select(k => k.GetString()!).Order());
        Assert.Equal(before, Profiles.GetManifest().Profiles.Count);
        Assert.Null(_factory.Services.GetRequiredService<DeckImageStore>().TryLoad(imageId));
    }

    [Theory]
    [InlineData(true, "", false)]
    [InlineData(false, "", false)]
    [InlineData(true, "&privileged=drop", false)]
    [InlineData(true, "&privileged=keep", true)]
    [InlineData(false, "&privileged=keep", true)]
    public async Task Answer_DecidesWhetherPrivilegedKeysSurvive(bool package, string query, bool kept)
    {
        var res = await Desktop().PostAsync("/profiles/import?replace=true&deviceKeys=keep" + query, new ByteArrayContent(Privileged(package, out _)));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var expected = kept ? new[] { "hotkey", "text", "openUrl" } : new string?[] { null, null, "openUrl" };
        Assert.Equal(expected, LiveKeys("Keys"));
    }

    // A pre-v18 file holds its keys on the physical deck, which a load migrates into presets.
    [Fact]
    public async Task LegacyPerDeckKeys_AreStrippedToo()
    {
        var settings = new NexusSettings();
        settings.StreamDeck.Decks["serial-1"] = new PhysicalDeckSettings { LegacyDeck = Keys(null) };

        var res = await Desktop().PostAsync("/profiles/import?replace=true&privileged=drop&deviceKeys=keep", new ByteArrayContent(Json(settings, "Default")));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var preset = Assert.Single(Store.Load().StreamDeck.Presets);
        Assert.Equal([null, null, "openUrl"], preset.Deck.Pages[0].Slots.Select(s => s.Action?.Type));
    }

    [Fact]
    public void CloudImport_KeepsPrivilegedKeys()
    {
        Profiles.ImportProfileJson(Encoding.UTF8.GetString(Json(PrivilegedSettings(null), "Default")), replaceExisting: true);

        Assert.Equal(["hotkey", "text", "openUrl"], LiveKeys("Keys"));
    }

    [Fact]
    public async Task LegacyZip_StillImportsItsAppData()
    {
        var file = Zip(
            ("profile.json", Json(new NexusSettings(), "Legacy")),
            ("app-data/com.hellonexus.aquarium/save.json", Encoding.UTF8.GetBytes("""{"revision":1,"updatedAt":"t","data":{"fish":7}}""")));

        var res = await Desktop().PostAsync("/profiles/import", new ByteArrayContent(file));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var id = doc.RootElement.GetProperty("profile").GetProperty("id").GetString()!;
        var data = _factory.Services.GetRequiredService<AppDataStore>().ReadProfile(id);
        Assert.Equal(7, data["com.hellonexus.aquarium"]["save"].GetProperty("fish").GetInt32());
    }

    public static TheoryData<string> Hostile => new()
    {
        "entries", "oversize", "lying-length", "traversal", "nested", "extension", "hash",
    };

    [Theory]
    [MemberData(nameof(Hostile))]
    public async Task HostilePackage_IsRefused_AndWritesNothing(string kind)
    {
        var profile = ("profile.json", Json(new NexusSettings { Lighting = { LastMediaId = "a" } }, "Hostile"));
        var meta = ("assets/lighting-media/a/meta.json", Encoding.UTF8.GetBytes("""{"id":"a"}"""));
        var file = kind switch
        {
            "entries" => Zip([profile, .. Enumerable.Range(0, ProfilePackage.MaxEntries).Select(i => ($"pad{i}", Array.Empty<byte>()))]),
            "oversize" => Zip(profile, meta, ("assets/lighting-media/a/frames.bin", new byte[PackageAssets.MaxAssetBytes + 1])),
            "lying-length" => Understate(Zip(profile, meta, ("assets/lighting-media/a/frames.bin", new byte[PackageAssets.MaxAssetBytes + 1])), "assets/lighting-media/a/frames.bin"),
            "traversal" => Zip(profile, ("assets/lighting-media/../meta.json", meta.Item2)),
            "nested" => Zip(profile, ("assets/lighting-media/a/b/meta.json", meta.Item2)),
            "extension" => Zip(profile, ("assets/panel-bg/a/media.exe", [1])),
            _ => Zip(profile, meta, ($"assets/deck-images/{new string('0', 64)}.png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])),
        };
        var before = Profiles.GetManifest().Profiles.Count;

        var res = await Desktop().PostAsync("/profiles/import", new ByteArrayContent(file));

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal(before, Profiles.GetManifest().Profiles.Count);
        Assert.Empty(Items());
    }

    private HttpClient Desktop()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _factory.Services.GetRequiredService<TokenService>().Token);
        return client;
    }

    private async Task<byte[]> Export()
    {
        var res = await Desktop().GetAsync($"/profiles/{Profiles.ActiveProfileId}/export");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadAsByteArrayAsync();
    }

    private IEnumerable<string?> LiveKeys(string preset) =>
        Store.Load().StreamDeck.Presets.Single(p => p.Name == preset).Deck.Pages[0].Slots.Select(s => s.Action?.Type);

    private void DeleteLibraries()
    {
        foreach (var library in new[] { "panel-bg", "media", "slv3", "corsair", "deck-images" })
        {
            Directory.Delete(Dir(library), recursive: true);
            Directory.CreateDirectory(Dir(library));
        }
    }

    private async Task<string> ImportAsNew(byte[] file, string query = "")
    {
        var res = await Desktop().PostAsync("/profiles/import" + query, new ByteArrayContent(file));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("profile").GetProperty("id").GetString()!;
    }

    private List<string> Items() => Directory.Exists(_factory.Root)
        ? Directory.EnumerateFiles(_factory.Root, "*", SearchOption.AllDirectories)
            .Where(f => !Path.GetFileName(Path.GetDirectoryName(f)!).StartsWith("src", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList()
        : [];

    private void Item(string dir, params (string Name, string Content)[] files)
    {
        Directory.CreateDirectory(Dir(dir));
        foreach (var (name, content) in files)
        {
            File.WriteAllText(Path.Combine(Dir(dir), name), content);
        }
    }

    /// <summary>Puts one asset of every kind behind the active profile's live settings; returns the deck image id.</summary>
    private string Seed()
    {
        foreach (var id in new[] { "bg-live", "bg-preset" })
        {
            Item($"panel-bg/{PanelId}/{id}", ("meta.json", $$"""{"id":"{{id}}"}"""), ("media.png", id));
        }
        foreach (var id in new[] { "light-live", "light-preset" })
        {
            Item($"media/{id}", ("meta.json", $$"""{"id":"{{id}}","width":1,"height":1,"fps":1}"""), ("thumb.jpg", id), ("frames.bin", id));
        }
        Item("slv3/tl-media", ("meta.json", """{"id":"tl-media","delays":[10,10]}"""), ("frame-0000.jpg", "a"), ("frame-0001.jpg", "b"));
        Item("corsair/corsair-media", ("meta.json", """{"id":"corsair-media"}"""), ("frame-0000.jpg", "c"));
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 7 };
        var imageId = _factory.Services.GetRequiredService<DeckImageStore>().Store(png)!;

        Store.Update(s =>
        {
            s.PanelDevices[PanelId] = new PanelDeviceRecord
            {
                Id = PanelId,
                Capabilities = new PanelDeviceCapabilities { Surface = PanelSurfaces.Y70 },
                LastSeenAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                BackgroundMediaId = "bg-live",
                Presets = [new PanelPreset { Id = "look", Name = "Look", BackgroundMediaOrder = ["bg-preset"] }],
            };
            s.Lighting.LastMediaId = "light-live";
            s.Lighting.LayoutPresets = [new LayoutPreset { Id = "lp", Name = "Desk", Look = new LightingPresetLook { LastMediaId = "light-preset" } }];
            s.Devices.TlLcdScreens["screen-1"] = new LianLiWirelessScreenSettings { MediaId = "tl-media" };
            s.Devices.Corsair.LcdSelectedMediaId = "corsair-media";
            s.StreamDeck.Presets =
            [
                new DeckPreset
                {
                    Id = "p1", Name = "Keys", Cols = 1, Rows = 1,
                    Deck = new DeckConfig { Pages = [new DeckPage { Slots = [new DeckSlot { Icon = new DeckIcon { Kind = "image", Value = imageId } }] }] },
                },
            ];
        });
        return imageId;
    }

    private static DeckConfig Keys(string? imageId) => new()
    {
        Pages =
        [
            new DeckPage
            {
                Slots =
                [
                    new DeckSlot { Icon = imageId is null ? null : new DeckIcon { Kind = "image", Value = imageId }, Action = new DeckAction { Type = "hotkey", Keys = "ctrl+c" } },
                    new DeckSlot { Action = new DeckAction { Type = "text", Text = "hi" } },
                    new DeckSlot { Action = new DeckAction { Type = "openUrl", Url = "https://hellonexus.com" } },
                ],
            },
        ],
    };

    private static NexusSettings PrivilegedSettings(string? imageId)
    {
        var settings = new NexusSettings();
        settings.StreamDeck.Presets.Add(new DeckPreset { Id = "p1", Name = "Keys", Cols = 3, Rows = 1, Deck = Keys(imageId) });
        return settings;
    }

    private static byte[] Json(NexusSettings settings, string name) => JsonSerializer.SerializeToUtf8Bytes(
        new ProfileExport { Name = name, Settings = settings }, PersistenceJsonContext.Default.ProfileExport);

    private static byte[] Privileged(bool package, out string imageId, string name = "Default")
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.Concat(Guid.NewGuid().ToByteArray()).ToArray();
        imageId = PackageAssets.Sha256Hex(png);
        var json = Json(PrivilegedSettings(imageId), name);
        return package ? Zip(("profile.json", json), ($"assets/deck-images/{imageId}.png", png)) : json;
    }

    private static byte[] Zip(params (string Name, byte[] Bytes)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in entries)
            {
                using var s = zip.CreateEntry(name).Open();
                s.Write(bytes);
            }
        }
        return ms.ToArray();
    }

    /// <summary>Rewrites the central directory so <paramref name="name"/> declares a few bytes.</summary>
    private static byte[] Understate(byte[] zip, string name)
    {
        var target = Encoding.UTF8.GetBytes(name);
        for (var i = 0; i + 46 + target.Length <= zip.Length; i++)
        {
            if (zip.AsSpan(i, 4).SequenceEqual("PK\x01\x02"u8) && zip.AsSpan(i + 46, target.Length).SequenceEqual(target))
            {
                BinaryPrimitives.WriteUInt32LittleEndian(zip.AsSpan(i + 24, 4), 4);
                return zip;
            }
        }
        throw new InvalidOperationException("entry not found");
    }
}
