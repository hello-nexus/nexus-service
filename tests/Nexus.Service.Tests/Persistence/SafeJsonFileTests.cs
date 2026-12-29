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
    [InlineData("empty")]
    [InlineData("zeros")]
    public void A_damaged_file_comes_back_from_its_last_good_copy_and_is_kept_aside(string damage)
    {
        TwoVersions();
        var good = File.ReadAllBytes(FilePath);
        var damaged = damage switch
        {
            "truncated" => good[..(good.Length / 2)],
            // What a stop can leave of a file whose blocks were never written.
            "zeros" => new byte[good.Length],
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
    public void A_file_edited_outside_nexus_is_accepted_and_stamped_again_on_the_next_save()
    {
        TwoVersions();
        var edited = File.ReadAllText(FilePath).Replace("\"v\": 2", "\"v\": 7").Replace("\"v\":2", "\"v\":7");
        File.WriteAllText(FilePath, edited);

        var text = Read(out var source);

        Assert.Equal(7, V(text));
        Assert.Equal(SafeJsonFile.Source.Current, source);
        Assert.DoesNotContain("nexusChecksum", text);
        Assert.Empty(Kept());
        Assert.True(SafeJsonFile.HasLogged(FilePath));

        SafeJsonFile.Write(FilePath, text);
        Assert.True(SafeJsonFile.IsComplete(File.ReadAllBytes(FilePath), out _, out var stillEdited));
        Assert.False(stillEdited);
    }

    [Fact]
    public void A_clean_read_forgets_what_was_logged_so_the_next_problem_is_logged_again()
    {
        TwoVersions();
        File.WriteAllText(FilePath, File.ReadAllText(FilePath).Replace("\"v\":2", "\"v\":7"));
        Read(out _);
        Assert.True(SafeJsonFile.HasLogged(FilePath));

        SafeJsonFile.Write(FilePath, """{"v":8}""");
        Read(out _);

        Assert.False(SafeJsonFile.HasLogged(FilePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_file_with_a_byte_order_mark_reads_like_the_older_readers_read_it(bool stamped)
    {
        if (stamped)
        {
            SafeJsonFile.Write(FilePath, """{"v":4}""");
        }
        else
        {
            File.WriteAllText(FilePath, """{"v":4}""");
        }
        File.WriteAllBytes(FilePath, [0xEF, 0xBB, 0xBF, .. File.ReadAllBytes(FilePath)]);

        var text = Read(out var source);

        Assert.Equal(4, V(text));
        Assert.Equal(SafeJsonFile.Source.Current, source);
        Assert.Empty(Kept());
    }

    [Fact]
    public void A_missing_file_with_no_temp_file_was_deleted_and_its_last_good_copy_goes_too()
    {
        TwoVersions();
        File.Delete(FilePath);

        Assert.Null(SafeJsonFile.ReadText(FilePath, null, out var source));

        Assert.Equal(SafeJsonFile.Source.Current, source);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void A_new_file_does_not_inherit_the_last_good_copy_a_deleted_one_left()
    {
        SafeJsonFile.Write(FilePath, """{"v":1}""");
        SafeJsonFile.Write(FilePath, """{"v":2}""");
        // An older build deletes only the file itself.
        File.Delete(FilePath);

        SafeJsonFile.Write(FilePath, """{"v":5}""");
        File.WriteAllText(FilePath, "{ cut");

        Assert.Equal("{ cut", SafeJsonFile.ReadText(FilePath));
    }

    [Fact]
    public void A_save_whose_old_security_cannot_be_copied_still_lands_with_the_restricted_default()
    {
        SafeJsonFile.Write(FilePath, """{"v":1}""");
        var step = SafeJsonFile.CopySecurityStep;
        SafeJsonFile.CopySecurityStep = static (_, _) => throw new UnauthorizedAccessException("injected");
        try
        {
            SafeJsonFile.Write(FilePath, """{"v":2}""");
        }
        finally
        {
            SafeJsonFile.CopySecurityStep = step;
        }

        Assert.True(SafeJsonFile.HasLogged(Temp));
        Assert.Equal(2, V(Read(out _)));
        if (OperatingSystem.IsWindows())
        {
            var sections = System.Security.AccessControl.AccessControlSections.Access;
            var acl = new FileInfo(FilePath).GetAccessControl(sections).GetSecurityDescriptorSddlForm(sections);
            Assert.Equal("D:PAI(A;;FA;;;SY)(A;;FA;;;BA)", acl);
        }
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
    public void A_partial_temp_file_beside_a_good_file_is_ignored_and_left_in_place()
    {
        SafeJsonFile.Write(FilePath, """{"v":1}""");
        var whole = File.ReadAllBytes(FilePath);
        File.WriteAllBytes(Temp, whole[..(whole.Length - 3)]);

        Assert.Equal(1, V(Read(out var source)));
        Assert.Equal(SafeJsonFile.Source.Current, source);
        Assert.True(File.Exists(Temp));
    }

    [Fact]
    public void A_partial_temp_file_with_no_file_is_a_first_write_that_never_landed_and_is_removed()
    {
        SafeJsonFile.Write(FilePath, """{"v":1}""");
        var whole = File.ReadAllBytes(FilePath);
        File.Delete(FilePath);
        File.WriteAllBytes(Temp, whole[..(whole.Length - 3)]);

        Assert.Null(SafeJsonFile.ReadText(FilePath));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void A_replace_stopped_between_its_steps_leaves_a_complete_temp_file_the_read_finishes()
    {
        TwoVersions();
        var next = Path.Combine(_dir, "next.json");
        SafeJsonFile.Write(next, """{"v":3}""");
        File.Move(next, Temp);
        // The File.Replace fallback, stopped after the target left and before the temp file took its name.
        Assert.Throws<IOException>(() => AtomicJsonFile.RenameOverOnWindows(Temp, FilePath,
            static (_, _) => false,
            static (_, _) => throw new UnauthorizedAccessException("held with delete sharing"),
            static (_, p) => { File.Delete(p); throw new IOException("stopped"); }));
        Assert.False(File.Exists(FilePath));

        Assert.Equal(3, V(Read(out var source)));
        Assert.Equal(SafeJsonFile.Source.Temp, source);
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

    // ── the last good copy is a hard link ───────────────────────────────

    private static readonly DateTime Old = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private sealed class Stopped : Exception;

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    /// <summary>Hard links fail for files in this test's folder, as on FAT or a share without links.</summary>
    private Restore FailLinks()
    {
        var step = SafeJsonFile.HardLinkStep;
        var dir = Path.GetFullPath(_dir);
        SafeJsonFile.HardLinkStep = (existing, link) =>
        {
            if (link.StartsWith(dir, StringComparison.Ordinal))
            {
                throw new IOException("injected: no hard links here");
            }
            step(existing, link);
        };
        return new Restore(() => SafeJsonFile.HardLinkStep = step);
    }

    /// <summary>Runs <paramref name="onStep"/> after each step of keeping a last good copy of a file in this test's folder.</summary>
    private Restore OnStep(Action<string, string> onStep)
    {
        var dir = Path.GetFullPath(_dir);
        SafeJsonFile.StepDone = (path, step) =>
        {
            if (Path.GetFullPath(path).StartsWith(dir, StringComparison.Ordinal))
            {
                onStep(path, step);
            }
        };
        return new Restore(() => SafeJsonFile.StepDone = null);
    }

    private static byte[] ReadAll(FileStream held)
    {
        using var copy = new MemoryStream();
        held.Position = 0;
        held.CopyTo(copy);
        return copy.ToArray();
    }

    private static FileStream Hold(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    [Fact]
    public void The_last_good_copy_is_the_replaced_file_itself_and_no_later_write_reaches_it()
    {
        SafeJsonFile.Write(FilePath, """{"v":1}""");
        File.SetLastWriteTimeUtc(FilePath, Old);
        var first = File.ReadAllBytes(FilePath);

        SafeJsonFile.Write(FilePath, """{"v":2}""");

        Assert.Equal(first, File.ReadAllBytes(LastGood));
        // A copy is a new file with a new write time; a link is the replaced file.
        Assert.Equal(Old, File.GetLastWriteTimeUtc(LastGood));
        Assert.False(SafeJsonFile.HasLoggedLinkFallback(FilePath));
        var second = File.ReadAllBytes(FilePath);
        using (var held = Hold(FilePath))
        {
            SafeJsonFile.Write(FilePath, """{"v":3}""");

            Assert.Equal(second, ReadAll(held));
            Assert.Equal(second, File.ReadAllBytes(LastGood));
        }
        Assert.Equal(3, V(Read(out _)));
        Assert.False(File.Exists(AtomicJsonFile.TempPathFor(LastGood)));
    }

    [Fact]
    public void Where_hard_links_fail_the_last_good_copy_is_a_full_copy_and_the_fallback_is_logged()
    {
        SafeJsonFile.Write(FilePath, """{"v":1}""");
        File.SetLastWriteTimeUtc(FilePath, Old);
        var first = File.ReadAllBytes(FilePath);

        using (FailLinks())
        {
            SafeJsonFile.Write(FilePath, """{"v":2}""");
        }

        Assert.Equal(first, File.ReadAllBytes(LastGood));
        Assert.NotEqual(Old, File.GetLastWriteTimeUtc(LastGood));
        Assert.True(SafeJsonFile.HasLoggedLinkFallback(FilePath));
        Assert.Equal(2, V(Read(out _)));
        Assert.False(File.Exists(AtomicJsonFile.TempPathFor(LastGood)));
    }

    [Fact]
    public void A_staging_file_left_linked_to_the_current_file_is_never_written_through()
    {
        SafeJsonFile.Write(FilePath, """{"v":1}""");
        File.SetLastWriteTimeUtc(FilePath, Old);
        var first = File.ReadAllBytes(FilePath);
        SafeJsonFile.HardLinkStep(Path.GetFullPath(FilePath), Path.GetFullPath(AtomicJsonFile.TempPathFor(LastGood)));

        using (var held = Hold(FilePath))
        {
            using (FailLinks())
            {
                SafeJsonFile.Write(FilePath, """{"v":2}""");
            }

            Assert.Equal(first, ReadAll(held));
            Assert.Equal(Old, File.GetLastWriteTimeUtc(held.SafeFileHandle));
        }
        Assert.Equal(first, File.ReadAllBytes(LastGood));
        Assert.Equal(2, V(Read(out _)));
    }

    [Theory]
    [InlineData("cleared", 1)]
    [InlineData("linked", 1)]
    [InlineData("kept", 2)]
    public void A_write_stopped_after_any_step_of_keeping_the_last_good_copy_leaves_the_file_and_a_good_copy(string stopAt, int lastGoodThen)
    {
        TwoVersions();
        var second = File.ReadAllBytes(FilePath);

        using (OnStep((_, step) => { if (step == stopAt) throw new Stopped(); }))
        {
            Assert.Throws<Stopped>(() => SafeJsonFile.Write(FilePath, """{"v":3}"""));
        }

        Assert.Equal(2, V(Read(out var source)));
        Assert.Equal(SafeJsonFile.Source.Current, source);
        Assert.True(SafeJsonFile.IsComplete(File.ReadAllBytes(LastGood), out var kept));
        Assert.Equal(lastGoodThen, V(Encoding.UTF8.GetString(kept)));

        SafeJsonFile.Write(FilePath, """{"v":3}""");

        Assert.Equal(3, V(Read(out _)));
        Assert.Equal(second, File.ReadAllBytes(LastGood));
        Assert.False(File.Exists(AtomicJsonFile.TempPathFor(LastGood)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_swap_is_finished_by_renaming_its_complete_temp_file_never_by_rewriting_it(bool damaged)
    {
        TwoVersions();
        var next = Path.Combine(_dir, "next.json");
        SafeJsonFile.Write(next, """{"v":3}""");
        File.Move(next, Temp);
        if (damaged)
        {
            File.WriteAllText(FilePath, "{ cut");
            File.SetLastWriteTimeUtc(FilePath, Old.AddDays(-1));
        }
        else
        {
            File.Delete(FilePath);
        }
        File.SetLastWriteTimeUtc(Temp, Old);

        Assert.Equal(3, V(Read(out var source)));
        Assert.Equal(SafeJsonFile.Source.Temp, source);
        // A rewrite stamps a new write time, and a stop inside it leaves a cut temp file and no file.
        Assert.Equal(Old, File.GetLastWriteTimeUtc(FilePath));
        Assert.False(File.Exists(Temp));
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
    public void A_stamped_app_save_that_fails_its_checksum_and_is_not_a_save_comes_back_from_its_last_good_copy()
    {
        var store = Store();
        store.Put("p1", "com.test.app", "save", 0, J("""{"fish":1}"""));
        store.Put("p1", "com.test.app", "save", 1, J("""{"fish":2}"""));
        var stamped = File.ReadAllText(SavePath);
        // Parses as an object under its old checksum, with no save in it.
        File.WriteAllText(SavePath, stamped[..(stamped.IndexOf(',') + 1)] + "\"x\":1}");

        var (revision, _, data) = Store().Get("p1", "com.test.app", "save");

        Assert.Equal(1, revision);
        Assert.Equal(1, data!.Value.GetProperty("fish").GetInt32());
        Assert.Empty(Store().MovedAsideKeys("p1"));
    }

    [Fact]
    public void An_app_save_an_older_build_deleted_stays_deleted_and_its_last_good_copy_is_removed()
    {
        var store = Store();
        store.Put("p1", "com.test.app", "save", 0, J("""{"fish":1}"""));
        store.Put("p1", "com.test.app", "save", 1, J("""{"fish":2}"""));
        store.Put("p1", "com.test.app", "kept", 0, J("""{"fish":9}"""));
        // An older build deletes only the save itself.
        File.Delete(SavePath);

        var bundle = Store().ReadProfile("p1");

        Assert.Equal(["kept"], bundle["com.test.app"].Keys);
        Assert.False(File.Exists(SafeJsonFile.LastGoodPathFor(SavePath)));
        Assert.Equal(0, Store().Get("p1", "com.test.app", "save").Revision);
    }

    [Fact]
    public void An_app_with_only_a_deleted_saves_last_good_copy_left_has_no_saves_and_the_copy_is_removed()
    {
        var store = Store();
        store.Put("p1", "com.test.app", "save", 0, J("1"));
        store.Put("p1", "com.test.app", "save", 1, J("2"));
        File.Delete(SavePath);

        Assert.Empty(Store().AppIdsFor("p1"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(SavePath)!));
    }

    [Fact]
    public void A_deleted_saves_last_good_copy_does_not_count_against_the_key_limit()
    {
        var store = Store();
        var dir = Path.GetDirectoryName(SavePath)!;
        for (var i = 0; i < AppDataStore.MaxKeysPerApp; i++)
        {
            store.Put("p1", "com.test.app", "k" + i, 0, J("1"));
        }
        // Each key a stray last good copy only, as an older build's delete leaves it.
        foreach (var file in Directory.GetFiles(dir, "*.json"))
        {
            File.Move(file, file + ".bak");
        }

        Store().Put("p1", "com.test.app", "fresh", 0, J("1"));

        Assert.True(File.Exists(Path.Combine(dir, "fresh.json")));
    }

    [Fact]
    public void A_save_a_stopped_first_write_left_in_its_temp_file_counts_against_the_key_limit()
    {
        var store = Store();
        var dir = Path.GetDirectoryName(SavePath)!;
        for (var i = 0; i < AppDataStore.MaxKeysPerApp; i++)
        {
            store.Put("p1", "com.test.app", "k" + i, 0, J("1"));
        }
        // Each key stopped before its first swap: the save is whole in the temp file and a read finishes it.
        foreach (var file in Directory.GetFiles(dir, "*.json"))
        {
            File.Move(file, AtomicJsonFile.TempPathFor(file));
        }

        var result = Store().Put("p1", "com.test.app", "fresh", 0, J("1"));

        Assert.Equal(AppDataStore.PutOutcome.TooManyKeys, result.Outcome);
    }

    [Fact]
    public void A_save_that_is_not_a_document_is_moved_aside_with_its_last_good_copy()
    {
        var store = Store();
        store.Put("p1", "com.test.app", "save", 0, J("1"));
        store.Put("p1", "com.test.app", "save", 1, J("2"));
        SafeJsonFile.Write(SavePath, """{"notAnAppSave":true}""");

        Assert.Equal(0, Store().Get("p1", "com.test.app", "save").Revision);

        Assert.False(File.Exists(SavePath));
        Assert.False(File.Exists(SafeJsonFile.LastGoodPathFor(SavePath)));
        Assert.Equal(0, Store().Get("p1", "com.test.app", "save").Revision);
    }

    [Fact]
    public void An_app_save_restored_from_its_last_good_copy_is_listed_as_a_restored_problem()
    {
        var store = Store();
        store.Put("p1", "com.test.app", "save", 0, J("""{"fish":1}"""));
        store.Put("p1", "com.test.app", "save", 1, J("""{"fish":2}"""));
        File.WriteAllText(SavePath, "{ cut");

        Store().Get("p1", "com.test.app", "save");

        var problem = Assert.Single(LoadProblems.Snapshot(), p => p.Path == SavePath);
        Assert.True(problem.Restored);
        Assert.Equal("com.test.app", problem.AppId);
        Assert.NotNull(problem.KeptPath);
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

    [Fact]
    public void A_restored_profile_list_drops_a_profile_whose_file_was_deleted_since()
    {
        var other = ProfileWithTwoVersions();
        string first;
        byte[] listed;
        var (store, profiles) = Boot();
        using (store)
        using (profiles)
        {
            first = profiles.ActiveProfileId;
            profiles.RenameProfile(other, "Renamed");
            listed = File.ReadAllBytes(ListPath);
            profiles.DeleteProfile(other);
        }
        // A last good copy one write older than the delete, as a stop between the two writes leaves it.
        File.WriteAllBytes(SafeJsonFile.LastGoodPathFor(ListPath), listed);
        File.WriteAllText(ListPath, "{ cut");

        var (store2, profiles2) = Boot();
        using var _ = store2;
        using var __ = profiles2;

        Assert.Equal([first], profiles2.GetManifest().Profiles.Select(p => p.Id));
    }

    [Fact]
    public void A_library_swap_leaves_no_last_good_copy_that_could_list_the_outgoing_library()
    {
        var other = ProfileWithTwoVersions();
        var (store, profiles) = Boot();
        using (store)
        using (profiles)
        {
            profiles.ReplaceLibrary([("cloud-1", "Incoming", new NexusSettings())]);

            // Before the next list write, which closing the manager makes, replaces it anyway.
            Assert.DoesNotContain(other, File.Exists(SafeJsonFile.LastGoodPathFor(ListPath)) ? File.ReadAllText(SafeJsonFile.LastGoodPathFor(ListPath)) : "");
        }

        Assert.Empty(Directory.GetFiles(_dir, $"profile-{other}.json*"));
        File.WriteAllText(ListPath, "{ cut");

        var (store2, profiles2) = Boot();
        using var _ = store2;
        using var __ = profiles2;
        Assert.Equal(["cloud-1"], profiles2.GetManifest().Profiles.Select(p => p.Id));
    }

    [Fact]
    public void An_edited_profile_file_leaks_no_checksum_into_settings_the_model_or_an_export()
    {
        var other = ProfileWithTwoVersions();
        File.WriteAllText(ProfileFile(other), File.ReadAllText(ProfileFile(other)).Replace("0.75", "0.5"));
        var (store, profiles) = Boot();
        using var _ = store;
        using var __ = profiles;

        profiles.SwitchProfile(other);
        store.TryFlushNow();

        Assert.Equal(0.5f, store.Load().Lighting.GlobalBrightness);
        Assert.False(store.Load().ExtensionData?.ContainsKey("nexusChecksum") ?? false);
        Assert.DoesNotContain("nexusChecksum", File.ReadAllText(SettingsPath));
        Assert.DoesNotContain("nexusChecksum", profiles.ExportProfileJson(other)!);
    }

    [Fact]
    public void A_missing_profile_list_comes_back_from_its_last_good_copy_with_names_and_order_and_the_copy_stays()
    {
        var other = ProfileWithTwoVersions();
        List<string> order;
        var (store, profiles) = Boot();
        using (store)
        using (profiles)
        {
            profiles.RenameProfile(other, "Renamed");
            profiles.RenameProfile(profiles.ActiveProfileId, "First");
            order = profiles.GetManifest().Profiles.Select(p => p.Id).ToList();
        }
        File.Delete(ListPath);

        var (store2, profiles2) = Boot();
        using var _ = store2;
        using var __ = profiles2;

        // A last good copy can name the profile active one switch ago, so the live state gets a profile after these.
        Assert.Equal(order, profiles2.GetManifest().Profiles.Select(p => p.Id).Take(order.Count));
        Assert.Equal("Renamed", profiles2.GetManifest().Profiles.Single(p => p.Id == other).Name);
        Assert.True(File.Exists(SafeJsonFile.LastGoodPathFor(ListPath)));
    }

    [Fact]
    public void A_profile_list_finished_from_its_temp_file_keeps_its_active_profile_and_writes_its_file()
    {
        ProfileWithTwoVersions();
        string third;
        var (store, profiles) = Boot();
        using (store)
        using (profiles)
        {
            third = profiles.CreateProfile("Third").Id;
            profiles.SwitchProfile(third);
        }
        // A stop after the list naming the new active profile was written and before its own file landed.
        File.Move(ListPath, AtomicJsonFile.TempPathFor(ListPath));
        SafeJsonFile.Delete(ProfileFile(third));

        var (store2, profiles2) = Boot();
        using var _ = store2;
        using var __ = profiles2;

        Assert.Equal(third, profiles2.ActiveProfileId);
        Assert.Contains(third, profiles2.GetManifest().Profiles.Select(p => p.Id));
        Assert.True(File.Exists(ProfileFile(third)));
    }

    /// <summary>Held without delete or write sharing, as a backup agent or a scanner can hold it.</summary>
    private static FileStream HoldLocked(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read);

    private static void AssertOlderCompleteCopy(byte[] before, string lastGood)
    {
        var after = File.ReadAllBytes(lastGood);
        Assert.Equal(before, after);
        Assert.True(SafeJsonFile.IsComplete(after, out _, out var edited));
        Assert.False(edited);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_failed_refresh_of_the_last_good_copy_is_logged_again_after_a_refresh_lands(bool failLinks)
    {
        TwoVersions();
        // A folder in its place refuses the link and the copy alike, on every OS.
        File.Delete(LastGood);
        Directory.CreateDirectory(LastGood);
        using (failLinks ? FailLinks() : null)
        {
            SafeJsonFile.Write(FilePath, """{"v":3}""");

            Assert.True(SafeJsonFile.HasLoggedNotKept(FilePath));
            Assert.Equal(3, V(Read(out _)));

            Directory.Delete(LastGood);
            SafeJsonFile.Write(FilePath, """{"v":4}""");
        }

        Assert.False(SafeJsonFile.HasLoggedNotKept(FilePath));
        Assert.True(SafeJsonFile.IsComplete(File.ReadAllBytes(LastGood), out var kept));
        Assert.Equal(3, V(Encoding.UTF8.GetString(kept)));
    }

    [WindowsOnlyFact]
    public void A_list_write_lands_while_its_last_good_copy_is_held_open_and_the_older_copy_stays()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var other = ProfileWithTwoVersions();
        var lastGood = SafeJsonFile.LastGoodPathFor(ListPath);
        var (store, profiles) = Boot();
        using (store)
        using (profiles)
        {
            var before = File.ReadAllBytes(lastGood);
            using (HoldLocked(lastGood))
            {
                profiles.RenameProfile(other, "Renamed");

                Assert.Contains("Renamed", Encoding.UTF8.GetString(SafeJsonFile.ReadBytes(ListPath)!));
                AssertOlderCompleteCopy(before, lastGood);
            }
        }
    }

    [WindowsOnlyFact]
    public void An_app_save_lands_while_its_last_good_copy_is_held_open_by_link_or_by_copy()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        foreach (var failLinks in new[] { false, true })
        {
            var appId = failLinks ? "com.test.copy" : "com.test.link";
            var store = Store();
            store.Put("p1", appId, "save", 0, J("""{"fish":1}"""));
            store.Put("p1", appId, "save", 1, J("""{"fish":2}"""));
            var lastGood = SafeJsonFile.LastGoodPathFor(Path.Combine(_dir, "profiles", "p1", appId, "save.json"));
            var before = File.ReadAllBytes(lastGood);

            using (failLinks ? FailLinks() : null)
            using (HoldLocked(lastGood))
            {
                Assert.Equal(AppDataStore.PutOutcome.Ok, store.Put("p1", appId, "save", 2, J("""{"fish":3}""")).Outcome);

                AssertOlderCompleteCopy(before, lastGood);
            }
            var (revision, _, data) = Store().Get("p1", appId, "save");
            Assert.Equal(3, revision);
            Assert.Equal(3, data!.Value.GetProperty("fish").GetInt32());
        }
    }

    [WindowsOnlyFact]
    public void A_library_swap_finishes_when_the_outgoing_lists_last_good_copy_is_held_open()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        ProfileWithTwoVersions();
        FileStream? held = null;
        var list = Path.GetFullPath(ListPath);
        var (store, profiles) = Boot();
        using (store)
        using (profiles)
        // Held without delete sharing from the moment each list write keeps its last good copy until the next one starts.
        using (OnStep((path, step) =>
        {
            if (Path.GetFullPath(path) != list)
            {
                return;
            }
            held?.Dispose();
            held = step == "kept" ? new FileStream(SafeJsonFile.LastGoodPathFor(list), FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null;
        }))
        {
            profiles.ReplaceLibrary([("cloud-1", "Incoming", new NexusSettings())]);
            Assert.Equal(["cloud-1"], profiles.GetManifest().Profiles.Select(p => p.Id));
            held?.Dispose();
        }
    }
}
