using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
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

    [Fact]
    public void OtherDisplayBoundMonitorsKeepTheDesktopSeed()
    {
        Assert.Null(PanelLayoutDefaults.StripSeedFor(Record("xeneon-edge", displayId: "disp1")));
    }
}
