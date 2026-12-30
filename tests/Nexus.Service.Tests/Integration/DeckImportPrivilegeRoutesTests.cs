using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nexus.Service.Auth;
using Nexus.Service.Deck;
using Nexus.Service.Models;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Profiles;
using Nexus.Service.Routes;

namespace Nexus.Service.Tests.Integration;

public sealed class DeckImportPrivilegeFactory : NexusAppFactory
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "nexus-import-privilege-" + Guid.NewGuid().ToString("N"));
    public DeckImageStore Images => Services.GetRequiredService<DeckImageStore>();

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<DeckImageStore>();
            services.AddSingleton(new DeckImageStore(Path.Combine(Root, "deck-images")));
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

public sealed class DeckImportPrivilegeRoutesTests : IClassFixture<DeckImportPrivilegeFactory>
{
    private const string DeviceId = "import-privilege-dev";
    private const string ImportDeck = "/deck/presets/import";
    private const string ImportPanel = "/panel/devices/" + DeviceId + "/presets/import";
    private const string ImportDashboard = "/dashboard/presets/import";

    private readonly DeckImportPrivilegeFactory _factory;

    public DeckImportPrivilegeRoutesTests(DeckImportPrivilegeFactory factory)
    {
        _factory = factory;
        _factory.ResetSettings();
        Store.Update(s => s.PanelDevices[DeviceId] = new PanelDeviceRecord
        {
            Id = DeviceId,
            Capabilities = new PanelDeviceCapabilities { Surface = PanelSurfaces.Y70 },
        });
    }

    private IConfigStore Store => _factory.Services.GetRequiredService<IConfigStore>();

    public static TheoryData<string> Routes => new() { ImportDeck, ImportPanel, ImportDashboard };

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Ask_ListsTheKinds_AndWritesNothing(string route)
    {
        var file = Package(route, out var imageId);
        var before = Snapshot();

        var res = await Desktop().PostAsync(route + "?privileged=ask", new ByteArrayContent(file));

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.GetProperty("error").GetBoolean());
        Assert.Equal("deck_action_requires_desktop", doc.RootElement.GetProperty("msg").GetString());
        Assert.Equal(
            new[] { "hotkey", "text" },
            doc.RootElement.GetProperty("privileged").EnumerateArray().Select(k => k.GetString()!).Order());
        Assert.Equal(before, Snapshot());
        Assert.Null(_factory.Images.TryLoad(imageId));
    }

    // An older client sends no answer; it must keep importing, with the privileged actions dropped.
    [Theory]
    [InlineData(ImportDeck, "")]
    [InlineData(ImportDeck, "?allowPrivileged=0")]
    [InlineData(ImportPanel, "")]
    [InlineData(ImportDashboard, "")]
    public async Task NoAnswer_DropsThePrivilegedActions(string route, string query)
    {
        var res = await Desktop().PostAsync(route + query, new ByteArrayContent(Package(route, out var imageId)));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var slots = Store.Load().StreamDeck.Presets.Single(p => p.Name == "Keys").Deck.Pages[0].Slots;
        Assert.Equal([null, null, "openUrl"], slots.Select(s => s.Action?.Type));
        Assert.Equal(imageId, slots[0].Icon!.Value);
    }

    [Theory]
    [InlineData(ImportDeck, "privileged=keep")]
    [InlineData(ImportDeck, "allowPrivileged=1")]
    [InlineData(ImportPanel, "privileged=keep")]
    [InlineData(ImportDashboard, "privileged=keep")]
    public async Task Keep_ImportsTheActions(string route, string query)
    {
        var res = await Desktop().PostAsync($"{route}?{query}", new ByteArrayContent(Package(route, out var imageId)));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var slots = Store.Load().StreamDeck.Presets.Single(p => p.Name == "Keys").Deck.Pages[0].Slots;
        Assert.Equal(["hotkey", "text", "openUrl"], slots.Select(s => s.Action?.Type));
        Assert.NotNull(_factory.Images.TryLoad(imageId));
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Drop_ImportsEverythingElse(string route)
    {
        var res = await Desktop().PostAsync(route + "?privileged=drop", new ByteArrayContent(Package(route, out var imageId)));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var slots = Store.Load().StreamDeck.Presets.Single(p => p.Name == "Keys").Deck.Pages[0].Slots;
        Assert.Equal([null, null, "openUrl"], slots.Select(s => s.Action?.Type));
        Assert.Equal(imageId, slots[0].Icon!.Value);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Keep_FromARemoteAssistRep_IsRefused(string route)
    {
        var client = Desktop();
        client.DefaultRequestHeaders.Add(RemoteAssistDenylist.ActorHeader, RemoteAssistDenylist.ActorRep);
        var file = Package(route, out _, new DeckAction { Type = "nexus", NexusAction = new DeckNexusAction { Op = "deviceSetting" } });
        var before = Snapshot();

        var res = await client.PostAsync(route + "?privileged=keep", new ByteArrayContent(file));

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal("deck_action_requires_desktop", doc.RootElement.GetProperty("msg").GetString());
        Assert.Equal(before, Snapshot());
    }

    // The helper is tested directly: these routes are not AllowPanel, so the auth middleware would refuse a panel session first.
    [Theory]
    [InlineData("?privileged=keep")]
    [InlineData("?allowPrivileged=1")]
    public void Keep_WithoutTheDesktopToken_IsRefusedByTheImportCheck(string query)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
        ctx.Request.Host = new HostString("localhost");
        ctx.Request.QueryString = new QueryString(query);
        ctx.Request.Headers.Authorization = "Bearer phone-session-token";

        var refusal = DeckImportPrivilege.Check(ctx, _factory.Services.GetRequiredService<TokenService>(), [], out var drop);

        Assert.False(drop);
        Assert.Equal(403, Assert.IsAssignableFrom<IStatusCodeHttpResult>(refusal).StatusCode);
        var body = Assert.IsType<ApiResponse>(Assert.IsAssignableFrom<IValueHttpResult>(refusal).Value);
        Assert.Equal("deck_action_requires_desktop", body.Msg);
    }

    [Fact]
    public void Drop_StripsNestedPrivilegedActions_AndKeepsTheirNeighbours()
    {
        static DeckAction Hotkey() => new() { Type = "hotkey", Keys = "ctrl+c" };
        static DeckAction Url() => new() { Type = "openUrl", Url = "https://hellonexus.com" };
        static DeckDial Dial(DeckAction turnRight) => new() { Action = new DeckDialAction { Type = "custom", TurnRight = turnRight } };
        var deck = new DeckConfig
        {
            Pages =
            [
                new DeckPage
                {
                    Slots =
                    [
                        new DeckSlot { Action = new DeckAction { Type = "sequence", Steps = [new DeckSequenceStep { Action = Url() }, new DeckSequenceStep { Action = Hotkey() }] } },
                        new DeckSlot { Action = new DeckAction { Type = "toggle", On = Url(), Off = Hotkey() } },
                        new DeckSlot { Folder = new DeckFolder { Slots = [new DeckSlot { Action = Hotkey() }, new DeckSlot { Action = Url() }] } },
                    ],
                    Dials = [Dial(Hotkey()), new DeckDial { Stack = [Dial(Hotkey()), Dial(Url())] }],
                },
            ],
        };

        DeckLayoutPolicy.StripPrivileged(deck, null);

        var page = deck.Pages[0];
        Assert.Null(page.Slots[0].Action);
        Assert.Null(page.Slots[1].Action);
        Assert.Null(page.Slots[2].Folder!.Slots[0].Action);
        Assert.NotNull(page.Slots[2].Folder!.Slots[1].Action);
        Assert.Null(page.Dials![0].Action);
        Assert.Null(page.Dials[1].Stack![0].Action);
        Assert.NotNull(page.Dials[1].Stack![1].Action);
        Assert.Empty(DeckLayoutPolicy.PrivilegedActions(deck));
    }

    [Fact]
    public void RefusedPanelImport_DoesNotRunTheDeckRestore()
    {
        var registry = _factory.Services.GetRequiredService<PanelDeviceRegistry>();
        Store.Update(s => s.PanelDevices[DeviceId].Presets =
            Enumerable.Range(0, PanelPresets.Cap).Select(i => new PanelPreset { Id = $"p{i}", Name = $"P{i}" }).ToList());
        Store.Update(s => s.PanelDevices[DeviceId].ActivePresetId = "p0");
        var ran = false;

        registry.ImportPreset(DeviceId, new PanelPreset { Name = "New" }, "New", out var capped, onAccepted: _ => ran = true);

        Assert.True(capped);
        Assert.False(ran);
    }

    private HttpClient Desktop()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _factory.Services.GetRequiredService<TokenService>().Token);
        return client;
    }

    private string Snapshot()
    {
        var s = Store.Load();
        return $"{s.StreamDeck.Presets.Count}/{s.StreamDeck.Instances.Count}/{s.Panel.DashboardPresets?.Count}/{s.PanelDevices[DeviceId].Presets?.Count}";
    }

    /// <summary>A file for the route whose deck holds a hotkey, a text key and a URL key, the first with an image the service does not have yet.</summary>
    private byte[] Package(string route, out string imageId, DeckAction? only = null)
    {
        var source = new DeckImageStore(Path.Combine(_factory.Root, "src-" + Guid.NewGuid().ToString("N")));
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.Concat(Guid.NewGuid().ToByteArray()).ToArray();
        imageId = source.Store(png)!;
        var preset = new DeckPreset
        {
            Id = "p1",
            Name = "Keys",
            Cols = 3,
            Rows = 1,
            Deck = new DeckConfig
            {
                Pages =
                [
                    new DeckPage
                    {
                        Slots =
                        [
                            new DeckSlot { Icon = new DeckIcon { Kind = "image", Value = imageId }, Action = new DeckAction { Type = "hotkey", Keys = "ctrl+c" } },
                            new DeckSlot { Action = new DeckAction { Type = "text", Text = "hi" } },
                            new DeckSlot { Action = new DeckAction { Type = "openUrl", Url = "https://hellonexus.com" } },
                        ],
                    },
                ],
            },
        };
        if (only is not null)
        {
            var slots = preset.Deck.Pages[0].Slots;
            slots[0].Action = only;
            slots.RemoveRange(1, slots.Count - 1);
        }
        if (route == ImportDeck)
        {
            return DeckPresetPackage.Write(preset, source);
        }
        var settings = new NexusSettings();
        settings.StreamDeck.Presets.Add(preset);
        settings.StreamDeck.Instances["widget:w1"] = new DeckInstance { ActivePresetId = "p1" };
        var layout = new PanelLayoutDto { Pages = [new PanelPageDto { Id = "pg", Widgets = [new PanelWidgetDto { Id = "w1", Type = "deck" }] }] };
        return route == ImportPanel
            ? PresetPackage.WritePanel(new PanelPreset { Id = "x", Name = "Look", Layout = layout }, DeviceId, PanelSurfaces.Y70, null, settings.StreamDeck, source)
            : PresetPackage.WriteDashboard(new DashboardPreset { Id = "x", Name = "Look", Layout = layout }, settings.StreamDeck, source);
    }
}
