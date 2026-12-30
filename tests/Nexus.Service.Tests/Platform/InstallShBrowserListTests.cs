using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Nexus.Service.Platform;
using Nexus.Service.Platform.Linux;
using Xunit;

namespace Nexus.Service.Tests.Platform;

/// <summary>
/// installer/linux/install.sh warns about missing browsers from its own copy of the
/// service's Linux browser lists; a name or directory on one side only makes it warn
/// about a browser the service finds, or stay quiet about one it never looks for.
/// </summary>
public sealed class InstallShBrowserListTests
{
    private const string Home = "/home/u";

    private static string InstallSh([CallerFilePath] string file = "")
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", "..", ".."));
        return File.ReadAllText(Path.Combine(root, "installer", "linux", "install.sh"));
    }

    private static HashSet<string> BashArray(string script, string name)
    {
        var match = Regex.Match(script, $@"^{name}=\((.*?)^\)", RegexOptions.Multiline | RegexOptions.Singleline);
        Assert.True(match.Success, $"install.sh has no {name}=( ... ) array");
        return match.Groups[1].Value.Split('\n')
            .Select(line => line.Split('#')[0])
            .SelectMany(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Select(word => word.Trim('"', '\'').Replace("${TARGET_HOME}", Home).Replace("$TARGET_HOME", Home))
            .ToHashSet(StringComparer.Ordinal);
    }

    private static void AssertSameSet(IEnumerable<string> service, HashSet<string> script, string what)
    {
        var expected = service.ToHashSet(StringComparer.Ordinal);
        var missing = expected.Except(script).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var extra = script.Except(expected).OrderBy(x => x, StringComparer.Ordinal).ToList();
        Assert.True(missing.Count == 0 && extra.Count == 0,
            $"install.sh {what} drifted from the service: missing [{string.Join(", ", missing)}], extra [{string.Join(", ", extra)}]");
    }

    // The one intentional exception: LinuxBrowsers.SearchDirs also sweeps the daemon's
    // PATH, which install.sh cannot know, so only the fixed dirs are compared.
    [NonWindowsFact]
    public void BrowserDirs_match_the_service_search_dirs()
    {
        AssertSameSet(LinuxBrowsers.FixedSearchDirs(Home), BashArray(InstallSh(), "BROWSER_DIRS"), "BROWSER_DIRS");
    }

    [Fact]
    public void ChromiumNames_match_the_catalog()
    {
        AssertSameSet(
            DesktopBrowserCatalog.LinuxChromiumBinaryNames.Concat(DesktopBrowserCatalog.LinuxChromiumFlatpakIds),
            BashArray(InstallSh(), "CHROMIUM_NAMES"),
            "CHROMIUM_NAMES");
    }

    [Fact]
    public void FirefoxNames_match_the_catalog()
    {
        AssertSameSet(
            DesktopBrowserCatalog.LinuxFirefoxNames
                .Concat(DesktopBrowserCatalog.LinuxFirefoxFlatpakIds)
                .Concat(DesktopBrowserCatalog.LinuxFirefoxForkNames)
                .Concat(DesktopBrowserCatalog.LinuxFirefoxForkFlatpakIds),
            BashArray(InstallSh(), "FIREFOX_NAMES"),
            "FIREFOX_NAMES");
    }

    // Curated absolute paths must also be reachable by the installer's dir-times-name sweep.
    [NonWindowsFact]
    public void Every_curated_probe_path_is_covered_by_install_sh()
    {
        var script = InstallSh();
        var dirs = BashArray(script, "BROWSER_DIRS");
        var chromium = BashArray(script, "CHROMIUM_NAMES");
        var firefox = BashArray(script, "FIREFOX_NAMES");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var fixedDirs = LinuxBrowsers.FixedSearchDirs(home).ToHashSet(StringComparer.Ordinal);

        void Check(IEnumerable<string> candidates, HashSet<string> names, string family)
        {
            foreach (var path in candidates)
            {
                var dir = Path.GetDirectoryName(path)!;
                if (!fixedDirs.Contains(dir))
                    continue;
                var mapped = string.IsNullOrEmpty(home) ? dir : dir.Replace(home, Home, StringComparison.Ordinal);
                Assert.True(dirs.Contains(mapped) && names.Contains(Path.GetFileName(path)),
                    $"install.sh cannot see the {family} probe path {path}");
            }
        }

        Check(LinuxBrowsers.ChromiumFamily(), chromium, "Chromium");
        Check(LinuxBrowsers.FirefoxFamily(), firefox, "Firefox");
    }
}
