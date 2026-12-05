using Nexus.Service.Models.Panel;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Panel;
using Nexus.Service.Sockets;
using Nexus.Service.Telemetry;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Widgets.Wingman;

public sealed class WingmanWidgetPlacerTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly TestableConfigStore _config;
    private readonly DashboardLayoutRevision _revision = new();
    private readonly List<(string Event, (string Key, object? Value)[] Props)> _events = new();
    private readonly WingmanWidgetPlacer _placer;

    private sealed class Recorder(List<(string Event, (string Key, object? Value)[] Props)> sink) : ITelemetry
    {
        public void Capture(string @event, params (string Key, object? Value)[] properties) => sink.Add((@event, properties));
        public void Identify(params (string Key, object? Value)[] properties) { }
    }

    public WingmanWidgetPlacerTests()
    {
        _config = new TestableConfigStore(Path.Combine(_dir.Root, "settings.json"));
        _placer = new WingmanWidgetPlacer(_config, new MultiplexHub(), _revision, new Recorder(_events));
    }

    public void Dispose() => _dir.Dispose();

    private static AppEntry Entry(string id, string[] sizes, string? def = null) => new()
    {
        Id = id,
        RootPath = "",
        Source = AppInstallPaths.Source.Wingman,
        Manifest = new AppManifest { Sizes = sizes.ToList(), DefaultSize = def },
    };

    private static PanelWidgetDto Tile(string id, string size, int col, int row) => new() { Id = id, Type = "clock", Size = size, Col = col, Row = row };

    private void SetLayout(params PanelWidgetDto[] widgets) => _config.Update(s =>
    {
        var page = new PanelPageDto { Id = "p0" };
        page.Widgets.AddRange(widgets);
        s.Panel.DashboardLayout = new PanelLayoutDto { Surface = "desktop", LayoutSchemaVersion = 2, Pages = { page } };
    });

    private static IEnumerable<PanelWidgetDto> Fill(int cols, int rows, string size, int span) =>
        Enumerable.Range(0, rows / span).SelectMany(r => Enumerable.Range(0, cols / span).Select(c => Tile($"f{r}-{c}", size, c * span, r * span)));

    private List<PanelWidgetDto> Widgets() => _config.Load().Panel.DashboardLayout!.Pages.SelectMany(p => p.Widgets).ToList();

    [Fact]
    public void Places_into_the_saved_layout_with_no_dashboard_connected()
    {
        SetLayout(Tile("a", "4x4", 0, 0));
        var result = _placer.Place(Entry("local.wingman.cpu", new[] { "2x2", "4x2" }, "4x2"), null);
        Assert.True(result.Placed);
        Assert.Equal("4x2", result.Size);
        Assert.Equal((4, 0), (result.Col, result.Row));
        var saved = Widgets();
        Assert.Equal(2, saved.Count);
        Assert.Contains(saved, w => w.Type == "app:local.wingman.cpu" && w.Col == 4 && w.Row == 0 && w.Size == "4x2");
    }

    [Fact]
    public void Starts_from_the_default_dashboard_when_none_was_ever_saved()
    {
        var result = _placer.Place(Entry("local.wingman.cpu", new[] { "2x2" }), null);
        Assert.True(result.Placed);
        Assert.Contains(Widgets(), w => w.Type == "app:local.wingman.cpu");
    }

    [Fact]
    public void Never_moves_or_removes_an_existing_widget()
    {
        var existing = new[] { Tile("a", "2x2", 3, 1), Tile("b", "4x4", 8, 0) };
        SetLayout(existing);
        Assert.True(_placer.Place(Entry("local.wingman.cpu", new[] { "2x2" }), null).Placed);
        var after = Widgets();
        foreach (var w in existing)
        {
            var kept = after.Single(x => x.Id == w.Id);
            Assert.Equal((w.Col, w.Row, w.Size), (kept.Col, kept.Row, kept.Size));
        }
    }

    [Fact]
    public void A_full_grid_grows_below_instead_of_refusing()
    {
        SetLayout(Fill(WingmanWidgetPlacer.GridCols, WingmanWidgetPlacer.MinGridRows, "4x4", 4).ToArray());
        var result = _placer.Place(Entry("local.wingman.cpu", new[] { "2x2", "4x4" }), "4x4");
        Assert.True(result.Placed);
        Assert.Equal((0, WingmanWidgetPlacer.MinGridRows), (result.Col, result.Row));
        Assert.Equal(9, Widgets().Count);
    }

    [Fact]
    public void Only_the_first_page_counts_for_room_and_for_an_existing_copy()
    {
        _config.Update(s =>
        {
            var page0 = new PanelPageDto { Id = "p0" };
            var page1 = new PanelPageDto { Id = "p1" };
            page1.Widgets.Add(new PanelWidgetDto { Id = "far", Type = "clock", Size = "2x2", Col = 0, Row = 40 });
            page1.Widgets.Add(new PanelWidgetDto { Id = "dup", Type = "app:local.wingman.cpu", Size = "2x2", Col = 0, Row = 0 });
            s.Panel.DashboardLayout = new PanelLayoutDto { Surface = "desktop", LayoutSchemaVersion = 2, Pages = { page0, page1 } };
        });
        var result = _placer.Place(Entry("local.wingman.cpu", new[] { "4x4" }), null);
        Assert.True(result.Placed);
        Assert.False(result.AlreadyPlaced);
        Assert.Equal((0, 0), (result.Col, result.Row));
        Assert.Single(_config.Load().Panel.DashboardLayout!.Pages[0].Widgets);
    }

    [Fact]
    public void Placing_writes_a_copy_and_leaves_the_layout_a_reader_holds_untouched()
    {
        SetLayout(Tile("a", "2x2", 0, 0));
        var held = _config.Load().Panel.DashboardLayout!;
        _placer.Place(Entry("local.wingman.cpu", new[] { "2x2" }), null);
        Assert.Single(held.Pages[0].Widgets);
        Assert.Equal(2, Widgets().Count);
        Assert.NotSame(held, _config.Load().Panel.DashboardLayout);
    }

    [Fact]
    public void A_placement_reports_app_placed_telemetry_and_bumps_the_revision()
    {
        SetLayout();
        var before = _revision.Current;
        _placer.Place(Entry("local.wingman.cpu", new[] { "2x2" }), null);
        Assert.Equal(before + 1, _revision.Current);
        var placed = Assert.Single(_events, e => e.Event == TelemetryEvents.AppPlaced);
        Assert.Contains(placed.Props, p => p.Key == "app_id" && (string?)p.Value == "local.wingman.cpu");
        _placer.Place(Entry("local.wingman.cpu", new[] { "2x2" }), null);
        Assert.Equal(before + 1, _revision.Current);
    }

    [Fact]
    public void A_hole_too_small_for_the_asked_size_grows_the_grid_instead_of_shrinking_the_widget()
    {
        var widgets = Fill(WingmanWidgetPlacer.GridCols, WingmanWidgetPlacer.MinGridRows, "2x2", 2).Where(w => w.Id != "f1-1").ToArray();
        SetLayout(widgets);
        var result = _placer.Place(Entry("local.wingman.cpu", new[] { "2x2", "4x4" }), "4x4");
        Assert.True(result.Placed);
        Assert.Equal("4x4", result.Size);
        Assert.False(result.SizeChanged);
        Assert.Equal((0, WingmanWidgetPlacer.MinGridRows), (result.Col, result.Row));
    }

    [Theory]
    [InlineData("1x1")]
    [InlineData("3x3")]
    [InlineData("4x4")]
    public void A_size_the_widget_does_not_offer_is_refused(string size)
    {
        SetLayout();
        var result = _placer.Place(Entry("local.wingman.cpu", new[] { "2x2" }), size);
        Assert.False(result.Placed);
        Assert.Contains(size, result.Reason);
        Assert.Empty(Widgets());
    }

    [Fact]
    public void A_widget_with_no_allowed_size_is_refused()
    {
        SetLayout();
        Assert.False(_placer.Place(Entry("local.wingman.cpu", new[] { "1x1" }), null).Placed);
    }

    [Fact]
    public void Placing_a_widget_already_on_the_dashboard_adds_no_copy_and_reports_where_it_is()
    {
        SetLayout();
        var entry = Entry("local.wingman.cpu", new[] { "2x2", "4x2" });
        var first = _placer.Place(entry, "2x2");
        var again = _placer.Place(entry, "4x2");
        Assert.True(again.Placed);
        Assert.True(again.AlreadyPlaced);
        Assert.Equal((first.Col, first.Row, "2x2"), (again.Col, again.Row, again.Size));
        Assert.Single(Widgets());
    }

    private PanelLayoutDto Place(out long revisionAfter)
    {
        _placer.Place(Entry("local.wingman.cpu", new[] { "2x2" }), null);
        revisionAfter = _revision.Current;
        return _config.Load().Panel.DashboardLayout!;
    }

    private static PanelLayoutDto Saved(params PanelWidgetDto[] widgets) =>
        new() { Surface = "desktop", Pages = { new PanelPageDto { Id = "p0", Widgets = widgets.ToList() } } };

    [Fact]
    public void A_late_save_based_on_an_older_revision_keeps_the_placed_widget()
    {
        SetLayout(Tile("a", "2x2", 0, 0));
        var baseRevision = _revision.Current;
        var stored = Place(out _);
        var stale = Saved(Tile("a", "2x2", 0, 0), Tile("b", "2x2", 2, 0));
        _placer.KeepRecent(stale, baseRevision, stored);
        Assert.Equal(3, stale.Pages[0].Widgets.Count);
        var kept = stale.Pages[0].Widgets.Single(w => w.Type == "app:local.wingman.cpu");
        Assert.NotEqual((2, 0), (kept.Col, kept.Row));
    }

    [Fact]
    public void A_save_based_on_the_revision_that_included_the_widget_may_remove_it()
    {
        SetLayout();
        var stored = Place(out var revision);
        var removed = Saved();
        _placer.KeepRecent(removed, revision, stored);
        Assert.Empty(removed.Pages[0].Widgets);
    }

    [Fact]
    public void A_removal_stays_removed_when_a_stale_save_arrives_later()
    {
        SetLayout();
        var older = _revision.Current;
        Place(out var seen);
        SetLayout();
        var storedAfterRemoval = _config.Load().Panel.DashboardLayout;
        var stale = Saved();
        _placer.KeepRecent(stale, older, storedAfterRemoval);
        Assert.Empty(stale.Pages[0].Widgets);
        Assert.True(seen > older);
    }

    [Fact]
    public void A_save_with_no_base_revision_is_left_alone()
    {
        SetLayout();
        var stored = Place(out _);
        var saved = Saved();
        _placer.KeepRecent(saved, null, stored);
        Assert.Empty(saved.Pages[0].Widgets);
    }

    [Fact]
    public void A_save_that_already_has_the_placed_widget_is_left_alone()
    {
        SetLayout();
        var baseRevision = _revision.Current;
        var stored = Place(out _);
        var saved = Saved(stored.Pages[0].Widgets.Single());
        _placer.KeepRecent(saved, baseRevision, stored);
        Assert.Single(saved.Pages[0].Widgets);
    }
}
