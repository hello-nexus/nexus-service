using Nexus.Service.Models.Panel;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Widgets.Wingman;

public sealed class WingmanWidgetPlacerTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly TestableConfigStore _config;
    private DateTime _now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly WingmanWidgetPlacer _placer;

    public WingmanWidgetPlacerTests()
    {
        _config = new TestableConfigStore(Path.Combine(_dir.Root, "settings.json"));
        _placer = new WingmanWidgetPlacer(_config, new MultiplexHub(), () => _now);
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
    public void A_full_dashboard_refuses_with_a_reason_and_changes_nothing()
    {
        SetLayout(Fill(WingmanWidgetPlacer.GridCols, WingmanWidgetPlacer.MinGridRows, "4x4", 4).ToArray());
        var before = Widgets().Count;
        var result = _placer.Place(Entry("local.wingman.cpu", new[] { "2x2", "4x4" }), null);
        Assert.False(result.Placed);
        Assert.Contains("no free space", result.Reason);
        Assert.Equal(before, Widgets().Count);
    }

    [Fact]
    public void A_hole_too_small_for_the_asked_size_takes_a_smaller_size_of_the_widget_and_says_so()
    {
        var widgets = Fill(WingmanWidgetPlacer.GridCols, WingmanWidgetPlacer.MinGridRows, "2x2", 2).Where(w => w.Id != "f1-1").ToArray();
        SetLayout(widgets);
        var result = _placer.Place(Entry("local.wingman.cpu", new[] { "2x2", "4x4" }), "4x4");
        Assert.True(result.Placed);
        Assert.Equal("2x2", result.Size);
        Assert.True(result.SizeChanged);
        Assert.Equal((2, 2), (result.Col, result.Row));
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

    [Fact]
    public void A_stale_layout_save_right_after_a_placement_does_not_drop_it()
    {
        SetLayout(Tile("a", "2x2", 0, 0));
        _placer.Place(Entry("local.wingman.cpu", new[] { "2x2" }), null);
        var stale = new PanelLayoutDto { Surface = "desktop", Pages = { new PanelPageDto { Id = "p0", Widgets = { Tile("a", "2x2", 0, 0), Tile("b", "2x2", 2, 0) } } } };
        _placer.KeepRecent(stale);
        Assert.Equal(3, stale.Pages[0].Widgets.Count);
        var kept = stale.Pages[0].Widgets.Single(w => w.Type == "app:local.wingman.cpu");
        Assert.NotEqual((2, 0), (kept.Col, kept.Row));
    }

    [Fact]
    public void A_layout_saved_after_the_protection_window_may_remove_the_widget()
    {
        SetLayout();
        _placer.Place(Entry("local.wingman.cpu", new[] { "2x2" }), null);
        _now += WingmanWidgetPlacer.ProtectWindow + TimeSpan.FromSeconds(1);
        var saved = new PanelLayoutDto { Surface = "desktop", Pages = { new PanelPageDto { Id = "p0" } } };
        _placer.KeepRecent(saved);
        Assert.Empty(saved.Pages[0].Widgets);
    }

    [Fact]
    public void A_save_that_already_has_the_placed_widget_is_left_alone()
    {
        SetLayout();
        _placer.Place(Entry("local.wingman.cpu", new[] { "2x2" }), null);
        var saved = new PanelLayoutDto { Surface = "desktop", Pages = { new PanelPageDto { Id = "p0", Widgets = { Widgets().Single() } } } };
        _placer.KeepRecent(saved);
        Assert.Single(saved.Pages[0].Widgets);
    }
}
