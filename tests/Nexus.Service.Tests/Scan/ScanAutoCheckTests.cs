using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Monitoring.Events;
using Nexus.Service.Scan;
using Xunit;

namespace Nexus.Service.Tests.Scan;

public sealed class ScanAutoCheckTests : IDisposable
{
    private static readonly long Hour = (long)TimeSpan.FromHours(1).TotalMilliseconds;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-scan-auto-" + Guid.NewGuid().ToString("N"));
    private readonly List<(string Kind, string Label, string? Detail)> _events = new();
    private long _now = 1_800_000_000_000;
    private bool _busy;
    private readonly FakeScanPlatform _platform = ScanFixtures.SamplePlatform();
    private readonly FakeTransport _transport = new() { Respond = items => FakeTransport.Answer(items) };
    private readonly ScanFindingsStore _store;
    private readonly ScanService _scan;
    private readonly ScanAutoCheck _check;

    public ScanAutoCheckTests()
    {
        _store = new ScanFindingsStore(Path.Combine(_dir, "f.json"));
        _scan = ScanFixtures.NewService(_platform, _store, _transport, () => Interlocked.Read(ref _now));
        _check = new ScanAutoCheck(_scan, () => _busy, (k, l, d) => _events.Add((k, l, d)), () => Interlocked.Read(ref _now));
    }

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

    private async Task FirstScan()
    {
        Assert.True(_scan.Start().Started);
        await _scan.Current!;
        Assert.True(_scan.FirstScanCompleted);
    }

    private void MarkFirstScanDone() => _store.Update(f => f.FirstScan.CompletedUtcMs = 1);

    private void Advance(long ms) => Interlocked.Add(ref _now, ms);

    [Fact]
    public async Task Nothing_runs_before_the_first_scan_or_while_the_last_scan_is_under_a_day_old()
    {
        Assert.Equal(ScanAutoCheckResult.NotDue, await _check.RunIfDueAsync(CancellationToken.None));
        Assert.Equal(0, _platform.Collects);

        await FirstScan();
        Advance(23 * Hour);
        Assert.Equal(ScanAutoCheckResult.NotDue, await _check.RunIfDueAsync(CancellationToken.None));
        Assert.Equal(1, _platform.Collects);
        Assert.Empty(_events);
    }

    [Fact]
    public async Task A_scan_older_than_a_day_runs_by_itself_and_records_one_handled_event_with_counts()
    {
        await FirstScan();
        var before = _scan.Findings().Items.Count(i => i.Status == "present");
        Advance(25 * Hour);
        _platform.Build = _ =>
        {
            var inv = ScanFixtures.Sample();
            inv.Programs.Add(new ScanProgram("Fresh Tool", "Fresh Co", null, null, null, false));
            return inv;
        };

        var result = await _check.RunIfDueAsync(CancellationToken.None);

        Assert.Equal(ScanAutoCheckResult.Completed, result);
        Assert.Equal(2, _platform.Collects);
        var e = Assert.Single(_events);
        Assert.Equal("auto.scan-checked", e.Kind);
        Assert.Equal(ScanAutoCheck.Label, e.Label);
        Assert.Equal($"items={before + 1};new=1;recommended=0", e.Detail);
        Assert.Equal(_now, _scan.LastScanUtcMs);
    }

    [Fact]
    public async Task Only_items_without_an_answer_are_sent_to_the_api_on_a_re_check()
    {
        await FirstScan();
        _transport.Requests.Clear();
        Advance(25 * Hour);

        await _check.RunIfDueAsync(CancellationToken.None);

        Assert.Empty(_transport.Requests);
    }

    [Fact]
    public async Task A_game_or_focus_mode_defers_the_check_and_it_runs_once_the_way_is_clear()
    {
        await FirstScan();
        Advance(25 * Hour);
        _busy = true;

        Assert.Equal(ScanAutoCheckResult.Deferred, await _check.RunIfDueAsync(CancellationToken.None));
        Assert.Equal(1, _platform.Collects);
        _busy = false;
        Assert.Equal(ScanAutoCheckResult.Completed, await _check.RunIfDueAsync(CancellationToken.None));
        Assert.Equal(2, _platform.Collects);
    }

    [Fact]
    public async Task A_scan_already_running_defers_the_check_without_starting_another()
    {
        await FirstScan();
        Advance(25 * Hour);
        _platform.Gate = new ManualResetEventSlim(false);
        Assert.True(_scan.Start().Started);

        Assert.Equal(ScanAutoCheckResult.Deferred, await _check.RunIfDueAsync(CancellationToken.None));

        _platform.Gate.Set();
        await _scan.Current!;
        Assert.Equal(2, _platform.Collects);
        Assert.Empty(_events);
    }

    [Fact]
    public async Task Without_wingman_pro_nothing_runs()
    {
        await FirstScan();
        Advance(25 * Hour);
        _transport.Active = false;

        Assert.Equal(ScanAutoCheckResult.NotDue, await _check.RunIfDueAsync(CancellationToken.None));
        Assert.Equal(1, _platform.Collects);
    }

    [Fact]
    public async Task Unexplained_items_get_a_quiet_re_check_after_six_hours_with_no_event()
    {
        await FirstScan();
        Assert.Equal(0, _scan.UnexplainedCount);

        _transport.Respond = _ => new ScanExplainOutcome(ScanExplainStatus.Failed, null);
        _platform.Build = _ =>
        {
            var inv = ScanFixtures.Sample();
            inv.Programs.Add(new ScanProgram("Late Tool", "Late Co", null, null, null, false));
            return inv;
        };
        Advance(Hour);
        Assert.True(_scan.Start().Started);
        await _scan.Current!;
        Assert.Equal(1, _scan.UnexplainedCount);

        Advance(5 * Hour);
        Assert.Equal(ScanAutoCheckResult.NotDue, await _check.RunIfDueAsync(CancellationToken.None));
        Advance(2 * Hour);
        _transport.Respond = items => FakeTransport.Answer(items);
        Assert.Equal(ScanAutoCheckResult.Completed, await _check.RunIfDueAsync(CancellationToken.None));
        Assert.Equal(0, _scan.UnexplainedCount);
        Assert.Empty(_events);
    }

    [Fact]
    public async Task A_failed_scan_records_nothing()
    {
        await FirstScan();
        Advance(25 * Hour);
        _platform.Build = _ => throw new InvalidOperationException("boom");

        Assert.Equal(ScanAutoCheckResult.Failed, await _check.RunIfDueAsync(CancellationToken.None));
        Assert.Empty(_events);
    }

    [Fact]
    public async Task The_worker_waits_well_past_boot_then_checks_on_a_jittered_cadence()
    {
        await FirstScan();
        Advance(25 * Hour);
        var waits = new List<TimeSpan>();
        using var cts = new CancellationTokenSource();
        var worker = new ScanAutoCheckWorker(
            _check,
            _scan,
            (span, token) =>
            {
                waits.Add(span);
                if (waits.Count == 3)
                {
                    cts.Cancel();
                }
                return Task.CompletedTask;
            },
            () => 0.5);

        await worker.StartAsync(cts.Token);
        await worker.ExecuteTask!;

        Assert.True(waits[0] >= TimeSpan.FromMinutes(8));
        Assert.Equal(TimeSpan.FromMinutes(8) + TimeSpan.FromMinutes(3.5), waits[0]);
        Assert.Equal(ScanAutoCheckWorker.AfterRunEvery, waits[1]);
        Assert.Equal(ScanAutoCheckWorker.NotDueEvery, waits[2]);
        Assert.Equal(2, _platform.Collects);
    }

    [Theory]
    [InlineData(0.0, 0.8)]
    [InlineData(1.0, 1.2)]
    public void Waits_stay_within_a_fifth_of_their_base(double random, double factor)
    {
        var worker = new ScanAutoCheckWorker(_check, _scan, random: () => random);

        Assert.Equal(TimeSpan.FromTicks((long)(ScanAutoCheckWorker.DeferredEvery.Ticks * factor)), worker.NextWait(ScanAutoCheckResult.Deferred));
    }

    [Fact]
    public void Detail_is_the_three_counts()
    {
        Assert.Equal("items=144;new=3;recommended=9", ScanAutoCheck.Detail(new ScanCheckSummary(144, 3, 9)));
        Assert.Equal("auto.scan-checked", HandledEventKinds.ScanChecked);
    }

    private void AddProgram(string name, string publisher)
    {
        _platform.Build = _ =>
        {
            var inv = ScanFixtures.Sample();
            inv.Programs.Add(new ScanProgram(name, publisher, null, null, null, false));
            return inv;
        };
    }

    [Fact]
    public async Task An_item_that_can_never_be_answered_does_not_start_a_retry_scan()
    {
        AddProgram("alice", "Acme Tools");
        await FirstScan();
        Assert.Equal(0, _scan.RetryableCount);
        Assert.Equal(1, _scan.UnexplainedCount);

        Advance(7 * Hour);

        Assert.Equal(ScanAutoCheckResult.NotDue, await _check.RunIfDueAsync(CancellationToken.None));
        Assert.Equal(1, _platform.Collects);
    }

    [Fact]
    public async Task An_item_whose_request_matches_another_takes_that_answer()
    {
        _platform.Build = _ =>
        {
            var inv = ScanFixtures.Sample();
            inv.Programs.Add(new ScanProgram("Foo", "Acme Tools", null, null, null, false));
            inv.Programs.Add(new ScanProgram("alice Foo", "Acme Tools", null, null, null, false));
            return inv;
        };

        await FirstScan();

        var items = _scan.Findings().Items.Where(i => i.Publisher == "Acme Tools").ToList();
        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.Equal(ScanExplainStates.Explained, i.ExplainState));
        Assert.Equal(0, _scan.UnexplainedCount);
    }

    [Fact]
    public async Task A_repeatedly_rejected_item_backs_off_and_stops_counting_as_retryable()
    {
        AddProgram("Odd Tool", "Odd Co");
        _transport.Respond = items =>
        {
            var outcome = FakeTransport.Answer(items);
            foreach (var r in outcome.Response!.Results.Where(r => r.What == "does a thing" && r.Key.StartsWith("odd|", StringComparison.Ordinal)))
            {
                r.Category = "nonsense";
            }
            return outcome;
        };
        await FirstScan();
        Assert.Equal(1, _scan.UnexplainedCount);
        Assert.Equal(0, _scan.RetryableCount);

        Advance(7 * Hour);
        Assert.Equal(1, _scan.RetryableCount);
        Assert.Equal(ScanAutoCheckResult.Completed, await _check.RunIfDueAsync(CancellationToken.None));

        Advance(7 * Hour);
        Assert.Equal(0, _scan.RetryableCount);
        Advance(6 * Hour);
        Assert.Equal(1, _scan.RetryableCount);
    }

    [Fact]
    public async Task Quiet_retries_never_move_the_daily_schedule_so_the_event_still_fires_on_time()
    {
        AddProgram("Late Tool", "Late Co");
        _transport.Respond = _ => new ScanExplainOutcome(ScanExplainStatus.Failed, null);
        Assert.True(_scan.Start().Started);
        await _scan.Current!;
        var first = _scan.LastCheckUtcMs;
        Assert.True(_scan.RetryableCount > 0);
        MarkFirstScanDone();

        Advance(7 * Hour);
        Assert.Equal(ScanAutoCheckResult.Completed, await _check.RunIfDueAsync(CancellationToken.None));
        Advance(7 * Hour);
        Assert.Equal(ScanAutoCheckResult.Completed, await _check.RunIfDueAsync(CancellationToken.None));
        Assert.Empty(_events);
        Assert.Equal(first, _scan.LastCheckUtcMs);

        Advance(11 * Hour);
        Assert.Equal(ScanAutoCheckResult.Completed, await _check.RunIfDueAsync(CancellationToken.None));
        Assert.Single(_events);
        Assert.True(_scan.LastCheckUtcMs > first);
    }

    [Fact]
    public async Task A_clock_moved_back_counts_as_due()
    {
        await FirstScan();
        Advance(-2 * Hour);

        Assert.Equal(ScanAutoCheckResult.Completed, await _check.RunIfDueAsync(CancellationToken.None));
        Assert.Single(_events);
        Assert.Equal(_now, _scan.LastCheckUtcMs);
    }

    [Fact]
    public async Task A_manual_scan_counts_as_the_check_of_the_day()
    {
        await FirstScan();
        Advance(20 * Hour);
        Assert.True(_scan.Start().Started);
        await _scan.Current!;
        Advance(10 * Hour);

        Assert.Equal(ScanAutoCheckResult.NotDue, await _check.RunIfDueAsync(CancellationToken.None));
    }

    [Fact]
    public async Task The_worker_waits_again_after_the_pc_slept_and_stops_at_once_when_scans_are_unsupported()
    {
        await FirstScan();
        var waits = new List<TimeSpan>();
        using var cts = new CancellationTokenSource();
        var worker = new ScanAutoCheckWorker(
            _check,
            _scan,
            (span, token) =>
            {
                waits.Add(span);
                // The second wait is the one that spans a night's sleep.
                if (waits.Count == 2)
                {
                    Advance(8 * Hour);
                }
                if (waits.Count == 4)
                {
                    cts.Cancel();
                }
                return Task.CompletedTask;
            },
            () => 0.5,
            () => Interlocked.Read(ref _now));

        await worker.StartAsync(cts.Token);
        await worker.ExecuteTask!;

        Assert.Equal(TimeSpan.FromMinutes(11.5), waits[0]);
        Assert.Equal(ScanAutoCheckWorker.NotDueEvery, waits[1]);
        Assert.Equal(TimeSpan.FromMinutes(11.5), waits[2]);

        var none = ScanFixtures.NewService(new UnsupportedScanPlatform(), new ScanFindingsStore(Path.Combine(_dir, "u.json")));
        var idle = new ScanAutoCheckWorker(new ScanAutoCheck(none, () => false, (_, _, _) => { }), none, (_, _) => throw new InvalidOperationException("must not wait"));
        await idle.StartAsync(CancellationToken.None);
        await idle.ExecuteTask!;
    }
}
