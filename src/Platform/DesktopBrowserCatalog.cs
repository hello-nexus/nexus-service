using System;
using System.Collections.Generic;
using System.Linq;

namespace Nexus.Service.Platform;

/// <summary>
/// Single source of truth for desktop browsers Nexus launches and accepts in
/// <see cref="Nexus.Service.Auth.DesktopCallerAuthority"/>. Compiled on every
/// RID so the launcher lists and caller allowlist cannot drift apart.
/// </summary>
internal static class DesktopBrowserCatalog
{
    // macOS Chromium-family app bundles launched in --app mode by OpenInAppMode.
    internal static readonly string[] MacAppModeBrowserNames =
    {
        "Google Chrome",
        "Microsoft Edge",
        "Chromium",
        "Arc",
        "Brave Browser",
    };

    internal static readonly string[] MacAppModeBrowserPaths =
        Array.ConvertAll(MacAppModeBrowserNames, name => $"/Applications/{name}.app/Contents/MacOS/{name}");

    // Additional macOS Chromium-family browsers users open as default browser.
    private static readonly string[] MacAdditionalChromiumBrowserNames =
    {
        "Vivaldi",
        "Opera",
    };

    private static readonly string[] MacAllChromiumBrowserNames =
        MacAppModeBrowserNames.Concat(MacAdditionalChromiumBrowserNames).ToArray();

    private static readonly string[] MacChromiumHelperVariantPrefixes =
        Array.ConvertAll(MacAllChromiumBrowserNames, name => name + " Helper (");

    // Linux Chromium-family launchers probed by LinuxBrowsers.
    internal static readonly string[] LinuxChromiumBinaryNames =
    {
        "chromium", "chromium-browser", "chromium-freeworld", "ungoogled-chromium",
        "google-chrome", "google-chrome-stable", "brave", "brave-browser",
        "microsoft-edge", "microsoft-edge-stable", "vivaldi", "vivaldi-stable",
        "thorium-browser", "helium",
    };

    internal static readonly string[] LinuxChromiumFlatpakIds =
    {
        "org.chromium.Chromium",
        "com.google.Chrome",
        "com.brave.Browser",
        "com.microsoft.Edge",
    };

    // Linux Firefox + forks probed by LinuxBrowsers.
    internal static readonly string[] LinuxFirefoxNames =
    {
        "firefox", "firefox-esr",
    };

    internal static readonly string[] LinuxFirefoxFlatpakIds =
    {
        "org.mozilla.firefox",
    };

    internal static readonly string[] LinuxFirefoxForkNames =
    {
        "zen-browser", "zen", "librewolf", "floorp", "cachy-browser", "waterfox",
    };

    internal static readonly string[] LinuxFirefoxForkFlatpakIds =
    {
        "app.zen_browser.zen",
        "io.gitlab.librewolf-community",
        "one.ablaze.floorp",
        "net.waterfox.waterfox",
    };

    // Resolved ELF targets behind Linux launcher wrapper scripts and Flatpaks
    // (/proc/<pid>/exe resolves symlinks to the underlying binary).
    private static readonly string[] LinuxResolvedBrowserBinaries =
    {
        "chrome",
        "msedge",
        "vivaldi-bin",
        "opera",
        "thorium",
        "firefox-bin",
        "zen-bin",
        "librewolf-bin",
        "floorp-bin",
        "waterfox-bin",
        "cachy-browser-bin",
    };

    internal static readonly string[] WindowsBrowserExecutables =
    {
        "msedgewebview2.exe",
        "msedge.exe",
        "chrome.exe",
        "brave.exe",
        "firefox.exe",
        "vivaldi.exe",
        "opera.exe",
    };

    private static readonly HashSet<string> CaseInsensitiveNames = BuildCaseInsensitiveNames();
    private static readonly HashSet<string> ExactNames = BuildExactNames();

    private static HashSet<string> BuildCaseInsensitiveNames()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in WindowsBrowserExecutables) set.Add(n);
        foreach (var n in LinuxFirefoxNames) set.Add(n);
        set.Add("firefox-bin");
        return set;
    }

    private static HashSet<string> BuildExactNames()
    {
        var set = new HashSet<string>(StringComparer.Ordinal)
        {
            "com.apple.WebKit.Networking",
            "Safari",
        };
        foreach (var app in MacAllChromiumBrowserNames)
        {
            set.Add(app);
            set.Add(app + " Helper");
        }
        foreach (var n in LinuxChromiumBinaryNames) set.Add(n);
        foreach (var n in LinuxChromiumFlatpakIds) set.Add(n);
        foreach (var n in LinuxFirefoxFlatpakIds) set.Add(n);
        foreach (var n in LinuxFirefoxForkNames) set.Add(n);
        foreach (var n in LinuxFirefoxForkFlatpakIds) set.Add(n);
        foreach (var n in LinuxResolvedBrowserBinaries) set.Add(n);
        return set;
    }

    internal static bool IsKnownDesktopBrowserFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        if (CaseInsensitiveNames.Contains(fileName) || ExactNames.Contains(fileName))
            return true;

        // macOS Chromium-family variant helpers such as Chrome 158/159's
        // "Google Chrome Helper (Aperitif)" or "(Renderer)".
        if (fileName.EndsWith(")", StringComparison.Ordinal))
        {
            foreach (var prefix in MacChromiumHelperVariantPrefixes)
            {
                if (fileName.StartsWith(prefix, StringComparison.Ordinal)
                    && fileName.Length > prefix.Length + 1)
                {
                    return true;
                }
            }
        }

        return false;
    }
}
