using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Scan;
using Xunit;

namespace Nexus.Service.Tests.Scan;

public sealed class ScanCleanupTests : IDisposable
{
    private const string Cam = "nzxt|nzxt cam";
    private const string Spotify = "spotify|spotify";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-scan-" + Guid.NewGuid().ToString("N"));
    private long _clock = 5_000_000;

    private string StorePath => Path.Combine(_dir, "scan-findings.json");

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

    private ScanService NewService(FakeScanPlatform platform, IScanExplainTransport? ai = null) =>
        ScanFixtures.NewService(platform, new ScanFindingsStore(StorePath), ai ?? new FakeTransport { Respond = items => FakeTransport.Answer(items) }, () => Interlocked.Add(ref _clock, 10));

    private static async Task<ScanService> Scanned(ScanService service)
    {
        service.Start();
        await service.Current!;
        return service;
    }

    private static Task<ScanCleanupJobResponse> Run(ScanService service, params (string Key, string Action)[] actions) => RunWith(service, false, actions);

    private static async Task<ScanCleanupJobResponse> RunWith(ScanService service, bool withoutRestorePoint, params (string Key, string Action)[] actions)
    {
        var started = service.StartCleanup(new ScanCleanupBody
        {
            Actions = actions.Select(a => new ScanCleanupAction { Key = a.Key, Action = a.Action }).ToList(),
            ContinueWithoutRestorePoint = withoutRestorePoint,
        });
        Assert.False(started.Error, started.Msg);
        await service.CurrentCleanup!;
        return service.GetCleanup(started.JobId)!;
    }

    [Fact]
    public async Task Actions_run_in_order_one_at_a_time_with_a_single_restore_point_before_the_first_removal()
    {
        var platform = ScanFixtures.SamplePlatform();
        var service = await Scanned(NewService(platform));

        var job = await Run(service, (Cam, ScanActions.Uninstall), (Spotify, ScanActions.RemoveStoreApp), ("|qos.exe", ScanActions.DisableStartup));

        Assert.Equal("done", job.State);
        Assert.All(job.Actions, a => Assert.Equal("done", a.Status));
        Assert.Equal(
            new[] { "restore-point", "uninstall:quiet", "remove-store:SpotifyAB.SpotifyMusic_1.0.0.0_x64__zpdnekdrzrea0", "capture:Qos", "disable:Qos" },
            platform.Calls);
        Assert.True(job.RestorePoint!.Created);
        Assert.Contains("Qos", platform.Disabled);
    }

    [Fact]
    public async Task No_restore_point_is_made_for_disable_and_stop_only_batches()
    {
        var platform = ScanFixtures.SamplePlatform();
        var service = await Scanned(NewService(platform));

        var job = await Run(service, ("|qos.exe", ScanActions.DisableStartup), (Cam, ScanActions.Stop));

        Assert.DoesNotContain("restore-point", platform.Calls);
        Assert.Null(job.RestorePoint);
    }

    [Fact]
    public async Task Without_a_restore_point_removals_wait_for_the_user_and_other_actions_still_run()
    {
        var platform = ScanFixtures.SamplePlatform();
        platform.RestorePointCreated = false;
        var service = await Scanned(NewService(platform));

        var job = await Run(service, (Cam, ScanActions.Uninstall), (Spotify, ScanActions.RemoveStoreApp), ("|qos.exe", ScanActions.DisableStartup));

        Assert.False(job.RestorePoint!.Created);
        Assert.Equal("System Restore is off", job.RestorePoint.Note);
        Assert.Equal("needs-user", job.Actions[0].Status);
        Assert.Contains("restore point", job.Actions[0].Message);
        Assert.Equal("needs-user", job.Actions[1].Status);
        Assert.Equal("done", job.Actions[2].Status);
        Assert.Empty(platform.Launched);
        Assert.DoesNotContain(platform.Calls, c => c.StartsWith("remove-store", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_user_can_continue_without_a_restore_point_explicitly()
    {
        var platform = ScanFixtures.SamplePlatform();
        platform.RestorePointCreated = false;
        var service = await Scanned(NewService(platform));

        var job = await RunWith(service, true, (Cam, ScanActions.Uninstall));

        Assert.Equal("done", job.Actions[0].Status);
        Assert.Single(platform.Launched);
    }

    [Fact]
    public async Task Quiet_uninstall_falls_back_to_the_interactive_command_and_waits_for_the_user()
    {
        var platform = ScanFixtures.SamplePlatform();
        platform.LaunchFunc = plan => plan.Quiet ? new ScanLaunchResult(false, false, "a silent uninstaller must be signed by the publisher") : new ScanLaunchResult(true, true, null);
        platform.InstalledChecksBeforeGone = 3;
        var service = await Scanned(NewService(platform));

        var job = await Run(service, (Cam, ScanActions.Uninstall));

        Assert.Equal(new[] { "restore-point", "uninstall:quiet", "uninstall:interactive" }, platform.Calls);
        Assert.Equal("done", job.Actions[0].Status);
        Assert.Equal(@"C:\Program Files\NZXT CAM\unins000.exe", platform.Launched.Last().Exe);
        Assert.Equal("/VERYSILENT", platform.Launched.First().Arguments);
    }

    [Fact]
    public async Task An_uninstaller_that_never_finishes_fails_the_action_and_the_batch_moves_on()
    {
        var platform = ScanFixtures.SamplePlatform();
        platform.UninstallCompletes = false;
        var service = await Scanned(NewService(platform));

        var job = await Run(service, (Cam, ScanActions.Uninstall), ("|qos.exe", ScanActions.DisableStartup));

        Assert.Equal("failed", job.Actions[0].Status);
        Assert.Equal("done", job.Actions[1].Status);
        Assert.DoesNotContain(service.Findings().Changes, c => c.Type == "cleaned" && c.Action == "uninstall");
    }

    [Fact]
    public async Task Refused_actions_fail_without_touching_the_platform()
    {
        var platform = ScanFixtures.SamplePlatform();
        var service = await Scanned(NewService(platform));
        service.SetMark("|qos.exe", "known", null);
        var store = new ScanFindingsStore(StorePath);
        store.Update(f => f.Items.Single(i => i.Key == Spotify).Ai = new ScanAi { Category = "essential" });
        service = ScanFixtures.NewService(platform, store, null, () => Interlocked.Add(ref _clock, 10));

        var nexus = ScanKey.ForProgram("Nexus", "Nexus version 3.1.14");
        var job = await Run(
            service,
            ("nobody|nothing", ScanActions.Uninstall),
            (nexus, ScanActions.Stop),
            ("|qos.exe", ScanActions.DisableStartup),
            (Spotify, ScanActions.RemoveStoreApp),
            ("microsoft|microsoft edge", ScanActions.Uninstall),
            ("|portable.exe", ScanActions.Uninstall));

        Assert.All(job.Actions, a => Assert.Equal("failed", a.Status));
        Assert.Empty(platform.Launched);
        Assert.Empty(platform.Disabled);
        Assert.DoesNotContain(platform.Calls, c => c.StartsWith("remove-store", StringComparison.Ordinal) || c == "stop");
    }

    [Fact]
    public async Task Store_removal_is_refused_when_the_package_name_is_malformed()
    {
        var platform = ScanFixtures.SamplePlatform();
        platform.Build = _ =>
        {
            var inv = ScanFixtures.Sample();
            var i = inv.Programs.FindIndex(p => p.IsStoreApp);
            inv.Programs[i] = new ScanProgram("Spotify", "Spotify AB", inv.Programs[i].InstallLocation, null, null, true) { PackageFullName = "bad name; calc" };
            return inv;
        };
        var service = await Scanned(NewService(platform));

        var job = await Run(service, (Spotify, ScanActions.RemoveStoreApp));

        Assert.Equal("failed", job.Actions[0].Status);
        Assert.DoesNotContain(platform.Calls, c => c.StartsWith("remove-store", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("SpotifyAB.SpotifyMusic_1.0.0.0_x64__zpdnekdrzrea0", true)]
    [InlineData("Vendor.App_2.1.0.0_neutral_~_8wekyb3d8bbwe", false)]
    [InlineData("Vendor.App_2.1.0.0_neutral__8wekyb3d8bbwe", true)]
    [InlineData("a b_1_x64__zpdnekdrzrea0", false)]
    [InlineData("App_1.0_x64__short", false)]
    [InlineData("..\\evil_1.0_x64__zpdnekdrzrea0", false)]
    [InlineData("", false)]
    public void Package_full_names_are_validated_strictly(string name, bool valid) =>
        Assert.Equal(valid, ScanStorePackage.IsValidFullName(name));

    [Fact]
    public async Task Measured_results_become_cleaned_changes_and_reclaimed_totals()
    {
        var platform = ScanFixtures.SamplePlatform();
        platform.RunningPids.Add(10);
        var service = await Scanned(NewService(platform));

        var job = await Run(service, (Cam, ScanActions.Stop), (Spotify, ScanActions.RemoveStoreApp), ("|qos.exe", ScanActions.DisableStartup));

        Assert.Equal(40, job.Actions[0].FreedMemMb);
        Assert.Equal(300, job.Actions[1].FreedDiskMb);
        var found = service.Findings();
        Assert.Equal(40, found.Reclaimed.MemMb);
        Assert.Equal(300, found.Reclaimed.DiskMb);
        Assert.Equal(1, found.Reclaimed.StartupItems);
        Assert.True(found.Reclaimed.SinceUtcMs > 0);
        var cleaned = found.Changes.Where(c => c.Type == "cleaned").ToList();
        Assert.Equal(3, cleaned.Count);
        Assert.Contains(cleaned, c => c.Action == "stop" && c.FreedMemMb == 40);
        Assert.Contains(cleaned, c => c.Action == "remove-store-app" && c.FreedDiskMb == 300);
    }

    [Fact]
    public void Invalid_requests_are_rejected_before_a_job_exists()
    {
        var service = ScanFixtures.NewService(ScanFixtures.SamplePlatform(), new ScanFindingsStore(StorePath));

        Assert.True(service.StartCleanup(null).Error);
        Assert.True(service.StartCleanup(new ScanCleanupBody { Actions = new() }).Error);
        Assert.True(service.StartCleanup(new ScanCleanupBody { Actions = new() { new ScanCleanupAction { Key = "k", Action = "format-disk" } } }).Error);
        Assert.True(service.StartCleanup(new ScanCleanupBody { Actions = new() { new ScanCleanupAction { Key = "", Action = "stop" } } }).Error);
        var twice = new ScanCleanupAction { Key = "k", Action = "stop" };
        Assert.True(service.StartCleanup(new ScanCleanupBody { Actions = new() { twice, new ScanCleanupAction { Key = "k", Action = "stop" } } }).Error);
        Assert.Null(service.GetCleanup("missing"));
    }

    [Fact]
    public async Task One_cleanup_at_a_time_and_no_scan_starts_while_it_runs()
    {
        var platform = ScanFixtures.SamplePlatform();
        var service = await Scanned(NewService(platform));
        platform.Gate = new ManualResetEventSlim(false);

        var first = service.StartCleanup(new ScanCleanupBody { Actions = new() { new ScanCleanupAction { Key = "|qos.exe", Action = ScanActions.DisableStartup } } });
        var second = service.StartCleanup(new ScanCleanupBody { Actions = new() { new ScanCleanupAction { Key = Cam, Action = ScanActions.Stop } } });

        Assert.False(first.Error);
        Assert.True(second.Error);
        Assert.False(service.Start().Started);
        Assert.Equal("running", service.GetCleanup(first.JobId)!.State);
        platform.Gate.Set();
        await service.CurrentCleanup!;
        Assert.Equal("done", service.GetCleanup(first.JobId)!.State);
        Assert.True(service.Start().Started);
        await service.Current!;
    }

    [Fact]
    public async Task Cleanup_is_refused_while_a_scan_runs()
    {
        var platform = ScanFixtures.SamplePlatform();
        var service = await Scanned(NewService(platform));
        platform.Gate = new ManualResetEventSlim(false);
        service.Start();

        Assert.True(service.StartCleanup(new ScanCleanupBody { Actions = new() { new ScanCleanupAction { Key = Cam, Action = ScanActions.Stop } } }).Error);

        platform.Gate.Set();
        await service.Current!;
    }

    [Fact]
    public async Task A_key_already_in_the_running_job_is_refused_with_a_code_and_the_active_job_is_reported_for_resume()
    {
        var platform = ScanFixtures.SamplePlatform();
        var service = await Scanned(NewService(platform));
        platform.Gate = new ManualResetEventSlim(false);

        var first = service.StartCleanup(new ScanCleanupBody { Actions = new() { new ScanCleanupAction { Key = Cam, Action = ScanActions.Stop } } });
        var same = service.StartCleanup(new ScanCleanupBody { Actions = new() { new ScanCleanupAction { Key = Cam, Action = ScanActions.Uninstall } } });
        var other = service.StartCleanup(new ScanCleanupBody { Actions = new() { new ScanCleanupAction { Key = "|qos.exe", Action = ScanActions.DisableStartup } } });

        Assert.Equal(ScanCodes.AlreadyQueued, same.Code);
        Assert.Equal(first.JobId, same.JobId);
        Assert.Equal(ScanCodes.CleanupRunning, other.Code);
        Assert.Equal(first.JobId, service.Findings().ActiveCleanupJobId);

        platform.Gate.Set();
        await service.CurrentCleanup!;
        Assert.Null(service.Findings().ActiveCleanupJobId);
    }

    [Fact]
    public async Task A_single_uninstall_is_refused_while_that_items_uninstaller_may_still_be_open()
    {
        var platform = ScanFixtures.SamplePlatform();
        var service = await Scanned(NewService(platform));

        var first = await service.UninstallAsync(Cam, CancellationToken.None);
        var second = await service.UninstallAsync(Cam, CancellationToken.None);
        var cleanup = service.StartCleanup(new ScanCleanupBody { Actions = new() { new ScanCleanupAction { Key = Cam, Action = ScanActions.Uninstall } } });

        Assert.False(first.Error);
        Assert.True(second.Error);
        Assert.Equal(ScanCodes.UninstallerRunning, second.Code);
        Assert.Equal(ScanCodes.UninstallerRunning, cleanup.Code);
        Assert.Single(platform.Launched);
    }

    [Fact]
    public async Task A_failed_batch_uninstall_frees_the_item_for_another_try()
    {
        var platform = ScanFixtures.SamplePlatform();
        platform.UninstallCompletes = false;
        var service = await Scanned(NewService(platform));

        var job = await Run(service, (Cam, ScanActions.Uninstall));

        Assert.Equal(ScanCodes.UninstallerNotFinished, job.Actions[0].Code);
        Assert.False(service.UninstallerRunning(Cam));
    }

    [Fact]
    public async Task Every_failure_carries_a_stable_code_beside_its_message()
    {
        var platform = ScanFixtures.SamplePlatform();
        platform.RestorePointCreated = false;
        platform.LaunchResult = new ScanLaunchResult(false, false, "uninstaller signer does not match the publisher");
        var service = await Scanned(NewService(platform));

        var job = await Run(service, ("nobody|nothing", ScanActions.Stop), ("microsoft|microsoft edge", ScanActions.Stop), (Cam, ScanActions.Uninstall));

        Assert.Equal(ScanCodes.NotFound, job.Actions[0].Code);
        Assert.Equal(ScanCodes.RefusedProtected, job.Actions[1].Code);
        Assert.Equal(ScanCodes.RestorePointFailed, job.Actions[2].Code);
        Assert.All(job.Actions, a => Assert.False(string.IsNullOrEmpty(a.Message)));

        var forced = await RunWith(service, true, (Cam, ScanActions.Uninstall));
        Assert.Equal(ScanCodes.UninstallerRefused, forced.Actions[0].Code);
        Assert.Equal("uninstaller signer does not match the publisher", forced.Actions[0].Message);
    }

    [Fact]
    public void The_continue_without_restore_point_flag_has_a_fixed_wire_name()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new ScanCleanupBody { ContinueWithoutRestorePoint = true }, Nexus.Service.Serialization.AppJsonContext.Default.ScanCleanupBody);
        var back = System.Text.Json.JsonSerializer.Deserialize("""{"actions":[{"key":"k","action":"stop"}],"continueWithoutRestorePoint":true}""", Nexus.Service.Serialization.AppJsonContext.Default.ScanCleanupBody);

        Assert.Contains("\"continueWithoutRestorePoint\":true", json, StringComparison.Ordinal);
        Assert.True(back!.ContinueWithoutRestorePoint);
        Assert.Equal("stop", back.Actions![0].Action);
    }
}
