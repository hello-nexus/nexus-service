using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AdvancedSharpAdbClient.Models;
using Nexus.Service.Devices;
using Nexus.Service.QSeries;
using Xunit;

namespace Nexus.Service.Tests.QSeries;

public class CycleBackoffTests
{
    private static TimeSpan Min(double m) => TimeSpan.FromMinutes(m);
    private const string S = "0123456789ABCDEF";

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 8)]
    [InlineData(4, 16)]
    [InlineData(5, 30)]
    [InlineData(40, 30)]
    public void Delay_doubles_then_caps(int cycles, int expectedMinutes)
    {
        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), QSeriesCycleBackoff.DelayAfter(cycles));
    }

    [Fact]
    public void First_cycle_is_immediate_then_each_is_spaced_further()
    {
        var b = new QSeriesCycleBackoff();
        Assert.Equal(TimeSpan.Zero, b.Remaining(S, Min(0)));

        Assert.Equal(1, b.RecordCycle(S, Min(0), forced: false));
        Assert.Equal(Min(1), b.Remaining(S, Min(1)));
        Assert.Equal(TimeSpan.Zero, b.Remaining(S, Min(2)));

        Assert.Equal(2, b.RecordCycle(S, Min(2), forced: false));
        Assert.Equal(Min(4), b.Remaining(S, Min(2)));
        Assert.Equal(TimeSpan.Zero, b.Remaining(S, Min(6)));
    }

    [Fact]
    public void Forced_cycle_resets_the_count_to_one()
    {
        var b = new QSeriesCycleBackoff();
        b.RecordCycle(S, Min(0), forced: false);
        b.RecordCycle(S, Min(2), forced: false);
        b.RecordCycle(S, Min(6), forced: false);

        Assert.Equal(1, b.RecordCycle(S, Min(7), forced: true));
        Assert.Equal(1, b.CyclesSinceHealthy(S));
    }

    [Fact]
    public void Clears_after_the_healthy_period_online_and_not_before()
    {
        var b = new QSeriesCycleBackoff();
        b.RecordCycle(S, Min(0), forced: false);
        b.RecordCycle(S, Min(2), forced: false);

        Assert.False(b.NoteOnline(S, Min(3)));
        Assert.False(b.NoteOnline(S, Min(17)));
        Assert.True(b.NoteOnline(S, Min(19)));
        Assert.Equal(0, b.CyclesSinceHealthy(S));
        Assert.Equal(TimeSpan.Zero, b.Remaining(S, Min(19)));
    }

    [Fact]
    public void Going_offline_restarts_the_online_streak()
    {
        var b = new QSeriesCycleBackoff();
        b.RecordCycle(S, Min(0), forced: false);
        b.NoteOnline(S, Min(1));
        b.NoteNotOnline(S);

        Assert.False(b.NoteOnline(S, Min(20)));
        Assert.Equal(1, b.CyclesSinceHealthy(S));
    }

    [Fact]
    public void Offline_and_invisible_paths_share_one_counter()
    {
        // Both paths call RecordCycle on the same instance, so alternating
        // offline and invisible cycles escalate together.
        var b = new QSeriesCycleBackoff();
        b.RecordCycle(S, Min(0), forced: false);
        b.RecordCycle(S, Min(2), forced: false);

        Assert.Equal(Min(4), b.Remaining(S, Min(2)));
    }

    [Fact]
    public void Clear_forgets_the_standing_backoff()
    {
        var b = new QSeriesCycleBackoff();
        b.RecordCycle(S, Min(0), forced: false);
        b.RecordCycle(S, Min(2), forced: false);
        Assert.Contains(S, b.TrackedSerials);

        b.Clear(S);

        Assert.Empty(b.TrackedSerials);
        Assert.Equal(TimeSpan.Zero, b.Remaining(S, Min(2)));
    }

    [Fact]
    public void Prune_ends_the_streak_of_serials_that_left_the_list()
    {
        var b = new QSeriesCycleBackoff();
        b.RecordCycle(S, Min(0), forced: false);
        b.NoteOnline(S, Min(1));
        b.PruneOnlineExcept(new HashSet<string>());

        Assert.False(b.NoteOnline(S, Min(30)));
        Assert.Equal(1, b.CyclesSinceHealthy(S));
    }

    [Fact]
    public void Gone_clear_needs_persistence_and_is_suppressed_in_the_own_cycle_window()
    {
        var b = new QSeriesCycleBackoff();
        b.RecordCycle(S, Min(0), forced: false);

        Assert.False(b.NoteGone(S, Min(1), inOwnCycleWindow: false));
        Assert.False(b.NoteGone(S, Min(1) + TimeSpan.FromSeconds(10), inOwnCycleWindow: false));
        Assert.True(b.NoteGone(S, Min(1) + TimeSpan.FromSeconds(31), inOwnCycleWindow: false));

        // The own-cycle window restarts the persistence clock.
        Assert.False(b.NoteGone(S, Min(2), inOwnCycleWindow: true));
        Assert.False(b.NoteGone(S, Min(2) + TimeSpan.FromSeconds(10), inOwnCycleWindow: false));
        b.NoteNotGone(S);
        Assert.False(b.NoteGone(S, Min(3), inOwnCycleWindow: false));
    }

    [Fact]
    public void Serials_are_independent()
    {
        var b = new QSeriesCycleBackoff();
        b.RecordCycle(S, Min(0), forced: false);

        Assert.Equal(TimeSpan.Zero, b.Remaining("OTHER", Min(0)));
    }

    [Fact]
    public void Suppression_is_logged_once_per_step()
    {
        var b = new QSeriesCycleBackoff();
        b.RecordCycle(S, Min(0), forced: false);

        Assert.True(b.ShouldLogSuppression(S));
        Assert.False(b.ShouldLogSuppression(S));
        b.RecordCycle(S, Min(2), forced: false);
        Assert.True(b.ShouldLogSuppression(S));
    }
}

public class UsbSwitchTrackerTests
{
    private const string Panel = "0123456789ABCDEF";
    private static readonly TimeSpan T0 = TimeSpan.FromHours(100);

    private static string Link(int vid, int pid, string serial) =>
        $@"\\?\USB#VID_{vid:X4}&PID_{pid:X4}#{serial}#{{a5dcbf10-6530-11d2-901f-00c04fb951ed}}";

    [Fact]
    public void Panel_pid_switch_with_quiet_cooler_is_panel_initiated()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x0E8D, 0x201D, Panel), T0);
        t.Observe(true, Link(0x0E8D, 0x2005, Panel), T0.AddMilliseconds(400));

        Assert.True(t.TryGetPanelInitiatedSwitch(Panel, T0.AddSeconds(10), out var detail));
        Assert.Contains("201D -> 2005", detail);
    }

    [Fact]
    public void Cooler_event_near_the_switch_means_the_hub_was_disturbed()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x3402, 0x0400, "208335A73432"), T0.AddSeconds(-3));
        t.Observe(false, Link(0x0E8D, 0x201C, Panel), T0);
        t.Observe(true, Link(0x0E8D, 0x2005, Panel), T0.AddMilliseconds(400));

        Assert.False(t.TryGetPanelInitiatedSwitch(Panel, T0.AddSeconds(10), out _));
    }

    [Fact]
    public void Cooler_event_long_before_the_switch_is_ignored()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(true, Link(0x3402, 0x0400, "208335A73432"), T0.AddMinutes(-5));
        t.Observe(false, Link(0x0E8D, 0x201D, Panel), T0);
        t.Observe(true, Link(0x0E8D, 0x2005, Panel), T0.AddMilliseconds(400));

        Assert.True(t.TryGetPanelInitiatedSwitch(Panel, T0.AddSeconds(10), out _));
    }

    [Fact]
    public void Same_pid_replug_is_a_reseat()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x0E8D, 0x201D, Panel), T0);
        t.Observe(true, Link(0x0E8D, 0x201D, Panel), T0.AddSeconds(2));

        Assert.False(t.TryGetPanelInitiatedSwitch(Panel, T0.AddSeconds(10), out _));
    }

    [Fact]
    public void Arrival_long_after_removal_is_not_a_switch()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x0E8D, 0x201D, Panel), T0);
        t.Observe(true, Link(0x0E8D, 0x2005, Panel), T0.AddSeconds(30));

        Assert.False(t.TryGetPanelInitiatedSwitch(Panel, T0.AddSeconds(35), out _));
    }

    [Fact]
    public void Switch_expires_after_the_attribution_window()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x0E8D, 0x201D, Panel), T0);
        t.Observe(true, Link(0x0E8D, 0x2005, Panel), T0.AddMilliseconds(400));

        Assert.True(t.TryGetPanelInitiatedSwitch(Panel, T0.AddSeconds(59), out _));
        Assert.False(t.TryGetPanelInitiatedSwitch(Panel, T0.AddSeconds(61), out _));
    }

    [Fact]
    public void Other_serial_and_unparseable_links_never_match()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x0E8D, 0x201D, "OTHERPHONE"), T0);
        t.Observe(true, Link(0x0E8D, 0x2005, "OTHERPHONE"), T0.AddMilliseconds(400));
        t.Observe(true, "garbage", T0);

        Assert.False(t.TryGetPanelInitiatedSwitch(Panel, T0.AddSeconds(5), out _));
    }

    [Fact]
    public void No_events_means_no_suppression()
    {
        Assert.False(new QSeriesUsbSwitchTracker().TryGetPanelInitiatedSwitch(Panel, T0, out _));
    }

    [Fact]
    public void A_switch_explains_one_transport_change_only()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x0E8D, 0x201D, Panel), T0);
        t.Observe(true, Link(0x0E8D, 0x2005, Panel), T0.AddMilliseconds(400));

        Assert.True(t.TryGetPanelInitiatedSwitch(Panel, T0.AddSeconds(10), out _));
        Assert.False(t.TryGetPanelInitiatedSwitch(Panel, T0.AddSeconds(11), out _));
    }

    [Fact]
    public void A_later_same_pid_replug_invalidates_the_switch()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x0E8D, 0x201D, Panel), T0);
        t.Observe(true, Link(0x0E8D, 0x2005, Panel), T0.AddMilliseconds(400));
        t.Observe(false, Link(0x0E8D, 0x201D, Panel), T0.AddSeconds(30));
        t.Observe(true, Link(0x0E8D, 0x201D, Panel), T0.AddSeconds(32));

        Assert.False(t.TryGetPanelInitiatedSwitch(Panel, T0.AddSeconds(33), out _));
    }

    [Fact]
    public void A_non_switch_arrival_invalidates_the_switch()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x0E8D, 0x201D, Panel), T0);
        t.Observe(true, Link(0x0E8D, 0x2005, Panel), T0.AddMilliseconds(400));
        t.Observe(true, Link(0x0E8D, 0x2005, Panel), T0.AddSeconds(20));

        Assert.False(t.TryGetPanelInitiatedSwitch(Panel, T0.AddSeconds(21), out _));
    }

    [Fact]
    public void Serial_match_ignores_case()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x0E8D, 0x201D, Panel.ToLowerInvariant()), T0);
        t.Observe(true, Link(0x0E8D, 0x2005, Panel.ToLowerInvariant()), T0.AddMilliseconds(400));

        Assert.True(t.TryGetPanelInitiatedSwitch(Panel, T0.AddSeconds(5), out _));
    }

    [Fact]
    public void Same_pid_replug_is_a_reseat_taken_once()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x0E8D, 0x201D, Panel), T0);
        t.Observe(true, Link(0x0E8D, 0x201D, Panel), T0.AddSeconds(8));

        Assert.True(t.TakeReseat(Panel, T0, T0.AddSeconds(9)));
        Assert.False(t.TakeReseat(Panel, T0, T0.AddSeconds(9)));
    }

    [Fact]
    public void Cooler_removal_and_arrival_pair_is_a_reseat_for_the_panel()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x3402, 0x0400, "208335A73432"), T0);
        t.Observe(false, Link(0x0E8D, 0x201D, Panel), T0.AddSeconds(1));
        t.Observe(true, Link(0x3402, 0x0400, "208335A73432"), T0.AddSeconds(6));

        Assert.True(t.TakeReseat(Panel, T0.AddSeconds(-1), T0.AddSeconds(7)));
    }

    [Fact]
    public void Reseating_one_cooler_does_not_clear_another_panels_backoff()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x0E8D, 0x201D, Panel), T0.AddHours(-1));
        t.Observe(false, Link(0x0E8D, 0x201D, "OTHERPANEL"), T0.AddSeconds(1));
        t.Observe(false, Link(0x3402, 0x0400, "208335A73432"), T0);
        t.Observe(true, Link(0x3402, 0x0400, "208335A73432"), T0.AddSeconds(6));

        Assert.False(t.TakeReseat(Panel, T0.AddSeconds(-1), T0.AddSeconds(7)));
        Assert.True(t.TakeReseat("OTHERPANEL", T0.AddSeconds(-1), T0.AddSeconds(7)));
    }

    [Fact]
    public void Lone_cooler_arrival_or_removal_is_not_a_reseat()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(true, Link(0x3402, 0x0400, "208335A73432"), T0);
        t.Observe(false, Link(0x3402, 0x0403, "208335A73432"), T0.AddMinutes(5));

        Assert.False(t.TakeReseat(Panel, default, T0.AddMinutes(5)));
    }

    [Fact]
    public void Chatty_non_cooler_hyte_pid_does_not_count()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x3402, 0x0501, "NP50"), T0);
        t.Observe(true, Link(0x3402, 0x0501, "NP50"), T0.AddSeconds(2));

        Assert.False(t.TakeReseat(Panel, default, T0.AddSeconds(3)));
    }

    [Fact]
    public void Stale_bounce_is_ignored()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x3402, 0x0400, "208335A73432"), T0);
        t.Observe(true, Link(0x3402, 0x0400, "208335A73432"), T0.AddSeconds(6));

        Assert.False(t.TakeReseat(Panel, default, T0.AddHours(3)));
    }

    [Fact]
    public void Reseat_older_than_the_last_cycle_is_ignored()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x0E8D, 0x201D, Panel), T0);
        t.Observe(true, Link(0x0E8D, 0x201D, Panel), T0.AddSeconds(8));

        Assert.False(t.TakeReseat(Panel, T0.AddSeconds(20), T0.AddSeconds(30)));
    }

    [Fact]
    public void Our_own_cycle_is_not_a_reseat()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.NoteOwnCycle(T0);
        t.Observe(false, Link(0x0E8D, 0x201D, Panel), T0.AddSeconds(1));
        t.Observe(true, Link(0x0E8D, 0x201D, Panel), T0.AddSeconds(4));
        t.Observe(false, Link(0x3402, 0x0400, "208335A73432"), T0.AddSeconds(5));

        Assert.False(t.TakeReseat(Panel, default, T0.AddSeconds(100)));
    }

    [Fact]
    public void A_reseat_after_the_own_cycle_window_counts()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.NoteOwnCycle(T0);
        t.Observe(false, Link(0x0E8D, 0x201D, Panel), T0.AddSeconds(90));
        t.Observe(true, Link(0x0E8D, 0x201D, Panel), T0.AddSeconds(95));

        Assert.True(t.TakeReseat(Panel, default, T0.AddSeconds(100)));
    }

    [Fact]
    public void Removal_with_no_return_is_not_a_reseat()
    {
        var t = new QSeriesUsbSwitchTracker();
        t.Observe(false, Link(0x0E8D, 0x201D, Panel), T0);

        Assert.False(t.TakeReseat(Panel, default, T0.AddSeconds(100)));
    }
}

public class ClassifyAdbVisibilityTests
{
    private static UsbDeviceEntry Entry() => new() { VendorId = 0x0E8D, ProductId = 0x201D, Name = "HYTE Q60 Display" };

    private static readonly HashSet<string> Known = new(StringComparer.Ordinal) { "S" };

    [Fact]
    public void Names_the_fault_layer()
    {
        var offline = new[] { new DeviceData { Serial = "S", State = DeviceState.Offline } };
        Assert.Contains("protocol", QSeriesPortWatcher.ClassifyAdbVisibility(offline, [Entry()], Known));
        Assert.Contains("adb blind", QSeriesPortWatcher.ClassifyAdbVisibility([], [Entry()], Known));
        Assert.Equal("link absent", QSeriesPortWatcher.ClassifyAdbVisibility([], [], Known));
    }

    [Fact]
    public void A_mediatek_phone_with_a_serial_does_not_count_as_the_panel()
    {
        var phone = new[] { new DeviceData { Serial = "PHONE1", State = DeviceState.Offline } };
        var phoneUsb = new UsbDeviceEntry { VendorId = 0x0E8D, ProductId = 0x2008, Name = "Some Phone", Serial = "PHONE1" };
        Assert.Contains("adb blind", QSeriesPortWatcher.ClassifyAdbVisibility(phone, [phoneUsb], Known));
    }

    [Fact]
    public void An_unrelated_adb_device_does_not_count_as_the_panel()
    {
        var phone = new[] { new DeviceData { Serial = "PHONE1", State = DeviceState.Online } };
        Assert.Contains("adb blind", QSeriesPortWatcher.ClassifyAdbVisibility(phone, [Entry()], Known));
    }

    [Fact]
    public void A_panel_never_seen_online_listed_unauthorized_is_named_unauthorized()
    {
        // Field case: generic serial, model empty on an unauthorized row, never online this run.
        var adb = new[] { new DeviceData { Serial = "0123456789ABCDEF", State = DeviceState.Unauthorized } };
        var usb = new UsbDeviceEntry { VendorId = 0x0E8D, ProductId = 0x201D, Name = "HYTE Q60 Display", Serial = "0123456789ABCDEF" };
        var none = new HashSet<string>(StringComparer.Ordinal);

        Assert.Equal("0123456789ABCDEF", QSeriesPortWatcher.FindUnauthorizedQSeries(adb, [usb], none));
        Assert.Contains("unauthorized", QSeriesPortWatcher.ClassifyAdbVisibility(adb, [usb], none));
    }

    [Fact]
    public void A_known_panel_serial_listed_unauthorized_is_found()
    {
        var adb = new[] { new DeviceData { Serial = "S", State = DeviceState.Unauthorized } };
        Assert.Equal("S", QSeriesPortWatcher.FindUnauthorizedQSeries(adb, [Entry()], Known));
    }

    [Fact]
    public void An_unauthorized_phone_is_not_the_panel()
    {
        var phone = new[] { new DeviceData { Serial = "PHONE1", State = DeviceState.Unauthorized } };
        var phoneUsb = new UsbDeviceEntry { VendorId = 0x0E8D, ProductId = 0x2008, Name = "Some Phone", Serial = "PHONE1" };
        Assert.Null(QSeriesPortWatcher.FindUnauthorizedQSeries(phone, [phoneUsb, Entry()], Known));
    }

    [Fact]
    public void An_offline_panel_is_not_unauthorized()
    {
        var offline = new[] { new DeviceData { Serial = "S", State = DeviceState.Offline } };
        Assert.Null(QSeriesPortWatcher.FindUnauthorizedQSeries(offline, [Entry()], Known));
        Assert.Contains("protocol", QSeriesPortWatcher.ClassifyAdbVisibility(offline, [Entry()], Known));
    }
}

public class PostRebootReenumTests
{
    private static readonly TimeSpan Now = TimeSpan.FromHours(100);

    [Fact]
    public void Retry_cooldown_is_waived_only_when_asked_and_the_run_cap_still_holds()
    {
        var lastEscalation = Now.AddMinutes(-1);
        var lastAny = Now.AddMinutes(-5);

        Assert.NotNull(QSeriesPortWatcher.EscalationSuppressionReason(1, lastAny, lastEscalation, Now));
        Assert.Null(QSeriesPortWatcher.EscalationSuppressionReason(1, lastAny, lastEscalation, Now, ignoreRetryCooldown: true));
        Assert.NotNull(QSeriesPortWatcher.EscalationSuppressionReason(3, lastAny, lastEscalation, Now, ignoreRetryCooldown: true));
        // The shared post-reboot cooldown is never waived.
        Assert.NotNull(QSeriesPortWatcher.EscalationSuppressionReason(1, Now.AddSeconds(-30), lastEscalation, Now, ignoreRetryCooldown: true));
    }

    [Fact]
    public void Waiver_is_spent_after_one_use_so_the_next_escalation_honors_the_cooldown()
    {
        var lastEscalation = Now.AddMinutes(-4);
        var lastAny = Now.AddMinutes(-4);

        // First waived escalation passes; once spent, the same state is blocked again.
        Assert.Null(QSeriesPortWatcher.EscalationSuppressionReason(
            1, lastAny, lastEscalation, Now,
            ignoreRetryCooldown: QSeriesPortWatcher.RetryCooldownWaivable(true, waiverSpent: false)));
        Assert.NotNull(QSeriesPortWatcher.EscalationSuppressionReason(
            2, lastAny, lastEscalation, Now,
            ignoreRetryCooldown: QSeriesPortWatcher.RetryCooldownWaivable(true, waiverSpent: true)));
        Assert.False(QSeriesPortWatcher.RetryCooldownWaivable(false, waiverSpent: false));
    }

    [Fact]
    public void Only_a_timeout_counts_a_reboot_as_attempted()
    {
        Assert.True(QSeriesPortWatcher.RebootMayHaveHappened(new TimeoutException()));
        Assert.False(QSeriesPortWatcher.RebootMayHaveHappened(new InvalidOperationException()));
        Assert.False(QSeriesPortWatcher.RebootMayHaveHappened(new OperationCanceledException()));
    }

    [Fact]
    public void Rolled_back_reboot_record_restores_the_prior_value_or_removes_it()
    {
        var map = new Dictionary<string, TimeSpan>(StringComparer.Ordinal) { ["S"] = Now };
        QSeriesPortWatcher.RestoreOrRemove(map, "S", Now.AddMinutes(-9));
        Assert.Equal(Now.AddMinutes(-9), map["S"]);
        QSeriesPortWatcher.RestoreOrRemove(map, "S", null);
        Assert.False(map.ContainsKey("S"));
    }

    [Fact]
    public void Suppression_line_repeats_after_each_re_arm()
    {
        var logged = new HashSet<string>(StringComparer.Ordinal);
        Assert.NotNull(QSeriesPortWatcher.EscalationSuppressionMessage("S", "reason", logged));
        Assert.Null(QSeriesPortWatcher.EscalationSuppressionMessage("S", "reason", logged));
        logged.Remove("S");
        Assert.NotNull(QSeriesPortWatcher.EscalationSuppressionMessage("S", "reason", logged));
    }

    [Fact]
    public void Reseat_pair_window_covers_the_gone_confirmation_plus_a_poll()
    {
        Assert.True(QSeriesUsbSwitchTracker.ReseatPairWindow
            >= QSeriesCycleBackoff.GoneConfirm + TimeSpan.FromSeconds(10));
    }
}

public class TimedAdbCallTests
{
    [Fact]
    public async Task A_call_that_never_returns_times_out_with_a_stall_error()
    {
        var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
            TimedAdbClient.Bounded<int>(
                "adb shell 'x'", TimeSpan.FromMilliseconds(50),
                async _ => { await Task.Delay(Timeout.Infinite, CancellationToken.None); return 1; },
                CancellationToken.None));
        Assert.Contains("exceeded", ex.Message);
    }

    [Fact]
    public async Task A_fast_call_returns_its_result()
    {
        Assert.Equal(7, await TimedAdbClient.Bounded("x", TimeSpan.FromSeconds(5), _ => Task.FromResult(7), CancellationToken.None));
    }

    [Fact]
    public async Task A_cancellation_not_from_our_timeout_is_rethrown_as_is()
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            TimedAdbClient.Bounded<int>(
                "x", TimeSpan.FromSeconds(5),
                async _ => { await Task.Yield(); throw new OperationCanceledException(); },
                CancellationToken.None));

        Assert.IsAssignableFrom<OperationCanceledException>(ex);
        Assert.IsNotType<TimeoutException>(ex);
    }

    [Fact]
    public async Task Caller_cancellation_is_not_reported_as_a_stall()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TimedAdbClient.Bounded<int>("x", TimeSpan.FromSeconds(5), t => Task.Delay(Timeout.Infinite, t).ContinueWith(_ => 1, t), cts.Token));
    }
}
