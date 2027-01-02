using System.Text.Json;
#if WINDOWS
using Microsoft.Win32;
#endif

namespace Nexus.Service.Games;

/// <summary>Epic installs recorded by the rebuilt Epic Games Launcher, which writes no ProgramData Manifests\*.item files.</summary>
internal static class EpicLauncherSources
{
    public readonly record struct Install(string Dir, string LaunchExe);

    /// <summary>Accepted installs per source and the names they got; a Missing source had no folder to read.</summary>
    public sealed record Counts(int Launcher, int Lists, int InstallHelper, bool InstallHelperMissing, IReadOnlyList<string> Names);

    internal const string InstallationsFileName = "installations.jsonl";
    internal const string InstallHelperDir = @"C:\ProgramData\Epic\EpicOnlineServicesShared\InstallHelper\InstalledItems";
    private const string Eglv2FolderName = "com.epicgames.eglv2";

    /// <summary>Adds every launcher-recorded base game to <paramref name="candidates"/>, named by <see cref="EpicGameNames.Resolve"/>.</summary>
    internal static Counts Collect(
        IReadOnlyList<string> installationFiles,
        string installHelperDir,
        List<(string, string, string, string)> candidates,
        List<string> failures,
        Func<Install, string> name)
    {
        var launcher = new List<Install>();
        foreach (var file in installationFiles)
        {
            ReadInstallations(file, launcher, failures);
        }

        var helper = new List<Install>();
        var helperMissing = !Directory.Exists(installHelperDir);
        if (!helperMissing)
        {
            ReadInstallHelperItems(installHelperDir, helper, failures);
        }

        // Names list only the entry dedupe keeps: the first per install dir, manifests and earlier stores included.
        var seenDirs = new HashSet<string>(
            candidates.Select(c => InstalledGameCollectors.CanonicalDirKey(c.Item2)), StringComparer.OrdinalIgnoreCase);
        var names = new List<string>();
        foreach (var install in launcher.Concat(helper))
        {
            var gameName = name(install);
            if (gameName.Length > 0)
            {
                candidates.Add((gameName, install.Dir, "epic", ""));
                if (seenDirs.Add(InstalledGameCollectors.CanonicalDirKey(install.Dir)))
                {
                    names.Add(gameName);
                }
            }
        }
        return new Counts(launcher.Count, installationFiles.Count, helper.Count, helperMissing, names);
    }

    // One JSON object per line; a later line for the same installationId replaces an earlier one.
    internal static void ReadInstallations(string path, List<Install> installs, List<string> failures)
    {
        var latest = new Dictionary<string, (bool Keep, Install Install)>(StringComparer.Ordinal);
        var order = new List<string>();
        var lineNo = 0;
        string? unreadLine = null;
        try
        {
            foreach (var line in ReadSharedLines(path))
            {
                lineNo++;
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }
                if (unreadLine is not null)
                {
                    failures.Add(unreadLine);
                    unreadLine = null;
                }
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    var dir = InstalledGameCollectors.ReadJsonString(root, "dir");
                    var id = InstalledGameCollectors.ReadJsonString(root, "installationId");
                    if (id.Length == 0)
                    {
                        id = dir;
                    }
                    // Add-ons (LEGO Fortnite content and the like) carry their base game's installationId as parent.
                    var keep = dir.Length > 0
                        && InstalledGameCollectors.ReadJsonString(root, "parentInstallationId").Length == 0
                        && !(root.ValueKind == JsonValueKind.Object
                            && root.TryGetProperty("complete", out var complete)
                            && complete.ValueKind == JsonValueKind.False);
                    if (!latest.ContainsKey(id))
                    {
                        order.Add(id);
                    }
                    latest[id] = (keep, new Install(dir, InstalledGameCollectors.ReadJsonString(root, "launchExecutable")));
                }
                catch (JsonException ex)
                {
                    // Held until another line follows: the last line may be one the launcher is still appending.
                    unreadLine = $"{InstallationsFileName} line {lineNo} ({ex.GetType().Name})";
                }
            }
        }
        catch (Exception ex)
        {
            failures.Add($"{InstallationsFileName} ({ex.GetType().Name})");
        }

        foreach (var id in order)
        {
            var (keep, install) = latest[id];
            if (keep && Directory.Exists(install.Dir))
            {
                installs.Add(install);
            }
        }
    }

    internal static void ReadInstallHelperItems(string dir, List<Install> installs, List<string> failures)
    {
        string[] files;
        try
        {
            files = Directory.GetFiles(dir, "*.egi");
        }
        catch (Exception ex)
        {
            failures.Add($"{Path.GetFileName(dir)} ({ex.GetType().Name})");
            return;
        }

        foreach (var file in files)
        {
            try
            {
                using var doc = JsonDocument.Parse(string.Join('\n', ReadSharedLines(file)));
                var root = doc.RootElement;
                var installDir = InstalledGameCollectors.ReadJsonString(root, "dir");
                var launchExe = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("manifestData", out var manifest)
                    ? InstalledGameCollectors.ReadJsonString(manifest, "launchExe")
                    : "";
                if (installDir.Length > 0 && Directory.Exists(installDir))
                {
                    installs.Add(new Install(installDir, launchExe));
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{Path.GetFileName(file)} ({ex.GetType().Name})");
            }
        }
    }

    // The launcher keeps its own files open for writing.
    private static IEnumerable<string> ReadSharedLines(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }

    /// <summary>Folders that may hold a user's installations.jsonl: the launcher's AppDataPath, then the default under the profile.</summary>
    internal static IEnumerable<string> CandidateDataDirs(string profileDir, string appDataPath)
    {
        // An unexpanded variable would expand against LocalSystem's profile, not the user's.
        if (!appDataPath.Contains('%') && IsAbsoluteWindowsPath(appDataPath))
        {
            yield return appDataPath.TrimEnd('\\', '/');
        }
        if (profileDir.Length > 0)
        {
            yield return $@"{profileDir.TrimEnd('\\', '/')}\AppData\Local\{Eglv2FolderName}";
        }
    }

    private static bool IsAbsoluteWindowsPath(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal)
        || (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/');

#if WINDOWS
    /// <summary>installations.jsonl of every local user profile; the service runs as LocalSystem, so HKCU and %LOCALAPPDATA% are not the user's.</summary>
    internal static List<string> FindInstallationFiles()
    {
        var files = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var profiles = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
        if (profiles is null)
        {
            return files;
        }

        foreach (var sid in profiles.GetSubKeyNames())
        {
            if (!sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) || sid.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            try
            {
                using var profile = profiles.OpenSubKey(sid);
                var profileDir = profile?.GetValue("ProfileImagePath") as string ?? "";
                foreach (var dataDir in CandidateDataDirs(profileDir, ReadAppDataPath(sid)))
                {
                    var file = Path.Combine(dataDir, InstallationsFileName);
                    if (seen.Add(file) && File.Exists(file))
                    {
                        files.Add(file);
                    }
                }
            }
            catch
            {
                // One unreadable profile must not hide the others.
            }
        }
        return files;
    }

    // HKEY_USERS holds only the hives of users who are signed in.
    private static string ReadAppDataPath(string sid)
    {
        try
        {
            using var key = Registry.Users.OpenSubKey($@"{sid}\Software\Epic Games\EpicGamesLauncher");
            return key?.GetValue("AppDataPath") as string ?? "";
        }
        catch
        {
            return "";
        }
    }
#endif
}

/// <summary>Names a launcher-found Epic game, which its install records do not: exe version info, then the install folder.</summary>
internal static class EpicGameNames
{
    /// <summary>Slug to title of well-known Epic games, whose keys came from the old manifests' store DisplayName and must not change.</summary>
    internal static readonly IReadOnlyDictionary<string, string> WellKnownTitles = new[]
    {
        "Fortnite", "Rocket League®", "Genshin Impact", "Marvel Rivals", "Grand Theft Auto V Enhanced",
        "Fall Guys", "Dead by Daylight", "ARC Raiders", "Zenless Zone Zero", "Honkai: Star Rail",
        "Unreal Editor for Fortnite", "Aniimo", "Petit Planet",
    }.ToDictionary(GameCatalog.Slugify, t => t, StringComparer.Ordinal);

    // Engine, launcher and anti-cheat names some game exes carry instead of the game's.
    private static readonly HashSet<string> GenericNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "UnrealGame", "UE4Game", "UE5Game", "UE4", "UE5", "Unreal Engine", "Unreal Engine 4", "Unreal Engine 5",
        "BootstrapPackagedGame", "Epic Games Launcher", "Epic Online Services", "EOS Bootstrapper",
        "Easy Anti-Cheat", "EasyAntiCheat", "EasyAntiCheat Bootstrapper",
    };

    /// <summary>The first of ProductName, FileDescription and folder name whose slug is a known key wins; otherwise that first usable name.</summary>
    internal static string Resolve(
        EpicLauncherSources.Install install,
        Func<string, (string ProductName, string FileDescription)?> readVersion,
        IReadOnlyDictionary<string, string> knownTitlesBySlug)
    {
        var names = new List<string>(3);
        if (install.LaunchExe.Length > 0 && readVersion(Path.Combine(install.Dir, install.LaunchExe)) is { } version)
        {
            AddIfUsable(names, version.ProductName);
            AddIfUsable(names, version.FileDescription);
        }
        AddIfUsable(names, Path.GetFileName(install.Dir.TrimEnd('\\', '/')));

        foreach (var name in names)
        {
            if (knownTitlesBySlug.TryGetValue(GameCatalog.Slugify(name), out var title))
            {
                return title;
            }
        }
        return names.Count > 0 ? names[0] : "";
    }

    /// <summary>Known keys for <see cref="Resolve"/>: the well-known titles, overridden by the titles this PC already recorded.</summary>
    internal static Dictionary<string, string> KnownTitles(IEnumerable<(string GameKey, string Name, string Store)> recorded)
    {
        var known = new Dictionary<string, string>(WellKnownTitles, StringComparer.Ordinal);
        foreach (var (gameKey, name, store) in recorded)
        {
            var slug = GameCatalog.Slugify(name);
            if (store == "epic" && slug.Length > 0 && gameKey == GameCatalog.BuildGameKey("epic", "", name))
            {
                known[slug] = name;
            }
        }
        return known;
    }

    private static void AddIfUsable(List<string> names, string? name)
    {
        var trimmed = name?.Trim() ?? "";
        if (trimmed.Length > 0 && GameCatalog.Slugify(trimmed).Length > 0 && !GenericNames.Contains(trimmed)
            && !trimmed.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase))
        {
            names.Add(trimmed);
        }
    }

    internal static (string ProductName, string FileDescription)? ReadVersionInfo(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
            return (info.ProductName ?? "", info.FileDescription ?? "");
        }
        catch
        {
            return null;
        }
    }
}
