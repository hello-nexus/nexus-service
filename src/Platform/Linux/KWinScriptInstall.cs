using System;
using System.Collections.Generic;
using System.IO;
using Nexus.Service.Persistence;

namespace Nexus.Service.Platform.Linux;

/// <summary>
/// Installs a KWin script package for the daemon's D-Bus <c>loadScript(path, name)</c>.
/// The root daemon keeps it under its own state root, never in the session user's home:
/// root following a user-planted symlink there (on write or chown) hands out a root file
/// takeover. KWin takes any absolute main.js path and only scans XDG data dirs for
/// autoload, so the package needs no home install and is never auto-unloaded by
/// Scripting.start. A non-root run (systemd --user, dev) owns the home, so it keeps it.
/// </summary>
internal static class KWinScriptInstall
{
    internal const string SystemSubdir = "kwin-scripts";

    private static readonly HashSet<string> LegacyCleaned = new(StringComparer.Ordinal);

    /// <summary>Package directory for <paramref name="pluginId"/>, or null when there is nowhere to put it.</summary>
    internal static string? PackageDir(string pluginId, string? systemRoot, string? home)
    {
        if (systemRoot is not null)
            return Path.Combine(systemRoot, SystemSubdir, pluginId);
        return string.IsNullOrEmpty(home) ? null : LegacyUserPackageDir(home, pluginId);
    }

    /// <summary>Where earlier builds, running as root, wrote the package into the user's home.</summary>
    internal static string LegacyUserPackageDir(string home, string pluginId)
        => Path.Combine(home, ".local", "share", "kwin", "scripts", pluginId);

    /// <summary>Writes the package and returns the main.js path to hand to loadScript; null on failure or no target.</summary>
    internal static string? Install(string pluginId, string metadataJson, string mainJs)
    {
        var systemRoot = NexusDataPaths.SystemDaemonRoot;
        var home = LinuxSession.SessionHome ?? Environment.GetEnvironmentVariable("HOME");
        var dir = PackageDir(pluginId, systemRoot, home);
        if (dir is null)
            return null;
        var main = WritePackage(dir, metadataJson, mainJs);
        if (systemRoot is not null)
            RemoveLegacyUserCopy(pluginId);
        return main;
    }

    internal static string WritePackage(string packageDir, string metadataJson, string mainJs)
    {
        var codeDir = Path.Combine(packageDir, "contents", "code");
        Directory.CreateDirectory(codeDir);
        var metadata = Path.Combine(packageDir, "metadata.json");
        var main = Path.Combine(codeDir, "main.js");
        AtomicJsonFile.Write(metadata, metadataJson);
        AtomicJsonFile.Write(main, mainJs);
        // KWin runs as the session user and reads these, so the root umask must not hide them.
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode dirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
            const UnixFileMode fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
            foreach (var d in new[] { packageDir, Path.Combine(packageDir, "contents"), codeDir })
                File.SetUnixFileMode(d, dirMode);
            File.SetUnixFileMode(metadata, fileMode);
            File.SetUnixFileMode(main, fileMode);
        }
        return main;
    }

    /// <summary>
    /// Removes the old home copy, which KWin would still autoload at login. The delete runs as the session user
    /// (setpriv), so a symlink planted in the tree can only reach what that user already owns; root never walks it.
    /// A root-owned remnant of the old nexus-focus install resists the user-side delete and is left: its content is
    /// the same script our explicit unload-then-load replaces by plugin id.
    /// </summary>
    private static void RemoveLegacyUserCopy(string pluginId)
    {
        if (LinuxSession.SessionUid is not { } uid || LinuxSession.SessionGid is null || string.IsNullOrEmpty(LinuxSession.SessionHome))
            return;
        lock (LegacyCleaned)
        {
            if (!LegacyCleaned.Add(pluginId))
                return;
        }
        var (file, args) = LinuxSession.WrapSpawnAsSessionUser(
            "rm", ["-rf", "--", LegacyUserPackageDir(LinuxSession.SessionHome, pluginId)]);
        try { ShellExecutor.RunExit(file, 5000, [.. args]); }
        catch (Exception ex) { Console.Error.WriteLine($"[kwin-script] legacy copy cleanup failed for {pluginId} (uid {uid}): {ex.Message}"); }
    }
}
