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
        Assert.True(cam.Item.CanToggleStartup);
        Assert.True(cam.Item.CanUninstall);
        Assert.Equal(2, cam.Entries.Count);
    }

    [Fact]
    public void Startup_entry_with_no_program_is_an_orphan_with_a_signer_and_exe_key()
    {
        var groups = ScanGrouper.Group(ScanFixtures.Sample(), ScanFixtures.SamplePlatform());
        var qos = Find(groups, "|qos.exe");

        Assert.True(qos.Item.Orphan);
        Assert.Equal(ScanSignStates.Unsigned, qos.Item.SignState);
        Assert.False(qos.Item.CanUninstall);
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
        Assert.False(nexus.Item.CanToggleStartup);
        Assert.False(nexus.Item.CanUninstall);
        Assert.DoesNotContain(groups, g => g.Item.Key.EndsWith("|nexus.exe", System.StringComparison.Ordinal));
    }

    [Fact]
    public void Microsoft_programs_are_protected_and_windows_directory_entries_are_skipped()
    {
        var groups = ScanGrouper.Group(ScanFixtures.Sample(), ScanFixtures.SamplePlatform());

        Assert.True(Find(groups, "microsoft|microsoft edge").Protected);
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
}
