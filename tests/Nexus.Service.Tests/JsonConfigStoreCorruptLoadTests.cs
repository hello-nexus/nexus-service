using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Tests;

/// <summary>
/// Exercises the REAL <see cref="JsonConfigStore"/> (not a hand-written fake):
/// a corrupt settings.json must load defaults without throwing AND preserve the
/// unreadable bytes in a stamped <c>.corrupt-*</c> copy so user config isn't silently
/// destroyed; and a written setting must survive a reopen.
/// </summary>
public sealed class JsonConfigStoreCorruptLoadTests : IDisposable
{
    private readonly string _dir;
    private readonly string _path;

    public JsonConfigStoreCorruptLoadTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "nexus-corrupt-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "settings.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string Kept() => Assert.Single(Directory.GetFiles(_dir, "settings.json.corrupt-*"));

    [Fact]
    public void Corrupt_file_loads_defaults_and_is_backed_up()
    {
        File.WriteAllText(_path, "{ this is not valid json ");

        using var store = new JsonConfigStore(_path);
        var settings = store.Load();

        Assert.NotNull(settings); // defaults, no throw
        Assert.Contains("not valid json", File.ReadAllText(Kept()));
    }

    [Fact]
    public void Corrupt_file_marks_onboarding_already_complete()
    {
        // The file existed (however unreadable), so this is an upgrade of an
        // existing install, not a fresh one - the welcome screen must not
        // reappear for it.
        File.WriteAllText(_path, "{ this is not valid json ");

        using var store = new JsonConfigStore(_path);
        var settings = store.Load();

        Assert.True(settings.OnboardingCompleted);
    }

    [Fact]
    public void Corrupt_file_keeps_umbra_v1_fans_on_the_motherboard()
    {
        File.WriteAllText(_path, "{ this is not valid json ");

        using var store = new JsonConfigStore(_path);

        Assert.True(store.Load().Devices.AsiahorseUmbra.V1KeepMbOnConnect);
    }

    [Fact]
    public void Corrupt_file_keeps_telemetry_off()
    {
        // The file existed, so the corrupt-fallback path routes through
        // Migrate() like any other pre-existing document, never the
        // fresh-install !File.Exists branch that defaults telemetry on.
        File.WriteAllText(_path, "{ this is not valid json ");

        using var store = new JsonConfigStore(_path);
        var settings = store.Load();

        Assert.False(settings.Telemetry.CollectAnonymousData);
    }

    [Fact]
    public void Setting_round_trips_through_a_reopen()
    {
        using (var store = new JsonConfigStore(_path))
        {
            store.Update(s => s.Lighting.GlobalBrightness = 0.5f);
            store.FlushNow();
        }

        using var reopened = new JsonConfigStore(_path);
        Assert.Equal(0.5f, reopened.Load().Lighting.GlobalBrightness);
    }

    [Fact]
    public void Unreadable_field_elsewhere_resets_only_its_section_and_keeps_sign_ins()
    {
        File.WriteAllText(_path, """
            {
              "lighting": { "globalBrightness": "not a number" },
              "auth": {
                "cloudAccounts": [ { "accountId": "acct-1", "username": "nicola", "refreshToken": "refresh-1" } ],
                "activeCloudAccountId": "acct-1"
              }
            }
            """);

        using var store = new JsonConfigStore(_path);
        var auth = store.Load().Auth!;

        var account = Assert.Single(auth.CloudAccounts);
        Assert.Equal("refresh-1", account.RefreshToken);
        Assert.Equal("acct-1", auth.ActiveCloudAccountId);
        Assert.Contains("not a number", File.ReadAllText(Kept()));
        using var reopened = new JsonConfigStore(_path);
        Assert.Equal("refresh-1", Assert.Single(reopened.Load().Auth!.CloudAccounts).RefreshToken);
    }

    [Fact]
    public void Failed_flush_is_retried_by_the_next_one()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        using var store = new JsonConfigStore(_path);
        store.Load();
        store.Update(s => s.Lighting.GlobalBrightness = 0.25f);

        var mode = File.GetUnixFileMode(_dir);
        File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            store.FlushNow();
        }
        finally
        {
            File.SetUnixFileMode(_dir, mode);
        }
        store.FlushNow();

        using var reopened = new JsonConfigStore(_path);
        Assert.Equal(0.25f, reopened.Load().Lighting.GlobalBrightness);
    }

    [Fact]
    public void Zero_filled_settings_recovers_from_bak()
    {
        File.WriteAllText(_path, "{ \"lighting\": { \"globalBrightness\": 0.4 } }");
        File.Move(_path, _path + ".bak");
        File.WriteAllBytes(_path, new byte[256]);

        using var store = new JsonConfigStore(_path);
        var settings = store.Load();

        Assert.Equal(0.4f, settings.Lighting.GlobalBrightness);
        Assert.Equal(new byte[256], File.ReadAllBytes(Kept()));
        using var reopened = new JsonConfigStore(_path);
        Assert.Equal(0.4f, reopened.Load().Lighting.GlobalBrightness);
        Assert.Contains("0.4", File.ReadAllText(_path + ".bak"));
    }

    [Fact]
    public void Corrupt_settings_and_corrupt_bak_reset_the_section_keep_auth_and_leave_the_bak_alone()
    {
        File.WriteAllText(_path, """
            { "lighting": { "globalBrightness": "x" },
              "auth": { "cloudAccounts": [ { "accountId": "a", "username": "n", "refreshToken": "r1" } ], "activeCloudAccountId": "a" } }
            """);
        File.WriteAllBytes(_path + ".bak", new byte[64]);

        using var store = new JsonConfigStore(_path);
        var settings = store.Load();

        Assert.Equal(1f, settings.Lighting.GlobalBrightness);
        Assert.Equal("r1", Assert.Single(settings.Auth!.CloudAccounts).RefreshToken);
        Assert.Contains("globalBrightness", File.ReadAllText(Kept()));
        // A load that did not read the whole file does not rotate the backup.
        Assert.Equal(new byte[64], File.ReadAllBytes(_path + ".bak"));
    }

    [Fact]
    public void Missing_settings_with_valid_bak_recovers()
    {
        File.WriteAllText(_path + ".bak", "{ \"lighting\": { \"globalBrightness\": 0.4 } }");

        using var store = new JsonConfigStore(_path);

        Assert.Equal(0.4f, store.Load().Lighting.GlobalBrightness);
        Assert.True(File.Exists(_path));
        Assert.Empty(Directory.GetFiles(_dir, "settings.json.corrupt*"));
    }

    [Fact]
    public void Missing_settings_without_bak_loads_defaults()
    {
        using var store = new JsonConfigStore(_path);

        Assert.Equal(1f, store.Load().Lighting.GlobalBrightness);
        Assert.False(File.Exists(_path + ".bak"));
    }

    [Fact]
    public void Missing_settings_with_corrupt_bak_loads_defaults()
    {
        File.WriteAllBytes(_path + ".bak", new byte[64]);

        using var store = new JsonConfigStore(_path);

        Assert.Equal(1f, store.Load().Lighting.GlobalBrightness);
    }

    [UnprivilegedUnixFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void Unreadable_primary_for_a_non_parse_reason_does_not_recover_from_bak()
    {
        File.WriteAllText(_path, "{ \"lighting\": { \"globalBrightness\": 0.9 } }");
        File.SetUnixFileMode(_path, UnixFileMode.None);
        const string bakJson = "{ \"lighting\": { \"globalBrightness\": 0.4 } }";
        File.WriteAllText(_path + ".bak", bakJson);

        using var store = new JsonConfigStore(_path);
        var settings = store.Load();

        Assert.Equal(1f, settings.Lighting.GlobalBrightness);
        Assert.DoesNotContain("0.4", File.ReadAllText(_path));
    }

    [Fact]
    public void Old_schema_bak_is_migrated_on_recovery()
    {
        File.WriteAllText(_path, "{ nope");
        File.WriteAllText(_path + ".bak", "{ \"schemaVersion\": 5, \"theme\": { \"themeMode\": \"dark\" } }");

        using var store = new JsonConfigStore(_path);
        var settings = store.Load();

        Assert.Equal(NexusSettings.CurrentSchemaVersion, settings.SchemaVersion);
        Assert.Equal("dark", settings.Theme.ThemeMode);
        Assert.Matches("\"schemaVersion\":\\s*" + NexusSettings.CurrentSchemaVersion, File.ReadAllText(_path));
    }

    [Fact]
    public void Bak_keeps_the_replaced_files_owner_only_mode_on_unix()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        using (var store = new JsonConfigStore(_path))
        {
            store.Load();
            File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            store.Update(s => s.Lighting.GlobalBrightness = 0.6f);
            store.FlushNow();
        }

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_path + ".bak"));
    }

    private const string Stored = """{ "lighting": { "globalBrightness": 0.4 } }""";
    private const string StoredWithSignIn = """
        { "lighting": { "globalBrightness": 0.4 },
          "auth": { "cloudAccounts": [ { "accountId": "a", "username": "n", "refreshToken": "r1" } ], "activeCloudAccountId": "a" } }
        """;

    [UnprivilegedUnixFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void A_file_that_cannot_be_opened_is_moved_aside_and_the_sign_in_survives()
    {
        File.WriteAllText(_path, Stored);
        File.WriteAllText(_path + ".bak", StoredWithSignIn);
        File.SetUnixFileMode(_path, UnixFileMode.None);

        using var store = new JsonConfigStore(_path);
        Assert.Equal("r1", Assert.Single(store.Load().Auth!.CloudAccounts).RefreshToken);
        store.Update(s => s.Lighting.GlobalBrightness = 0.7f);
        Assert.True(store.TryFlushNow());

        var kept = Assert.Single(Directory.GetFiles(_dir, "settings.json.unreadable-*"));
        File.SetUnixFileMode(kept, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.Equal(Stored, File.ReadAllText(kept));
        Assert.Contains("r1", File.ReadAllText(_path + ".bak"));
        using var reopened = new JsonConfigStore(_path);
        Assert.Equal(0.7f, reopened.Load().Lighting.GlobalBrightness);
        Assert.Single(reopened.Load().Auth!.CloudAccounts);
    }

    [UnprivilegedUnixFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void A_file_that_can_be_neither_opened_nor_moved_is_never_written_over()
    {
        File.WriteAllText(_path, Stored);
        File.WriteAllText(_path + ".bak", StoredWithSignIn);
        File.SetUnixFileMode(_path, UnixFileMode.None);
        var mode = File.GetUnixFileMode(_dir);
        File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            using var store = new JsonConfigStore(_path);
            var lines = Logged(() => Assert.Single(store.Load().Auth!.CloudAccounts));
            Assert.Single(lines, l => l.EndsWith($"the file was left where it is, at {_path}", StringComparison.Ordinal));
            // Writable again: the file must stay untouched for the rest of this run all the same.
            File.SetUnixFileMode(_dir, mode);
            store.Update(s => s.Lighting.GlobalBrightness = 0.7f);
            Assert.Equal(0.7f, store.Load().Lighting.GlobalBrightness);
            Assert.False(store.TryFlushNow());
        }
        finally
        {
            File.SetUnixFileMode(_dir, mode);
        }

        File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.Equal(Stored, File.ReadAllText(_path));
        using var next = new JsonConfigStore(_path);
        Assert.Equal(0.4f, next.Load().Lighting.GlobalBrightness);
    }

    // The file may be written over next, so the line must not say it stays.
    [Fact]
    public void A_failed_copy_of_a_file_that_was_read_does_not_claim_the_file_stays()
    {
        File.WriteAllText(_path, "a file where the copy needs a folder");
        var path = Path.Combine(_path, "inner.json");

        var lines = Logged(() => Assert.Null(LoadProblems.Report(path, "{ broken", [])));

        Assert.Single(lines, l => l.Contains("inner.json could not be read in full") && l.EndsWith("no copy of the original could be made", StringComparison.Ordinal));
    }

    private static List<string> Logged(Action act)
    {
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void Note(string line) => lines.Enqueue(line);
        ServiceLog.LineWritten += Note;
        try { act(); }
        finally { ServiceLog.LineWritten -= Note; }
        return lines.ToList();
    }

    [UnprivilegedUnixFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void Profile_files_keep_what_they_hold_while_nothing_can_be_saved()
    {
        string first, second;
        using (var store = new JsonConfigStore(_path))
        using (var profiles = new ProfileManager(store, autosave: false))
        {
            profiles.Initialize();
            store.Update(s => s.Lighting.GlobalBrightness = 0.4f);
            first = profiles.GetManifest().ActiveProfileId!;
            second = profiles.CreateProfile("Second").Id;
            profiles.SwitchProfile(first);
            profiles.FlushNow();
            store.FlushNow();
        }
        Dictionary<string, string> Files() => Directory.GetFiles(_dir, "profile*.json").ToDictionary(f => f, File.ReadAllText);
        var before = Files();
        Assert.Equal(3, before.Count);

        File.SetUnixFileMode(_path, UnixFileMode.None);
        var mode = File.GetUnixFileMode(_dir);
        File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            using var store = new JsonConfigStore(_path);
            store.Load();
            Assert.True(store.SavingStopped);
            File.SetUnixFileMode(_dir, mode);
            using var profiles = new ProfileManager(store, autosave: false);
            profiles.Initialize();
            store.Update(s => s.Lighting.GlobalBrightness = 0.7f);
            profiles.FlushNow();
            Assert.Null(profiles.ExportProfileForSync(first));
            profiles.SwitchProfile(second);
            store.Update(s => s.Lighting.GlobalBrightness = 0.6f);
            profiles.FlushNow();
        }
        finally
        {
            File.SetUnixFileMode(_dir, mode);
            File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        Assert.Equal(before, Files());
    }

    [UnprivilegedUnixFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void A_file_that_opens_again_within_the_retry_time_loads_as_usual()
    {
        File.WriteAllText(_path, Stored);
        File.SetUnixFileMode(_path, UnixFileMode.None);
        using var unlock = new Timer(_ => File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite), null, 150, Timeout.Infinite);

        using var store = new JsonConfigStore(_path);

        Assert.Equal(0.4f, store.Load().Lighting.GlobalBrightness);
        Assert.Empty(Directory.GetFiles(_dir, "settings.json.unreadable-*"));
    }

    [UnprivilegedUnixFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void A_migration_whose_write_fails_keeps_the_migrated_settings_and_writes_them_later()
    {
        File.WriteAllText(_path, "{ \"schemaVersion\": 5, \"theme\": { \"themeMode\": \"dark\" } }");
        var mode = File.GetUnixFileMode(_dir);
        File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        using var store = new JsonConfigStore(_path);
        try
        {
            Assert.Equal("dark", store.Load().Theme.ThemeMode);
        }
        finally
        {
            File.SetUnixFileMode(_dir, mode);
        }
        Assert.True(store.TryFlushNow());

        Assert.Matches("\"schemaVersion\":\\s*" + NexusSettings.CurrentSchemaVersion, File.ReadAllText(_path));
        using var reopened = new JsonConfigStore(_path);
        Assert.Equal("dark", reopened.Load().Theme.ThemeMode);
    }
}
