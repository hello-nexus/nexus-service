using System.Text;
using System.Text.Json;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Nexus.Service.Widgets;

namespace Nexus.Service.Tests.Persistence;

/// <summary>src/Persistence/SafeJsonFile.cs and its three callers: app saves, profile files and the profile list.</summary>
public sealed class SafeJsonFileTests : IDisposable
{
    private readonly string _dir;

    public SafeJsonFileTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "nexus-safe-file-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string FilePath => Path.Combine(_dir, "save.json");
    private string LastGood => SafeJsonFile.LastGoodPathFor(FilePath);
    private string Temp => AtomicJsonFile.TempPathFor(FilePath);

    private string Read(out SafeJsonFile.Source source) => SafeJsonFile.ReadText(FilePath, null, out source)!;

    private string[] Kept() => Directory.GetFiles(_dir, "save.json.corrupt-*");

    /// <summary>Two writes: the first is then the last good copy.</summary>
    private void TwoVersions()
    {
        SafeJsonFile.Write(FilePath, """{"v":1}""");
        SafeJsonFile.Write(FilePath, """{"v":2}""");
    }

    private static int V(string json) => JsonDocument.Parse(json).RootElement.GetProperty("v").GetInt32();

    [Fact]
    public void A_written_file_carries_its_checksum_and_reads_back_without_it()
    {
        SafeJsonFile.Write(FilePath, """{"v":1}""");

        Assert.StartsWith("""{"nexusChecksum":""", File.ReadAllText(FilePath));
        Assert.Equal("""{"v":1}""", Read(out var source));
        Assert.Equal(SafeJsonFile.Source.Current, source);
        Assert.False(File.Exists(Temp));
    }

    [Fact]
    public void A_write_keeps_the_version_it_replaces_as_the_last_good_copy()
    {
        TwoVersions();

        Assert.True(SafeJsonFile.IsComplete(File.ReadAllBytes(LastGood), out var content));
        Assert.Equal(1, V(Encoding.UTF8.GetString(content)));
        Assert.Equal(2, V(Read(out _)));
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("checksum")]
    [InlineData("empty")]
    public void A_damaged_file_comes_back_from_its_last_good_copy_and_is_kept_aside(string damage)
    {
        TwoVersions();
        var good = File.ReadAllBytes(FilePath);
        var damaged = damage switch
        {
            "truncated" => good[..(good.Length / 2)],
            // Still one whole JSON object, with a value that is not what was written.
            "checksum" => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(good).Replace("\"v\": 2", "\"v\": 7").Replace("\"v\":2", "\"v\":7")),
            _ => [],
        };
        Assert.NotEqual(good, damaged);
        File.WriteAllBytes(FilePath, damaged);

        Assert.Equal(1, V(Read(out var source)));

        Assert.Equal(SafeJsonFile.Source.LastGood, source);
        Assert.Equal(damaged, File.ReadAllBytes(Assert.Single(Kept())));
        Assert.Equal(1, V(Read(out var again)));
        Assert.Equal(SafeJsonFile.Source.Current, again);
    }

    [Fact]
    public void A_missing_file_comes_back_from_its_last_good_copy()
    {
        TwoVersions();
        File.Delete(FilePath);

        Assert.Equal(1, V(Read(out var source)));
        Assert.Equal(SafeJsonFile.Source.LastGood, source);
        Assert.True(File.Exists(FilePath));
    }

    [Fact]
    public void A_swap_stopped_with_the_file_gone_is_finished_from_a_complete_temp_file()
    {
        TwoVersions();
        // A stop inside a multi-step replace: the new version is whole in the temp file and the target is gone.
        File.Move(FilePath, Temp);
        File.SetLastWriteTimeUtc(Temp, DateTime.UtcNow.AddMinutes(1));

        Assert.Equal(2, V(Read(out var source)));
        Assert.Equal(SafeJsonFile.Source.Temp, source);
        Assert.False(File.Exists(Temp));
    }

    [Fact]
    public void A_partial_temp_file_is_ignored_and_left_in_place()
    {
        SafeJsonFile.Write(FilePath, """{"v":1}""");
        var whole = File.ReadAllBytes(FilePath);
        File.Delete(FilePath);
        File.WriteAllBytes(Temp, whole[..(whole.Length - 3)]);

        Assert.Null(SafeJsonFile.ReadText(FilePath));
        Assert.True(File.Exists(Temp));
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void A_stale_temp_file_never_replaces_a_good_file_or_a_newer_last_good_copy()
    {
        SafeJsonFile.Write(FilePath, """{"v":0}""");
        var v0 = File.ReadAllBytes(FilePath);
        TwoVersions();
        // Left by a write that failed before its swap, older than both versions since.
        File.WriteAllBytes(Temp, v0);
        File.SetLastWriteTimeUtc(Temp, DateTime.UtcNow.AddMinutes(-10));

        Assert.Equal(2, V(Read(out _)));
        Assert.True(File.Exists(Temp));

        File.WriteAllText(FilePath, "{ cut");
        Assert.Equal(1, V(Read(out var source)));
        Assert.Equal(SafeJsonFile.Source.LastGood, source);
    }

    [Fact]
    public void A_file_written_without_a_checksum_still_loads()
    {
        File.WriteAllText(FilePath, "{\n  \"v\": 3\n}");

        Assert.Equal(3, V(Read(out var source)));
        Assert.Equal(SafeJsonFile.Source.Current, source);
    }

    [Fact]
    public void Delete_removes_the_last_good_copy_and_the_temp_files()
    {
        TwoVersions();
        File.WriteAllText(Temp, "{}");
        File.WriteAllText(AtomicJsonFile.TempPathFor(LastGood), "{}");

        SafeJsonFile.Delete(FilePath);

        Assert.Empty(Directory.GetFiles(_dir));
        Assert.Null(SafeJsonFile.ReadText(FilePath));
    }

    [WindowsOnlyFact]
    public void A_write_keeps_the_owner_and_access_list_of_the_file_it_replaces_on_the_file_and_its_last_good_copy()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        SafeJsonFile.Write(FilePath, """{"v":1}""");
        var sections = System.Security.AccessControl.AccessControlSections.Owner | System.Security.AccessControl.AccessControlSections.Access;
        var custom = new System.Security.AccessControl.FileSecurity();
        // Protected, with an extra entry an administrator could have added.
        custom.SetSecurityDescriptorSddlForm("O:BAD:PAI(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x100001;;;NS)", sections);
        new FileInfo(FilePath).SetAccessControl(custom);
        string Sddl(string path) => new FileInfo(path).GetAccessControl(sections).GetSecurityDescriptorSddlForm(sections);
        var before = Sddl(FilePath);

        SafeJsonFile.Write(FilePath, """{"v":2}""");

        Assert.Equal(before, Sddl(FilePath));
        Assert.Equal(before, Sddl(LastGood));
    }

    [WindowsOnlyFact]
    public void A_write_keeps_the_hidden_and_system_attributes_and_creation_time_of_the_file_it_replaces()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        SafeJsonFile.Write(FilePath, """{"v":1}""");
        var created = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetCreationTimeUtc(FilePath, created);
        File.SetAttributes(FilePath, FileAttributes.Hidden | FileAttributes.System);

        SafeJsonFile.Write(FilePath, """{"v":2}""");
        SafeJsonFile.Write(FilePath, """{"v":3}""");

        Assert.Equal(FileAttributes.Hidden | FileAttributes.System, File.GetAttributes(FilePath) & (FileAttributes.Hidden | FileAttributes.System));
        Assert.Equal(created, File.GetCreationTimeUtc(FilePath));
        Assert.Contains("\"v\":3", Encoding.UTF8.GetString(SafeJsonFile.ReadBytes(FilePath)!));
    }

    [WindowsOnlyFact]
    public void A_hidden_temp_file_left_by_a_stopped_write_does_not_block_the_next_write()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        SafeJsonFile.Write(FilePath, """{"v":1}""");
        var tmp = AtomicJsonFile.TempPathFor(FilePath);
        File.WriteAllText(tmp, "{");
        File.SetAttributes(tmp, FileAttributes.Hidden | FileAttributes.System);
        File.SetLastWriteTimeUtc(tmp, File.GetLastWriteTimeUtc(FilePath).AddMinutes(-1));

        SafeJsonFile.Write(FilePath, """{"v":2}""");

        Assert.Contains("\"v\":2", Encoding.UTF8.GetString(SafeJsonFile.ReadBytes(FilePath)!));
    }

    // ── older builds read what this one writes ───────────────────────────

    [Fact]
    public void An_app_save_written_now_reads_through_the_older_app_save_contract()
    {
        var store = new AppDataStore(() => _dir, () => "p1");
        store.Put("p1", "com.test.app", "save", 0, JsonDocument.Parse("""{"fish":1}""").RootElement);
        var path = Path.Combine(_dir, "profiles", "p1", "com.test.app", "save.json");

        // The read an older build does: the whole file into AppDataFile, unknown members skipped.
        var doc = JsonSerializer.Deserialize(File.ReadAllText(path), PersistenceJsonContext.Default.AppDataFile)!;

        Assert.Equal(1, doc.Revision);
        Assert.Equal(1, doc.Data.GetProperty("fish").GetInt32());
    }

    [Fact]
    public void A_profile_list_rewritten_by_an_older_build_loads_without_a_stale_checksum()
    {
        var list = new ProfileManifest { ActiveProfileId = "a", Profiles = [new ProfileEntry { Id = "a", Name = "A" }] };
        SafeJsonFile.Write(FilePath, JsonSerializer.Serialize(list, PersistenceJsonContext.Default.ProfileManifest));

        // An older build keeps the member as unknown data and writes the list back without a checksum of its own.
        var old = JsonSerializer.Deserialize(File.ReadAllText(FilePath), PersistenceJsonContext.Default.ProfileManifest)!;
        Assert.True(old.ExtensionData!.ContainsKey("nexusChecksum"));
        old.ActiveProfileId = "b";
        File.WriteAllText(FilePath, JsonSerializer.Serialize(old, PersistenceJsonContext.Default.ProfileManifest));

        var text = Read(out var source);

        Assert.Equal(SafeJsonFile.Source.Current, source);
        Assert.DoesNotContain("nexusChecksum", text);
        Assert.Equal("b", JsonSerializer.Deserialize(text, PersistenceJsonContext.Default.ProfileManifest)!.ActiveProfileId);
    }

    [Fact]
    public void A_profile_file_rewritten_by_an_older_build_loads_without_a_stale_checksum()
    {
        var settings = new NexusSettings();
        settings.Lighting.GlobalBrightness = 0.25f;
        SafeJsonFile.Write(FilePath, PersistedJson.Serialize(settings));

        var parsed = TolerantJson.Parse(File.ReadAllText(FilePath), PersistenceJsonContext.Default.NexusSettings)!;
        Assert.Empty(parsed.Failures);
        parsed.Value.Lighting.GlobalBrightness = 0.75f;
        File.WriteAllText(FilePath, PersistedJson.Serialize(parsed.Value));

        var text = Read(out var source);

        Assert.Equal(SafeJsonFile.Source.Current, source);
        Assert.DoesNotContain("nexusChecksum", text);
        Assert.Equal(0.75f, TolerantJson.Parse(text, PersistenceJsonContext.Default.NexusSettings)!.Value.Lighting.GlobalBrightness);
    }

    // ── app saves ─────────────────────────────────────────────────────────

    private AppDataStore Store() => new(() => _dir, () => "p1");

    private string SavePath => Path.Combine(_dir, "profiles", "p1", "com.test.app", "save.json");

    private static JsonElement J(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    [Fact]
    public void An_app_save_stopped_mid_swap_is_finished_from_its_temp_file_not_started_over()
    {
        var store = Store();
        store.Put("p1", "com.test.app", "save", 0, J("""{"fish":1}"""));
        store.Put("p1", "com.test.app", "save", 1, J("""{"fish":2}"""));
        File.Move(SavePath, AtomicJsonFile.TempPathFor(SavePath));
        File.SetLastWriteTimeUtc(AtomicJsonFile.TempPathFor(SavePath), DateTime.UtcNow.AddMinutes(1));

        var (revision, _, data) = Store().Get("p1", "com.test.app", "save");

        Assert.Equal(2, revision);
        Assert.Equal(2, data!.Value.GetProperty("fish").GetInt32());
    }

    [Fact]
    public void A_damaged_app_save_comes_back_from_its_last_good_copy_without_starting_over()
    {
        var store = Store();
        store.Put("p1", "com.test.app", "save", 0, J("""{"fish":1}"""));
        store.Put("p1", "com.test.app", "save", 1, J("""{"fish":2}"""));
        File.WriteAllText(SavePath, "{ cut");

        var (revision, _, data) = Store().Get("p1", "com.test.app", "save");

        Assert.Equal(1, revision);
        Assert.Equal(1, data!.Value.GetProperty("fish").GetInt32());
        Assert.Empty(Store().MovedAsideKeys("p1"));
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, ".kept", "p1", "com.test.app"), "save.json.corrupt-*"));
    }

    [Fact]
    public void An_app_save_with_only_its_last_good_copy_left_is_still_backed_up()
    {
        var store = Store();
        store.Put("p1", "com.test.app", "save", 0, J("""{"fish":1}"""));
        store.Put("p1", "com.test.app", "save", 1, J("""{"fish":2}"""));
        File.Delete(SavePath);

        var bundle = Store().ReadProfile("p1");

        Assert.Equal(1, bundle["com.test.app"]["save"].GetProperty("fish").GetInt32());
    }

    [Fact]
    public void An_app_saves_last_good_copy_is_not_a_key_and_is_not_exported()
    {
        var store = Store();
        store.Put("p1", "com.test.app", "save", 0, J("1"));
        store.Put("p1", "com.test.app", "save", 1, J("2"));

        Assert.True(File.Exists(SafeJsonFile.LastGoodPathFor(SavePath)));
        Assert.Equal(["save"], store.ReadProfile("p1")["com.test.app"].Keys);
    }

    [Fact]
    public void Deleting_an_app_save_removes_its_last_good_copy_and_temp_file_so_neither_brings_it_back()
    {
        var store = Store();
        store.Put("p1", "com.test.app", "save", 0, J("1"));
        store.Put("p1", "com.test.app", "save", 1, J("2"));
        File.WriteAllText(AtomicJsonFile.TempPathFor(SavePath), File.ReadAllText(SavePath));

        store.Delete("p1", "com.test.app", "save");

        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(SavePath)!));
        Assert.Equal(0, Store().Get("p1", "com.test.app", "save").Revision);
    }

    [Fact]
    public void A_restore_that_drops_an_app_save_removes_its_last_good_copy()
    {
        var store = Store();
        store.Put("p1", "com.test.app", "save", 0, J("1"));
        store.Put("p1", "com.test.app", "save", 1, J("2"));

        store.ReplaceApps("p1", new Dictionary<string, Dictionary<string, JsonElement>> { ["com.test.app"] = new() { ["other"] = J("3") } });

        Assert.False(File.Exists(SafeJsonFile.LastGoodPathFor(SavePath)));
        Assert.Equal(0, Store().Get("p1", "com.test.app", "save").Revision);
    }

    // ── profile files and the profile list ───────────────────────────────

    private string SettingsPath => Path.Combine(_dir, "settings.json");
    private string ProfileFile(string id) => Path.Combine(_dir, $"profile-{id}.json");
    private string ListPath => Path.Combine(_dir, "profiles.json");

    private (JsonConfigStore Store, ProfileManager Profiles) Boot()
    {
        var store = new JsonConfigStore(SettingsPath);
        var profiles = new ProfileManager(store, autosave: false);
        profiles.Initialize();
        return (store, profiles);
    }

    /// <summary>A second profile saved twice with different brightness, the second save current; the first profile stays active.</summary>
    private string ProfileWithTwoVersions()
    {
        var (store, profiles) = Boot();
        using var _ = store;
        using var __ = profiles;
        var first = profiles.ActiveProfileId;
        var other = profiles.CreateProfile("Other").Id;
        profiles.SwitchProfile(other);
        store.Update(s => s.Lighting.GlobalBrightness = 0.25f);
        profiles.SwitchProfile(first);
        profiles.SwitchProfile(other);
        store.Update(s => s.Lighting.GlobalBrightness = 0.75f);
        profiles.SwitchProfile(first);
        return other;
    }

    private float Brightness(string id)
    {
        var (store, profiles) = Boot();
        using var _ = store;
        using var __ = profiles;
        profiles.SwitchProfile(id);
        return store.Load().Lighting.GlobalBrightness;
    }

    [Fact]
    public void A_damaged_profile_file_comes_back_from_its_last_good_copy_not_from_defaults()
    {
        var other = ProfileWithTwoVersions();
        Assert.True(SafeJsonFile.IsComplete(File.ReadAllBytes(SafeJsonFile.LastGoodPathFor(ProfileFile(other))), out var lastGood));
        var saved = TolerantJson.Parse(Encoding.UTF8.GetString(lastGood), PersistenceJsonContext.Default.NexusSettings)!.Value.Lighting.GlobalBrightness;
        Assert.NotEqual(new NexusSettings().Lighting.GlobalBrightness, saved);
        File.WriteAllText(ProfileFile(other), "{ cut");

        Assert.Equal(saved, Brightness(other));
        Assert.Single(Directory.GetFiles(_dir, $"profile-{other}.json.corrupt-*"));
    }

    [Fact]
    public void A_profile_file_stopped_mid_swap_is_finished_from_its_temp_file_not_rebuilt_from_defaults()
    {
        var other = ProfileWithTwoVersions();
        File.Move(ProfileFile(other), AtomicJsonFile.TempPathFor(ProfileFile(other)));
        File.SetLastWriteTimeUtc(AtomicJsonFile.TempPathFor(ProfileFile(other)), DateTime.UtcNow.AddMinutes(1));

        Assert.Equal(0.75f, Brightness(other));
    }

    [Fact]
    public void Deleting_a_profile_removes_its_last_good_copy_and_temp_file()
    {
        var other = ProfileWithTwoVersions();
        File.WriteAllText(AtomicJsonFile.TempPathFor(ProfileFile(other)), File.ReadAllText(ProfileFile(other)));
        var (store, profiles) = Boot();
        using (store)
        using (profiles)
        {
            profiles.DeleteProfile(other);
        }

        Assert.Empty(Directory.GetFiles(_dir, $"profile-{other}.json*"));
    }

    [Fact]
    public void A_damaged_profile_list_comes_back_from_its_last_good_copy_with_every_profile()
    {
        var other = ProfileWithTwoVersions();
        var first = "";
        var (store, profiles) = Boot();
        using (store)
        using (profiles)
        {
            first = profiles.GetManifest().Profiles.Single(p => p.Id != other).Id;
            profiles.RenameProfile(other, "Renamed");
        }
        File.WriteAllText(ListPath, "{ cut");

        var (store2, profiles2) = Boot();
        using var _ = store2;
        using var __ = profiles2;

        var ids = profiles2.GetManifest().Profiles.Select(p => p.Id).ToList();
        Assert.Contains(first, ids);
        Assert.Contains(other, ids);
        // Only the list holds names; a rebuild from the profile files alone would not know this one.
        Assert.Equal("Renamed", profiles2.GetManifest().Profiles.Single(p => p.Id == other).Name);
        Assert.Single(Directory.GetFiles(_dir, "profiles.json.corrupt-*"));
    }
}
