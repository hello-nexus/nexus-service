using Nexus.Service.Peripherals.LianLiWireless;
using Xunit;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3TxBudgetTests
{
    private long _nowMs = 1_000_000;

    private Slv3TxBudget Create() => new(new object(), () => _nowMs);

    [Fact]
    public void A_recovery_upload_is_admitted_before_a_regular_one_that_queued_first()
    {
        var budget = Create();
        var regular = budget.Enqueue("A", Slv3UploadPriority.Regular, latePasses: false);
        var recovery = budget.Enqueue("B", Slv3UploadPriority.Recovery, latePasses: false);

        Assert.False(budget.TryAdmit(regular, 50));
        Assert.True(budget.TryAdmit(recovery, 50));
        Assert.True(budget.TryAdmit(regular, 50));
    }

    [Fact]
    public void Every_new_upload_goes_before_any_late_passes_and_recovery_before_regular_within_each()
    {
        var budget = Create();
        var regularLate = budget.Enqueue("A", Slv3UploadPriority.Regular, latePasses: true);
        var recoveryLate = budget.Enqueue("C", Slv3UploadPriority.Recovery, latePasses: true);
        var regular = budget.Enqueue("B", Slv3UploadPriority.Regular, latePasses: false);

        Assert.False(budget.TryAdmit(recoveryLate, 10));
        Assert.True(budget.TryAdmit(regular, 10));
        Assert.False(budget.TryAdmit(regularLate, 10));
        Assert.True(budget.TryAdmit(recoveryLate, 10));
        Assert.True(budget.TryAdmit(regularLate, 10));
    }

    [Fact]
    public void The_head_waits_until_its_burst_fits_and_blocks_smaller_uploads_behind_it()
    {
        var budget = Create();
        budget.Add(150);
        var head = budget.Enqueue("A", Slv3UploadPriority.Regular, latePasses: false);
        var small = budget.Enqueue("B", Slv3UploadPriority.Regular, latePasses: false);

        Assert.False(budget.TryAdmit(head, 90));
        Assert.False(budget.TryAdmit(small, 10));
        Assert.True(budget.QueuedFor("A"));

        _nowMs += Slv3TxBudget.WindowMs + 1;
        Assert.True(budget.TryAdmit(head, 90));
        budget.Add(90);
        Assert.False(budget.QueuedFor("A"));
        Assert.True(budget.TryAdmit(small, 10));
    }

    [Fact]
    public void A_burst_larger_than_the_whole_budget_goes_alone_into_an_empty_second()
    {
        var budget = Create();
        Write(budget, 1);
        var big = budget.Enqueue("A", Slv3UploadPriority.Recovery, latePasses: false);

        Assert.False(budget.TryAdmit(big, Slv3TxBudget.PayloadsPerSecond + 50));
        _nowMs += Slv3TxBudget.WindowMs + 1;
        Assert.True(budget.TryAdmit(big, Slv3TxBudget.PayloadsPerSecond + 50));
    }

    private const int ResendLimit = Slv3TxBudget.PayloadsPerSecond - Slv3TxBudget.ResendReserve;

    private void Write(Slv3TxBudget budget, int count)
    {
        budget.Add(count);
        for (var i = 0; i < count; i++) budget.NoteWrite();
    }

    private void AdmitResend(Slv3TxBudget budget, int cost)
    {
        Assert.True(budget.TryAdmit(budget.Enqueue("R", Slv3UploadPriority.Recovery, latePasses: false), cost));
        Write(budget, cost);
    }

    [Fact]
    public void A_resend_counts_what_was_really_written_and_what_started_sends_still_owe()
    {
        var budget = Create();
        // Booked long ago but written now, like late passes behind a stalled TX.
        budget.Add(100);
        _nowMs += Slv3TxBudget.WindowMs + 1;
        for (var i = 0; i < 100; i++) budget.NoteWrite();
        var started = budget.Reserve(20);

        var resend = budget.Enqueue("R", Slv3UploadPriority.Recovery, latePasses: false);
        Assert.False(budget.TryAdmit(resend, ResendLimit - 119));
        Assert.True(budget.TryAdmit(resend, ResendLimit - 120));
        budget.Release(started);
        Assert.True(budget.YieldFrame(20));
    }

    [Fact]
    public void The_stricter_count_lasts_until_a_second_after_the_last_payload_of_a_resend()
    {
        var budget = Create();
        AdmitResend(budget, 30);
        var late = budget.Reserve(10, resend: true);
        Write(budget, ResendLimit - 40);

        _nowMs += 5_000;
        Write(budget, ResendLimit - 10);
        Assert.False(budget.YieldFrame(1));
        for (var i = 0; i < 10; i++) budget.Take(late);
        budget.Release(late);
        _nowMs += Slv3TxBudget.WindowMs;
        Assert.False(budget.YieldFrame(11));
        _nowMs += 1;
        Assert.True(budget.YieldFrame(Slv3TxBudget.PayloadsPerSecond));
    }

    [Fact]
    public void A_one_time_frame_waits_for_room_and_then_goes_ahead_of_the_queue()
    {
        var budget = Create();
        // Near a resend the stricter limit would refuse this one.
        Write(budget, 60);
        Assert.True(budget.TryFrame("A", 116));
        Write(budget, 110);
        Assert.False(budget.TryFrame("A", 116));
        Assert.True(budget.HasClaim("A"));

        _nowMs += Slv3TxBudget.WindowMs + 1;
        Assert.True(budget.TryFrame("A", 116));
        AdmitResend(budget, 100);
        Assert.False(budget.TryFrame("A", 116));
        Assert.True(budget.HasClaim("A"));
        // The queue and live frames leave the claimed room alone, and a later claim does not overtake it.
        var regular = budget.Enqueue("B", Slv3UploadPriority.Regular, latePasses: false);
        Assert.False(budget.TryAdmit(regular, 10));
        Assert.False(budget.YieldFrame(5));
        Assert.False(budget.TryFrame("C", 6));

        for (var waited = 0; waited < Slv3TxBudget.WindowMs; waited += 100)
        {
            _nowMs += 100;
            if (waited + 100 < Slv3TxBudget.WindowMs) Assert.False(budget.TryFrame("A", 116));
        }
        _nowMs += 1;
        Assert.True(budget.TryFrame("A", 116));
        Assert.False(budget.HasClaim("A"));
    }

    [Fact]
    public void Control_frames_are_counted_apart_from_lighting_and_take_no_room_from_it()
    {
        var budget = Create();
        Write(budget, 100);
        for (var i = 0; i < 90; i++) budget.NoteWrite(control: true);

        Assert.True(budget.TryFrame("A", 80));
        Assert.True(budget.YieldFrame(80));
        Assert.True(budget.TryAdmit(budget.Enqueue("A", Slv3UploadPriority.Regular, latePasses: false), 80));
        Assert.False(budget.TryFrame("A", 81));
        var stats = budget.TakeStats();
        Assert.Equal((100, 90), (stats.LightingMax, stats.ControlMax));
    }

    [Fact]
    public void Late_copies_count_from_when_they_are_written_not_from_when_they_are_booked()
    {
        var budget = Create();
        budget.Add(100);
        _nowMs += 400;
        for (var i = 0; i < 100; i++) budget.NoteWrite();
        _nowMs += Slv3TxBudget.WindowMs - 399;
        Assert.Equal(0, budget.Count());
        var upload = budget.Enqueue("A", Slv3UploadPriority.Regular, latePasses: false);

        Assert.False(budget.TryAdmit(upload, 100));
        Assert.True(budget.TryAdmit(upload, 80));
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(10, false)]
    public void An_upload_may_count_on_payloads_that_age_out_while_it_is_written(int burstMs, bool admitted)
    {
        var budget = Create();
        budget.NoteBurst(100, burstMs);
        for (var i = 0; i < 100; i++) budget.NoteWrite();
        _nowMs += Slv3TxBudget.WindowMs - 70;
        var upload = budget.Enqueue("A", Slv3UploadPriority.Regular, latePasses: false);

        Assert.Equal(admitted, budget.TryAdmit(upload, 100));
    }

    [Fact]
    public void A_claim_nobody_renews_lapses_so_the_queue_goes_on()
    {
        var budget = Create();
        AdmitResend(budget, 100);
        Assert.False(budget.TryFrame("A", 116));
        var regular = budget.Enqueue("B", Slv3UploadPriority.Regular, latePasses: false);
        _nowMs += Slv3TxBudget.ClaimMs;
        Assert.False(budget.TryAdmit(regular, 30));
        _nowMs += 1;
        Assert.True(budget.TryAdmit(regular, 30));
    }

    [Fact]
    public void Stats_report_the_peak_waits_and_timeouts_since_the_last_take()
    {
        var budget = Create();
        Write(budget, 120);
        var recovery = budget.Enqueue("A", Slv3UploadPriority.Recovery, latePasses: false);
        _nowMs += 400;
        Assert.False(budget.TryAdmit(recovery, 100));
        _nowMs += 700;
        Assert.True(budget.TryAdmit(recovery, 100));
        var gaveUp = budget.Enqueue("B", Slv3UploadPriority.Regular, latePasses: false);
        budget.Leave(gaveUp, timedOut: true);

        var stats = budget.TakeStats();
        Assert.Equal(new Slv3TxBudget.Stats(120, 120, 0, 1100, 1100, 1, 1, 0), stats);
        Assert.Equal(new Slv3TxBudget.Stats(0, 0, 0, 0, 0, 0, 0, 0), budget.TakeStats());
    }

    [Fact]
    public void A_live_frame_leaves_the_queue_head_room_for_its_burst()
    {
        var budget = Create();
        budget.Add(60);
        Assert.True(budget.YieldFrame(10));

        var head = budget.Enqueue("A", Slv3UploadPriority.Regular, latePasses: false);
        Assert.True(budget.YieldFrame(10));
        Assert.False(budget.TryAdmit(head, 125));
        Assert.False(budget.YieldFrame(10));
        Assert.Equal(1, budget.TakeStats().FramesHeld);

        budget.Leave(head);
        Assert.True(budget.YieldFrame(10));
    }

    [Fact]
    public void Late_passes_waiting_at_the_head_do_not_hold_live_frames_back()
    {
        var budget = Create();
        Write(budget, 60);
        var late = budget.Enqueue("A", Slv3UploadPriority.Recovery, latePasses: true);
        Assert.False(budget.TryAdmit(late, 125));
        Assert.True(budget.YieldFrame(10));
    }

    [Fact]
    public async Task A_waiter_wakes_when_the_head_leaves_without_waiting_for_the_air_to_age_out()
    {
        var budget = Create();
        budget.Add(170);
        var head = budget.Enqueue("A", Slv3UploadPriority.Regular, latePasses: false);
        var wait = budget.WaitForChangeAsync(10_000);
        budget.Leave(head);
        Assert.Same(wait, await Task.WhenAny(wait, Task.Delay(2_000)));
    }

    [Fact]
    public void Dropping_a_chains_uploads_frees_the_queue_near_resends_and_does_nothing_without_them()
    {
        var budget = Create();
        var untouched = budget.Enqueue("A", Slv3UploadPriority.Regular, latePasses: false);
        budget.Drop("A");
        Assert.True(budget.Queued(untouched));
        budget.Leave(untouched);

        var resend = budget.Enqueue("B", Slv3UploadPriority.Recovery, latePasses: false);
        var stale = budget.Enqueue("A", Slv3UploadPriority.Regular, latePasses: false);
        Assert.True(budget.TryAdmit(resend, 50));
        _nowMs += 5_000;
        var other = budget.Enqueue("C", Slv3UploadPriority.Regular, latePasses: false);
        budget.Drop("a");
        Assert.False(budget.Queued(stale));
        Assert.False(budget.TryAdmit(stale, 10));
        Assert.True(budget.TryAdmit(other, 10));
    }
}
