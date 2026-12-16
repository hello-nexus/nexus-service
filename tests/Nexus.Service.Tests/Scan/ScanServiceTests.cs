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

    [Fact]
    public async Task Unseen_clears_after_seen_and_returns_for_an_item_found_later()
    {
        var service = await ServiceWithOneNewItem();
        var before = service.Findings();
        Assert.Equal(0, before.SeenUtcMs);
        Assert.Single(before.Items, i => i.Unseen && i.Key == "|fresh.exe");

        service.MarkSeen();
        var after = service.Findings();
        Assert.True(after.SeenUtcMs > 0);
        Assert.Contains(after.Items, i => i.IsNew && i.Key == "|fresh.exe");
        Assert.DoesNotContain(after.Items, i => i.Unseen);

        var platform = ScanFixtures.SamplePlatform();
        platform.Build = _ =>
        {
            var inv = ScanFixtures.Sample();
            inv.Runs.Add(new ScanRunEntry("run-machine", "Fresh", @"""C:\Program Files\Fresh\fresh.exe""", true));
            inv.Runs.Add(new ScanRunEntry("run-machine", "Later", @"""C:\Program Files\Later\later.exe""", true));
            return inv;
        };
        var again = ScanFixtures.NewService(platform, new ScanFindingsStore(StorePath), null, () => Interlocked.Add(ref _clock, 10));
        await RunScan(again);
        Assert.Single(again.Findings().Items, i => i.Unseen);
        Assert.Contains(again.Findings().Items, i => i.Unseen && i.Key == "|later.exe");
    }

    [Fact]
    public async Task Seen_marker_survives_a_reload_and_never_moves_backward()
    {
        var service = await ServiceWithOneNewItem();
        service.MarkSeen();
        var marker = service.Findings().SeenUtcMs;

        var reloaded = ScanFixtures.NewService(ScanFixtures.SamplePlatform(), new ScanFindingsStore(StorePath));
        Assert.Equal(marker, reloaded.Findings().SeenUtcMs);

        var earlier = ScanFixtures.NewService(ScanFixtures.SamplePlatform(), new ScanFindingsStore(StorePath), null, () => 5);
        earlier.MarkSeen();
        Assert.Equal(marker, earlier.Findings().SeenUtcMs);
        reloaded.MarkSeen();
        Assert.True(reloaded.Findings().SeenUtcMs >= marker);
    }

    [Fact]
    public async Task Seen_and_unseen_serialize_with_their_wire_names()
    {
        var service = await ServiceWithOneNewItem();
        var json = System.Text.Json.JsonSerializer.Serialize(service.Findings(), Nexus.Service.Serialization.AppJsonContext.Default.ScanFindingsResponse);
        using var doc = System.Text.Json.JsonDocument.Parse(json);

        Assert.Equal(0, doc.RootElement.GetProperty("seenUtcMs").GetInt64());
        Assert.Contains(doc.RootElement.GetProperty("items").EnumerateArray(), e => e.GetProperty("unseen").GetBoolean());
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
