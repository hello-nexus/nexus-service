using System.Text.Json;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;

namespace Nexus.Service.Tests.Persistence;

/// <summary>
/// profiles.json missing at boot. The states a stop inside File.Replace leaves on Windows are built by hand here, so these
/// cover what boot does with them, not that Windows produces them.
/// </summary>
public class MissingProfileListTests : IDisposable
{
    private readonly string _dir;

    public MissingProfileListTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "nexus-test-missing-list-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string SettingsPath => Path.Combine(_dir, "settings.json");
    private string ListPath => Path.Combine(_dir, "profiles.json");
    private string TempPath => AtomicJsonFile.TempPathFor(ListPath);
    private string ProfileFile(string id) => Path.Combine(_dir, $"profile-{id}.json");

    /// <summary>Boots on the directory, runs <paramref name="use"/>, shuts down, and returns the list as it was after <paramref name="use"/>.</summary>
    private ProfileManifest Boot(Action<ProfileManager, JsonConfigStore>? use = null)
    {
        using var store = new JsonConfigStore(SettingsPath);
        using var profiles = new ProfileManager(store, autosave: false);
        profiles.Initialize();
        use?.Invoke(profiles, store);
        return JsonSerializer.Deserialize(
            JsonSerializer.Serialize(profiles.GetManifest(), PersistenceJsonContext.Default.ProfileManifest),
            PersistenceJsonContext.Default.ProfileManifest)!;
    }

    private static string[] Ids(ProfileManifest list) => list.Profiles.Select(p => p.Id).ToArray();

    [Fact]
    public void The_only_profile_stays_active_when_the_list_is_missing()
    {
        var before = Boot((_, store) => store.Update(s => s.Theme.AccentColor = "#123456"));
        File.Delete(ListPath);

        var accent = "";
        var after = Boot((_, store) => accent = store.Load().Theme.AccentColor);

        Assert.Equal(before.ActiveProfileId, after.ActiveProfileId);
        Assert.Equal([before.ActiveProfileId], Ids(after));
        Assert.Equal("#123456", accent);
        // Written again, so the next boot reads it like any other.
        Assert.True(File.Exists(ListPath));
        Assert.Equal(after.ActiveProfileId, Boot().ActiveProfileId);
    }

    [Fact]
    public void With_several_profiles_every_one_is_listed_and_the_live_state_gets_its_own()
    {
        var second = "";
        var before = Boot((p, _) => second = p.CreateProfile("Second").Id);
        var first = before.Profiles[0].Id;
        File.Delete(ListPath);

        var after = Boot();

        Assert.Contains(first, Ids(after));
        Assert.Contains(second, Ids(after));
        Assert.Equal(3, after.Profiles.Count);
        Assert.Equal("Recovered", after.Profiles.Single(p => p.Id == after.ActiveProfileId).Name);
        Assert.DoesNotContain(after.ActiveProfileId, new[] { first, second });
    }

    [Fact]
    public void A_write_interrupted_after_the_old_list_was_removed_is_finished_from_the_temp_file()
    {
        var before = Boot((p, _) =>
        {
            p.CreateProfile("Second");
            p.CreateProfile("Third");
        });
        File.Move(ListPath, TempPath);

        var after = Boot();

        Assert.Equal(before.ActiveProfileId, after.ActiveProfileId);
        Assert.Equal(before.Profiles.Select(p => (p.Id, p.Name)), after.Profiles.Select(p => (p.Id, p.Name)));
        Assert.True(File.Exists(ListPath));
        Assert.False(File.Exists(TempPath));
    }

    [Fact]
    public void A_stale_temp_file_never_hides_a_profile_created_after_it()
    {
        var first = Boot().ActiveProfileId;
        var stale = File.ReadAllText(ListPath);
        var second = "";
        Boot((p, _) => second = p.CreateProfile("Second").Id);
        File.Delete(ListPath);
        File.WriteAllText(TempPath, stale);

        var after = Boot();

        Assert.Equal(first, after.ActiveProfileId);
        Assert.Equal(new[] { first, second }.Order(), Ids(after).Order());
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ \"activeProfileId\": \"a")]
    [InlineData("{ \"activeProfileId\": \"gone\", \"profiles\": [] }")]
    public void A_temp_file_that_is_not_a_whole_list_is_ignored(string temp)
    {
        var before = Boot();
        File.Delete(ListPath);
        File.WriteAllText(TempPath, temp);

        Assert.Equal(before.ActiveProfileId, Boot().ActiveProfileId);
    }

    [Fact]
    public void A_temp_file_that_cannot_be_opened_is_left_for_the_next_boot()
    {
        var before = Boot((p, _) => p.CreateProfile("Second"));
        File.Move(ListPath, TempPath);
        var text = File.ReadAllText(TempPath);

        using (new FileStream(TempPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Boot((p, _) => p.SaveActiveProfile());
        }

        Assert.False(File.Exists(ListPath));
        Assert.Equal(text, File.ReadAllText(TempPath));
        Assert.Equal(before.ActiveProfileId, Boot().ActiveProfileId);
    }

    [Fact]
    public void A_damaged_list_keeps_the_only_profile_active()
    {
        var before = Boot();
        File.WriteAllText(ListPath, "{ garbage");

        var after = Boot();

        Assert.Equal(before.ActiveProfileId, after.ActiveProfileId);
        Assert.Equal([before.ActiveProfileId], Ids(after));
    }

    [Fact]
    public void A_first_run_starts_with_one_default_profile()
    {
        var list = Boot();

        Assert.Equal("Default", Assert.Single(list.Profiles).Name);
        Assert.Equal(list.Profiles[0].Id, list.ActiveProfileId);
    }

    [Fact]
    public void A_factory_reset_that_left_a_profile_file_behind_does_not_bring_the_profile_back()
    {
        var before = Boot();
        Nexus.Service.Lifecycle.FactoryReset.DeleteSettingsFiles(_dir);
        File.Delete(ListPath);

        var after = Boot();

        Assert.Equal("Default", Assert.Single(after.Profiles).Name);
        Assert.DoesNotContain(before.ActiveProfileId, Ids(after));
    }

    [Fact]
    public void A_pending_library_swap_never_rebuilds_the_list_from_the_previous_owners_files()
    {
        var before = Boot((_, store) => store.Update(s => (s.Auth ??= new AuthSettings()).LibrarySwapPending = ProfileManager.StagingDirName));
        File.Delete(ListPath);

        Assert.DoesNotContain(before.ActiveProfileId, Ids(Boot()));
    }

    [Fact]
    public void An_orphaned_profile_next_to_a_valid_list_changes_nothing()
    {
        // What an install that already lost its list looks like: a fresh Default in use, the old profile's file, the
        // File.Replace leftover, and a temp file from a write that failed.
        var before = Boot((_, store) => store.Update(s => s.Theme.AccentColor = "#123456"));
        File.WriteAllText(ProfileFile("0dd0dd00"), """{ "theme": { "accentColor": "#654321" } }""");
        File.WriteAllText(ListPath + "~RFad61940.TMP", """{ "activeProfileId": "0dd0dd00", "profiles": [ { "id": "0dd0dd00", "name": "Old" } ] }""");
        var orphan = File.ReadAllText(ProfileFile("0dd0dd00"));
        var leftover = File.ReadAllText(ListPath + "~RFad61940.TMP");
        File.Copy(ListPath + "~RFad61940.TMP", TempPath);

        var accent = "";
        var after = Boot((p, store) =>
        {
            accent = store.Load().Theme.AccentColor;
            p.SaveActiveProfile();
        });

        Assert.Equal(before.ActiveProfileId, after.ActiveProfileId);
        Assert.Equal(before.Profiles.Select(p => (p.Id, p.Name)), after.Profiles.Select(p => (p.Id, p.Name)));
        Assert.Equal("#123456", accent);
        Assert.Equal(orphan, File.ReadAllText(ProfileFile("0dd0dd00")));
        Assert.Equal(leftover, File.ReadAllText(ListPath + "~RFad61940.TMP"));
    }
}
