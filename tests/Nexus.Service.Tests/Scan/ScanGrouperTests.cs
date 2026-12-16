using System.Linq;
using Nexus.Service.Scan;
using Xunit;

namespace Nexus.Service.Tests.Scan;

public sealed class ScanGrouperTests
{
    private static ScanGroup Find(System.Collections.Generic.List<ScanGroup> groups, string key) =>
        groups.Single(g => g.Item.Key == key);

    [Fact]
    public void Ties_services_tasks_and_processes_to_the_installed_program()
    {
        var platform = ScanFixtures.SamplePlatform();
        var groups = ScanGrouper.Group(ScanFixtures.Sample(), platform);

        var cam = Find(groups, "nzxt|nzxt cam");
        Assert.Contains(ScanKinds.App, cam.Item.Kinds);
        Assert.Contains(ScanKinds.Service, cam.Item.Kinds);
        Assert.Contains(ScanKinds.Task, cam.Item.Kinds);
        Assert.Contains(ScanKinds.Process, cam.Item.Kinds);
        Assert.Equal(ScanKinds.App, cam.Item.PrimaryKind);
        Assert.True(cam.Item.RunsAsSystem);
        Assert.True(cam.Item.StartupEnabled);
        Assert.Equal(40, cam.Item.MemMb);
        Assert.Equal(ScanSignStates.Signed, cam.Item.SignState);
        Assert.False(cam.Item.Orphan);
        Assert.True(cam.Item.HasStartupEntries);
        Assert.True(cam.Item.HasUninstaller);
        Assert.True(cam.Item.HasRunning);
        Assert.Equal(2, cam.Entries.Count);
    }

    [Fact]
    public void Startup_entry_with_no_program_is_an_orphan_with_a_signer_and_exe_key()
    {
        var groups = ScanGrouper.Group(ScanFixtures.Sample(), ScanFixtures.SamplePlatform());
        var qos = Find(groups, "|qos.exe");

        Assert.True(qos.Item.Orphan);
        Assert.Equal(ScanSignStates.Unsigned, qos.Item.SignState);
        Assert.False(qos.Item.HasUninstaller);
        Assert.Null(qos.Item.LocalClass);
    }

    [Fact]
    public void Entry_pointing_at_a_missing_file_is_flagged_missing()
    {
        var groups = ScanGrouper.Group(ScanFixtures.Sample(), ScanFixtures.SamplePlatform());

        Assert.True(Find(groups, "|gone.exe").Item.MissingFile);
        Assert.False(Find(groups, "nzxt|nzxt cam").Item.MissingFile);
    }

    [Fact]
    public void User_authored_scripts_and_tasks_are_classified_yours_and_never_orphans()
    {
        var groups = ScanGrouper.Group(ScanFixtures.Sample(), ScanFixtures.SamplePlatform());
        var yours = groups.Where(g => g.Item.LocalClass == ScanLocalClass.Yours).ToList();

        Assert.Equal(2, yours.Count);
        Assert.All(yours, g => Assert.False(g.Item.Orphan));
    }

    [Fact]
    public void Nexus_own_entries_are_classified_nexus_and_protected()
    {
        var groups = ScanGrouper.Group(ScanFixtures.Sample(), ScanFixtures.SamplePlatform());
        var nexus = Find(groups, ScanKey.ForProgram("Nexus", "Nexus version 3.1.14"));

        Assert.Equal(ScanLocalClass.Nexus, nexus.Item.LocalClass);
        Assert.True(nexus.Protected);
        Assert.True(nexus.IsNexus);
        Assert.DoesNotContain(groups, g => g.Item.Key.EndsWith("|nexus.exe", System.StringComparison.Ordinal));
    }

    [Fact]
    public void Microsoft_programs_are_protected_and_windows_directory_entries_are_skipped()
    {
        var groups = ScanGrouper.Group(ScanFixtures.Sample(), ScanFixtures.SamplePlatform());

        Assert.True(Find(groups, "microsoft|microsoft edge").IsMicrosoft);
        Assert.DoesNotContain(groups, g => g.Item.Name.Contains("Windows Thing", System.StringComparison.Ordinal));
    }

    [Fact]
    public void Running_process_with_no_owner_becomes_a_process_item()
    {
        var groups = ScanGrouper.Group(ScanFixtures.Sample(), ScanFixtures.SamplePlatform());
        var portable = Find(groups, "|portable.exe");

        Assert.Equal(ScanKinds.Process, portable.Item.PrimaryKind);
        Assert.False(portable.Item.Orphan);
        Assert.False(portable.Item.StartupEnabled);
        Assert.Equal("service", portable.Item.Parent);
    }

    [Fact]
    public void Disabled_startup_entries_report_startup_off()
    {
        var inv = ScanFixtures.Sample();
        inv.Runs.Clear();
        inv.Tasks.Clear();
        inv.Services.RemoveAll(s => s.Name != "CAMService");
        inv.Services[0] = inv.Services[0] with { Enabled = false };

        var cam = Find(ScanGrouper.Group(inv, ScanFixtures.SamplePlatform()), "nzxt|nzxt cam");

        Assert.False(cam.Item.StartupEnabled);
        Assert.All(cam.Item.Sources.Where(s => s.Kind == ScanSourceKinds.Service), s => Assert.False(s.Enabled));
    }

    [Theory]
    [InlineData(@"C:\Program Files\NZXT CAM", "nzxt cam")]
    [InlineData(@"C:\Program Files (x86)\Microsoft\Edge\Application", "microsoft edge")]
    [InlineData(@"D:\SteamLibrary\steamapps\common\Hades II\x64", "hades ii")]
    [InlineData(@"C:\Windows\System32", "#windows")]
    [InlineData(@"C:\Users\alice\AppData\Local\Programs\Foo\bin", "foo")]
    public void Folder_key_names_the_vendor_or_product_folder(string dir, string expected) =>
        Assert.Equal(expected, ScanPaths.FolderKey(dir));

    [Theory]
    [InlineData(@"""C:\Program Files\A B\x.exe"" -k run", @"C:\Program Files\A B\x.exe")]
    [InlineData(@"C:\Program Files\A B\x.exe -k run", @"C:\Program Files\A B\x.exe")]
    [InlineData(@"powershell.exe -File C:\s\clean.ps1", @"C:\s\clean.ps1")]
    [InlineData(@"cmd.exe /c C:\s\run.bat", @"C:\s\run.bat")]
    public void Effective_target_follows_interpreters_to_the_script(string command, string expected) =>
        Assert.Equal(expected, ScanPaths.EffectiveTarget(command));

    [Fact]
    public void Inline_interpreter_command_has_no_target() =>
        Assert.Null(ScanPaths.EffectiveTarget("powershell.exe", "-Command Get-Date"));

    private static ScanInventory WithTasks(params ScanTaskEntry[] tasks)
    {
        var inv = ScanFixtures.Sample();
        foreach (var t in tasks)
        {
            inv.Tasks.Add(t);
        }
        return inv;
    }

    private const string Sid = "S-1-5-21-1-2-3-1001";
    private const string SoftLandingUser = @"\SoftLanding\" + Sid + @"\";
    private const string ComHandler = "comhandler:{11111111-2222-3333-4444-555555555555}";

    private static ScanTaskEntry WindowsTask(string name, string sid = Sid) => new(@"\SoftLanding\" + sid + @"\" + name, "", ComHandler, "", true, false);

    [Theory]
    [InlineData("ActionCenterDeferralTask-{455759c4-7e51-439f-8b1a-49e6f2d9bbec}", "actioncenterdeferraltask")]
    [InlineData("ActionCenterRefreshForExpirationTask-{e235e0b4-5e07-406e-86f8-90acbd1bf528}", "actioncenterrefreshforexpirationtask")]
    [InlineData("SoftLandingDeferralTask-{faeab878-8b20-4d73-93ae-b16db449fd7c}", "softlandingdeferraltask")]
    [InlineData("SoftLandingRefreshForExpirationTask-{ae98db66-6b0a-4f39-82df-965eb66829f5}", "softlandingrefreshforexpirationtask")]
    public void Windows_soft_landing_tasks_are_not_orphans_and_key_by_path_without_the_guid(string task, string expected)
    {
        var item = ScanGrouper.Group(WithTasks(WindowsTask(task)), ScanFixtures.SamplePlatform())
            .Single(g => g.Item.Key.StartsWith("wintask:", System.StringComparison.Ordinal)).Item;

        Assert.Equal(@"wintask:\softlanding\" + Sid.ToLowerInvariant() + @"\" + expected, item.Key);
        Assert.True(item.IsMicrosoft);
        Assert.False(item.Orphan);
        Assert.False(ScanMerge.IsFlagged(item, false));
    }

    [Fact]
    public void A_task_recreated_under_a_new_guid_keeps_one_identity_and_two_users_stay_two_items()
    {
        var keys = ScanGrouper.Group(
                WithTasks(
                    WindowsTask("SoftLandingDeferralTask-{faeab878-8b20-4d73-93ae-b16db449fd7c}"),
                    WindowsTask("SoftLandingDeferralTask-{ae98db66-6b0a-4f39-82df-965eb66829f5}"),
                    WindowsTask("SoftLandingDeferralTask-{ae98db66-6b0a-4f39-82df-965eb66829f5}", "S-1-5-21-1-2-3-1002")),
                ScanFixtures.SamplePlatform())
            .Where(g => g.Item.Key.StartsWith("wintask:", System.StringComparison.Ordinal)).ToList();

        Assert.Equal(2, keys.Count);
        Assert.Contains(keys, g => g.Entries.Count == 2);
        Assert.Equal(2, keys.Select(g => g.Item.Key).Distinct().Count());
    }

    [Theory]
    [InlineData(@"\SoftLandingX\S-1-5-21-1-2-3-1001\Task", "", ComHandler)]
    [InlineData(@"\Vendor\SoftLanding\S-1-5-21-1-2-3-1001\Task", "", ComHandler)]
    [InlineData(@"\SoftLanding\S-1-5-21-1-2-3-1001\Task", "", @"""C:\Program Files\Vendor\x.exe""")]
    [InlineData(@"\SoftLanding\S-1-5-21-1-2-3-1001\Task", "Vendor Inc", ComHandler)]
    [InlineData(@"\SoftLanding\NotASid\Task", "", ComHandler)]
    [InlineData(@"\SoftLanding\S-1-5-21-1-2-3-1001\Deeper\Task", "", ComHandler)]
    [InlineData(@"\SoftLanding\Task", "", ComHandler)]
    public void Look_alike_task_shapes_are_not_windows_owned(string path, string author, string command) =>
        Assert.Null(ScanGrouper.WindowsTaskKey(new ScanTaskEntry(path, author, command, "", true, false)));

    [Fact]
    public void An_unsigned_system_exe_task_under_soft_landing_is_flagged_and_can_still_be_disabled()
    {
        var platform = ScanFixtures.SamplePlatform();
        platform.Signers[@"C:\Program Files\Evil\up.exe"] = new ScanSignerInfo(ScanSignStates.Unsigned, null);
        platform.Existing.Add(@"C:\Program Files\Evil\up.exe");
        var inv = WithTasks(new ScanTaskEntry(SoftLandingUser + "Updater", "", @"""C:\Program Files\Evil\up.exe""", "", true, true));
        var item = ScanGrouper.Group(inv, platform).Single(g => g.Item.Key == "|up.exe").Item;

        Assert.False(item.IsMicrosoft);
        Assert.Equal(ScanSignStates.Unsigned, item.SignState);
        Assert.True(ScanMerge.IsFlagged(item, false));
        item.Ai = new ScanAi { What = "x", Category = "optional" };
        ScanPolicy.ApplyCapabilities(item, false);
        Assert.True(item.CanDisableStartup);
    }

    [Fact]
    public void A_third_party_root_task_named_like_a_windows_task_stays_an_orphan_and_does_not_merge()
    {
        const string name = "ActionCenterDeferralTask-{455759c4-7e51-439f-8b1a-49e6f2d9bbec}";
        var inv = WithTasks(WindowsTask(name), new ScanTaskEntry(@"\" + name, "Vendor Inc", @"""C:\Program Files\OldVendor\upd.exe""", "", true, false));
        var groups = ScanGrouper.Group(inv, ScanFixtures.SamplePlatform());

        var windows = groups.Single(g => g.Item.Key.StartsWith("wintask:", System.StringComparison.Ordinal)).Item;
        var vendor = groups.Single(g => g.Item.Key == "|upd.exe").Item;
        Assert.True(windows.IsMicrosoft);
        Assert.False(windows.Orphan);
        Assert.False(vendor.IsMicrosoft);
        Assert.True(vendor.Orphan);
        Assert.True(ScanMerge.IsFlagged(vendor, false));
    }

    [Fact]
    public void A_third_party_label_keyed_task_with_a_guid_keeps_its_full_name_and_key()
    {
        const string name = "VendorSync-{455759c4-7e51-439f-8b1a-49e6f2d9bbec}";
        var inv = WithTasks(new ScanTaskEntry(@"\Vendor\" + name, "", ComHandler, "", true, false));
        var item = ScanGrouper.Group(inv, ScanFixtures.SamplePlatform()).Single(g => g.Item.Name == name).Item;

        Assert.Equal(ScanKey.ForUnowned(null, name, name), item.Key);
        Assert.True(item.Orphan);
        Assert.True(ScanMerge.IsFlagged(item, false));
    }

    [Fact]
    public void A_colliding_third_party_key_does_not_hand_microsoft_status_to_the_third_party_item()
    {
        var inv = WithTasks(
            new ScanTaskEntry(@"\Microsoft\Windows\Foo\Clash", "", ComHandler, "", true, false),
            new ScanTaskEntry(@"\Clash", "Vendor Inc", ComHandler, "", true, false));
        var groups = ScanGrouper.Group(inv, ScanFixtures.SamplePlatform());

        var third = groups.Single(g => g.Item.Key == "|clash").Item;
        Assert.False(third.IsMicrosoft);
        Assert.True(third.Orphan);
        Assert.Contains(groups, g => g.Item.IsMicrosoft && g.Item.Key.StartsWith("mstask:", System.StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Task-{455759c4-7e51-439f-8b1a-49e6f2d9bbec}", "Task")]
    [InlineData("Task{455759c4-7e51-439f-8b1a-49e6f2d9bbec}", "Task")]
    [InlineData("{455759c4-7e51-439f-8b1a-49e6f2d9bbec}", "{455759c4-7e51-439f-8b1a-49e6f2d9bbec}")]
    [InlineData("Plain", "Plain")]
    public void Instance_guid_suffix_is_dropped_only_when_a_name_remains(string name, string expected) =>
        Assert.Equal(expected, ScanGrouper.StripInstanceGuid(name));
}
