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
        budget.Add(1);
        var big = budget.Enqueue("A", Slv3UploadPriority.Recovery, latePasses: false);

        Assert.False(budget.TryAdmit(big, Slv3TxBudget.PayloadsPerSecond + 50));
        _nowMs += Slv3TxBudget.WindowMs + 1;
        Assert.True(budget.TryAdmit(big, Slv3TxBudget.PayloadsPerSecond + 50));
    }

    [Fact]
    public void Stats_report_the_peak_waits_and_timeouts_since_the_last_take()
    {
        var budget = Create();
        budget.Add(120);
        var recovery = budget.Enqueue("A", Slv3UploadPriority.Recovery, latePasses: false);
        _nowMs += 400;
        Assert.False(budget.TryAdmit(recovery, 100));
        _nowMs += 700;
        Assert.True(budget.TryAdmit(recovery, 100));
        var gaveUp = budget.Enqueue("B", Slv3UploadPriority.Regular, latePasses: false);
        budget.Leave(gaveUp, timedOut: true);

        var stats = budget.TakeStats();
        Assert.Equal(new Slv3TxBudget.Stats(120, 1100, 1100, 1, 1, 0), stats);
        Assert.Equal(new Slv3TxBudget.Stats(0, 0, 0, 0, 0, 0), budget.TakeStats());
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
        budget.Add(60);
        var late = budget.Enqueue("A", Slv3UploadPriority.Recovery, latePasses: true);
        Assert.False(budget.TryAdmit(late, 125));
        Assert.True(budget.YieldFrame(10));
    }

    [Fact]
    public void Late_passes_leave_room_for_the_next_window_of_every_chain_that_uploaded_within_the_second()
    {
        var budget = Create();
        Assert.True(budget.TryAdmit(budget.Enqueue("A", Slv3UploadPriority.Regular, latePasses: false), 80));
        budget.Add(80);
        var late = budget.Enqueue("A", Slv3UploadPriority.Regular, latePasses: true);
        Assert.False(budget.TryAdmit(late, 30));

        _nowMs += 720;
        Assert.True(budget.TryAdmit(budget.Enqueue("A", Slv3UploadPriority.Regular, latePasses: false), 80));
        budget.Add(80);
        budget.Leave(late);

        // Once no window has gone for a second, late passes take what the air has left.
        _nowMs += Slv3TxBudget.WindowMs + 1;
        late = budget.Enqueue("A", Slv3UploadPriority.Regular, latePasses: true);
        Assert.True(budget.TryAdmit(late, 170));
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
}
