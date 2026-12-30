using Nexus.Service.Platform.Linux;
using Xunit;

namespace Nexus.Service.Tests.Platform;

public sealed class LinuxStreamRendererAvailabilityTests
{
    private const string SystemFlatpak = "/var/lib/flatpak/exports/bin/org.chromium.Chromium";
    private const string UserFlatpak = "/home/u/.local/share/flatpak/exports/bin/com.brave.Browser";

    [Fact]
    public void No_browser_reports_noBrowser()
    {
        Assert.Equal("noBrowser", LinuxStreamRenderHost.MissingRendererReason([]));
        Assert.Null(LinuxStreamRenderHost.RendererBrowser([]));
    }

    [Fact]
    public void Only_flatpak_browsers_report_flatpak()
    {
        string[] installed = [UserFlatpak, SystemFlatpak];
        Assert.Equal("flatpak", LinuxStreamRenderHost.MissingRendererReason(installed));
        Assert.Null(LinuxStreamRenderHost.RendererBrowser(installed));
    }

    // Flatpak exports probe first, so a native browser installed beside one must still be picked.
    [Fact]
    public void Native_browser_after_a_flatpak_is_picked()
    {
        string[] installed = [UserFlatpak, "/usr/bin/brave-origin"];
        Assert.Null(LinuxStreamRenderHost.MissingRendererReason(installed));
        Assert.Equal("/usr/bin/brave-origin", LinuxStreamRenderHost.RendererBrowser(installed));
    }

    [Theory]
    [InlineData("/usr/bin/google-chrome")]
    [InlineData("/snap/bin/chromium")]
    public void Native_or_snap_browser_is_available(string path)
    {
        Assert.Null(LinuxStreamRenderHost.MissingRendererReason([path]));
        Assert.Equal(path, LinuxStreamRenderHost.RendererBrowser([path]));
    }
}
