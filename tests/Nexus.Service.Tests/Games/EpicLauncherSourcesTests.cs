using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nexus.Service.Games;

namespace Nexus.Service.Tests.Games;

public sealed class EpicLauncherSourcesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nexus-eglv2-" + Guid.NewGuid().ToString("N")[..8]);

    public EpicLauncherSourcesTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Game(string folder)
    {
        var dir = Path.Combine(_root, "Epic Games", folder);
        Directory.CreateDirectory(dir);
        return dir;
    }

    // Shape of an installations.jsonl line as the rebuilt launcher writes it (fields per the public reports).
    private static string Line(string id, string dir, bool? complete = true, string? parent = null, string? launch = null)
    {
        var line = new Dictionary<string, object?>
        {
            ["installationId"] = id,
            ["dir"] = dir,
            ["platform"] = "Windows",
            ["namespace"] = "fn",
            ["itemId"] = "4fe75bbc5a674f4f9b356b5c90567da5",
            ["artifactId"] = "Fortnite",
            ["version"] = "++Fortnite+Release-39.10-CL-48000000-Windows",
            ["writtenAt"] = "2026-12-30T18:00:00Z",
        };
        if (complete is { } c) line["complete"] = c;
        if (parent is not null) line["parentInstallationId"] = parent;
        if (launch is not null) line["launchExecutable"] = launch;
        return JsonSerializer.Serialize(line);
    }

    private string WriteJsonl(params string[] lines)
    {
        var path = Path.Combine(_root, EpicLauncherSources.InstallationsFileName);
        File.WriteAllLines(path, lines);
        return path;
    }

    [Fact]
    public void Installations_keep_complete_base_games_and_skip_add_ons_incomplete_and_missing_dirs()
    {
        var fortnite = Game("Fortnite");
        var rivals = Game("MarvelRivals");
        var path = WriteJsonl(
            Line("a1", fortnite, launch: "FortniteGame/Binaries/Win64/FortniteLauncher.exe"),
            Line("a2", fortnite, parent: "a1"),
            Line("a3", rivals, complete: false),
            Line("a4", Path.Combine(_root, "Epic Games", "Uninstalled")),
            "",
            Line("a5", Game("NoCompleteField"), complete: null));
        var installs = new List<EpicLauncherSources.Install>();
        var failures = new List<string>();

        EpicLauncherSources.ReadInstallations(path, installs, failures);

        Assert.Equal(
            [
                new EpicLauncherSources.Install(fortnite, "FortniteGame/Binaries/Win64/FortniteLauncher.exe"),
                new EpicLauncherSources.Install(Path.Combine(_root, "Epic Games", "NoCompleteField"), ""),
            ],
            installs);
        Assert.Empty(failures);
    }

    [Fact]
    public void A_later_line_for_the_same_installation_replaces_the_earlier_one()
    {
        var finished = Game("Finished");
        var removed = Game("Removed");
        var path = WriteJsonl(
            Line("done", finished, complete: false),
            Line("gone", removed),
            Line("done", finished),
            Line("gone", removed, complete: false));
        var installs = new List<EpicLauncherSources.Install>();

        EpicLauncherSources.ReadInstallations(path, installs, []);

        Assert.Equal(finished, Assert.Single(installs).Dir);
    }

    [Fact]
    public void An_unreadable_installations_line_is_reported_by_line_number_except_a_half_written_last_line()
    {
        var fortnite = Game("Fortnite");
        var path = WriteJsonl("{ not json", Line("a1", fortnite), "{\"installationId\":\"half", "  ");
        var installs = new List<EpicLauncherSources.Install>();
        var failures = new List<string>();

        EpicLauncherSources.ReadInstallations(path, installs, failures);

        Assert.Equal(fortnite, Assert.Single(installs).Dir);
        Assert.Matches(@"^installations\.jsonl line 1 \(Json\w*Exception\)$", Assert.Single(failures));
    }

    [Fact]
    public void Install_helper_items_read_dir_and_launch_exe_and_report_a_broken_file_by_name()
    {
        var items = Path.Combine(_root, "InstalledItems");
        Directory.CreateDirectory(items);
        var rivals = Game("MarvelRivals");
        // Shape of an InstallHelper .egi (v4) file per the public report.
        File.WriteAllText(Path.Combine(items, "rivals.egi"), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["itemId"] = "c1a2b3",
            ["sandboxId"] = "d4e5f6",
            ["artifactId"] = "MarvelRivalsApp",
            ["dir"] = rivals,
            ["manifestData"] = new Dictionary<string, object> { ["launchExe"] = "MarvelRivals_Launcher.exe", ["version"] = "1.0" },
        }));
        File.WriteAllText(Path.Combine(items, "gone.egi"), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["dir"] = Path.Combine(_root, "Epic Games", "Gone"),
        }));
        File.WriteAllText(Path.Combine(items, "broken.egi"), "{ not json");
        var installs = new List<EpicLauncherSources.Install>();
        var failures = new List<string>();

        EpicLauncherSources.ReadInstallHelperItems(items, installs, failures);

        Assert.Equal(new EpicLauncherSources.Install(rivals, "MarvelRivals_Launcher.exe"), Assert.Single(installs));
        Assert.Matches(@"^broken\.egi \(Json\w*Exception\)$", Assert.Single(failures));
    }

    [Fact]
    public void Collect_names_every_source_and_counts_them()
    {
        var fortnite = Game("Fortnite");
        var rivals = Game("MarvelRivals");
        var items = Path.Combine(_root, "InstalledItems");
        Directory.CreateDirectory(items);
        File.WriteAllText(Path.Combine(items, "r.egi"), JsonSerializer.Serialize(new Dictionary<string, object> { ["dir"] = rivals }));
        var candidates = new List<(string, string, string, string)>();

        var counts = EpicLauncherSources.Collect(
            [WriteJsonl(Line("a1", fortnite))], items, candidates, [], i => Path.GetFileName(i.Dir));

        Assert.Equal([("Fortnite", fortnite, "epic", ""), ("MarvelRivals", rivals, "epic", "")], candidates);
        Assert.Equal((1, 1, 1, false), (counts.Launcher, counts.Lists, counts.InstallHelper, counts.InstallHelperMissing));
        Assert.Equal(["Fortnite", "MarvelRivals"], counts.Names);
    }

    [Fact]
    public void Collect_names_each_install_dir_once_and_not_one_an_earlier_entry_holds()
    {
        var fortnite = Game("Fortnite");
        var rivals = Game("MarvelRivals");
        var items = Path.Combine(_root, "InstalledItems");
        Directory.CreateDirectory(items);
        File.WriteAllText(Path.Combine(items, "r.egi"), JsonSerializer.Serialize(new Dictionary<string, object> { ["dir"] = rivals }));
        var candidates = new List<(string, string, string, string)> { ("Fortnite", fortnite, "epic", "") };

        var counts = EpicLauncherSources.Collect(
            [WriteJsonl(Line("a1", fortnite), Line("a2", rivals))], items, candidates, [], i => Path.GetFileName(i.Dir));

        Assert.Equal(["MarvelRivals"], counts.Names);
        Assert.Equal(4, candidates.Count);
    }

    [Fact]
    public void Collect_with_no_lists_and_no_install_helper_folder_adds_nothing()
    {
        var candidates = new List<(string, string, string, string)>();

        var counts = EpicLauncherSources.Collect([], Path.Combine(_root, "missing"), candidates, [], _ => "x");

        Assert.Empty(candidates);
        Assert.Equal((0, 0, 0, true), (counts.Launcher, counts.Lists, counts.InstallHelper, counts.InstallHelperMissing));
        Assert.Empty(counts.Names);
    }

    [Fact]
    public void Data_dirs_are_a_literal_app_data_path_then_the_profile_default()
    {
        Assert.Equal(
            [@"D:\EpicData", @"C:\Users\someone\AppData\Local\com.epicgames.eglv2"],
            EpicLauncherSources.CandidateDataDirs(@"C:\Users\someone", @"D:\EpicData\"));
        Assert.Equal(
            [@"C:\Users\someone\AppData\Local\com.epicgames.eglv2"],
            EpicLauncherSources.CandidateDataDirs(@"C:\Users\someone", @"%LOCALAPPDATA%\com.epicgames.eglv2"));
        Assert.Equal(
            [@"C:\Users\someone\AppData\Local\com.epicgames.eglv2"],
            EpicLauncherSources.CandidateDataDirs(@"C:\Users\someone", ""));
        Assert.Equal(
            [@"C:\Users\someone\AppData\Local\com.epicgames.eglv2"],
            EpicLauncherSources.CandidateDataDirs(@"C:\Users\someone", @"\EpicData"));
        Assert.Equal(
            [@"\\nas\epic", @"C:\Users\someone\AppData\Local\com.epicgames.eglv2"],
            EpicLauncherSources.CandidateDataDirs(@"C:\Users\someone", @"\\nas\epic"));
    }

    private static EpicLauncherSources.Install At(string folder, string launchExe = "Game.exe") =>
        new(Path.Combine("C:", "Users", "someone", "Epic Games", folder), launchExe);

    private static Func<string, (string, string)?> Version(string product, string description) => _ => (product, description);

    private static string KeyOf(string name) => GameCatalog.BuildGameKey("epic", "", name);

    [Fact]
    public void Name_is_the_product_name_then_the_file_description_then_the_folder()
    {
        var none = new Dictionary<string, string>();

        Assert.Equal("Sludge Life", EpicGameNames.Resolve(At("SludgeLife"), Version("Sludge Life", "SludgeLife.exe"), none));
        Assert.Equal("Sludge Life 2", EpicGameNames.Resolve(At("SL2"), Version("UnrealGame", "Sludge Life 2"), none));
        Assert.Equal("Sludge Life 2", EpicGameNames.Resolve(At("SL2"), Version("  ", "Sludge Life 2"), none));
        Assert.Equal("SL2", EpicGameNames.Resolve(At("SL2"), Version("BootstrapPackagedGame", "Microsoft® Windows® Operating System"), none));
        Assert.Equal("SL2", EpicGameNames.Resolve(At("SL2"), _ => null, none));
        Assert.Equal("SL2", EpicGameNames.Resolve(At("SL2", ""), Version("Never read", ""), none));
    }

    [Fact]
    public void The_version_info_is_read_from_the_launch_exe_under_the_install_dir()
    {
        string? read = null;

        EpicGameNames.Resolve(At("Fortnite", "FortniteGame/Binaries/Win64/FortniteLauncher.exe"),
            path => { read = path; return null; }, new Dictionary<string, string>());

        Assert.Equal(Path.Combine(At("Fortnite").Dir, "FortniteGame/Binaries/Win64/FortniteLauncher.exe"), read);
    }

    [Theory]
    [InlineData("Fortnite", "Fortnite", "", "epic:fortnite")]
    [InlineData("Fortnite", "FortniteLauncher", "Fortnite Launcher", "epic:fortnite")]
    [InlineData("Fortnite", "", "", "epic:fortnite")]
    [InlineData("rocketleague", "Rocket League", "", "epic:rocketleague")]
    [InlineData("rocketleague", "", "", "epic:rocketleague")]
    [InlineData("GenshinImpact", "Genshin Impact", "", "epic:genshinimpact")]
    [InlineData("FallGuys", "", "", "epic:fallguys")]
    public void Well_known_games_keep_their_existing_keys(string folder, string product, string description, string expectedKey)
    {
        var name = EpicGameNames.Resolve(At(folder), Version(product, description), EpicGameNames.KnownTitles([]));

        Assert.Equal(expectedKey, KeyOf(name));
    }

    [Fact]
    public void A_known_key_matches_with_its_existing_title()
    {
        var known = EpicGameNames.KnownTitles([]);

        Assert.Equal("Rocket League®", EpicGameNames.Resolve(At("rocketleague"), Version("Rocket League", ""), known));
    }

    [Fact]
    public void Every_well_known_title_slugs_to_its_own_key()
    {
        foreach (var (slug, title) in EpicGameNames.WellKnownTitles)
        {
            Assert.Equal("epic:" + slug, KeyOf(title));
        }
        Assert.Equal("Fortnite", EpicGameNames.WellKnownTitles["fortnite"]);
    }

    [Fact]
    public void A_game_this_pc_already_recorded_keeps_its_key_and_title()
    {
        var known = EpicGameNames.KnownTitles(
        [
            ("epic:sludgelife", "Sludge Life", "epic"),
            ("steam:1091500", "Cyberpunk 2077", "steam"),
            ("epic:mismatched", "Other Name", "epic"),
        ]);

        Assert.Equal("Sludge Life", EpicGameNames.Resolve(At("SludgeLife"), Version("SLUDGE LIFE Launcher", ""), known));
        Assert.False(known.ContainsKey("cyberpunk2077"));
        Assert.False(known.ContainsKey("othername"));
        Assert.False(known.ContainsKey("mismatched"));
    }

    [Fact]
    public void A_recorded_title_overrides_the_well_known_one()
    {
        var known = EpicGameNames.KnownTitles([("epic:rocketleague", "Rocket League", "epic")]);

        Assert.Equal("Rocket League", known["rocketleague"]);
    }

    [Fact]
    public void A_manifest_name_wins_over_a_launcher_name_for_the_same_dir_and_steam_still_wins_over_both()
    {
        var merged = InstalledGameCollectors.DedupeByInstallDir(
        [
            ("Fortnite", @"C:\Games\Fortnite", "epic", ""),
            ("FortniteFolder", @"C:\Games\Fortnite\", "epic", ""),
            ("Rocket League®", @"C:\Games\RL", "epic", ""),
            ("Rocket League", @"C:\Games\RL", "steam", "252950"),
        ]);

        Assert.Equal(
            [("Fortnite", @"C:\Games\Fortnite", "epic", ""), ("Rocket League", @"C:\Games\RL", "steam", "252950")],
            merged);
    }

    [Fact]
    public void Epic_sources_log_once_until_they_change_and_not_at_all_when_empty()
    {
        var logger = new ListLogger();
        var catalog = new GameCatalog(logger, new List<(string, GameIdentity)>());
        var sources = InstalledGameCollectors.DescribeEpicSources(0, true, new EpicLauncherSources.Counts(1, 1, 0, true, ["Fortnite"]));

        catalog.ApplyRefresh([], [], sources);
        catalog.ApplyRefresh([], [], sources);
        catalog.ApplyRefresh([], [], "");

        Assert.Equal(
            [
                (LogLevel.Information, "[game-catalog] 0 games: steam 0, epic 0, ubisoft 0, battlenet 0"),
                (LogLevel.Information, "[game-catalog] epic sources: manifests 0 (no folder), launcher 1 (1 list), install helper 0 (no folder): Fortnite"),
            ],
            logger.Entries);
    }

    [Fact]
    public void Epic_sources_describe_each_source()
    {
        Assert.Equal("epic sources: manifests 3, launcher 0 (2 lists), install helper 4",
            InstalledGameCollectors.DescribeEpicSources(3, false, new EpicLauncherSources.Counts(0, 2, 4, false, [])));
        Assert.EndsWith("install helper 12: g1, g2, g3, g4, g5, g6, g7, g8, g9, g10, ...",
            InstalledGameCollectors.DescribeEpicSources(0, false,
                new EpicLauncherSources.Counts(0, 1, 12, false, Enumerable.Range(1, 12).Select(i => $"g{i}").ToList())));
        Assert.Equal("epic sources: manifests 0 (no folder), launcher unavailable",
            InstalledGameCollectors.DescribeEpicSources(0, true, null));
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
