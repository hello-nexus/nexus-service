using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Scan;
using Xunit;

namespace Nexus.Service.Tests.Scan;

public sealed class ScanExplainStateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-scan-state-" + Guid.NewGuid().ToString("N"));
    private long _clock = 1_000_000;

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

    private ScanService NewService(FakeScanPlatform platform, IScanExplainTransport? ai) =>
        ScanFixtures.NewService(platform, new ScanFindingsStore(Path.Combine(_dir, "f.json")), ai, () => Interlocked.Add(ref _clock, 10));

    private static async Task RunScan(ScanService service)
    {
        Assert.True(service.Start().Started);
        await service.Current!;
    }

    private static ScanItem Item(ScanService service, string key) => service.Findings().Items.Single(i => i.Key == key);

    private const string Cam = "nzxt|nzxt cam";

    [Fact]
    public async Task An_answered_item_is_explained_and_the_nexus_and_user_items_are_local_with_their_class_as_the_reason()
    {
        var service = NewService(ScanFixtures.SamplePlatform(), new FakeTransport { Respond = items => FakeTransport.Answer(items) });
        await RunScan(service);

        var cam = Item(service, Cam);
        Assert.Equal(ScanExplainStates.Explained, cam.ExplainState);
        Assert.Null(cam.ExplainReason);
        var locals = service.Findings().Items.Where(i => i.LocalClass is not null).ToList();
        Assert.NotEmpty(locals);
        Assert.All(locals, i =>
        {
            Assert.Equal(ScanExplainStates.Local, i.ExplainState);
            Assert.Equal(i.LocalClass, i.ExplainReason);
        });
    }

    [Fact]
    public async Task A_failed_request_leaves_the_item_pending_with_reason_failed_and_a_later_answer_clears_it()
    {
        var transport = new FakeTransport { Respond = _ => new ScanExplainOutcome(ScanExplainStatus.Failed, null) };
        var service = NewService(ScanFixtures.SamplePlatform(), transport);
        await RunScan(service);

        var cam = Item(service, Cam);
        Assert.Equal(ScanExplainStates.Pending, cam.ExplainState);
        Assert.Equal(ScanExplainReasons.Failed, cam.ExplainReason);

        transport.Respond = items => FakeTransport.Answer(items);
        await RunScan(service);
        Assert.Equal(ScanExplainStates.Explained, Item(service, Cam).ExplainState);
    }

    [Fact]
    public async Task An_item_the_service_held_back_is_pending_deferred_and_an_invalid_answer_is_pending_rejected()
    {
        var camKey = ScanKey.ForRequest(ScanKinds.App, "NZXT CAM 4.76.9", "NZXT, Inc.", null, null);
        var qosKey = ScanKey.ForRequest(ScanKinds.Process, "Qos", null, null, "Qos.exe");
        var transport = new FakeTransport
        {
            Respond = items =>
            {
                var outcome = FakeTransport.Answer(items, new HashSet<string> { camKey });
                foreach (var result in outcome.Response!.Results.Where(r => r.Key == qosKey))
                {
                    result.Category = "not-a-category";
                }
                return outcome;
            },
        };
        var service = NewService(ScanFixtures.SamplePlatform(), transport);
        await RunScan(service);

        Assert.Equal(ScanExplainReasons.Deferred, Item(service, Cam).ExplainReason);
        var qos = service.Findings().Items.Single(i => i.Ai is null && i.ExplainReason == ScanExplainReasons.Rejected);
        Assert.Equal(ScanExplainStates.Pending, qos.ExplainState);
    }

    [Fact]
    public async Task An_account_without_the_feature_or_an_unofficial_build_is_unavailable_not_pending()
    {
        var inactive = new FakeTransport { Active = false };
        var service = NewService(ScanFixtures.SamplePlatform(), inactive);
        await RunScan(service);
        var cam = Item(service, Cam);
        Assert.Equal(ScanExplainStates.Unavailable, cam.ExplainState);
        Assert.Equal(ScanExplainReasons.NotEntitled, cam.ExplainReason);

        var none = NewService(ScanFixtures.SamplePlatform(), null);
        await RunScan(none);
        Assert.Equal(ScanExplainStates.Unavailable, Item(none, Cam).ExplainState);
        Assert.Equal(ScanExplainReasons.NotEntitled, Item(none, Cam).ExplainReason);
    }

    [Fact]
    public async Task An_item_not_yet_tried_is_pending_queued()
    {
        var transport = new FakeTransport { Respond = items => FakeTransport.Answer(items) };
        var service = NewService(ScanFixtures.SamplePlatform(), transport);
        await RunScan(service);
        var store = new ScanFindingsStore(Path.Combine(_dir, "f.json"));
        store.Update(f => f.Items.Single(i => i.Key == Cam).Ai = null);

        var reloaded = ScanFixtures.NewService(ScanFixtures.SamplePlatform(), store, transport);
        var cam = reloaded.Findings().Items.Single(i => i.Key == Cam);

        Assert.Equal(ScanExplainStates.Pending, cam.ExplainState);
        Assert.Equal(ScanExplainReasons.Queued, cam.ExplainReason);
    }

    [Fact]
    public async Task An_item_with_nothing_left_to_send_after_private_text_is_removed_is_unavailable_unsendable()
    {
        var platform = ScanFixtures.SamplePlatform();
        platform.Build = _ =>
        {
            var inv = ScanFixtures.Sample();
            inv.Programs.Add(new ScanProgram("alice", "Acme Tools", null, null, null, false));
            return inv;
        };
        var service = NewService(platform, new FakeTransport { Respond = items => FakeTransport.Answer(items) });
        await RunScan(service);

        var hidden = service.Findings().Items.Single(i => i.Name == "alice");
        Assert.Equal(ScanExplainStates.Unavailable, hidden.ExplainState);
        Assert.Equal(ScanExplainReasons.Unsendable, hidden.ExplainReason);
    }

    [Fact]
    public async Task A_gone_item_without_an_answer_is_unavailable_gone()
    {
        var platform = ScanFixtures.SamplePlatform();
        var service = NewService(platform, new FakeTransport { Respond = _ => new ScanExplainOutcome(ScanExplainStatus.Failed, null) });
        await RunScan(service);
        platform.Build = _ =>
        {
            var inv = ScanFixtures.Sample();
            inv.Programs.RemoveAll(p => p.Name.StartsWith("NZXT", StringComparison.Ordinal));
            inv.Services.RemoveAll(s => s.Name == "CAMService");
            inv.Tasks.RemoveAll(t => t.FullPath.Contains("NZXT", StringComparison.Ordinal));
            inv.Processes.RemoveAll(p => p.Name == "service");
            return inv;
        };
        await RunScan(service);

        var cam = Item(service, Cam);
        Assert.Equal("gone", cam.Status);
        Assert.Equal(ScanExplainStates.Unavailable, cam.ExplainState);
        Assert.Equal(ScanExplainReasons.Gone, cam.ExplainReason);
    }

    [Fact]
    public async Task After_a_restart_a_non_entitled_account_reads_unavailable_without_a_scan_and_issues_survive()
    {
        var path = Path.Combine(_dir, "f.json");
        var failing = new FakeTransport { Respond = _ => new ScanExplainOutcome(ScanExplainStatus.Failed, null) };
        var first = ScanFixtures.NewService(ScanFixtures.SamplePlatform(), new ScanFindingsStore(path), failing, () => Interlocked.Add(ref _clock, 10));
        await RunScan(first);

        var restarted = ScanFixtures.NewService(ScanFixtures.SamplePlatform(), new ScanFindingsStore(path), failing, () => Interlocked.Add(ref _clock, 10));
        Assert.Equal(ScanExplainReasons.Failed, Item(restarted, Cam).ExplainReason);

        var noPro = new FakeTransport { Active = false };
        var later = ScanFixtures.NewService(ScanFixtures.SamplePlatform(), new ScanFindingsStore(path), noPro, () => Interlocked.Add(ref _clock, 10));
        Assert.True(await later.IsEntitledAsync(CancellationToken.None) is false);
        var cam = Item(later, Cam);
        Assert.Equal(ScanExplainStates.Unavailable, cam.ExplainState);
        Assert.Equal(ScanExplainReasons.NotEntitled, cam.ExplainReason);
    }

    [Fact]
    public async Task An_unsendable_reason_survives_a_restart_and_the_bookkeeping_never_reaches_the_wire_or_the_file_as_state()
    {
        var path = Path.Combine(_dir, "f.json");
        var platform = ScanFixtures.SamplePlatform();
        platform.Build = _ =>
        {
            var inv = ScanFixtures.Sample();
            inv.Programs.Add(new ScanProgram("alice", "Acme Tools", null, null, null, false));
            return inv;
        };
        var transport = new FakeTransport { Respond = items => FakeTransport.Answer(items) };
        await RunScan(ScanFixtures.NewService(platform, new ScanFindingsStore(path), transport, () => Interlocked.Add(ref _clock, 10)));

        var restarted = ScanFixtures.NewService(platform, new ScanFindingsStore(path), transport, () => Interlocked.Add(ref _clock, 10));
        var hidden = restarted.Findings().Items.Single(i => i.Name == "alice");
        Assert.Equal(ScanExplainReasons.Unsendable, hidden.ExplainReason);
        Assert.Equal(0, hidden.ExplainAttempts);
        Assert.Null(hidden.ExplainIssue);

        var raw = File.ReadAllText(path);
        Assert.DoesNotContain("explainState", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("explainReason", raw, StringComparison.Ordinal);
        Assert.Contains("explainIssue", raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_request_is_asked_again_once_in_the_same_scan_and_the_second_answer_is_taken()
    {
        var calls = 0;
        var transport = new FakeTransport
        {
            Respond = items => ++calls == 1 ? new ScanExplainOutcome(ScanExplainStatus.Failed, null) : FakeTransport.Answer(items),
        };
        var service = NewService(ScanFixtures.SamplePlatform(), transport);
        await RunScan(service);

        Assert.Equal(2, transport.Requests.Count);
        Assert.Equal(0, service.Status().UnexplainedCount);
        Assert.Equal(ScanExplainStates.Explained, Item(service, Cam).ExplainState);
    }

    [Fact]
    public async Task Actions_read_signers_fresh_while_scans_use_what_they_remember()
    {
        var platform = ScanFixtures.SamplePlatform();
        var service = NewService(platform, new FakeTransport { Respond = items => FakeTransport.Answer(items) });
        await RunScan(service);
        Assert.Equal(0, platform.FreshSignerReads);

        await service.SetStartupAsync(Cam, enabled: false, CancellationToken.None);

        Assert.True(platform.FreshSignerReads > 0);
    }
}
