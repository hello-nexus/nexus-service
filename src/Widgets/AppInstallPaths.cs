using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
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
    }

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
    /// the dir must be owned by SYSTEM/Administrators and writable only by them.
    /// No-op unless running as the LocalSystem daemon: a dev running the service
    /// interactively keeps the root writable.
    /// Best-effort; never blocks startup. Returns true when the root is trusted
    /// (non-Windows, interactive run, or locked and verified owned by admins).
    /// </summary>
    public static bool SecureUserRoots()
    {
        if (!OperatingSystem.IsWindows())
            return true;
        try
        {
            if (!WindowsDirectorySecurity.IsLocalSystem())
                return true;
            var appData = ResolveAppData();
            if (string.IsNullOrEmpty(appData))
                return false;
            return TrySecureDir(Path.Combine(appData, "apps"));
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[apps] lock user root failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Reports whether the user app root may be trusted for widget discovery.
    /// Always true off Windows or outside the LocalSystem daemon; under
    /// LocalSystem requires a real directory (not a reparse point) owned by
    /// SYSTEM or Administrators.
    /// </summary>
    public static bool IsUserRootTrusted(string dir)
    {
        if (!OperatingSystem.IsWindows())
            return true;
        try
        {
            if (!WindowsDirectorySecurity.IsLocalSystem())
                return true;
            return IsUserRootTrusted(dir, WindowsDirectorySecurity.IsReparsePoint, WindowsDirectorySecurity.IsOwnedByAdmins);
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsUserRootTrusted(
        string dir,
        Func<string, bool> isReparsePoint,
        Func<string, bool> isOwnedByAdmins) =>
        !isReparsePoint(dir) && isOwnedByAdmins(dir);

    [SupportedOSPlatform("windows")]
    private static bool TrySecureDir(string dir) =>
        TrySecureDir(
            dir,
            WindowsDirectorySecurity.IsReparsePoint,
            d => WindowsDirectorySecurity.Protect(d, resetOwner: true),
            WindowsDirectorySecurity.IsOwnedByAdmins);

    internal static bool TrySecureDir(
        string dir,
        Func<string, bool> isReparsePoint,
        Action<string> protect,
        Func<string, bool> isOwnedByAdmins)
    {
        try
        {
            if (isReparsePoint(dir))
            {
                ServiceLog.Warn($"[apps] {dir} is a reparse point; refusing to trust or lock it");
                return false;
            }
            protect(dir);
            if (isReparsePoint(dir))
            {
                ServiceLog.Warn($"[apps] {dir} became a reparse point after locking; contents not trusted");
                return false;
            }
            // Protect swallows a failed owner reset, and an owner keeps WRITE_DAC
            // over the DACL just written - so the lock is only real if it took.
            if (isOwnedByAdmins(dir))
                return true;
            ServiceLog.Warn($"[apps] {dir} not owned by SYSTEM/Administrators after locking; contents not trusted");
            return false;
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[apps] lock {dir} failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }
}
