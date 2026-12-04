using System;
using System.Collections.Generic;
using System.Globalization;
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

    private const UnixFileMode DirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private static readonly string[] LegacyPluginIds = ["nexus-panel-y70", "nexus-focus"];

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
        {
            // A strict service UMask must not hide the parent from KWin.
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(Path.Combine(systemRoot, SystemSubdir), DirMode);
            RemoveLegacyUserCopies(LegacyPluginIds);
        }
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
            const UnixFileMode fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
            foreach (var d in new[] { packageDir, Path.Combine(packageDir, "contents"), codeDir })
                File.SetUnixFileMode(d, DirMode);
            File.SetUnixFileMode(metadata, fileMode);
            File.SetUnixFileMode(main, fileMode);
        }
        return main;
    }

    /// <summary>
    /// Repairs and removes the old home copies. Root-owned leftovers (kwin/, kwin/scripts/, the nexus-focus package)
    /// go through the fd-based <see cref="KWinLegacyRepair"/>, which never follows a link. What remains is user-owned
    /// and is deleted as the session user (setpriv), so a planted symlink can only reach what that user already owns.
    /// Each runs once per process, and only a success is remembered so a failure retries on the next load.
    /// </summary>
    private static void RemoveLegacyUserCopies(string[] pluginIds)
    {
        var uid = LinuxSession.SessionUid;
        var gid = LinuxSession.SessionGid;
        var home = LinuxSession.SessionHome;
        if (uid is null || gid is null || string.IsNullOrEmpty(home))
            return;
        lock (LegacyCleaned)
        {
            if (LegacyCleaned.Contains(string.Join(',', pluginIds)))
                return;
        }
        // The repair aborts on a symlinked home component (stow/dotfiles); the user-side delete still has to run.
        var ok = KWinLegacyRepair.Run(home, uid.Value, gid.Value, pluginIds);
        foreach (var id in pluginIds)
        {
            var (file, args) = LegacyRemoveCommand(uid.Value, gid.Value, home, id);
            try { ok &= ShellExecutor.RunExit(file, 5000, [.. args]) == 0; }
            catch (Exception ex)
            {
                ok = false;
                Console.Error.WriteLine($"[kwin-script] legacy copy cleanup failed for {id}: {ex.Message}");
            }
        }
        if (ok)
        {
            lock (LegacyCleaned)
                LegacyCleaned.Add(string.Join(',', pluginIds));
        }
    }

    internal static (string File, string[] Args) LegacyRemoveCommand(uint uid, uint gid, string home, string pluginId)
        => ("setpriv", [
            "--reuid", uid.ToString(CultureInfo.InvariantCulture),
            "--regid", gid.ToString(CultureInfo.InvariantCulture),
            "--init-groups", "--", "rm", "-rf", "--", LegacyUserPackageDir(home, pluginId)]);
}
