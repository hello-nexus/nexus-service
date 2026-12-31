using Microsoft.Extensions.Logging;
using Nexus.Service.Games;

namespace Nexus.Service.Tests.Games;

public class GameCatalogTests
{
    [Theory]
    [InlineData("steam", "1091500", "Cyberpunk 2077", "steam:1091500")]
    [InlineData("epic", "", "Fortnite", "epic:fortnite")]
    [InlineData("ubisoft", "", "Assassin's Creed Valhalla", "ubisoft:assassinscreedvalhalla")]
    [InlineData("battlenet", "", "World of Warcraft", "battlenet:worldofwarcraft")]
    public void BuildGameKey_MatchesTheDecidedFormat(string store, string appId, string name, string expected)
    {
        Assert.Equal(expected, GameCatalog.BuildGameKey(store, appId, name));
    }

    [Theory]
    [InlineData("\"C:\\ProgramData\\Battle.net\\Agent\\Blizzard Uninstaller.exe\" --lang=enUS --uid=hs_beta --displayname=\"Hearthstone\"", "hs_beta")]
    [InlineData("\"C:\\ProgramData\\Battle.net\\Agent\\Blizzard Uninstaller.exe\" --lang=enUS --uid=battle.net --displayname=\"Battle.net\"", "battle.net")]
    [InlineData("\"C:\\ProgramData\\Battle.net\\Agent\\Blizzard Uninstaller.exe\" --lang=enUS --uid=wow_enus --displayname=\"World of Warcraft\"", "wow_enus")]
    [InlineData("\"C:\\ProgramData\\Battle.net\\Agent\\Blizzard Uninstaller.exe\" --lang=enUS --uid=prometheus", "prometheus")]
    [InlineData("\"C:\\ProgramData\\Battle.net\\Agent\\Blizzard Uninstaller.exe\" --uid=\"fenris\" --lang=enUS", "fenris")]
    [InlineData("\"C:\\Program Files (x86)\\Battle.net\\Battle.net Uninstaller.exe\"", "")]
    [InlineData("\"C:\\Program Files\\Other\\uninstall.exe\" --uid=wow_enus", "")]
    [InlineData("", "")]
    public void ReadBattleNetUid_ReadsOnlyABattleNetUninstallUid(string uninstallString, string expected)
    {
        Assert.Equal(expected, InstalledGameCollectors.ReadBattleNetUid(uninstallString));
    }

    [Theory]
    [InlineData("steam", "431960", true)]
    [InlineData("steam", "1091500", false)]
    [InlineData("epic", "431960", false)]
    public void IsNonGame_SkipsWallpaperEngineOnly(string store, string appId, bool expected)
    {
        Assert.Equal(expected, GameCatalog.IsNonGame(store, appId));
    }

    [Fact]
    public void Slugify_LowercasesAndStripsNonAlnum()
    {
        Assert.Equal("halflife2", GameCatalog.Slugify("Half-Life 2"));
    }

    // The shape Epic actually writes: pretty-printed, so the value does not
    // follow the colon directly, and the path is backslash-escaped. A
    // substring scan for "key":" matched none of it and silently dropped every
    // Epic game from the catalog.
    [Fact]
    public void ReadJsonString_ReadsAPrettyPrintedEpicManifest()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(
            "{\n  \"DisplayName\": \"Sludge Life\",\n  \"InstallLocation\": \"C:\\\\Program Files\\\\Epic Games\\\\SludgeLife\"\n}");

        Assert.Equal("Sludge Life", InstalledGameCollectors.ReadJsonString(doc.RootElement, "DisplayName"));
        Assert.Equal(
            @"C:\Program Files\Epic Games\SludgeLife",
            InstalledGameCollectors.ReadJsonString(doc.RootElement, "InstallLocation"));
    }

    [Fact]
    public void ReadJsonString_IsEmptyForAMissingOrNonStringKey()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("{\"DisplayName\": 7}");

        Assert.Equal("", InstalledGameCollectors.ReadJsonString(doc.RootElement, "DisplayName"));
        Assert.Equal("", InstalledGameCollectors.ReadJsonString(doc.RootElement, "InstallLocation"));
    }

    // dirKey values run through InstalledGameCollectors.CanonicalDirKey, the
    // same normalization the real index applies, so the comparison against
    // TryResolveAgainst's own Path.GetFullPath-normalized exePath lines up
    // on every OS this suite runs on (Path.GetFullPath treats a bare
    // "C:\..." string very differently on Windows vs. Unix, but both sides
    // going through the identical transform keeps the relative prefix
    // relationship intact either way).
    [Fact]
    public void TryResolveAgainst_LongestInstallDirPrefix_Wins()
    {
        var outer = new GameIdentity("steam:1", "Outer", "steam", "1");
        var inner = new GameIdentity("epic:inner", "Inner", "epic", "");
        var index = new List<(string DirKey, GameIdentity Game)>
        {
            (InstalledGameCollectors.CanonicalDirKey(@"C:\Games"), outer),
            (InstalledGameCollectors.CanonicalDirKey(@"C:\Games\Inner"), inner),
        };

        var resolved = GameCatalog.TryResolveAgainst(index, @"C:\Games\Inner\game.exe", out var identity);

        Assert.True(resolved);
        Assert.Equal("epic:inner", identity.GameKey);
    }

    [Fact]
    public void TryResolveAgainst_CaseInsensitive()
    {
        var game = new GameIdentity("steam:1", "Game", "steam", "1");
        var index = new List<(string DirKey, GameIdentity Game)>
        {
            (InstalledGameCollectors.CanonicalDirKey(@"C:\Games\Title"), game),
        };

        var resolved = GameCatalog.TryResolveAgainst(index, @"c:\games\title\GAME.EXE", out var identity);

        Assert.True(resolved);
        Assert.Equal("steam:1", identity.GameKey);
    }

    [Fact]
    public void TryResolveAgainst_ExeOutsideEveryInstallDir_ReturnsFalse()
    {
        var game = new GameIdentity("steam:1", "Game", "steam", "1");
        var index = new List<(string DirKey, GameIdentity Game)>
        {
            (InstalledGameCollectors.CanonicalDirKey(@"C:\Games\Title"), game),
        };

        var resolved = GameCatalog.TryResolveAgainst(index, @"C:\Windows\explorer.exe", out _);

        Assert.False(resolved);
    }

    [Fact]
    public void TryResolveAgainst_EmptyExePath_ReturnsFalse()
    {
        var resolved = GameCatalog.TryResolveAgainst(new List<(string, GameIdentity)>(), "", out _);
        Assert.False(resolved);
    }

    [Fact]
    public void A_refresh_logs_its_per_store_counts_once_until_they_change()
    {
        var logger = new ListLogger();
        var catalog = new GameCatalog(logger, new List<(string, GameIdentity)>());
        var games = new List<InstalledGameCollectors.Candidate>
        {
            new("Cyberpunk 2077", @"C:\Games\Cyberpunk", "steam", "1091500"),
            new("Fortnite", @"C:\Epic\Fortnite", "epic", ""),
            new("Sludge Life", @"C:\Epic\SludgeLife", "epic", ""),
        };

        catalog.ApplyRefresh(games, []);
        catalog.ApplyRefresh(games, []);
        games.RemoveAt(1);
        catalog.ApplyRefresh(games, []);

        Assert.Equal(
            [
                (LogLevel.Information, "[game-catalog] 3 games: steam 1, epic 2, ubisoft 0, battlenet 0"),
                (LogLevel.Information, "[game-catalog] 2 games: steam 1, epic 1, ubisoft 0, battlenet 0"),
            ],
            logger.Entries);
    }

    [Fact]
    public void Unreadable_epic_manifests_log_at_information_with_count_and_file_names_once()
    {
        var logger = new ListLogger();
        var catalog = new GameCatalog(logger, new List<(string, GameIdentity)>());
        string[] failures = ["A1B2.item (JsonReaderException)", "C3D4.item (IOException)"];

        catalog.ApplyRefresh([], failures);
        catalog.ApplyRefresh([], failures);
        catalog.ApplyRefresh([], []);

        Assert.Equal(
            [
                (LogLevel.Information, "[game-catalog] 0 games: steam 0, epic 0, ubisoft 0, battlenet 0"),
                (LogLevel.Information, "[game-catalog] 2 Epic manifests unreadable: A1B2.item (JsonReaderException), C3D4.item (IOException)"),
                (LogLevel.Information, "[game-catalog] Epic manifests all readable again"),
            ],
            logger.Entries);
    }

    [Fact]
    public void More_unreadable_epic_manifests_than_the_cap_list_the_first_ten_and_the_full_count()
    {
        var logger = new ListLogger();
        var catalog = new GameCatalog(logger, new List<(string, GameIdentity)>());

        catalog.ApplyRefresh([], Enumerable.Range(1, 12).Select(i => $"m{i}.item (IOException)").ToList());

        var line = logger.Entries[^1].Item2;
        Assert.StartsWith("[game-catalog] 12 Epic manifests unreadable: m1.item (IOException), ", line);
        Assert.EndsWith("m10.item (IOException), ...", line);
        Assert.DoesNotContain("m11.item", line);
    }

    [Fact]
    public void Epic_manifest_scan_reports_an_unreadable_manifest_by_file_name()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nexus-epic-" + Guid.NewGuid().ToString("N")[..8]);
        var install = Path.Combine(dir, "Fortnite");
        Directory.CreateDirectory(install);
        try
        {
            File.WriteAllText(Path.Combine(dir, "good.item"),
                System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["DisplayName"] = "Fortnite", ["InstallLocation"] = install }));
            File.WriteAllText(Path.Combine(dir, "broken.item"), "{ not json");
            var candidates = new List<(string, string, string, string)>();
            var failures = new List<string>();

            InstalledGameCollectors.CollectEpicManifests(dir, candidates, failures);

            Assert.Equal(("Fortnite", install, "epic", ""), Assert.Single(candidates));
            Assert.Matches(@"^broken\.item \(Json\w*Exception\)$", Assert.Single(failures));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class ListLogger : ILogger<GameCatalog>
    {
        public List<(LogLevel, string)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
