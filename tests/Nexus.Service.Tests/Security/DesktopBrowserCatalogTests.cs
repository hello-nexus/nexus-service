using System;
using System.IO;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Auth;
using Nexus.Service.Platform;
using Nexus.Service.Platform.Linux;
using Nexus.Service.Tests.Integration;

namespace Nexus.Service.Tests.Security;

/// <summary>
/// Regression tests verifying that DesktopCallerAuthority shares its macOS and
/// Linux browser lists with the launchers so the two cannot drift apart.
/// </summary>
public sealed class DesktopBrowserCatalogTests : IClassFixture<NexusAppFactory>
{
    private readonly DesktopCallerAuthority _authority;

    private sealed class DummyResolver : ILoopbackPeerResolver
    {
        public bool TryResolve(HttpContext ctx, out LoopbackPeerInfo? peer)
        {
            peer = null;
            return false;
        }
    }

    public DesktopBrowserCatalogTests(NexusAppFactory factory)
    {
        _authority = new DesktopCallerAuthority(
            factory.Services.GetRequiredService<TokenService>(),
            new DummyResolver(),
            factory.Services);
    }

    [Fact]
    public void EveryMacAppModeLauncherBrowser_AndHelperVariants_AreVerifiedDesktopClients()
    {
        foreach (var path in DesktopBrowserCatalog.MacAppModeBrowserPaths)
        {
            var peer = new LoopbackPeerInfo(100, "501", -1, true, true, path);
            Assert.True(_authority.IsVerifiedDesktopClient(peer), $"Mac launcher browser rejected: {path}");

            var appName = Path.GetFileName(path);
            var helperPath = $"/Applications/{appName}.app/Contents/Frameworks/{appName} Framework.framework/Helpers/{appName} Helper.app/Contents/MacOS/{appName} Helper";
            Assert.True(_authority.IsVerifiedDesktopClient(peer with { ExecutablePath = helperPath }), $"Mac helper rejected: {helperPath}");

            var aperitifPath = $"/Applications/{appName}.app/Contents/Frameworks/{appName} Framework.framework/Versions/159.0.8154.59/Helpers/{appName} Helper (Aperitif).app/Contents/MacOS/{appName} Helper (Aperitif)";
            Assert.True(_authority.IsVerifiedDesktopClient(peer with { ExecutablePath = aperitifPath }), $"Mac variant helper rejected: {aperitifPath}");
        }

        // Explicitly confirm Chrome 159 Aperitif helper and Chromium.app.
        Assert.True(DesktopBrowserCatalog.IsKnownDesktopBrowserFileName("Google Chrome Helper (Aperitif)"));
        Assert.True(DesktopBrowserCatalog.IsKnownDesktopBrowserFileName("Chromium"));
        Assert.True(DesktopBrowserCatalog.IsKnownDesktopBrowserFileName("Chromium Helper"));
    }

    [Fact]
    public void EveryLinuxLauncherBrowser_IsVerifiedDesktopClient()
    {
        var allLinuxCandidates = LinuxBrowsers.ChromiumFamily()
            .Concat(LinuxBrowsers.FirefoxFamily())
            .Select(Path.GetFileName)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.NotEmpty(allLinuxCandidates);

        foreach (var name in allLinuxCandidates)
        {
            var exePath = $"/usr/bin/{name}";
            var peer = new LoopbackPeerInfo(200, "1000", -1, false, true, exePath);
            Assert.True(_authority.IsVerifiedDesktopClient(peer), $"Linux launcher browser rejected: {name}");
        }

        // Resolved ELF targets behind wrapper scripts / Flatpak exports.
        foreach (var resolved in new[] { "chrome", "msedge", "vivaldi-bin", "thorium", "firefox-bin", "zen-bin", "librewolf-bin", "floorp-bin", "waterfox-bin", "cachy-browser-bin" })
        {
            var peer = new LoopbackPeerInfo(201, "1000", -1, false, true, $"/opt/browsers/{resolved}");
            Assert.True(_authority.IsVerifiedDesktopClient(peer), $"Linux resolved binary rejected: {resolved}");
        }
    }

    [Theory]
    [InlineData("/usr/bin/curl")]
    [InlineData("/usr/bin/python3")]
    [InlineData("/bin/bash")]
    [InlineData("/usr/local/bin/node")]
    [InlineData("/tmp/chromium")]
    [InlineData(@"C:\Users\Alice\AppData\Local\Temp\chromium.exe")]
    [InlineData(@"C:\Users\Public\chromium.exe")]
    [InlineData("/private/tmp/Google Chrome")]
    [InlineData("/var/tmp/zen-browser")]
    [InlineData("/dev/shm/firefox-esr")]
    [InlineData("/Applications/Fake.app/Contents/MacOS/Google Chrome Helper ()")]
    [InlineData("/Applications/Fake.app/Contents/MacOS/Evil Helper (Aperitif)")]
    public void UntrustedToolsAndTempSpoofedBrowsers_StayRejected(string executablePath)
    {
        var peer = new LoopbackPeerInfo(300, "501", -1, true, true, executablePath);
        Assert.False(_authority.IsVerifiedDesktopClient(peer));
    }

    [Theory]
    [InlineData(@"C:\Users\Alice\AppData\Local\Thorium\Application\thorium.exe")]
    [InlineData(@"C:\Program Files\WindowsApps\TheBrowserCompany.Arc_1.0.0.0_x64__ttt1ap7aakyb4\Arc.exe")]
    [InlineData(@"C:\Users\Alice\AppData\Local\Programs\Opera GX\opera.exe")]
    [InlineData(@"C:\Users\Alice\AppData\Local\Chromium\Application\chrome.exe")]
    [InlineData(@"C:\Users\Alice\AppData\Local\Chromium\Application\chromium.exe")]
    [InlineData(@"C:\Users\Alice\AppData\Local\Yandex\YandexBrowser\Application\browser.exe")]
    [InlineData("/Applications/Opera GX.app/Contents/MacOS/Opera")]
    [InlineData("/Applications/Opera GX.app/Contents/Frameworks/Opera Framework.framework/Helpers/Opera Helper.app/Contents/MacOS/Opera Helper")]
    [InlineData("/Applications/Yandex.app/Contents/MacOS/Yandex")]
    [InlineData("/Applications/Yandex.app/Contents/Frameworks/Yandex Framework.framework/Helpers/Yandex Helper.app/Contents/MacOS/Yandex Helper")]
    [InlineData("/Applications/Yandex.app/Contents/Frameworks/Yandex Framework.framework/Helpers/Yandex Helper (Aperitif).app/Contents/MacOS/Yandex Helper (Aperitif)")]
    [InlineData("/opt/yandex/browser/yandex_browser")]
    [InlineData("/usr/bin/yandex-browser-stable")]
    public void AddedChromiumBrowsers_AreVerifiedDesktopClients(string executablePath)
    {
        var peer = new LoopbackPeerInfo(400, "501", -1, false, true, executablePath);
        Assert.True(_authority.IsVerifiedDesktopClient(peer), executablePath);
    }

    [Theory]
    [InlineData(@"C:\Users\Alice\Downloads\browser.exe")]
    [InlineData(@"C:\Users\Alice\AppData\Local\Yandex\YandexBrowser\Application\tools\browser.exe")]
    [InlineData(@"C:\Users\Alice\AppData\Local\Temp\Yandex\YandexBrowser\Application\browser.exe")]
    [InlineData("/usr/bin/browser.exe")]
    public void GenericBrowserExe_OutsideTheYandexInstallFolder_StaysRejected(string executablePath)
    {
        var peer = new LoopbackPeerInfo(401, "501", -1, false, true, executablePath);
        Assert.False(_authority.IsVerifiedDesktopClient(peer));
    }

    [Fact]
    public void SupportedBrowserNames_NameEveryPlatformsChromiumAdditions()
    {
        foreach (var list in new[] { DesktopBrowserCatalog.WindowsSupportedBrowserNames, DesktopBrowserCatalog.MacSupportedBrowserNames })
        {
            foreach (var name in new[] { "Arc", "Opera GX", "Yandex Browser", "Chromium" })
            {
                Assert.Contains(name, list);
            }
        }
        Assert.Contains("Thorium", DesktopBrowserCatalog.WindowsSupportedBrowserNames);
        Assert.Contains("Yandex Browser", DesktopBrowserCatalog.LinuxSupportedBrowserNames);
    }
}
