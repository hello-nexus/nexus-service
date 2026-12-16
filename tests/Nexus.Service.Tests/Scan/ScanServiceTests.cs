using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Scan;
using Xunit;

namespace Nexus.Service.Tests.Scan;

public sealed class ScanServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-scan-" + Guid.NewGuid().ToString("N"));
    private long _clock = 1_000_000;

    private string StorePath => Path.Combine(_dir, "scan-findings.json");

    private ScanService NewService(FakeScanPlatform platform, IScanExplainTransport? ai = null, IScanUsageSource? usage = null) =>
        ScanFixtures.NewService(platform, new ScanFindingsStore(StorePath), ai, () => Interlocked.Add(ref _clock, 10), usage);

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

    private static FakeTransport Explaining() => new() { Respond = items => FakeTransport.Answer(items) };

    private static async Task RunScan(ScanService service)
    {
        Assert.True(service.Start().Started);
        await service.Current!;
    }

    [Fact]
    public async Task Scan_fills_findings_and_status_and_persists_across_a_new_store()
    {
        var service = NewService(ScanFixtures.SamplePlatform());
        await RunScan(service);

        var status = service.Status();
        Assert.Equal("idle", status.State);
        Assert.Equal("ok", status.LastResult);
        Assert.True(status.LastScanUtcMs > 0);

        var findings = service.Findings();
        Assert.True(findings.Supported);
        Assert.Contains(findings.Items, i => i.Key == "nzxt|nzxt cam");

        var reloaded = ScanFixtures.NewService(ScanFixtures.SamplePlatform(), new ScanFindingsStore(StorePath));
        Assert.Equal(findings.Items.Count, reloaded.Findings().Items.Count);
    }

    [Fact]
    public async Task Usage_fills_cpu_memory_and_in_game_cost_by_process_name()
    {
        var usage = new FixedUsage
        {
            Usage = new ScanUsage(
                new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["service"] = 1.5 },
                new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["service"] = 55 },
                new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["SERVICE"] = 3 },
                new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["service"] = 70 }),
        };
        var platform = ScanFixtures.SamplePlatform();
        platform.Build = _ =>
        {
            var inv = ScanFixtures.Sample();
            inv.Processes.Add(new ScanProcessEntry(12, 4, "service", @"C:\Program Files\NZXT CAM\service.exe", 5));
            return inv;
        };
        var service = NewService(platform, usage: usage);
        await RunScan(service);

        var cam = service.Findings().Items.Single(i => i.Key == "nzxt|nzxt cam");
        Assert.Equal(1.5, cam.CpuPct7d);
        Assert.Equal(55, cam.MemMb7d);
        Assert.Equal(3, cam.InGameCpuPct);
        Assert.Equal(70, cam.InGameMemMb);
    }

    [Fact]
    public async Task Second_start_while_running_returns_the_same_scan_and_cancel_ends_it()
    {
        var platform = ScanFixtures.SamplePlatform();
        platform.Gate = new ManualResetEventSlim(false);
        var service = NewService(platform);

        var first = service.Start();
        var second = service.Start();

        Assert.True(first.Started);
        Assert.False(second.Started);
        Assert.Equal(first.ScanId, second.ScanId);
        Assert.Equal("running", service.Status().State);
        Assert.True(service.Cancel());
        await service.Current!;
        Assert.Equal("cancelled", service.Status().LastResult);
        Assert.False(service.Cancel());
        Assert.True(service.Start().Started);
        platform.Gate.Set();
        await service.Current!;
        Assert.Equal("ok", service.Status().LastResult);
    }

    [Fact]
    public async Task Unsupported_platform_reports_not_supported_and_starts_nothing()
    {
        var service = ScanFixtures.NewService(new UnsupportedScanPlatform(), new ScanFindingsStore(StorePath));

        Assert.False(service.Start().Started);
        Assert.False(service.Status().Supported);
        Assert.False(service.Findings().Supported);
        Assert.True((await service.SetStartupAsync("k", false, CancellationToken.None)).Error);
    }

    [Fact]
    public async Task Pending_and_failed_explain_calls_leave_items_unexplained_and_the_next_scan_retries_only_those()
    {
        var platform = ScanFixtures.SamplePlatform();
        var transport = new FakeTransport();
        var camKey = ScanKey.ForRequest(ScanKinds.App, "NZXT CAM 4.76.9", "NZXT, Inc.", null, null);
        transport.Respond = items => FakeTransport.Answer(items, new HashSet<string> { camKey });
        var service = NewService(platform, transport);

        await RunScan(service);

        var first = service.Findings().Items;
        Assert.Null(first.Single(i => i.Key == "nzxt|nzxt cam").Ai);
        Assert.NotNull(first.Single(i => i.Key == "|qos.exe").Ai);
        Assert.Equal("ok", service.Status().LastResult);
        Assert.Equal(1, service.Status().UnexplainedCount);

        transport.Requests.Clear();
        transport.Respond = _ => new ScanExplainOutcome(ScanExplainStatus.Failed, null);
        await RunScan(service);
        Assert.Equal("ok", service.Status().LastResult);
        Assert.Equal(1, service.Status().UnexplainedCount);
        Assert.Equal(2, transport.Requests.Count);
        Assert.All(transport.Requests, r => Assert.Single(r));

        transport.Respond = items => FakeTransport.Answer(items);
        await RunScan(service);
        Assert.Equal(0, service.Status().UnexplainedCount);
        Assert.NotNull(service.Findings().Items.Single(i => i.Key == "nzxt|nzxt cam").Ai);
    }

    [Fact]
    public async Task Explain_requests_never_carry_local_classes_paths_or_user_names()
    {
        var transport = new FakeTransport { Respond = items => FakeTransport.Answer(items) };
        var service = NewService(ScanFixtures.SamplePlatform(), transport);
        await RunScan(service);

        var sent = transport.Requests.SelectMany(r => r).ToList();
        Assert.NotEmpty(sent);
        Assert.All(sent, i =>
        {
            Assert.DoesNotContain(@"\", i.Name + i.Exe + i.Publisher + i.Signer, StringComparison.Ordinal);
            Assert.DoesNotContain("alice", i.Name + i.Exe + i.Publisher, StringComparison.OrdinalIgnoreCase);
        });
        Assert.DoesNotContain(sent, i => i.Name.Contains("Nexus", StringComparison.Ordinal) || i.Exe == "clean.ps1");
        Assert.All(service.Findings().Items.Where(i => i.LocalClass is not null), i => Assert.Null(i.Ai));
    }

    [Fact]
    public async Task Unavailable_transport_means_no_requests_retry_and_no_error()
    {
        var transport = new FakeTransport();
        var service = NewService(ScanFixtures.SamplePlatform(), transport);
        await RunScan(service);

        Assert.Single(transport.Requests);
        Assert.Equal("ok", service.Status().LastResult);
        Assert.Null(service.Status().LastError);
    }

    [Fact]
    public async Task Is_new_covers_items_first_seen_within_a_week_after_the_first_scan_only()
    {
        var platform = ScanFixtures.SamplePlatform();
        var service = NewService(platform);
        await RunScan(service);
        Assert.All(service.Findings().Items, i => Assert.False(i.IsNew));

        platform.Build = _ =>
        {
            var inv = ScanFixtures.Sample();
            inv.Runs.Add(new ScanRunEntry("run-machine", "Fresh", @"""C:\Program Files\Fresh\fresh.exe""", true));
            return inv;
        };
        await RunScan(service);
        Assert.Contains(service.Findings().Items, i => i.IsNew && i.Key == "|fresh.exe");
        Assert.Single(service.Findings().Items, i => i.IsNew);

        Interlocked.Add(ref _clock, (long)TimeSpan.FromDays(8).TotalMilliseconds);
        Assert.DoesNotContain(service.Findings().Items, i => i.IsNew);
    }

    private async Task<ScanService> ServiceWithOneNewItem()
    {
        var platform = ScanFixtures.SamplePlatform();
        var service = NewService(platform);
        await RunScan(service);
        platform.Build = _ =>
        {
            var inv = ScanFixtures.Sample();
            inv.Runs.Add(new ScanRunEntry("run-machine", "Fresh", @"""C:\Program Files\Fresh\fresh.exe""", true));
            return inv;
        };
        await RunScan(service);
        return service;
    }

    private void Flag(string key) => new ScanFindingsStore(StorePath).Update(f => f.Items.Single(i => i.Key == key).Ai = new ScanAi { What = "x", Category = "bloat" });

    private ScanService ReloadedService() => ScanFixtures.NewService(ScanFixtures.SamplePlatform(), new ScanFindingsStore(StorePath), null, () => Interlocked.Add(ref _clock, 10));

    private static ScanItem Item(ScanService service, string key) => service.Findings().Items.Single(i => i.Key == key);

    [Fact]
    public async Task Seen_marks_only_the_named_items_and_ignores_unknown_keys()
    {
        var service = await ServiceWithOneNewItem();
        Flag("|fresh.exe");
        Assert.True(Item(ReloadedService(), "|fresh.exe").Unseen);

        Assert.True(ReloadedService().MarkSeen(new List<string?> { "|nothing.exe" }));
        Assert.True(Item(ReloadedService(), "|fresh.exe").Unseen);

        Assert.True(ReloadedService().MarkSeen(new List<string?> { "|fresh.exe", "|nothing.exe" }));
        var after = ReloadedService().Findings();
        Assert.True(after.Items.Single(i => i.Key == "|fresh.exe").IsNew);
        Assert.False(after.Items.Single(i => i.Key == "|fresh.exe").Unseen);
        Assert.DoesNotContain(after.Items, i => i.Key == "|nothing.exe");
        Assert.NotNull(service);
    }

    [Fact]
    public async Task A_second_seen_call_keeps_the_first_value_and_it_survives_a_reload()
    {
        await ServiceWithOneNewItem();
        new ScanFindingsStore(StorePath).Update(f => { });
        Assert.True(ReloadedService().MarkSeen(new List<string?> { "|fresh.exe" }));
        var first = new ScanFindingsStore(StorePath).Read(f => f.Items.Single(i => i.Key == "|fresh.exe").SeenUtcMs);
        Assert.True(first > 0);

        Assert.True(ReloadedService().MarkSeen(new List<string?> { "|fresh.exe" }));
        Assert.Equal(first, new ScanFindingsStore(StorePath).Read(f => f.Items.Single(i => i.Key == "|fresh.exe").SeenUtcMs));
    }

    [Fact]
    public async Task Bad_seen_requests_are_refused_and_change_nothing()
    {
        await ServiceWithOneNewItem();
        var service = ReloadedService();
        var tooMany = Enumerable.Repeat("|fresh.exe", 501).Cast<string?>().ToList();
        var tooLong = new List<string?> { "|fresh.exe", new string('k', ScanService.SeenKeyMaxLength + 1) };

        Assert.False(service.MarkSeen(null));
        Assert.False(service.MarkSeen(new List<string?> { "|fresh.exe", null }));
        Assert.False(service.MarkSeen(tooMany));
        Assert.False(service.MarkSeen(tooLong));
        Assert.Null(new ScanFindingsStore(StorePath).Read(f => f.Items.Single(i => i.Key == "|fresh.exe").SeenUtcMs));
        Assert.True(service.MarkSeen(Enumerable.Repeat("|fresh.exe", 500).Cast<string?>().ToList()));
    }

    [Fact]
    public async Task An_item_that_becomes_flagged_after_its_neighbors_were_marked_is_unseen_then()
    {
        await ServiceWithOneNewItem();
        new ScanFindingsStore(StorePath).Update(f => { var i = f.Items.Single(x => x.Key == "|fresh.exe"); i.Orphan = false; i.MissingFile = false; });
        Assert.False(Item(ReloadedService(), "|fresh.exe").Flagged);
        Assert.False(Item(ReloadedService(), "|fresh.exe").Unseen);
        Assert.True(ReloadedService().MarkSeen(new List<string?> { "|qos.exe" }));

        new ScanFindingsStore(StorePath).Update(f => f.Items.Single(x => x.Key == "|fresh.exe").Orphan = true);
        Assert.True(Item(ReloadedService(), "|fresh.exe").Unseen);
    }

    [Fact]
    public async Task A_kept_item_and_an_item_past_the_new_window_are_not_unseen()
    {
        var service = await ServiceWithOneNewItem();
        Flag("|fresh.exe");
        Assert.True(service.SetMark("|fresh.exe", "known", null));
        Assert.False(Item(service, "|fresh.exe").Unseen);
        Assert.True(service.RemoveMark("|fresh.exe"));
        Assert.True(Item(service, "|fresh.exe").Unseen);

        Interlocked.Add(ref _clock, (long)TimeSpan.FromDays(8).TotalMilliseconds);
        Assert.False(Item(service, "|fresh.exe").Unseen);
    }

    [Fact]
    public async Task Unseen_serializes_per_item_with_no_top_level_marker_and_no_stored_seen_time()
    {
        var service = await ServiceWithOneNewItem();
        Flag("|fresh.exe");
        Assert.True(service.MarkSeen(new List<string?> { "|qos.exe" }));
        var json = System.Text.Json.JsonSerializer.Serialize(ReloadedService().Findings(), Nexus.Service.Serialization.AppJsonContext.Default.ScanFindingsResponse);
        using var doc = System.Text.Json.JsonDocument.Parse(json);

        Assert.False(doc.RootElement.TryGetProperty("seenUtcMs", out _));
        Assert.Contains(doc.RootElement.GetProperty("items").EnumerateArray(), e => e.GetProperty("key").GetString() == "|fresh.exe" && e.GetProperty("unseen").GetBoolean());
        Assert.All(doc.RootElement.GetProperty("items").EnumerateArray(), e => Assert.False(e.TryGetProperty("seenUtcMs", out _)));
        var file = File.ReadAllText(StorePath);
        Assert.DoesNotContain("\"unseen\"", file, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"seenUtcMs\"", file);
    }

    [Fact]
    public void The_seen_body_binds_a_keys_array_and_rejects_non_strings()
    {
        var ok = System.Text.Json.JsonSerializer.Deserialize("{\"keys\":[\"a\",\"b\"],\"other\":1}", Nexus.Service.Serialization.AppJsonContext.Default.ScanSeenBody);
        Assert.Equal(new[] { "a", "b" }, ok!.Keys);
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => System.Text.Json.JsonSerializer.Deserialize("{\"keys\":[1]}", Nexus.Service.Serialization.AppJsonContext.Default.ScanSeenBody));
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => System.Text.Json.JsonSerializer.Deserialize("{\"keys\":\"a\"}", Nexus.Service.Serialization.AppJsonContext.Default.ScanSeenBody));
    }

    private const string OldGuidName = "SoftLandingDeferralTask-{faeab878-8b20-4d73-93ae-b16db449fd7c}";
    private const string TaskPath = @"\SoftLanding\S-1-5-21-1-2-3-1001\" + OldGuidName;

    [Fact]
    public async Task Old_soft_landing_items_move_to_the_new_key_and_re_enable_still_works()
    {
        var oldKey = "|" + OldGuidName.ToLowerInvariant();
        var control = ScanKey.ForUnowned(null, "VendorSync-{455759c4-7e51-439f-8b1a-49e6f2d9bbec}", "VendorSync-{455759c4-7e51-439f-8b1a-49e6f2d9bbec}");
        var store = new ScanFindingsStore(StorePath);
        store.Update(f =>
        {
            f.LastScanUtcMs = 50;
            f.BaselineUtcMs = 50;
            f.Items.Add(new ScanItem
            {
                Key = oldKey, Name = OldGuidName, Status = "present", FirstSeenUtcMs = 100, LastSeenUtcMs = 100, SeenUtcMs = 105, PrimaryKind = ScanKinds.Task, Kinds = { ScanKinds.Task },
                Sources = { new ScanSource { Kind = ScanSourceKinds.Task, Detail = "Scheduled task: " + TaskPath, Enabled = false } },
                Ai = new ScanAi { What = "kept explanation", Category = "essential" },
            });
            f.Marks.Add(new ScanMarkEntry { Key = oldKey, Name = OldGuidName, Mark = "known", MarkedUtcMs = 120 });
            f.Startup.Add(new ScanStartupRecord { Key = oldKey, Entries = { new ScanStartupRecordEntry { Kind = "task", Id = TaskPath, PreviousEnabled = true, ChangedUtcMs = 110 } } });
            f.Changes.Add(new ScanChange { TUtcMs = 110, Key = oldKey, Name = OldGuidName, Type = ScanChangeTypes.StartupDisabled });
        });
        var platform = ScanFixtures.SamplePlatform();
        platform.Disabled.Add(TaskPath);
        platform.Build = p =>
        {
            var inv = ScanFixtures.Sample();
            inv.Tasks.Add(new ScanTaskEntry(TaskPath, "", "comhandler:{a}", "", p.IsEnabled(TaskPath), false));
            return inv;
        };
        var service = ScanFixtures.NewService(platform, store, null, () => Interlocked.Add(ref _clock, 10));
        await RunScan(service);

        var newKey = @"wintask:\softlanding\s-1-5-21-1-2-3-1001\softlandingdeferraltask";
        var findings = service.Findings();
        var item = findings.Items.Single(i => i.Key == newKey);
        Assert.Equal(100, item.FirstSeenUtcMs);
        Assert.Equal(105, store.Read(f => f.Items.Single(i => i.Key == newKey).SeenUtcMs));
        Assert.Equal("kept explanation", item.Ai?.What);
        Assert.Equal("known", item.Mark?.Mark);
        Assert.DoesNotContain(findings.Items, i => i.Key == oldKey);
        Assert.DoesNotContain(findings.Changes, c => c.Type == ScanChangeTypes.Appeared && c.Key == newKey);
        Assert.Contains(findings.Changes, c => c.Key == newKey && c.Type == ScanChangeTypes.StartupDisabled);
        Assert.Equal(newKey, store.Read(f => f.Startup.Single().Key));
        Assert.DoesNotContain(findings.Items, i => i.Key.Contains("vendorsync") || i.Key == control);

        var on = await service.SetStartupAsync(newKey, true, CancellationToken.None);
        Assert.False(on.Error);
        Assert.Equal(1, on.Changed);
        Assert.Empty(platform.Disabled);

        await RunScan(service);
        Assert.Single(service.Findings().Items, i => i.Key == newKey);
    }

    private const string Sid = "S-1-5-21-1-2-3-1001";
    private static string SoftTask(string guid) => @"\SoftLanding\" + Sid + @"\SoftLandingDeferralTask-{" + guid + "}";
    private const string NewSoftKey = @"wintask:\softlanding\s-1-5-21-1-2-3-1001\softlandingdeferraltask";

    private static ScanItem OldTaskItem(string key, string path, string status, long lastSeen, long? seen = null) => new()
    {
        Key = key, Name = key, Status = status, FirstSeenUtcMs = 100, LastSeenUtcMs = lastSeen, SeenUtcMs = seen, PrimaryKind = ScanKinds.Task, Kinds = { ScanKinds.Task },
        Sources = { new ScanSource { Kind = ScanSourceKinds.Task, Detail = "Scheduled task: " + path } },
    };

    private FakeScanPlatform SoftLandingPlatform(params ScanTaskEntry[] tasks)
    {
        var platform = ScanFixtures.SamplePlatform();
        platform.Build = _ =>
        {
            var inv = ScanFixtures.Sample();
            foreach (var t in tasks)
            {
                inv.Tasks.Add(t);
            }
            return inv;
        };
        return platform;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Several_old_keys_fold_into_one_present_item_with_no_gone_or_returned_entry(bool goneSortsFirst)
    {
        var goneKey = "|softlandingdeferraltask-{" + (goneSortsFirst ? "aaaaaaaa-1111-4111-8111-111111111111" : "bbbbbbbb-1111-4111-8111-111111111111") + "}";
        var liveKey = "|softlandingdeferraltask-{" + (goneSortsFirst ? "bbbbbbbb-1111-4111-8111-111111111111" : "aaaaaaaa-1111-4111-8111-111111111111") + "}";
        var store = new ScanFindingsStore(StorePath);
        store.Update(f =>
        {
            f.LastScanUtcMs = 50;
            f.BaselineUtcMs = 50;
            f.Items.Add(OldTaskItem(goneKey, SoftTask("aaaaaaaa-1111-4111-8111-111111111111"), "gone", 90));
            f.Items.Add(OldTaskItem(liveKey, SoftTask("bbbbbbbb-1111-4111-8111-111111111111"), "present", 200, seen: 300));
            f.Marks.Add(new ScanMarkEntry { Key = goneKey, Name = goneKey, Mark = "known", MarkedUtcMs = 120 });
            f.Marks.Add(new ScanMarkEntry { Key = liveKey, Name = liveKey, Mark = "ignored", MarkedUtcMs = 200 });
            f.PendingUninstalls.Add(new ScanPendingUninstall { Key = goneKey, RequestedUtcMs = 130 });
            f.PendingUninstalls.Add(new ScanPendingUninstall { Key = liveKey, RequestedUtcMs = 140 });
            f.Startup.Add(new ScanStartupRecord { Key = liveKey, Entries = { new ScanStartupRecordEntry { Kind = "task", Id = SoftTask("bbbbbbbb-1111-4111-8111-111111111111"), PreviousEnabled = true, ChangedUtcMs = 110 } } });
        });
        var platform = SoftLandingPlatform(new ScanTaskEntry(SoftTask("cccccccc-1111-4111-8111-111111111111"), "", "comhandler:{a}", "", true, false));
        var service = ScanFixtures.NewService(platform, store, null, () => Interlocked.Add(ref _clock, 10));
        await RunScan(service);

        var findings = service.Findings();
        var item = findings.Items.Single(i => i.Key == NewSoftKey);
        Assert.Equal("present", item.Status);
        Assert.Equal(100, item.FirstSeenUtcMs);
        Assert.Equal("ignored", item.Mark?.Mark);
        Assert.Single(store.Read(f => f.Marks.Where(m => m.Key == NewSoftKey).ToList()));
        Assert.Single(store.Read(f => f.PendingUninstalls.Where(p => p.Key == NewSoftKey).ToList()));
        Assert.Equal(300, store.Read(f => f.Items.Single(i => i.Key == NewSoftKey).SeenUtcMs));
        Assert.Equal(NewSoftKey, store.Read(f => f.Startup.Single().Key));
        Assert.DoesNotContain(findings.Changes, c => c.Key == NewSoftKey);
        Assert.DoesNotContain(findings.Items, i => i.Key == goneKey || i.Key == liveKey);
    }

    [Fact]
    public async Task A_live_third_party_task_next_to_a_windows_one_keeps_its_data_across_scans()
    {
        const string vendorKey = "|upd.exe";
        var store = new ScanFindingsStore(StorePath);
        store.Update(f =>
        {
            f.LastScanUtcMs = 50;
            f.BaselineUtcMs = 50;
            f.Items.Add(OldTaskItem(vendorKey, SoftTask("11111111-1111-4111-8111-111111111111"), "present", 100, seen: 500));
            f.Marks.Add(new ScanMarkEntry { Key = vendorKey, Name = "upd", Mark = "known", MarkedUtcMs = 120 });
            f.Startup.Add(new ScanStartupRecord { Key = vendorKey, Entries = { new ScanStartupRecordEntry { Kind = "task", Id = SoftTask("11111111-1111-4111-8111-111111111111"), PreviousEnabled = true, ChangedUtcMs = 110 } } });
            f.Changes.Add(new ScanChange { TUtcMs = 110, Key = vendorKey, Name = "upd", Type = ScanChangeTypes.StartupDisabled });
        });
        var platform = SoftLandingPlatform(
            new ScanTaskEntry(SoftTask("11111111-1111-4111-8111-111111111111"), "Vendor Inc", @"""C:\Program Files\OldVendor\upd.exe""", "", true, false),
            new ScanTaskEntry(SoftTask("22222222-1111-4111-8111-111111111111"), "", "comhandler:{a}", "", true, false));
        var service = ScanFixtures.NewService(platform, store, null, () => Interlocked.Add(ref _clock, 10));
        await RunScan(service);
        await RunScan(service);

        var findings = service.Findings();
        Assert.Equal("known", findings.Items.Single(i => i.Key == vendorKey).Mark?.Mark);
        Assert.Equal(500, store.Read(f => f.Items.Single(i => i.Key == vendorKey).SeenUtcMs));
        Assert.Equal(vendorKey, store.Read(f => f.Startup.Single().Key));
        Assert.Contains(findings.Changes, c => c.Key == vendorKey && c.Type == ScanChangeTypes.StartupDisabled);
        Assert.DoesNotContain(findings.Changes, c => c.Key == vendorKey && c.Type is ScanChangeTypes.Appeared or ScanChangeTypes.Gone);
        Assert.Single(findings.Items, i => i.Key == NewSoftKey);
    }

    [Fact]
    public async Task Seen_writes_the_file_only_when_an_item_changes()
    {
        await ServiceWithOneNewItem();
        var service = ReloadedService();
        service.Findings();
        File.Delete(StorePath);

        Assert.True(service.MarkSeen(new List<string?>()));
        Assert.False(File.Exists(StorePath));
        Assert.True(service.MarkSeen(new List<string?> { "|nothing.exe" }));
        Assert.False(File.Exists(StorePath));

        Assert.True(service.MarkSeen(new List<string?> { "|fresh.exe" }));
        Assert.True(File.Exists(StorePath));
        File.Delete(StorePath);
        Assert.True(service.MarkSeen(new List<string?> { "|fresh.exe" }));
        Assert.False(File.Exists(StorePath));
    }

    [Fact]
    public async Task Seen_does_not_stamp_a_gone_item()
    {
        await ServiceWithOneNewItem();
        new ScanFindingsStore(StorePath).Update(f => f.Items.Single(i => i.Key == "|fresh.exe").Status = "gone");

        Assert.True(ReloadedService().MarkSeen(new List<string?> { "|fresh.exe" }));
        Assert.Null(new ScanFindingsStore(StorePath).Read(f => f.Items.Single(i => i.Key == "|fresh.exe").SeenUtcMs));
    }

    [Fact]
    public async Task A_real_third_party_orphan_is_flagged_and_can_be_disabled()
    {
        var service = NewService(ScanFixtures.SamplePlatform());
        await RunScan(service);
        Assert.True(Item(service, "|qos.exe").Flagged);
        Assert.False(Item(service, "|qos.exe").CanDisableStartup);

        new ScanFindingsStore(StorePath).Update(f => f.Items.Single(i => i.Key == "|qos.exe").Ai = new ScanAi { What = "x", Category = "optional" });
        var qos = Item(ReloadedService(), "|qos.exe");
        Assert.True(qos.Flagged);
        Assert.True(qos.CanDisableStartup);
    }

    [Fact]
    public async Task Status_reports_running_and_progress_only_while_a_scan_runs()
    {
        var platform = ScanFixtures.SamplePlatform();
        platform.Gate = new ManualResetEventSlim(false);
        var service = NewService(platform);
        service.Start();

        var running = service.Status();
        Assert.True(running.Running);
        Assert.InRange(running.Progress!.Value, 0, 1);

        platform.Gate.Set();
        await service.Current!;
        var idle = service.Status();
        Assert.False(idle.Running);
        Assert.Null(idle.Progress);
    }

    [Fact]
    public async Task Marks_flow_into_findings_and_clear_the_flag()
    {
        var service = NewService(ScanFixtures.SamplePlatform());
        await RunScan(service);
        Assert.True(service.Findings().Items.Single(i => i.Key == "|qos.exe").Flagged);

        Assert.True(service.SetMark("|qos.exe", "known", "mine"));

        var item = service.Findings().Items.Single(i => i.Key == "|qos.exe");
        Assert.False(item.Flagged);
        Assert.Equal("known", item.Mark!.Mark);
        Assert.Single(service.Marks().Marks);
        Assert.True(service.RemoveMark("|qos.exe"));
        Assert.True(service.Findings().Items.Single(i => i.Key == "|qos.exe").Flagged);
        Assert.False(service.SetMark("nope", "known", null));
    }

    [Fact]
    public async Task Findings_list_flagged_items_first()
    {
        var service = NewService(ScanFixtures.SamplePlatform());
        await RunScan(service);

        var items = service.Findings().Items;
        var firstUnflagged = items.FindIndex(i => !i.Flagged);
        Assert.True(firstUnflagged > 0);
        Assert.All(items.Skip(firstUnflagged), i => Assert.False(i.Flagged));
    }

    [Fact]
    public async Task Startup_disable_records_previous_state_and_enable_restores_it()
    {
        var platform = ScanFixtures.SamplePlatform();
        platform.Build = p =>
        {
            var inv = ScanFixtures.Sample();
            for (var i = 0; i < inv.Services.Count; i++)
            {
                inv.Services[i] = inv.Services[i] with { Enabled = p.IsEnabled(inv.Services[i].Name) };
            }
            for (var i = 0; i < inv.Tasks.Count; i++)
            {
                inv.Tasks[i] = inv.Tasks[i] with { Enabled = p.IsEnabled(inv.Tasks[i].FullPath) };
            }
            return inv;
        };
        var service = NewService(platform, Explaining());
        await RunScan(service);

        var off = await service.SetStartupAsync("nzxt|nzxt cam", false, CancellationToken.None);

        Assert.False(off.Error);
        Assert.Equal(2, off.Changed);
        Assert.False(off.StartupEnabled);
        Assert.Empty(off.Remaining);
        Assert.Contains("CAMService", platform.Disabled);
        Assert.Contains(service.Findings().Changes, c => c.Type == "startup-disabled");
        Assert.False(service.Findings().Items.Single(i => i.Key == "nzxt|nzxt cam").StartupEnabled);

        var reloaded = ScanFixtures.NewService(platform, new ScanFindingsStore(StorePath));
        var on = await reloaded.SetStartupAsync("nzxt|nzxt cam", true, CancellationToken.None);

        Assert.False(on.Error);
        Assert.Equal(2, on.Changed);
        Assert.True(on.StartupEnabled);
        Assert.Empty(platform.Disabled);
        Assert.Contains(reloaded.Findings().Changes, c => c.Type == "startup-enabled");
    }

    [Fact]
    public async Task Startup_disable_reports_entries_that_still_start_and_is_not_claimed_done()
    {
        var platform = ScanFixtures.SamplePlatform();
        platform.CannotDisable.Add(@"\Vendor\NZXT Update");
        platform.Build = p =>
        {
            var inv = ScanFixtures.Sample();
            for (var i = 0; i < inv.Services.Count; i++)
            {
                inv.Services[i] = inv.Services[i] with { Enabled = p.IsEnabled(inv.Services[i].Name) };
            }
            for (var i = 0; i < inv.Tasks.Count; i++)
            {
                inv.Tasks[i] = inv.Tasks[i] with { Enabled = p.IsEnabled(inv.Tasks[i].FullPath) };
            }
            return inv;
        };
        var service = NewService(platform, Explaining());
        await RunScan(service);

        var result = await service.SetStartupAsync("nzxt|nzxt cam", false, CancellationToken.None);

        Assert.False(result.Error);
        Assert.Equal("partly changed", result.Msg);
        Assert.True(result.StartupEnabled);
        Assert.Single(result.Remaining);
        Assert.Equal(ScanSourceKinds.Task, result.Remaining[0].Kind);
    }

    [Fact]
    public async Task Startup_change_is_refused_for_protected_unknown_and_essential_items_and_while_scanning()
    {
        var platform = ScanFixtures.SamplePlatform();
        var service = NewService(platform);
        await RunScan(service);

        var nexus = ScanKey.ForProgram("Nexus", "Nexus version 3.1.14");
        Assert.True((await service.SetStartupAsync(nexus, false, CancellationToken.None)).Error);
        Assert.True((await service.SetStartupAsync("microsoft|microsoft edge", false, CancellationToken.None)).Error);
        Assert.True((await service.SetStartupAsync("nobody|nothing", false, CancellationToken.None)).Error);
        Assert.Empty(platform.Disabled);

        var store = new ScanFindingsStore(StorePath);
        store.Update(f => f.Items.Single(i => i.Key == "|qos.exe").Ai = new ScanAi { Category = "essential" });
        var reloaded = ScanFixtures.NewService(platform, store);
        Assert.True((await reloaded.SetStartupAsync("|qos.exe", false, CancellationToken.None)).Error);
        Assert.Empty(platform.Disabled);

        platform.Gate = new ManualResetEventSlim(false);
        reloaded.Start();
        Assert.True((await reloaded.SetStartupAsync("nzxt|nzxt cam", false, CancellationToken.None)).Error);
        platform.Gate.Set();
        await reloaded.Current!;
    }

    [Fact]
    public async Task Uninstall_launches_the_programs_own_uninstaller_and_a_later_scan_logs_uninstalled()
    {
        var platform = ScanFixtures.SamplePlatform();
        var service = NewService(platform);
        await RunScan(service);

        var result = await service.UninstallAsync("nzxt|nzxt cam", CancellationToken.None);

        Assert.False(result.Error);
        Assert.True(result.Launched);
        Assert.Equal(@"C:\Program Files\NZXT CAM\unins000.exe", platform.Launched.Single().Exe);

        platform.Build = _ => new ScanInventory();
        await RunScan(service);

        Assert.Contains(service.Findings().Changes, c => c.Type == "uninstalled" && c.Key == "nzxt|nzxt cam");
    }

    [Fact]
    public async Task Uninstall_is_refused_for_protected_unlisted_and_unregistered_items()
    {
        var platform = ScanFixtures.SamplePlatform();
        var service = NewService(platform);
        await RunScan(service);

        Assert.True((await service.UninstallAsync(ScanKey.ForProgram("Nexus", "Nexus version 3.1.14"), CancellationToken.None)).Error);
        Assert.True((await service.UninstallAsync("microsoft|microsoft edge", CancellationToken.None)).Error);
        Assert.True((await service.UninstallAsync("nobody|nothing", CancellationToken.None)).Error);
        Assert.True((await service.UninstallAsync("|qos.exe", CancellationToken.None)).Error);
        Assert.Empty(platform.Launched);
    }

    [Fact]
    public async Task Uninstall_reports_the_platform_refusal_and_records_no_pending_uninstall()
    {
        var platform = ScanFixtures.SamplePlatform();
        platform.LaunchResult = new ScanLaunchResult(false, false, "uninstaller signer does not match the publisher");
        var service = NewService(platform);
        await RunScan(service);

        var result = await service.UninstallAsync("nzxt|nzxt cam", CancellationToken.None);

        Assert.True(result.Error);
        Assert.Equal("uninstaller signer does not match the publisher", result.Msg);
        Assert.Empty(new ScanFindingsStore(StorePath).Read(f => f.PendingUninstalls));
    }

    [Fact]
    public async Task First_scan_completes_only_after_an_entitled_explain_pass_and_can_be_reviewed_once()
    {
        var platform = ScanFixtures.SamplePlatform();
        var transport = new FakeTransport { Respond = items => FakeTransport.Answer(items) };
        var service = NewService(platform, transport);

        Assert.False(service.MarkFirstScanReviewed());
        await RunScan(service);

        var first = service.Findings().FirstScan;
        Assert.True(first.CompletedUtcMs > 0);
        Assert.False(first.Reviewed);
        Assert.True(service.MarkFirstScanReviewed());
        Assert.True(service.Findings().FirstScan.Reviewed);
    }

    [Fact]
    public async Task First_scan_is_not_complete_when_the_account_is_inactive_or_a_request_fails()
    {
        var inactive = new FakeTransport { Active = false };
        var service = NewService(ScanFixtures.SamplePlatform(), inactive);
        await RunScan(service);
        Assert.Equal(0, service.Findings().FirstScan.CompletedUtcMs);
        Assert.Empty(inactive.Requests);

        var failing = new FakeTransport { Respond = _ => new ScanExplainOutcome(ScanExplainStatus.Failed, null) };
        var other = ScanFixtures.NewService(ScanFixtures.SamplePlatform(), new ScanFindingsStore(Path.Combine(_dir, "other.json")), failing, () => Interlocked.Add(ref _clock, 10));
        await RunScan(other);
        Assert.Equal(0, other.Findings().FirstScan.CompletedUtcMs);
        Assert.False(other.MarkFirstScanReviewed());
    }

    [Fact]
    public async Task First_scan_starts_when_the_account_becomes_active_and_stops_checking_once_done()
    {
        var transport = new FakeTransport { Active = false, Respond = items => FakeTransport.Answer(items) };
        var service = NewService(ScanFixtures.SamplePlatform(), transport);

        Assert.False(await service.StartFirstScanIfDueAsync(CancellationToken.None));
        Assert.Null(service.Current);

        transport.Active = true;
        Assert.False(await service.StartFirstScanIfDueAsync(CancellationToken.None));
        await service.Current!;
        Assert.True(await service.StartFirstScanIfDueAsync(CancellationToken.None));
    }

    [Fact]
    public async Task First_scan_gives_up_after_three_attempts_that_never_complete()
    {
        var transport = new FakeTransport { Respond = _ => new ScanExplainOutcome(ScanExplainStatus.Failed, null) };
        var service = NewService(ScanFixtures.SamplePlatform(), transport);

        for (var i = 0; i < 3; i++)
        {
            Assert.False(await service.StartFirstScanIfDueAsync(CancellationToken.None));
            await service.Current!;
        }

        Assert.True(await service.StartFirstScanIfDueAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Findings_carry_usage_facts_capabilities_and_the_recommendation()
    {
        var facts = new FixedFacts
        {
            Facts = new ScanFacts
            {
                GameCount = 1,
                GameStores = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "steam" },
                Vendors = new[] { new ScanHardwareVendor("NZXT", false, false) },
            },
        };
        var transport = new FakeTransport
        {
            Respond = items => FakeTransport.Answer(items),
        };
        var store = new ScanFindingsStore(StorePath);
        var service = ScanFixtures.NewService(ScanFixtures.SamplePlatform(), store, transport, () => Interlocked.Add(ref _clock, 10), facts: facts);
        await RunScan(service);
        store.Update(f => f.Items.Single(i => i.Key == "nzxt|nzxt cam").Ai!.Category = "bloat");

        var cam = service.Findings().Items.Single(i => i.Key == "nzxt|nzxt cam");

        Assert.Null(cam.LastUsedUtcMs);
        Assert.False(cam.HardwareLink!.Present);
        Assert.True(cam.CanUninstall);
        Assert.True(cam.CanStop);
        Assert.True(cam.CanDisableStartup);
        Assert.False(cam.CanRemoveStoreApp);
        Assert.Equal(498, cam.DiskMb);
        Assert.Equal(ScanActions.Uninstall, cam.Recommended!.Action);
        Assert.Contains("category-bloat", cam.Recommended.Reasons);
    }
}
