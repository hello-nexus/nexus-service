using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using System.Security.Principal;
using Nexus.Service.Platform;

namespace Nexus.Service.Widgets;

/// <summary>
/// Per-OS install roots scanned by <see cref="AppRegistry"/>. Precedence
/// order: user installs shadow bundled.
/// </summary>
/// <remarks>
/// Discovery + serving live here; install / uninstall writes are handled by
/// <see cref="AppInstaller"/>. No root is signature-checked.
/// </remarks>
public static class AppInstallPaths
{
    public enum Source
    {
        /// <summary><c>apps/</c> in the user profile.</summary>
        User,
        /// <summary><c>apps/</c> next to the service binary.</summary>
        Bundled,
        /// <summary><c>apps-local/</c> in the data folder: side-loaded apps, scanned only in Developer mode.</summary>
        Local,
        /// <summary><c>apps-wingman/</c> in the user data dir: widgets Wingman authored. Last in shadowing order and limited to <see cref="WingmanWidgetIds.Prefix"/> ids.</summary>
        Wingman,
    }

    public const string LocalRootName = "apps-local";

    public readonly record struct Root(string Path, Source Source);

    /// <summary>
    /// All install roots that may contain widget directories, ordered such
    /// that earlier roots shadow later roots for the same widget id.
    /// </summary>
    public static IReadOnlyList<Root> Enumerate(string? baseDir = null)
    {
        var roots = new List<Root>();
        var appData = ResolveAppData();
        if (!string.IsNullOrEmpty(appData))
        {
            roots.Add(new Root(Path.Combine(appData, "apps"), Source.User));
        }
        var bundled = string.IsNullOrEmpty(baseDir) ? AppContext.BaseDirectory : baseDir;
        roots.Add(new Root(Path.Combine(bundled, "apps"), Source.Bundled));
        return roots;
    }

    /// <summary>Every root including the side-load root, which the registry gates on Developer mode.</summary>
    public static IReadOnlyList<Root> EnumerateAll(string? baseDir = null)
    {
        var roots = new List<Root>(Enumerate(baseDir));
        if (LocalRoot() is { } local) roots.Add(new Root(local, Source.Local));
#if DEV_TOOLS || INTERNAL_ALPHA
        // Last in shadowing order: a Wingman widget never shadows a bundled, Marketplace or side-loaded app.
        if (WingmanRoot() is { } wingman) roots.Add(new Root(wingman, Source.Wingman));
#endif
        return roots;
    }

    public static string? LocalRoot()
    {
        var appData = ResolveAppData();
        return string.IsNullOrEmpty(appData) ? null : Path.Combine(appData, LocalRootName);
    }

    public const string WingmanDirName = "apps-wingman";

    /// <summary>The directory Wingman-authored widgets are written to, or null when no data dir resolves.</summary>
    public static string? WingmanRoot()
    {
        var appData = ResolveAppData();
        return string.IsNullOrEmpty(appData) ? null : Path.Combine(appData, WingmanDirName);
    }

    private static string ResolveAppData()
    {
        if (Nexus.Service.Persistence.NexusDataPaths.SystemDaemonRoot is { } daemonRoot)
            return daemonRoot;
        if (OperatingSystem.IsWindows())
        {
            // Machine-wide under %ProgramData%, next to logs/settings, so the
            // LocalSystem daemon installs once for every user instead of burying
            // apps in the SYSTEM profile's Roaming. ProgramData is user-writable
            // by default, so SecureUserRoots() locks apps/ in prod.
            var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            return string.IsNullOrEmpty(programData) ? "" : Path.Combine(programData, "Nexus");
        }
        if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetEnvironmentVariable("HOME") ?? "";
            return string.IsNullOrEmpty(home) ? "" : Path.Combine(home, "Library", "Application Support", "Nexus");
        }
        // Linux: XDG_DATA_HOME or ~/.local/share/Nexus
        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (!string.IsNullOrEmpty(xdg)) return Path.Combine(xdg, "Nexus");
        var linHome = Environment.GetEnvironmentVariable("HOME") ?? "";
        return string.IsNullOrEmpty(linHome) ? "" : Path.Combine(linHome, ".local", "share", "Nexus");
    }

    /// <summary>
    /// Lock the user app root (<c>apps/</c>) so a non-admin local user can't
    /// plant a widget the service then discovers and serves. %ProgramData% is
    /// user-writable by default and app bundles execute (in the SDK sandbox), so
    /// the dir must be writable only by SYSTEM + Administrators.
    /// No-op unless running as the LocalSystem daemon: a dev running the service
    /// interactively keeps the root writable.
    /// Best-effort; never blocks startup.
    /// </summary>
    public static void SecureUserRoots()
    {
        if (!OperatingSystem.IsWindows())
            return;
        try
        {
            if (!WindowsIdentity.GetCurrent().IsSystem)
                return;
            var appData = ResolveAppData();
            if (string.IsNullOrEmpty(appData))
                return;
            SecureDir(Path.Combine(appData, "apps"));
            SecureDir(Path.Combine(appData, LocalRootName));
#if DEV_TOOLS || INTERNAL_ALPHA
            SecureDir(Path.Combine(appData, WingmanDirName));
#endif
        }
        catch { /* never block startup on an ACL failure */ }
    }

    [SupportedOSPlatform("windows")]
    private static void SecureDir(string dir) => WindowsDirectorySecurity.Protect(dir);
}
