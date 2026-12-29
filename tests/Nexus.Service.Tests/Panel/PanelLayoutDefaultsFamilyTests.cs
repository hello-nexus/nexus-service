using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Platform.Displays;

namespace Nexus.Service.Tests.Panel;

public class PanelLayoutDefaultsFamilyTests
{
    private static PanelDeviceRecord Record(string? family, string? displayId = null) => new()
    {
        Id = "rec1",
        DisplayId = displayId,
        Capabilities = new PanelDeviceCapabilities { Surface = PanelSurfaces.Monitor, Family = family, CssWidth = 440, CssHeight = 1920 },
    };

    [Fact]
    public void HorizonGetsItsPortraitStackEvenWhenDisplayBound()
    {
        var layout = PanelLayoutDefaults.StripSeedFor(Record(KnownPanelDisplays.HorizonFamily, displayId: "disp1"));

        Assert.NotNull(layout);
        Assert.Equal(PanelSurfaces.Monitor, layout!.Surface);
        var widgets = layout.Pages[0].Widgets;
        Assert.Equal(new[] { "clock", "calendar", "monitoring", "weather", "media", "deck" }, widgets.Select(w => w.Type));
        Assert.Equal(new[] { "4x4", "4x2", "2x2", "2x2", "4x4", "4x1" }, widgets.Select(w => w.Size));
        Assert.Equal(15, widgets[^1].Row);
        Assert.Equal("stacked", widgets[0].Config!["layout"].GetString());
        Assert.Equal(1, widgets[2].Config!["slotCount"].GetInt32());
    }

    [Theory]
    [InlineData(1920, 440)]
    [InlineData(null, null)]
    public void MeridianStartsInLandscapeWithHorizonsWidgetsInARow(int? width, int? height)
    {
        var record = Record(KnownPanelDisplays.MeridianFamily, displayId: "disp1");
        record.Capabilities!.CssWidth = width;
        record.Capabilities.CssHeight = height;

        var widgets = PanelLayoutDefaults.StripSeedFor(record)!.Pages[0].Widgets;

        Assert.Equal(
            new[] { ("clock", "4x4", 0, 0), ("calendar", "4x2", 4, 0), ("monitoring", "2x2", 4, 2), ("weather", "2x2", 6, 2), ("media", "4x4", 8, 0), ("deck", "4x1", 12, 3) },
            widgets.Select(w => (w.Type, w.Size, w.Col, w.Row)));
    }

    [Fact]
    public void MeridianTurnedToPortraitGetsHorizonsStack()
    {
        static IEnumerable<(string, string, int, int)> Seed(string family) =>
            PanelLayoutDefaults.StripSeedFor(Record(family, displayId: "disp1"))!.Pages[0].Widgets.Select(w => (w.Type, w.Size, w.Col, w.Row));

        Assert.Equal(Seed(KnownPanelDisplays.HorizonFamily), Seed(KnownPanelDisplays.MeridianFamily));
    }

    [Fact]
    public void AMeridianResetInLandscapeStillReadsAsDefaultAfterATurn()
    {
        var record = Record(KnownPanelDisplays.MeridianFamily, displayId: "disp1");
        record.Capabilities!.CssWidth = 1920;
        record.Capabilities.CssHeight = 440;
        record.Layout = PanelLayoutDefaults.StripSeedFor(record);
        (record.Capabilities.CssWidth, record.Capabilities.CssHeight) = (440, 1920);

        Assert.True(PanelProfileData.IsDefaultLook(record));

        record.Layout!.Pages[0].Widgets.RemoveAt(0);
        Assert.False(PanelProfileData.IsDefaultLook(record));
    }

    [Fact]
    public void OtherDisplayBoundMonitorsKeepTheDesktopSeed()
    {
        Assert.Null(PanelLayoutDefaults.StripSeedFor(Record("xeneon-edge", displayId: "disp1")));
    }
}
