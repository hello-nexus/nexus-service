using System.Text;
using Microsoft.Extensions.Logging;
#if WINDOWS
using Microsoft.Win32;
#endif

namespace Nexus.Service.Games;

/// <summary>Cheap installed-game enumeration (manifests/registry only, no
/// file content scan) used by GameCatalog.</summary>
internal static class InstalledGameCollectors
{
    public readonly record struct Candidate(string Name, string InstallDir, string Store, string AppId);

    /// <summary><paramref name="epicFailures"/> receives one "file (exception type)" per unreadable Epic manifest; <paramref name="epicSources"/> is empty off Windows.</summary>
    public static List<Candidate> CollectAll(ILogger logger, List<string> epicFailures,
        IReadOnlyDictionary<string, string> knownEpicTitles, out string epicSources)
    {
        var candidates = new List<(string, string, string, string)>();
        CollectSteamGames(candidates, logger);
        CollectUbisoftGames(candidates, logger);
        epicSources = CollectEpicGames(candidates, epicFailures, knownEpicTitles, logger);
        CollectBattleNetGames(candidates, logger);
        return DedupeByInstallDir(candidates).Select(c => new Candidate(c.Name, c.InstallDir, c.Store, c.AppId)).ToList();
    }

    // Store precedence for dedupe: lower value wins.
    private static int StorePrecedence(string store) => store switch
    {
        "steam" => 0,
        "epic" => 1,
        _ => 2,
    };

    // Normalizes Windows-style paths for dedup. Path.GetFullPath unifies separators
    // on Windows; on non-Windows hosts (test runs) it won't, so we normalize slashes
    // explicitly. The dict uses OrdinalIgnoreCase so drive-letter case is handled.
    public static string CanonicalDirKey(string dir)
    {
        try
        {
            return Path.GetFullPath(dir).TrimEnd('\\', '/').Replace('/', '\\');
        }
        catch
        {
            return dir.Trim().Replace('/', '\\');
        }
    }

    // Collapse candidates sharing the same normalized installDir to one entry,
    // keeping the one from the highest-precedence store (steam > epic > the rest).
    internal static List<(string Name, string InstallDir, string Store, string AppId)> DedupeByInstallDir(
        List<(string Name, string InstallDir, string Store, string AppId)> candidates)
    {
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var result = new List<(string Name, string InstallDir, string Store, string AppId)>(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            var (name, dir, store, appId) = candidates[i];
            var key = CanonicalDirKey(dir);
            if (seen.TryGetValue(key, out var existingIdx))
            {
                if (StorePrecedence(store) < StorePrecedence(result[existingIdx].Store))
                {
                    result[existingIdx] = (name, dir, store, appId);
                }
            }
            else
            {
                seen[key] = result.Count;
                result.Add((name, dir, store, appId));
            }
        }
        return result;
    }

    private static void CollectSteamGames(List<(string, string, string, string)> candidates, ILogger logger)
    {
        try
        {
            var libraryFolders = new List<string>(Nexus.Service.Lighting.SteamLibraryLocator.EnumerateLibraryPaths());
            if (libraryFolders.Count == 0)
            {
                return;
            }

            foreach (var library in libraryFolders)
            {
                var appsDir = Path.Combine(library, "steamapps");
                if (!Directory.Exists(appsDir))
                {
                    continue;
                }

                IEnumerable<string> manifests;
                try
                {
                    manifests = Directory.EnumerateFiles(appsDir, "appmanifest_*.acf");
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "[game-catalog] cannot enumerate steamapps in {Dir}", appsDir);
                    continue;
                }

                foreach (var manifest in manifests)
                {
                    try
                    {
                        var manifestFileName = Path.GetFileNameWithoutExtension(manifest);
                        var underscoreIdx = manifestFileName.IndexOf('_');
                        var appId = underscoreIdx >= 0 ? manifestFileName.Substring(underscoreIdx + 1) : "";

                        var name = "";
                        var installDir = "";
                        foreach (var rawLine in File.ReadLines(manifest))
                        {
                            var line = rawLine.Trim();
                            var key = ReadFirstQuotedValue(line);
                            if (key.Equals("name", StringComparison.OrdinalIgnoreCase) && name.Length == 0)
                            {
                                name = ReadSecondQuotedValue(line);
                            }
                            else if (key.Equals("installdir", StringComparison.OrdinalIgnoreCase) && installDir.Length == 0)
                            {
                                installDir = ReadSecondQuotedValue(line);
                            }
                        }

                        if (name.Length > 0 && installDir.Length > 0)
                        {
                            var fullPath = Path.Combine(library, "steamapps", "common", installDir);
                            if (Directory.Exists(fullPath))
                            {
                                candidates.Add((name, fullPath, "steam", appId));
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug(ex, "[game-catalog] cannot read manifest {Manifest}", manifest);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[game-catalog] Steam store unavailable");
        }
    }

    private static void CollectUbisoftGames(List<(string, string, string, string)> candidates, ILogger logger)
    {
#if WINDOWS
        try
        {
            string? gamesDir = null;
            try
            {
                var regVal = Registry.GetValue(
                    @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher", "InstallDir", null) as string;
                if (regVal is not null)
                {
                    gamesDir = Path.Combine(regVal, "games");
                }
            }
            catch
            {
                // fall through to default path
            }

            if (gamesDir is null || !Directory.Exists(gamesDir))
            {
                gamesDir = @"C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher\games";
            }

            if (!Directory.Exists(gamesDir))
            {
                return;
            }

            foreach (var dir in Directory.EnumerateDirectories(gamesDir))
            {
                var gameName = Path.GetFileName(dir);
                if (gameName.Length > 0)
                {
                    candidates.Add((gameName, dir, "ubisoft", ""));
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[game-catalog] Ubisoft Connect store unavailable");
        }
#endif
    }

    private static string CollectEpicGames(List<(string, string, string, string)> candidates, List<string> failures,
        IReadOnlyDictionary<string, string> knownTitles, ILogger logger)
    {
#if WINDOWS
        const string manifestDir = @"C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests";
        var manifests = candidates.Count;
        try
        {
            CollectEpicManifests(manifestDir, candidates, failures);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[game-catalog] Epic Games store unavailable");
        }
        manifests = candidates.Count - manifests;

        // After the manifests: dedupe keeps the first entry per install dir, so a manifest DisplayName wins.
        try
        {
            var counts = EpicLauncherSources.Collect(
                EpicLauncherSources.FindInstallationFiles(), EpicLauncherSources.InstallHelperDir, candidates, failures,
                install => EpicGameNames.Resolve(install, EpicGameNames.ReadVersionInfo, knownTitles));
            return DescribeEpicSources(manifests, !Directory.Exists(manifestDir), counts);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[game-catalog] Epic Games launcher installs unavailable");
            return DescribeEpicSources(manifests, !Directory.Exists(manifestDir), null);
        }
#else
        return "";
#endif
    }

    private const int MaxListedEpicNames = 10;

    internal static string DescribeEpicSources(int manifests, bool manifestsMissing, EpicLauncherSources.Counts? counts) =>
        $"epic sources: manifests {manifests}{(manifestsMissing ? " (no folder)" : "")}, "
        + (counts is { } c
            ? $"launcher {c.Launcher} ({c.Lists} {(c.Lists == 1 ? "list" : "lists")}), install helper {c.InstallHelper}{(c.InstallHelperMissing ? " (no folder)" : "")}"
                + (c.Names.Count == 0 ? "" : ": " + string.Join(", ", c.Names.Take(MaxListedEpicNames))
                    + (c.Names.Count > MaxListedEpicNames ? ", ..." : ""))
            : "launcher unavailable");

    internal static void CollectEpicManifests(string manifestDir, List<(string, string, string, string)> candidates, List<string> failures)
    {
        if (!Directory.Exists(manifestDir))
        {
            return;
        }

        foreach (var item in Directory.EnumerateFiles(manifestDir, "*.item"))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(item));
                var displayName = ReadJsonString(doc.RootElement, "DisplayName");
                var installLocation = ReadJsonString(doc.RootElement, "InstallLocation");
                if (displayName.Length > 0 && installLocation.Length > 0 && Directory.Exists(installLocation))
                {
                    candidates.Add((displayName, installLocation, "epic", ""));
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{Path.GetFileName(item)} ({ex.GetType().Name})");
            }
        }
    }

    // Battle.net games come from their machine-wide uninstall entries, whose
    // UninstallString runs a Battle.net component with --uid=<product>.
    private static void CollectBattleNetGames(List<(string, string, string, string)> candidates, ILogger logger)
    {
#if WINDOWS
        try
        {
            var found = new List<(string, string, string, string)>();
            foreach (var path in new[]
            {
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            })
            {
                using var uninstall = Registry.LocalMachine.OpenSubKey(path);
                if (uninstall is null)
                {
                    continue;
                }

                foreach (var id in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var entry = uninstall.OpenSubKey(id);
                        var name = (entry?.GetValue("DisplayName") as string ?? "").Trim();
                        var dir = entry?.GetValue("InstallLocation") as string ?? "";
                        var uid = ReadBattleNetUid(entry?.GetValue("UninstallString") as string ?? "");
                        // The launcher's own entry would otherwise make Battle.net.exe a game.
                        if (uid.Length > 0 && !uid.Equals("battle.net", StringComparison.OrdinalIgnoreCase)
                            && name.Length > 0 && dir.Length > 0 && Directory.Exists(dir))
                        {
                            found.Add((name, dir, "battlenet", ""));
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug(ex, "[game-catalog] cannot read uninstall entry {Id}", id);
                    }
                }
            }

            // Dedupe keeps the first entry per install dir; shortest name first
            // makes a base title win over a "Beta"/"Public Test" sharing its dir.
            candidates.AddRange(found.OrderBy(c => c.Item1.Length));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[game-catalog] Battle.net store unavailable");
        }
#endif
    }

    /// <summary>The --uid value of a Battle.net uninstall command, or "" when the command is not Battle.net's.</summary>
    internal static string ReadBattleNetUid(string uninstallString)
    {
        var battleNet = uninstallString.IndexOf("Battle.net", StringComparison.OrdinalIgnoreCase);
        if (battleNet < 0)
        {
            return "";
        }

        var flag = uninstallString.IndexOf("--uid=", battleNet, StringComparison.OrdinalIgnoreCase);
        if (flag < 0)
        {
            return "";
        }

        var start = flag + "--uid=".Length;
        var end = start;
        while (end < uninstallString.Length && !char.IsWhiteSpace(uninstallString[end]))
        {
            end++;
        }
        return uninstallString[start..end].Trim('"');
    }

    // A real JSON read, not a substring scan: Epic writes these manifests
    // pretty-printed, so the value does not follow the key's colon directly,
    // and its paths arrive backslash-escaped.
    internal static string ReadJsonString(System.Text.Json.JsonElement root, string key) =>
        root.ValueKind == System.Text.Json.JsonValueKind.Object
            && root.TryGetProperty(key, out var value)
            && value.ValueKind == System.Text.Json.JsonValueKind.String
                ? value.GetString() ?? ""
                : "";

    private static string ReadFirstQuotedValue(string line)
    {
        var start = line.IndexOf('"');
        if (start < 0)
        {
            return "";
        }

        var end = line.IndexOf('"', start + 1);
        return end > start ? line.Substring(start + 1, end - start - 1) : "";
    }

    private static string ReadSecondQuotedValue(string line)
    {
        var first = line.IndexOf('"');
        if (first < 0)
        {
            return "";
        }

        var firstEnd = line.IndexOf('"', first + 1);
        if (firstEnd < 0)
        {
            return "";
        }

        var second = line.IndexOf('"', firstEnd + 1);
        if (second < 0)
        {
            return "";
        }

        var secondEnd = line.IndexOf('"', second + 1);
        return secondEnd > second ? line.Substring(second + 1, secondEnd - second - 1) : "";
    }
}

/// <summary>One catalog game, keyed by a store-qualified identity. gameKey is
/// the cross-repo identity ("steam:&lt;appId&gt;" | "epic:&lt;slug&gt;" |
/// "ubisoft:&lt;slug&gt;" | "battlenet:&lt;slug&gt;"), slug being the lowercase alnum of Name.</summary>
public sealed record GameIdentity(string GameKey, string Name, string Store, string AppId);

/// <summary>Where a game key lives on disk, for callers that need the game itself rather than its identity.</summary>
public interface IGameInstallLocator
{
    bool TryGetInstallDir(string gameKey, out string installDir);
}

/// <summary>
/// Installed-game identity resolver: enumerates the same Steam/Epic/Ubisoft/Battle.net
/// sources (via InstalledGameCollectors) and matches a foreground exe path to a game by
/// longest install-dir prefix. Refreshed at boot and rate-limited to once
/// per RefreshRateLimitSeconds thereafter via NotifyUnknownExe, so a newly
/// installed game is picked up without a service restart.
/// </summary>
public sealed class GameCatalog : IGameInstallLocator
{
    private const long RefreshRateLimitSeconds = 600;

    // Steam apps that run on the desktop rather than as games. Wallpaper
    // Engine's always-running process otherwise holds the focus Game trigger on.
    private static readonly HashSet<string> NonGameSteamAppIds = new(StringComparer.Ordinal)
    {
        "431960", // Wallpaper Engine
    };

    // Stores listed in every refresh summary, zero counts included.
    private static readonly string[] SummaryStores = ["steam", "epic", "ubisoft", "battlenet"];
    private const int MaxListedEpicFailures = 10;

    private readonly ILogger<GameCatalog> _logger;
    private readonly object _lock = new();
    private long _lastRefreshEpoch;
    // Last logged summaries; refreshes repeat while an unknown exe is focused,
    // so only a change logs.
    private string? _loggedCounts;
    private string _loggedEpicFailures = "";
    private string _loggedEpicSources = "";
    private readonly BinaryFpsSessionStore? _sessions;
    private IReadOnlyList<(string DirKey, GameIdentity Game)> _resolveIndex = Array.Empty<(string, GameIdentity)>();

    public GameCatalog(ILogger<GameCatalog> logger, BinaryFpsSessionStore? sessions = null)
    {
        _logger = logger;
        _sessions = sessions;
        // Off the constructor thread: GameCatalog is a constructor dependency
        // of FpsSessionRecorder (a hosted service), so a synchronous scan
        // here would add Steam/Epic/Ubisoft enumeration latency directly to
        // service boot.
        Task.Run(RefreshNow);
    }

    internal GameCatalog(ILogger<GameCatalog> logger, IReadOnlyList<(string DirKey, GameIdentity Game)> resolveIndex)
    {
        _logger = logger;
        _resolveIndex = resolveIndex;
        _lastRefreshEpoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    /// <summary>The install directory a game key resolved from, for callers that need the game on disk rather than its identity.</summary>
    public bool TryGetInstallDir(string gameKey, out string installDir)
    {
        IReadOnlyList<(string DirKey, GameIdentity Game)> snapshot;
        lock (_lock) { snapshot = _resolveIndex; }

        foreach (var (dirKey, game) in snapshot)
        {
            if (string.Equals(game.GameKey, gameKey, StringComparison.Ordinal))
            {
                installDir = dirKey;
                return true;
            }
        }

        installDir = "";
        return false;
    }

    public void RefreshNow()
    {
        var epicFailures = new List<string>();
        var candidates = InstalledGameCollectors.CollectAll(
            _logger, epicFailures, EpicGameNames.KnownTitles(RecordedGames()), out var epicSources);
        ApplyRefresh(candidates, epicFailures, epicSources);
    }

    private IReadOnlyList<(string GameKey, string Name, string Store)> RecordedGames()
    {
        try
        {
            return _sessions?.KnownGames() ?? [];
        }
        catch (ObjectDisposedException)
        {
            return [];
        }
    }

    internal void ApplyRefresh(List<InstalledGameCollectors.Candidate> candidates, IReadOnlyList<string> epicFailures,
        string epicSources = "")
    {
        var index = new List<(string, GameIdentity)>(candidates.Count);
        foreach (var c in candidates)
        {
            if (IsNonGame(c.Store, c.AppId)) continue;
            var identity = new GameIdentity(BuildGameKey(c.Store, c.AppId, c.Name), c.Name, c.Store, c.AppId);
            index.Add((InstalledGameCollectors.CanonicalDirKey(c.InstallDir), identity));
        }

        var counts = $"{index.Count} games: " + string.Join(", ", SummaryStores.Select(store =>
            $"{store} {index.Count(e => e.Item2.Store == store)}"));
        var failures = epicFailures.Count == 0 ? "" : $"{epicFailures.Count} Epic manifests unreadable: "
            + string.Join(", ", epicFailures.Take(MaxListedEpicFailures))
            + (epicFailures.Count > MaxListedEpicFailures ? ", ..." : "");

        // Under the lock: overlapping refreshes log in publish order.
        lock (_lock)
        {
            _resolveIndex = index;
            _lastRefreshEpoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (counts != _loggedCounts)
            {
                _logger.LogInformation("[game-catalog] {Counts}", counts);
                _loggedCounts = counts;
            }
            if (failures != _loggedEpicFailures)
            {
                _logger.LogInformation("[game-catalog] {Failures}", failures.Length > 0 ? failures : "Epic manifests all readable again");
                _loggedEpicFailures = failures;
            }
            if (epicSources.Length > 0 && epicSources != _loggedEpicSources)
            {
                _logger.LogInformation("[game-catalog] {Sources}", epicSources);
                _loggedEpicSources = epicSources;
            }
        }
    }

    /// <summary>Rate-limited refresh trigger for a foreground exe the catalog
    /// could not resolve - a no-op within RefreshRateLimitSeconds of the last
    /// refresh, so a run of unrelated exes cannot each force a rescan. Runs
    /// off the caller's thread, the same reason the constructor's initial
    /// refresh does.</summary>
    public void NotifyUnknownExe()
    {
        lock (_lock)
        {
            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - _lastRefreshEpoch < RefreshRateLimitSeconds)
            {
                return;
            }
        }
        Task.Run(RefreshNow);
    }

    /// <summary>Resolves exePath to the catalog game whose install dir is the
    /// longest matching prefix (case-insensitive, separator-normalized).
    /// False when no catalog game's install dir contains exePath.</summary>
    public bool TryResolve(string exePath, out GameIdentity identity)
    {
        IReadOnlyList<(string DirKey, GameIdentity Game)> snapshot;
        lock (_lock) { snapshot = _resolveIndex; }
        return TryResolveAgainst(snapshot, exePath, out identity);
    }

    // Pure core of TryResolve, directly unit-testable against an injected
    // index rather than the live filesystem scan.
    internal static bool TryResolveAgainst(
        IReadOnlyList<(string DirKey, GameIdentity Game)> index, string exePath, out GameIdentity identity)
    {
        identity = null!;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return false;
        }

        string normalizedExe;
        try
        {
            normalizedExe = Path.GetFullPath(exePath).Replace('/', '\\');
        }
        catch
        {
            return false;
        }

        GameIdentity? best = null;
        var bestLen = -1;
        foreach (var (dirKey, game) in index)
        {
            if (dirKey.Length <= bestLen)
            {
                continue;
            }
            if (normalizedExe.StartsWith(dirKey + "\\", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalizedExe, dirKey, StringComparison.OrdinalIgnoreCase))
            {
                best = game;
                bestLen = dirKey.Length;
            }
        }

        if (best is null)
        {
            return false;
        }
        identity = best;
        return true;
    }

    internal static bool IsNonGame(string store, string appId) =>
        store == "steam" && NonGameSteamAppIds.Contains(appId);

    internal static string BuildGameKey(string store, string appId, string name) => store switch
    {
        "steam" => $"steam:{appId}",
        _ => $"{store}:{Slugify(name)}",
    };

    internal static string Slugify(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }
        return sb.ToString();
    }
}
