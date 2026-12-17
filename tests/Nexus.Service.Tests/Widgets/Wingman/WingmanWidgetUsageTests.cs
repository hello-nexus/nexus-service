using Nexus.Service.Models.Panel;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Widgets.Wingman;

/// <summary>Where a Wingman widget is placed, and that a delete takes it off every one of those places.</summary>
public sealed class WingmanWidgetUsageTests : IDisposable
{
    private const string Id = "local.wingman.cpu";
    private const string Type = "app:local.wingman.cpu";

    private readonly TempDir _dir = new();
    private readonly TestableConfigStore _config;
    private readonly DashboardLayoutRevision _revision = new();
    private readonly WingmanWidgetPlacer _placer;
    private readonly PanelDeviceRegistry _panels;
    private readonly WingmanWidgetStore _store;

    public WingmanWidgetUsageTests()
    {
        var root = _dir.Dir("apps-wingman");
        _config = new TestableConfigStore(Path.Combine(_dir.Root, "settings.json"));
        var registry = new AppRegistry(() => new List<AppInstallPaths.Root> { new(root, AppInstallPaths.Source.Wingman) });
        var hub = new MultiplexHub();
        var deleted = new DeletedWidgetTypes(registry);
        _placer = new WingmanWidgetPlacer(_config, hub, _revision, deleted: deleted);
        _panels = new PanelDeviceRegistry(_config, deleted: deleted);
        _store = new WingmanWidgetStore(registry, new WingmanWidgetApprovals(_config), new WingmanWidgetErrors(), hub,
            _panels, () => root, placer: _placer);
        Assert.True(_store.Create(null, WingmanWidgetValidatorTests.Good()).Ok);
    }

    public void Dispose() => _dir.Dispose();

    private static PanelLayoutDto Layout(params string[] types)
    {
        var page = new PanelPageDto { Id = "p0" };
        page.Widgets.AddRange(types.Select((type, i) => new PanelWidgetDto { Id = $"{type}-{i}", Type = type, Size = "2x2", Col = i * 2, Row = 0 }));
        return new PanelLayoutDto { Pages = { page } };
    }

    private static List<string> Types(PanelLayoutDto? layout) => layout!.Pages.SelectMany(p => p.Widgets).Select(w => w.Type).ToList();

    private void PlaceEverywhere() => _config.Update(s =>
    {
        s.Panel.DashboardLayout = Layout("clock", Type);
        s.Panel.DashboardPresets = new List<DashboardPreset> { new() { Id = "d1", Name = "Work", Layout = Layout(Type, "clock") } };
        s.PanelDevices["b"] = new PanelDeviceRecord { Id = "b", DisplayName = "Q60", Layout = Layout(Type), PortraitLayout = Layout(Type, "clock") };
        s.PanelDevices["a"] = new PanelDeviceRecord
        {
            Id = "a", DisplayName = "Kitchen", Layout = Layout("clock"),
            Presets = new List<PanelPreset> { new() { Id = "p1", Name = "Night", Layout = Layout(Type, "clock") } },
        };
        s.PanelDevices["c"] = new PanelDeviceRecord { Id = "c", DisplayName = "Other", Layout = Layout("clock") };
    });

    [Fact]
    public void Usage_names_each_screen_once_and_marks_the_ones_only_a_preset_holds()
    {
        PlaceEverywhere();
        var uses = WingmanWidgetUsage.Find(_config.Load(), Id);
        Assert.Equal(
            new[] { ("dashboard", "", false), ("panel", "Kitchen", true), ("panel", "Q60", false) },
            uses.Select(u => (u.Surface, u.Name, u.PresetOnly)));
    }

    [Fact]
    public void Usage_is_empty_for_a_widget_placed_nowhere()
    {
        _config.Update(s => s.Panel.DashboardLayout = Layout("clock", "app:local.wingman.cpu-two"));
        Assert.Empty(WingmanWidgetUsage.Find(_config.Load(), Id));
    }

    [Fact]
    public void Usage_ignores_the_stale_copy_of_the_active_preset()
    {
        _config.Update(s =>
        {
            s.Panel.DashboardLayout = Layout("clock");
            s.Panel.DashboardActivePresetId = "d1";
            s.Panel.DashboardPresets = new List<DashboardPreset> { new() { Id = "d1", Name = "Work", Layout = Layout(Type) } };
        });
        Assert.Empty(WingmanWidgetUsage.Find(_config.Load(), Id));
    }

    [Fact]
    public void Delete_takes_the_widget_off_the_dashboard_the_panels_and_every_saved_preset()
    {
        PlaceEverywhere();
        Assert.True(_store.Delete(Id).Ok);
        var s = _config.Load();
        Assert.Equal(new[] { "clock" }, Types(s.Panel.DashboardLayout));
        Assert.Equal(new[] { "clock" }, Types(s.Panel.DashboardPresets![0].Layout));
        Assert.Empty(Types(s.PanelDevices["b"].Layout));
        Assert.Equal(new[] { "clock" }, Types(s.PanelDevices["b"].PortraitLayout));
        Assert.Equal(new[] { "clock" }, Types(s.PanelDevices["a"].Presets![0].Layout));
        Assert.Equal(new[] { "clock" }, Types(s.PanelDevices["a"].Layout));
    }

    [Fact]
    public void A_dashboard_save_made_before_the_delete_cannot_bring_the_widget_back()
    {
        _config.Update(s => s.Panel.DashboardLayout = Layout("clock", Type));
        var before = _revision.Current;
        Assert.True(_store.Delete(Id).Ok);
        var stale = Layout("clock", Type);
        _placer.KeepRecent(stale, before, _config.Load().Panel.DashboardLayout);
        Assert.Equal(new[] { "clock" }, Types(stale));
    }

    [Fact]
    public void A_widget_made_again_under_the_same_id_can_be_placed_again()
    {
        _config.Update(s =>
        {
            s.Panel.DashboardLayout = Layout("clock", Type);
            s.PanelDevices["a"] = new PanelDeviceRecord { Id = "a", DisplayName = "Kitchen", Layout = Layout(Type) };
        });
        Assert.True(_store.Delete(Id).Ok);
        Assert.True(_store.Create(null, WingmanWidgetValidatorTests.Good()).Ok);
        Assert.True(_store.TryGet(Id, out _));
        _panels.Patch("a", new PanelDevicePatch { Layout = Layout(Type) });
        Assert.Equal(new[] { Type }, Types(_config.Load().PanelDevices["a"].Layout));
        var later = Layout("clock", Type);
        _placer.KeepRecent(later, _revision.Current, _config.Load().Panel.DashboardLayout);
        Assert.Equal(new[] { "clock", Type }, Types(later));
    }

    [Fact]
    public void Deleting_a_widget_placed_nowhere_leaves_the_dashboard_revision_alone()
    {
        _config.Update(s => s.Panel.DashboardLayout = Layout("clock"));
        var before = _revision.Current;
        Assert.True(_store.Delete(Id).Ok);
        Assert.Equal(before, _revision.Current);
        var stale = Layout("clock", Type);
        _placer.KeepRecent(stale, before, _config.Load().Panel.DashboardLayout);
        Assert.Equal(new[] { "clock" }, Types(stale));
    }

    [Fact]
    public void A_panel_save_made_before_the_delete_cannot_bring_the_widget_back()
    {
        _config.Update(s => s.PanelDevices["a"] = new PanelDeviceRecord { Id = "a", DisplayName = "Kitchen", Layout = Layout("clock", Type) });
        Assert.True(_store.Delete(Id).Ok);
        _panels.Patch("a", new PanelDevicePatch { Layout = Layout(Type, "clock", "app:local.wingman.other") });
        Assert.Equal(new[] { "clock", "app:local.wingman.other" }, Types(_config.Load().PanelDevices["a"].Layout));
    }

    [Fact]
    public void The_portrait_layout_of_a_saved_panel_preset_counts_and_is_cleaned()
    {
        _config.Update(s => s.PanelDevices["a"] = new PanelDeviceRecord
        {
            Id = "a", DisplayName = "Kitchen", Layout = Layout("clock"),
            Presets = new List<PanelPreset> { new() { Id = "p1", Name = "Night", Layout = Layout("clock"), PortraitLayout = Layout(Type, "clock") } },
        });
        Assert.True(Assert.Single(WingmanWidgetUsage.Find(_config.Load(), Id)).PresetOnly);
        Assert.True(_store.Delete(Id).Ok);
        Assert.Equal(new[] { "clock" }, Types(_config.Load().PanelDevices["a"].Presets![0].PortraitLayout));
    }

    [Fact]
    public void A_panel_that_only_plays_the_widget_in_its_playlist_counts_and_stops_playing_it()
    {
        PanelLayoutDto Playing(bool enabled)
        {
            var layout = Layout("clock");
            layout.WidgetPlaylist = new PanelWidgetPlaylistDto
            {
                Enabled = enabled, Types = { "clock", Type }, Order = { Type, "clock" }, Cursor = new PanelWidgetPlaylistCursorDto { Type = Type, At = 5 },
            };
            return layout;
        }
        _config.Update(s =>
        {
            s.PanelDevices["a"] = new PanelDeviceRecord { Id = "a", DisplayName = "Cooler", Layout = Playing(true) };
            s.PanelDevices["b"] = new PanelDeviceRecord { Id = "b", DisplayName = "Playlist off", Layout = Playing(false) };
        });
        Assert.Equal(new[] { "Cooler" }, WingmanWidgetUsage.Find(_config.Load(), Id).Select(u => u.Name));
        Assert.True(_store.Delete(Id).Ok);
        foreach (var id in new[] { "a", "b" })
        {
            var playlist = _config.Load().PanelDevices[id].Layout!.WidgetPlaylist!;
            Assert.Equal(new[] { "clock" }, playlist.Types);
            Assert.Equal(new[] { "clock" }, playlist.Order);
            Assert.Null(playlist.Cursor);
        }
    }
}
