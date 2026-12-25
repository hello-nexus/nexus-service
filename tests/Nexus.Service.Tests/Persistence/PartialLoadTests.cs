using System.Text.Json;
using System.Text.Json.Nodes;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;

namespace Nexus.Service.Tests.Persistence;

/// <summary>
/// One section of settings.json, a profile file or profiles.json that does not read must reset that section only. The
/// original stays on disk, the last good .bak survives, and nothing the load could not read is rewritten.
/// </summary>
public class PartialLoadTests : IDisposable
{
    private readonly string _dir;

    public PartialLoadTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "nexus-test-partial-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string SettingsPath => Path.Combine(_dir, "settings.json");

    private static JsonNode Read(string path) => JsonNode.Parse(File.ReadAllText(path))!;

    private string[] Copies(string path) =>
        Directory.GetFiles(_dir, Path.GetFileName(path) + ".corrupt-*").OrderBy(f => f, StringComparer.Ordinal).ToArray();

    private List<LoadProblem> Problems() => LoadProblems.Snapshot().Where(p => p.Path.StartsWith(_dir, StringComparison.Ordinal)).ToList();

    // A string where an object is expected: the section cannot deserialize, however the types change.
    private const string BadTheme = """{ "accentColor": 5 }""";

    private string WriteSettings(string themeJson = BadTheme)
    {
        var json = $$"""
            {
              "schemaVersion": {{NexusSettings.CurrentSchemaVersion}},
              "theme": {{themeJson}},
              "aiIntegration": { "allowDevices": false, "port": 9421 },
              "lighting": { "brightnessSchedule": { "sunShift": true } },
              "futureRoot": { "kept": [1, 2] }
            }
            """;
        File.WriteAllText(SettingsPath, json);
        return json;
    }

    [Fact]
    public void A_bad_section_resets_that_section_and_keeps_the_rest()
    {
        var original = WriteSettings();

        using var store = new JsonConfigStore(SettingsPath);
        var settings = store.Load();

        Assert.Equal(new ThemeSettings().AccentColor, settings.Theme.AccentColor);
        Assert.False(settings.AiIntegration.AllowDevices);
        Assert.Equal(9421, settings.AiIntegration.Port);
        Assert.True(settings.Lighting.BrightnessSchedule.SunShiftOn);
        var copy = Assert.Single(Copies(SettingsPath));
        Assert.Equal(original, File.ReadAllText(copy));
        var problem = Assert.Single(Problems());
        Assert.Equal(["theme"], problem.Sections);
        Assert.Equal(copy, problem.KeptPath);
        Assert.Equal("settings.json", problem.File);
    }

    [Fact]
    public void The_unread_section_is_written_back_unchanged_until_it_is_replaced()
    {
        WriteSettings();
        using var store = new JsonConfigStore(SettingsPath);
        store.Load();

        store.Update(s => s.AiIntegration.Port = 9500);
        store.FlushNow();

        var written = Read(SettingsPath);
        Assert.Equal(5, written["theme"]!["accentColor"]!.GetValue<int>());
        Assert.Equal(9500, written["aiIntegration"]!["port"]!.GetValue<int>());
        Assert.Equal("[1,2]", written["futureRoot"]!["kept"]!.ToJsonString());

        store.Update(s => s.Theme.AccentColor = "#112233");
        store.FlushNow();

        Assert.Equal("#112233", Read(SettingsPath)["theme"]!["accentColor"]!.GetValue<string>());
    }

    [Fact]
    public void A_load_that_failed_leaves_the_last_good_backup_alone_until_the_section_is_replaced()
    {
        WriteSettings();
        var good = """{ "schemaVersion": 1, "theme": { "accentColor": "#abcdef" } }""";
        var backupPath = AtomicJsonFile.BackupPathFor(SettingsPath);
        File.WriteAllText(backupPath, good);

        using var store = new JsonConfigStore(SettingsPath);
        store.Load();
        store.Update(s => s.AiIntegration.Port = 9500);
        store.FlushNow();
        store.Update(s => s.AiIntegration.Port = 9501);
        store.FlushNow();

        Assert.Equal(good, File.ReadAllText(backupPath));

        store.Update(s => s.Theme.AccentColor = "#112233");
        store.FlushNow();
        store.Update(s => s.AiIntegration.Port = 9502);
        store.FlushNow();

        Assert.NotEqual(good, File.ReadAllText(backupPath));
    }

    [Fact]
    public void A_file_that_is_not_json_is_kept_and_the_backup_survives_the_defaults_written_over_it()
    {
        var garbage = "{ this is not json";
        File.WriteAllText(SettingsPath, garbage);
        // A backup that parses would recover the file; one that does not keeps the test on the defaults path.
        var backupPath = AtomicJsonFile.BackupPathFor(SettingsPath);
        File.WriteAllText(backupPath, "also not json");

        using var store = new JsonConfigStore(SettingsPath);
        store.Load();
        store.Update(s => s.AiIntegration.Port = 9500);
        store.FlushNow();
        store.Update(s => s.AiIntegration.Port = 9501);
        store.FlushNow();

        Assert.Equal(garbage, File.ReadAllText(Assert.Single(Copies(SettingsPath))));
        Assert.Equal("also not json", File.ReadAllText(backupPath));
        Assert.Equal(9501, Read(SettingsPath)["aiIntegration"]!["port"]!.GetValue<int>());
        Assert.Equal([], Assert.Single(Problems()).Sections);
    }

    [Fact]
    public void A_clean_load_rotates_the_backup_again()
    {
        File.WriteAllText(SettingsPath, """{ "schemaVersion": 1, "theme": { "accentColor": "#abcdef" } }""");
        var backupPath = AtomicJsonFile.BackupPathFor(SettingsPath);
        File.WriteAllText(backupPath, "old");

        using var store = new JsonConfigStore(SettingsPath);
        store.Update(s => s.AiIntegration.Port = 9500);
        store.FlushNow();
        store.Update(s => s.AiIntegration.Port = 9501);
        store.FlushNow();

        Assert.NotEqual("old", File.ReadAllText(backupPath));
    }

    [Fact]
    public void The_sign_in_survives_a_bad_section_elsewhere()
    {
        File.WriteAllText(SettingsPath, $$"""
            { "schemaVersion": {{NexusSettings.CurrentSchemaVersion}}, "theme": {{BadTheme}},
              "auth": { "pairedDevices": [] } }
            """);

        using var store = new JsonConfigStore(SettingsPath);

        Assert.NotNull(store.Load().Auth);
    }

    [Fact]
    public void A_bad_schema_version_loads_as_current_and_is_not_kept()
    {
        File.WriteAllText(SettingsPath, """{ "schemaVersion": "abc", "aiIntegration": { "port": 9421 } }""");

        using var store = new JsonConfigStore(SettingsPath);
        var settings = store.Load();
        store.Update(s => s.AiIntegration.Port = 9500);
        store.FlushNow();

        Assert.Equal(NexusSettings.CurrentSchemaVersion, settings.SchemaVersion);
        Assert.Equal(NexusSettings.CurrentSchemaVersion, Read(SettingsPath)["schemaVersion"]!.GetValue<int>());
    }

    [Fact]
    public void A_stored_notifications_switch_survives_when_its_section_does_not_read()
    {
        File.WriteAllText(SettingsPath, $$"""
            { "schemaVersion": {{NexusSettings.CurrentSchemaVersion}},
              "diagnostics": { "notifications": { "enabled": false }, "sensorAlerts": 7 } }
            """);

        using var store = new JsonConfigStore(SettingsPath);

        Assert.False(store.Load().Diagnostics.Notifications.Enabled);
    }

    [Fact]
    public void Copies_are_never_overwritten_and_only_the_newest_five_are_kept()
    {
        var path = Path.Combine(_dir, "profile-x.json");
        var now = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 8; i++)
        {
            // Two failures within the same second get distinct names.
            now = now.AddSeconds(i % 2 == 0 ? 1 : 0);
            Assert.NotNull(LoadProblems.KeepCopy(path, "content " + i, now));
        }

        var kept = Copies(path);
        Assert.Equal(LoadProblems.KeepCopies, kept.Length);
        Assert.Equal(["content 3", "content 4", "content 5", "content 6", "content 7"], kept.Select(File.ReadAllText).ToArray());
    }

    [Fact]
    public void A_file_reported_again_with_the_same_content_does_not_get_a_second_copy()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, "{ bad");

        LoadProblems.Report(path, "{ bad", []);
        LoadProblems.Report(path, "{ bad", []);
        // A restart has no memory of the first report but finds the same content in the newest copy.
        Assert.Single(Copies(path));
        Assert.Equal(Copies(path)[0], LoadProblems.KeepCopy(path, "{ bad"));
        Assert.Single(Copies(path));
    }

    [Fact]
    public void Tolerant_parse_reports_a_clean_file_with_no_failures_and_a_non_object_as_unreadable()
    {
        var clean = TolerantJson.Parse("""{ "schemaVersion": 1 }""", PersistenceJsonContext.Default.NexusSettings);
        Assert.NotNull(clean);
        Assert.Empty(clean.Failures);

        Assert.Null(TolerantJson.Parse("[1,2]", PersistenceJsonContext.Default.NexusSettings));
        Assert.Null(TolerantJson.Parse("{ nope", PersistenceJsonContext.Default.NexusSettings));
    }

    [Fact]
    public void A_duplicated_key_with_one_bad_copy_fails_the_section_instead_of_applying_the_good_copy()
    {
        var parsed = TolerantJson.Parse($$"""{ "theme": {{BadTheme}}, "theme": {} }""", PersistenceJsonContext.Default.NexusSettings);

        Assert.NotNull(parsed);
        var failure = Assert.Single(parsed.Failures);
        Assert.Equal("theme", failure.Name);
        Assert.Equal("{}", failure.Raw);
    }

    // ---- profiles ----

    private (JsonConfigStore Store, ProfileManager Profiles) Profiles()
    {
        var store = new JsonConfigStore(SettingsPath);
        var profiles = new ProfileManager(store);
        profiles.Initialize();
        return (store, profiles);
    }

    private string ProfileFile(string id) => Path.Combine(_dir, $"profile-{id}.json");

    [Fact]
    public void A_bad_section_in_a_non_active_profile_survives_the_shared_flush()
    {
        var (store, profiles) = Profiles();
        using var _ = store;
        using var __ = profiles;
        var other = profiles.CreateProfile("Other");
        profiles.CreateProfile("Active");
        var original = """{ "lighting": { "brightnessSchedule": { "sunShift": true } }, "cooling": "oops" }""";
        File.WriteAllText(ProfileFile(other.Id), original);

        store.Update(s => s.AiIntegration.Port += 1);
        profiles.SaveActiveProfile();

        var written = Read(ProfileFile(other.Id));
        Assert.Equal("oops", written["cooling"]!.GetValue<string>());
        Assert.True(written["lighting"]!["brightnessSchedule"]!["sunShift"]!.GetValue<bool>());
        Assert.Equal(original, File.ReadAllText(Assert.Single(Copies(ProfileFile(other.Id)))));
        Assert.Contains(Problems(), p => p.File == $"profile-{other.Id}.json" && p.Sections.SequenceEqual(["cooling"]));
    }

    [Fact]
    public void A_profile_file_that_is_not_json_is_never_rewritten_by_a_flush_or_a_seed()
    {
        var (store, profiles) = Profiles();
        using var _ = store;
        using var __ = profiles;
        var other = profiles.CreateProfile("Other");
        profiles.CreateProfile("Active");
        File.WriteAllText(ProfileFile(other.Id), "{ garbage");
        // No good copy left to restore from.
        File.Delete(ProfileFile(other.Id) + ".bak");

        store.Update(s => s.AiIntegration.Port += 1);
        profiles.SaveActiveProfile();

        Assert.Equal("{ garbage", File.ReadAllText(ProfileFile(other.Id)));
        Assert.Equal("{ garbage", File.ReadAllText(Assert.Single(Copies(ProfileFile(other.Id)))));
    }

    [Fact]
    public void Switching_to_a_profile_file_that_is_not_json_is_refused_and_changes_nothing()
    {
        var (store, profiles) = Profiles();
        using var _ = store;
        using var __ = profiles;
        var other = profiles.CreateProfile("Other");
        profiles.CreateProfile("Active");
        var activeBefore = profiles.ActiveProfileId;
        File.WriteAllText(ProfileFile(other.Id), "{ garbage");
        // No good copy left to restore from.
        File.Delete(ProfileFile(other.Id) + ".bak");

        Assert.Throws<ProfileUnreadableException>(() => profiles.SwitchProfile(other.Id));

        Assert.Equal(activeBefore, profiles.ActiveProfileId);
        Assert.Equal("{ garbage", File.ReadAllText(ProfileFile(other.Id)));
    }

    [Fact]
    public void Switching_to_a_profile_with_a_bad_section_loads_the_rest_and_keeps_the_bad_one_in_the_file()
    {
        var (store, profiles) = Profiles();
        using var _ = store;
        using var __ = profiles;
        var other = profiles.CreateProfile("Other");
        profiles.CreateProfile("Active");
        File.WriteAllText(ProfileFile(other.Id),
            """{ "lighting": { "brightnessSchedule": { "sunShift": true } }, "cooling": "oops" }""");

        profiles.SwitchProfile(other.Id);

        Assert.True(store.Load().Lighting.BrightnessSchedule.SunShiftOn);
        profiles.SaveActiveProfile();
        Assert.Equal("oops", Read(ProfileFile(other.Id))["cooling"]!.GetValue<string>());
        Assert.NotEmpty(Copies(ProfileFile(other.Id)));
    }

    [Fact]
    public void A_profiles_file_that_is_not_json_does_not_orphan_the_profile_files()
    {
        var (store, profiles) = Profiles();
        var first = profiles.ActiveProfileId;
        var second = profiles.CreateProfile("Second");
        File.WriteAllText(ProfileFile(second.Id), """{ "lighting": { "brightnessSchedule": { "sunShift": true } } }""");
        profiles.Dispose();
        store.Dispose();
        var manifestPath = Path.Combine(_dir, "profiles.json");
        File.WriteAllText(manifestPath, "{ garbage");
        var secondBefore = File.ReadAllText(ProfileFile(second.Id));

        using var store2 = new JsonConfigStore(SettingsPath);
        using var profiles2 = new ProfileManager(store2);
        profiles2.Initialize();

        var manifest = profiles2.GetManifest();
        var ids = manifest.Profiles.Select(p => p.Id).ToList();
        Assert.Contains(first, ids);
        Assert.Contains(second.Id, ids);
        // Which one was active is lost with the file, so the live state gets its own profile instead of overwriting one of these.
        Assert.DoesNotContain(manifest.ActiveProfileId, new[] { first, second.Id });
        Assert.Contains(manifest.Profiles, p => p.Id == manifest.ActiveProfileId);
        Assert.Equal("{ garbage", File.ReadAllText(Assert.Single(Copies(manifestPath))));
        Assert.Equal(secondBefore, File.ReadAllText(ProfileFile(second.Id)));
    }

    [Fact]
    public void A_bad_profile_entry_keeps_the_good_ones_and_finds_its_own_file()
    {
        var (store, profiles) = Profiles();
        var first = profiles.ActiveProfileId;
        var second = profiles.CreateProfile("Second");
        profiles.Dispose();
        store.Dispose();
        var manifestPath = Path.Combine(_dir, "profiles.json");
        File.WriteAllText(manifestPath, $$"""
            { "activeProfileId": "{{first}}",
              "profiles": [ { "id": "{{first}}", "name": "Default", "createdAt": "", "updatedAt": "" }, { "id": 7, "name": ["x"] } ] }
            """);

        using var store2 = new JsonConfigStore(SettingsPath);
        using var profiles2 = new ProfileManager(store2);
        profiles2.Initialize();

        var manifest = profiles2.GetManifest();
        Assert.Equal(first, manifest.ActiveProfileId);
        Assert.Equal("Default", manifest.Profiles.Single(p => p.Id == first).Name);
        Assert.Contains(manifest.Profiles, p => p.Id == second.Id);
        Assert.Single(Copies(manifestPath));
    }

    [Fact]
    public void The_same_text_reported_again_as_an_unreadable_whole_replaces_the_section_report()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, "{ bad");

        LoadProblems.Report(path, "{ bad", ["theme"]);
        LoadProblems.Report(path, "{ bad", []);

        Assert.Empty(Assert.Single(Problems()).Sections);
        Assert.Single(Copies(path));
    }

    [Fact]
    public void A_profile_that_is_partly_unread_is_not_offered_to_cloud_sync()
    {
        var (store, profiles) = Profiles();
        using var _ = store;
        using var __ = profiles;
        var other = profiles.CreateProfile("Other");
        profiles.CreateProfile("Active");
        Assert.NotNull(profiles.ExportProfileForSync(other.Id));
        File.WriteAllText(ProfileFile(other.Id), """{ "cooling": "oops" }""");

        Assert.Null(profiles.ExportProfileForSync(other.Id));
    }

    [Fact]
    public void A_load_problem_is_listed_until_dismissed()
    {
        WriteSettings();
        using var store = new JsonConfigStore(SettingsPath);
        store.Load();
        var raised = 0;
        void Handler() => raised++;
        LoadProblems.Changed += Handler;
        try
        {
            var problem = Assert.Single(Problems());
            LoadProblems.Dismiss(problem.Id);

            Assert.Empty(Problems());
            // Other tests raise the same static event, so only that it fired is certain.
            Assert.True(raised >= 1);
        }
        finally
        {
            LoadProblems.Changed -= Handler;
        }
    }

    [Fact]
    public void The_wire_response_round_trips_through_the_source_generated_context()
    {
        var response = new LoadProblemsResponse
        {
            Problems = [new LoadProblem { Id = "a1", File = "settings.json", Sections = ["theme"], KeptPath = "/x/settings.json.corrupt-1", At = 5 }],
        };

        var json = JsonSerializer.Serialize(response, AppJsonContext.Default.LoadProblemsResponse);

        var back = JsonSerializer.Deserialize(json, AppJsonContext.Default.LoadProblemsResponse)!;
        Assert.Equal("theme", Assert.Single(Assert.Single(back.Problems).Sections));
        Assert.DoesNotContain("\"path\"", json);
    }
}
