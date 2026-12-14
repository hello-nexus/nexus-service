using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp.Tools;
using Nexus.Service.Monitoring.History;
using Nexus.Service.Scan;
using Xunit;

namespace Nexus.Service.Tests.Scan;

public sealed class ScanSecurityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-scan-" + Guid.NewGuid().ToString("N"));
    private long _clock = 9_000_000;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static ScanItem Item(string category, params string[] kinds)
    {
        var item = new ScanItem { Key = "k", Name = "App", Ai = new ScanAi { Category = category }, HasStartupEntries = kinds.Length > 0 };
        item.StartupEntryKinds.AddRange(kinds);
        return item;
    }

    [Theory]
    [InlineData("bloat", "service", true)]
    [InlineData("optional", "service", true)]
    [InlineData("suspicious", "task", true)]
    [InlineData("useful", "service", false)]
    [InlineData("useful", "run-machine", false)]
    [InlineData("unknown", "task", false)]
    [InlineData("useful", "run-user", true)]
    [InlineData("useful", "startup-folder-user", true)]
    [InlineData("driver-hardware", "run-machine", true)]
    [InlineData("driver-hardware", "task", true)]
    [InlineData("driver-hardware", "service", false)]
    public void Machine_level_entries_need_a_dispensable_category_and_a_drivers_services_are_never_touched(string category, string kind, bool allowed) =>
        Assert.Equal(allowed, ScanPolicy.EntryAllowed(Item(category, kind), kind));

    [Fact]
    public void Security_software_keeps_its_machine_entries_but_the_users_run_entries_stay_the_users_call()
    {
        var item = Item("bloat", "service", "run-machine", "task", "run-user");
        item.IsSecurity = true;
        item.HasUninstaller = item.HasStoreApp = item.HasRunning = true;

        Assert.False(ScanPolicy.EntryAllowed(item, "service"));
        Assert.False(ScanPolicy.EntryAllowed(item, "run-machine"));
        Assert.False(ScanPolicy.EntryAllowed(item, "task"));
        Assert.True(ScanPolicy.EntryAllowed(item, "run-user"));
        ScanPolicy.ApplyCapabilities(item, false);
        Assert.True(item.CanDisableStartup);
        Assert.False(item.CanUninstall || item.CanStop || item.CanRemoveStoreApp);
    }

    [Fact]
    public void A_driver_category_blocks_uninstall_remove_and_stop_but_not_its_tray_helper()
    {
        var item = Item("driver-hardware", "run-machine");
        item.HasUninstaller = item.HasStoreApp = item.HasRunning = true;

        ScanPolicy.ApplyCapabilities(item, false);

        Assert.False(item.CanUninstall || item.CanRemoveStoreApp || item.CanStop);
        Assert.True(item.CanDisableStartup);
    }

    [Fact]
    public void Windows_components_are_disable_only_and_only_when_the_ai_calls_them_bloat()
    {
        var promo = Item("bloat", "task");
        promo.IsMicrosoft = true;
        promo.HasRunning = promo.HasUninstaller = true;
        ScanPolicy.ApplyCapabilities(promo, false);
        Assert.True(promo.CanDisableStartup);
        Assert.False(promo.CanUninstall || promo.CanStop);

        var useful = Item("useful", "task");
        useful.IsMicrosoft = true;
        ScanPolicy.ApplyCapabilities(useful, false);
        Assert.False(useful.CanDisableStartup);
    }

    [Theory]
    [InlineData("Kaspersky Lab", true)]
    [InlineData("Bitdefender SRL", true)]
    [InlineData("CrowdStrike, Inc.", true)]
    [InlineData("NordVPN S.A.", true)]
    [InlineData("Veeam Software", true)]
    [InlineData("Avira Operations GmbH", true)]
    [InlineData("Cybereason Inc.", true)]
    [InlineData("Huntress Labs", true)]
    [InlineData("Check Point Software Technologies", true)]
    [InlineData("VIPRE Security", true)]
    [InlineData("Elastic N.V.", true)]
    [InlineData("Rapid7 LLC", true)]
    [InlineData("Tanium Inc.", true)]
    [InlineData("WithSecure Oyj", true)]
    [InlineData("F-Secure Corporation", true)]
    [InlineData("Palo Alto Networks", true)]
    [InlineData("Fortinet Inc", true)]
    [InlineData("Xcitium", true)]
    [InlineData("WatchGuard Technologies", true)]
    [InlineData("Proton AG", true)]
    [InlineData("Valve Corporation", false)]
    [InlineData("Avastar Games", false)]
    public void Security_vendor_list_matches_whole_words(string publisher, bool expected) =>
        Assert.Equal(expected, ScanSecurityVendors.IsSecurityVendor(publisher, null, null));

    [Fact]
    public void The_signer_is_matched_first_and_names_and_service_names_only_when_there_is_no_signer()
    {
        Assert.True(ScanSecurityVendors.IsSecurityVendor("Unknown", "Sophos Limited", "Helper"));
        Assert.False(ScanSecurityVendors.IsSecurityVendor("Unknown", "Contoso Ltd", "Sophos Helper"));
        Assert.True(ScanSecurityVendors.IsSecurityVendor("Unknown", null, "Sophos Helper"));
        Assert.True(ScanSecurityVendors.IsSecurityVendor(null, null, "Tunnel", "WireGuardTunnel$office"));
        Assert.True(ScanSecurityVendors.IsSecurityVendor(null, "", "Tunnel", "OpenVPNService"));
        Assert.False(ScanSecurityVendors.IsSecurityVendor(null, "Contoso Ltd", "Tunnel", "WireGuardTunnel$office"));
        Assert.False(ScanSecurityVendors.IsSecurityVendor(null, null, "Notepad", "Spooler"));
    }

    [Fact]
    public void Windows_promo_tasks_never_attach_to_a_third_party_product_with_a_similar_name()
    {
        var platform = ScanFixtures.SamplePlatform();
        var inv = new ScanInventory
        {
            WindowsDir = ScanFixtures.Windows,
            Programs = { new ScanProgram("SoftLanding Tools", "Contoso", @"C:\Program Files\SoftLanding", null, null, false) { FromMachine = true } },
            Tasks = { new ScanTaskEntry(@"\Microsoft\Windows\SoftLanding\SoftLandingCreativeManagementTask", "Microsoft Corporation", "comhandler:{AAAA}", "", true, false) },
        };

        var groups = ScanGrouper.Group(inv, platform);

        Assert.Equal(2, groups.Count);
        var tools = groups.Single(g => g.Item.Name == "SoftLanding Tools");
        Assert.DoesNotContain(tools.Entries, e => e.Kind == "task");
        Assert.True(groups.Single(g => g.Item.Name != "SoftLanding Tools").IsMicrosoft);
    }

    [Fact]
    public async Task A_tracked_uninstaller_blocks_a_second_one_until_its_process_exits()
    {
        var platform = ScanFixtures.SamplePlatform();
        platform.UninstallerPid = 4321;
        platform.RunningPids.Add(4321);
        var store = new ScanFindingsStore(Path.Combine(_dir, "u.json"));
        var service = ScanFixtures.NewService(platform, store, null, () => Interlocked.Add(ref _clock, 10));
        service.Start();
        await service.Current!;

        var first = await service.UninstallAsync("nzxt|nzxt cam", CancellationToken.None);
        var blocked = await service.UninstallAsync("nzxt|nzxt cam", CancellationToken.None);
        platform.RunningPids.Remove(4321);
        var after = await service.UninstallAsync("nzxt|nzxt cam", CancellationToken.None);

        Assert.False(first.Error);
        Assert.Equal(ScanCodes.UninstallerRunning, blocked.Code);
        Assert.False(after.Error);
        Assert.Equal(2, platform.Launched.Count);
    }

    [Fact]
    public async Task When_the_corrupt_findings_cannot_be_set_aside_destructive_actions_are_refused_with_a_code()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "scan-findings.json");
        File.WriteAllText(path, "not json");
        var store = new ScanFindingsStore(path, (_, _) => throw new IOException("locked"));
        var service = ScanFixtures.NewService(ScanFixtures.SamplePlatform(), store, null, () => Interlocked.Add(ref _clock, 10));

        Assert.True(store.Unavailable);
        Assert.Equal(ScanCodes.StoreUnavailable, (await service.SetStartupAsync("k", false, CancellationToken.None)).Code);
        Assert.Equal(ScanCodes.StoreUnavailable, (await service.UninstallAsync("k", CancellationToken.None)).Code);
        Assert.Equal(ScanCodes.StoreUnavailable, service.StartCleanup(new ScanCleanupBody { Actions = new() { new ScanCleanupAction { Key = "k", Action = ScanActions.Stop } } }).Code);
        store.Update(f => f.Items.Add(new ScanItem { Key = "x|x" }));
        Assert.Equal("not json", File.ReadAllText(path));
    }

    [Fact]
    public void Grouper_flags_security_vendors_protected_services_and_driver_packages()
    {
        var platform = ScanFixtures.SamplePlatform();
        var inv = ScanFixtures.Sample();
        inv.Programs.Add(new ScanProgram("Kaspersky Total", "Kaspersky Lab", @"C:\Program Files\Kaspersky", null, null, false) { FromMachine = true });
        inv.Programs.Add(new ScanProgram("Windows Driver Package - Contoso (WinUSB)", "Contoso", null, @"C:\Windows\System32\DrvInst.exe /u x", null, false) { FromMachine = true });
        inv.Programs.Add(new ScanProgram("Realtek Audio Console", "Realtek Semiconductor", @"C:\Program Files\Realtek", null, null, false) { FromMachine = true });
        inv.Services.Add(new ScanServiceEntry("RtkAudio", "Realtek Audio", @"""C:\Program Files\Realtek\rtk.exe""", true, true));
        inv.Services.Add(new ScanServiceEntry("Shield", "Shield", @"""C:\Program Files\Qos\shield.exe""", true, true, LaunchProtected: true));

        var groups = ScanGrouper.Group(inv, platform);

        Assert.True(groups.Single(g => g.Item.Name == "Kaspersky Total").Item.IsSecurity);
        Assert.True(groups.Single(g => g.Item.Name.StartsWith("Windows Driver Package", StringComparison.Ordinal)).Item.IsDriver);
        Assert.True(groups.Single(g => g.Item.Name == "Realtek Audio Console").Item.IsDriver);
        Assert.True(groups.Single(g => g.Item.ExeName == "shield.exe").Item.IsSecurity);
        Assert.False(groups.Single(g => g.Item.Key == "nzxt|nzxt cam").Item.IsSecurity);
    }

    [Fact]
    public void Merged_groups_keep_every_protective_flag_and_the_strongest_local_class()
    {
        var a = new ScanGroup(new ScanItem { Key = "k", LocalClass = ScanLocalClass.Yours });
        var b = new ScanGroup(new ScanItem { Key = "k", LocalClass = ScanLocalClass.Nexus, IsDriver = true, IsMicrosoft = true, IsSecurity = true, UserScoped = true }) { IsNexus = true, IsMicrosoft = true };

        ScanGrouper.MergeInto(a, b);

        Assert.Equal(ScanLocalClass.Nexus, a.Item.LocalClass);
        Assert.True(a.IsNexus && a.IsMicrosoft && a.Protected);
        Assert.True(a.Item.IsDriver && a.Item.IsMicrosoft && a.Item.IsSecurity && a.Item.UserScoped);
        var c = new ScanGroup(new ScanItem { Key = "k" });
        ScanGrouper.MergeInto(c, new ScanGroup(new ScanItem { Key = "k", LocalClass = ScanLocalClass.Yours }));
        Assert.Equal(ScanLocalClass.Yours, c.Item.LocalClass);
    }

    [Fact]
    public void Stop_targets_are_the_registered_images_and_their_folder_neighbors_in_the_users_session_only()
    {
        var platform = ScanFixtures.SamplePlatform();
        var inv = ScanFixtures.Sample();
        inv.Processes.Clear();
        inv.Processes.Add(new ScanProcessEntry(10, 4, "service", @"C:\Program Files\NZXT CAM\service.exe", 40, 111));
        inv.Processes.Add(new ScanProcessEntry(12, 4, "tray", @"C:\Program Files\NZXT CAM\tray.exe", 5, 112));
        inv.Processes.Add(new ScanProcessEntry(13, 4, "deep", @"C:\Program Files\NZXT CAM\sub\deep.exe", 5, 113));
        inv.Processes.Add(new ScanProcessEntry(14, 4, "other", @"C:\Program Files\NZXT CAM\service.exe", 5, 0));
        inv.Processes.Add(new ScanProcessEntry(15, 4, "svc2", @"C:\Program Files\NZXT CAM\service.exe", 5, 115, InUserSession: false));

        var cam = ScanGrouper.Group(inv, platform).Single(g => g.Item.Key == "nzxt|nzxt cam");

        Assert.Equal(new[] { 10, 12 }, cam.StopTargets.Select(t => t.Pid).OrderBy(p => p).ToArray());
        Assert.All(cam.StopTargets, t => Assert.NotEqual(0, t.StartTicks));
    }

    [Fact]
    public void A_folder_with_no_registered_exe_or_a_generic_library_claims_nothing()
    {
        var platform = new FakeScanPlatform();
        var inv = new ScanInventory
        {
            WindowsDir = ScanFixtures.Windows,
            Programs = { new ScanProgram("Cool Game", "Studio", @"D:\Games", null, null, false) { FromMachine = true } },
            Processes = { new ScanProcessEntry(20, 4, "launcher", @"D:\Games\launcher.exe", 90, 500) },
        };

        var game = ScanGrouper.Group(inv, platform).Single(g => g.Item.Name == "Cool Game");

        Assert.Empty(game.StopTargets);
        Assert.True(ScanPaths.IsGenericFolder(@"D:\Games"));
        Assert.True(ScanPaths.IsGenericFolder(@"D:\"));
        Assert.True(ScanPaths.IsGenericFolder("C:"));
        Assert.False(ScanPaths.IsGenericFolder(@"D:\Games\Cool Game"));
        Assert.False(ScanPaths.IsGenericFolder(@"C:\Program Files\NZXT CAM"));
    }

    [Fact]
    public void Windows_promo_tasks_become_microsoft_items_with_no_exe_and_disable_only_capabilities()
    {
        var platform = ScanFixtures.SamplePlatform();
        var inv = new ScanInventory
        {
            WindowsDir = ScanFixtures.Windows,
            Tasks = { new ScanTaskEntry(@"\Microsoft\Windows\SoftLanding\SoftLandingCreativeManagementTask", "Microsoft Corporation", "comhandler:{AAAA}", "", true, false) },
        };

        var promo = ScanGrouper.Group(inv, platform).Single();
        promo.Item.Ai = new ScanAi { Category = "bloat" };
        ScanPolicy.ApplyCapabilities(promo.Item, false);

        Assert.True(promo.IsMicrosoft);
        Assert.Equal("task", promo.Item.PrimaryKind);
        Assert.True(promo.Item.CanDisableStartup);
        Assert.False(promo.Item.CanUninstall || promo.Item.CanStop);
        Assert.False(promo.Item.MissingFile);
    }

    [Fact]
    public void Task_xml_with_a_com_handler_yields_a_comhandler_command()
    {
        const string xml = "<Task xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\"><Actions><ComHandler><ClassId>{ABC}</ClassId></ComHandler></Actions></Task>";

        var parsed = ScanTaskXml.Parse(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml)));

        Assert.Equal("comhandler:{ABC}", parsed!.Command);
    }

    [Fact]
    public void Admin_only_acl_test_allows_only_system_administrators_and_trusted_installer()
    {
        const string trustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        var good = new[]
        {
            new ScanAce("S-1-5-18", true, 0x1F01FF, false),
            new ScanAce("S-1-5-32-544", true, 0x1F01FF, false),
            new ScanAce(trustedInstaller, true, 0x1F01FF, false),
            new ScanAce("S-1-5-32-545", true, 0x1200A9, false),
            new ScanAce("S-1-1-0", true, 0x40000, true),
            new ScanAce("S-1-5-32-545", false, 0x2, false),
        };
        Assert.True(ScanAcl.IsAdminOnly(good, "S-1-5-18"));
        Assert.True(ScanAcl.IsAdminOnly(good, "S-1-5-32-544"));
        Assert.True(ScanAcl.IsAdminOnly(good, trustedInstaller));
        Assert.False(ScanAcl.IsAdminOnly(good, "S-1-5-21-1-2-3-1001"));
        Assert.False(ScanAcl.IsAdminOnly(good, "S-1-5-32-545"));
        Assert.False(ScanAcl.IsAdminOnly(good, null));
        Assert.False(ScanAcl.IsAdminOnly(good.Append(new ScanAce("S-1-5-32-545", true, 0x2, false)), "S-1-5-18"));
        Assert.False(ScanAcl.IsAdminOnly(good.Append(new ScanAce("S-1-5-11", true, 0x4, false)), "S-1-5-18"));
        Assert.False(ScanAcl.IsAdminOnly(good.Append(new ScanAce("S-1-1-0", true, 0x10000000, false)), "S-1-5-18"));
        Assert.False(ScanAcl.IsAdminOnly(good.Append(new ScanAce("S-1-5-21-1-2-3-1001", true, 0x10000, false)), "S-1-5-18"));
    }

    [Fact]
    public void Per_user_variables_expand_from_the_users_profile()
    {
        Assert.Equal(@"C:\Users\alice\AppData\Roaming\x.exe", ScanPaths.ExpandForUser(@"%AppData%\x.exe", @"C:\Users\alice\"));
        Assert.Contains("%APPDATA%", ScanPaths.ExpandForUser(@"%APPDATA%\x.exe", null), StringComparison.Ordinal);
    }

    private ScanService Explained(FakeScanPlatform platform, ScanFindingsStore store) =>
        ScanFixtures.NewService(platform, store, new FakeTransport { Respond = i => FakeTransport.Answer(i) }, () => Interlocked.Add(ref _clock, 10));

    [Fact]
    public async Task The_undo_record_is_saved_before_the_entry_is_changed_and_dropped_when_the_change_fails()
    {
        var platform = ScanFixtures.SamplePlatform();
        var store = new ScanFindingsStore(Path.Combine(_dir, "s.json"));
        var service = Explained(platform, store);
        service.Start();
        await service.Current!;
        var seenBefore = new List<bool>();
        platform.OnDisable = id => seenBefore.Add(store.Read(f => f.Startup.Any(r => r.Entries.Any(e => e.Id == id))));
        platform.CannotDisable.Add(@"\Vendor\NZXT Update");

        var result = await service.SetStartupAsync("nzxt|nzxt cam", false, CancellationToken.None);

        Assert.Equal(new[] { true, true }, seenBefore);
        Assert.Equal(1, result.Changed);
        var kept = store.Read(f => f.Startup.SelectMany(r => r.Entries).Select(e => e.Id).ToList());
        Assert.Equal(new[] { "CAMService" }, kept);
    }

    [Fact]
    public async Task Machine_level_changes_are_refused_for_a_category_that_is_not_dispensable()
    {
        var platform = ScanFixtures.SamplePlatform();
        var store = new ScanFindingsStore(Path.Combine(_dir, "s.json"));
        var service = Explained(platform, store);
        service.Start();
        await service.Current!;
        store.Update(f => f.Items.Single(i => i.Key == "nzxt|nzxt cam").Ai!.Category = "useful");

        var result = await service.SetStartupAsync("nzxt|nzxt cam", false, CancellationToken.None);

        Assert.True(result.Error);
        Assert.Empty(platform.Disabled);
    }

    [Fact]
    public void A_corrupt_findings_file_is_set_aside_and_never_overwritten()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "scan-findings.json");
        File.WriteAllText(path, "{ \"startup\": [ truncated");

        var store = new ScanFindingsStore(path);
        Assert.Empty(store.Read(f => f.Items));
        store.Update(f => f.Items.Add(new ScanItem { Key = "a|a" }));

        var aside = Directory.GetFiles(_dir, "scan-findings.json.corrupt-*");
        Assert.Single(aside);
        Assert.Equal("{ \"startup\": [ truncated", File.ReadAllText(aside[0]));
        Assert.Single(new ScanFindingsStore(path).Read(f => f.Items));
    }

    [Fact]
    public void With_nobody_signed_in_user_scoped_items_are_unknown_not_gone()
    {
        var file = new ScanFindingsFile();
        ScanMerge.ApplyScan(file, new[] { new ScanItem { Key = "u|u", UserScoped = true }, new ScanItem { Key = "m|m" } }, 1000);

        ScanMerge.ApplyScan(file, Array.Empty<ScanItem>(), 2000, userHiveAvailable: false);

        Assert.Equal("present", file.Items.Single(i => i.Key == "u|u").Status);
        Assert.Equal("gone", file.Items.Single(i => i.Key == "m|m").Status);
        ScanMerge.ApplyScan(file, Array.Empty<ScanItem>(), 3000, userHiveAvailable: true);
        Assert.Equal("gone", file.Items.Single(i => i.Key == "u|u").Status);
    }

    [Theory]
    [InlineData(@"Opens \\fileserver\share\alice\notes.txt now", "Opens now")]
    [InlineData(@"Task for alice at C:\Users\alice\x", "Task for at")]
    public void Scrub_removes_unc_and_drive_paths_and_user_names(string input, string expected) =>
        Assert.Equal(expected, ScanPrivacy.Scrub(input, new[] { "alice" }));

    [Fact]
    public async Task The_wingman_tool_scrubs_names_and_leaves_out_what_the_user_wrote()
    {
        var platform = ScanFixtures.SamplePlatform();
        platform.Build = _ =>
        {
            var inv = ScanFixtures.Sample();
            inv.Programs.Add(new ScanProgram(@"Notes for alice \\fileserver\share\x", "Contoso alice", null, null, null, false) { FromMachine = true });
            return inv;
        };
        var service = ScanFixtures.NewService(platform, new ScanFindingsStore(Path.Combine(_dir, "t.json")), null, () => Interlocked.Add(ref _clock, 10));
        service.Start();
        await service.Current!;

        var json = (await new GetScanFindingsTool(service).ExecuteAsync(null, CancellationToken.None)).Text;

        Assert.DoesNotContain("alice", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fileserver", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("mytool", json, StringComparison.Ordinal);
        Assert.DoesNotContain("clean.ps1", json, StringComparison.Ordinal);
        Assert.Contains("NZXT", json, StringComparison.Ordinal);
    }

    private sealed class RecordingApps : IAppUsageHistoryStore
    {
        public long OldSeenFrom { get; set; }
        public long LastBatchFrom { get; private set; }

        public void Append(IReadOnlyList<AppUsageTick> ticks, long? pruneCutoffSec)
        {
        }

        public IReadOnlyList<AppWindowStat> QueryTopApps(string metric, long fromSec, long toSec, int maxApps)
        {
            var result = new List<AppWindowStat> { new("recent", 10, 10) };
            if (fromSec <= OldSeenFrom && toSec >= OldSeenFrom)
            {
                result.Add(new AppWindowStat("old", 5, 5));
            }
            return result;
        }

        public IReadOnlyList<AppRawPoint> QueryAppSeries(string metric, string appName, long fromSec, long toSec) => Array.Empty<AppRawPoint>();

        public IReadOnlyList<long> QuerySampledTicks(string metric, long fromSec, long toSec) => Array.Empty<long>();

        public long? QueryFirstSeen(string appName) => null;

        public IReadOnlyDictionary<string, IReadOnlyList<AppRawPoint>> QueryAppSeriesBatch(string metric, IReadOnlyCollection<string> appNames, long fromSec, long toSec)
        {
            LastBatchFrom = fromSec;
            return appNames.ToDictionary(n => n, n => (IReadOnlyList<AppRawPoint>)new[] { new AppRawPoint(fromSec + 1234, 4, null), new AppRawPoint(fromSec + 3000, 0, null) });
        }
    }

    [Fact]
    public void Usage_facts_use_the_real_last_seen_time_and_leave_unrecorded_apps_unknown()
    {
        // The clock and the history retention are both fixed: retention is a process-wide setting other tests change while this runs.
        var now = 1_800_000_000_000L;
        var apps = new RecordingApps { OldSeenFrom = (now / 1000) - (45 * 86_400L) };

        var facts = new ScanFactsSource(() => Array.Empty<string>(), () => Array.Empty<string>(), null, apps, () => 90).Read(now);

        Assert.Equal(now, facts.Seen["recent"].LastMs);
        Assert.Equal(ScanFactsSource.RecentDays, facts.Seen["recent"].Days30);
        var old = facts.Seen["old"];
        Assert.Equal(0, old.Days30);
        Assert.True(now - old.LastMs > 40 * 86_400_000L);
        Assert.Equal((apps.LastBatchFrom + 1234) * 1000, old.LastMs);
        Assert.False(facts.Seen.ContainsKey("never-recorded"));
    }
}
