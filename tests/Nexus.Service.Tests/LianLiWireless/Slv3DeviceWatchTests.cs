using System.Collections.Generic;
using Nexus.Service.Peripherals.LianLiWireless;
using Xunit;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3DeviceWatchTests
{
    private const string Mac = "AABBCCDDEEFF";

    private static bool Bound(string mac) => true;

    [Fact]
    public void Echo_confirms_and_never_flags_stuck()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteSent(Mac, "01020304", 1_000);
        watch.NoteReported(Mac, "01020304", 1_400, log.Add);
        watch.Check(9_000, Bound, log.Add);
        Assert.DoesNotContain(log, l => l.Contains("STUCK") || l.StartsWith("[slv3-gap]"));
        var s = watch.Take(Mac, 9_000)!.Value;
        Assert.Equal(1, s.Sent);
        Assert.Equal(1, s.Confirmed);
        Assert.Equal(400, s.LatencyMaxMs);
        Assert.Equal(0, s.PendingMs);
    }

    [Fact]
    public void Revert_to_bare_idx_is_logged_once_with_upload_and_echo_ages()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteSent(Mac, "02080801", 1_000);
        watch.NoteReported(Mac, "02080801", 1_400, log.Add);
        watch.NoteReported(Mac, "00000000", 6_000, log.Add);
        watch.NoteReported(Mac, "00000000", 6_400, log.Add);
        watch.NoteReported(Mac, "00000001", 7_000, log.Add);
        var revert = Assert.Single(log, l => l.StartsWith("[slv3-revert]"));
        Assert.Contains("02080801 -> 00000000", revert);
        Assert.Contains("last upload 5000 ms ago", revert);
        Assert.Contains("last echo 4600 ms ago", revert);
    }

    [Fact]
    public void Revert_requests_exactly_one_resend_and_logs_the_last_window_detail()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteSent(Mac, "02080801", 1_000);
        watch.NoteWindowDetail(Mac, "02080801", 12, "skipped-budget");
        watch.NoteReported(Mac, "02080801", 1_400, log.Add);
        Assert.False(watch.TakeResend(Mac));
        watch.NoteReported(Mac, "00000000", 4_000, log.Add);
        watch.NoteReported(Mac, "00000000", 4_400, log.Add);
        Assert.True(watch.TakeResend(Mac));
        Assert.False(watch.TakeResend(Mac));
        Assert.Contains("window 02080801 packets=12 late passes=skipped-budget", Assert.Single(log, l => l.StartsWith("[slv3-revert]")));
        Assert.Contains($"[slv3-resend] chain {Mac}", Assert.Single(log, l => l.StartsWith("[slv3-resend]")));
    }

    [Fact]
    public void Revert_detail_is_the_upload_the_chain_was_showing_not_a_newer_one()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteSent(Mac, "02080801", 1_000);
        watch.NoteWindowDetail(Mac, "02080801", 12, "done");
        watch.NoteReported(Mac, "02080801", 1_400, log.Add);
        watch.NoteSent(Mac, "02080802", 3_500);
        watch.NoteWindowDetail(Mac, "02080802", 30, "skipped-budget");
        watch.NoteReported(Mac, "00000000", 4_000, log.Add);
        Assert.Contains("window 02080801 packets=12 late passes=done", Assert.Single(log, l => l.StartsWith("[slv3-revert]")));
    }

    [Fact]
    public void A_forced_upload_logs_its_start_and_its_echo_or_its_loss()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteSent(Mac, "02080801", 1_000, log.Add);
        watch.NoteForcedStart(Mac, "02080801", 12, "done-priority", 1_000, log.Add);
        watch.NoteReported(Mac, "02080801", 3_400, log.Add);
        Assert.Contains(log, l => l == $"[slv3-resend] chain {Mac} start window 02080801 packets=12 late=done-priority");
        Assert.Contains(log, l => l == $"[slv3-resend] chain {Mac} window 02080801 echoed after 2400 ms");

        watch.NoteSent(Mac, "02080802", 10_000, log.Add);
        watch.NoteForcedStart(Mac, "02080802", 12, "done-priority", 10_000, log.Add);
        watch.NoteSent(Mac, "02080803", 12_000, log.Add);
        Assert.Contains(log, l => l.Contains("window 02080802 not echoed before the next upload"));
    }

    [Fact]
    public void A_stall_end_requests_a_resend_on_every_chain_even_inside_the_interval()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteReported(Mac, "02080801", 1_000, log.Add);
        watch.NoteReported("112233445566", "02080801", 1_000, log.Add);
        watch.NoteReported(Mac, "00000000", 2_000, log.Add);
        Assert.True(watch.TakeResend(Mac));
        watch.RequestResendAll(2_500, log.Add);
        Assert.True(watch.TakeResend(Mac));
        Assert.True(watch.TakeResend("112233445566"));
        Assert.False(watch.TakeResend("112233445566"));
    }

    [Fact]
    public void A_stall_end_replay_carries_no_priority_but_a_revert_does()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteReported(Mac, "02080801", 1_000, log.Add);
        watch.RequestResendAll(2_000, log.Add);
        Assert.True(watch.TakeResend(Mac, out var replayPriority));
        Assert.False(replayPriority);

        watch.NoteReported(Mac, "00000000", 10_000, log.Add);
        Assert.True(watch.TakeResend(Mac, out var revertPriority));
        Assert.True(revertPriority);
    }

    [Fact]
    public void Stall_end_replays_are_limited_to_one_per_minute()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteReported(Mac, "02080801", 1_000, log.Add);
        watch.RequestResendAll(2_000, log.Add);
        Assert.True(watch.TakeResend(Mac));
        watch.RequestResendAll(2_000 + Slv3DeviceWatch.ReplayAllMinIntervalMs - 1, log.Add);
        Assert.False(watch.TakeResend(Mac));
        watch.RequestResendAll(2_000 + Slv3DeviceWatch.ReplayAllMinIntervalMs, log.Add);
        Assert.True(watch.TakeResend(Mac));
    }

    [Fact]
    public void A_live_frame_does_not_resolve_a_pending_forced_upload()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteSent(Mac, "02080801", 1_000, log.Add);
        watch.NoteForcedStart(Mac, "02080801", 12, "done-priority", 1_000, log.Add);
        watch.NoteSent(Mac, "02080802", 1_500, log.Add, live: true);
        Assert.DoesNotContain(log, l => l.Contains("not echoed"));
        watch.NoteReported(Mac, "02080801", 3_000, log.Add);
        Assert.Contains(log, l => l.Contains("echoed after 2000 ms"));
    }

    [Fact]
    public void Resends_are_limited_to_one_per_interval_even_when_reverts_repeat()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteReported(Mac, "02080801", 1_000, log.Add);
        watch.NoteReported(Mac, "00000000", 2_000, log.Add);
        Assert.True(watch.TakeResend(Mac));
        watch.NoteReported(Mac, "02080802", 2_500, log.Add);
        watch.NoteReported(Mac, "00000000", 2_000 + Slv3DeviceWatch.ResendMinIntervalMs - 1, log.Add);
        Assert.False(watch.TakeResend(Mac));
        watch.NoteReported(Mac, "02080803", 5_100, log.Add);
        watch.NoteReported(Mac, "00000000", 2_000 + Slv3DeviceWatch.ResendMinIntervalMs, log.Add);
        Assert.True(watch.TakeResend(Mac));
        Assert.False(watch.TakeResend(Mac));
    }

    [Fact]
    public void A_report_that_was_never_a_real_idx_requests_no_resend()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteReported(Mac, "00000000", 1_000, log.Add);
        watch.NoteReported(Mac, "00000001", 2_000, log.Add);
        Assert.False(watch.TakeResend(Mac));
    }

    [Fact]
    public void Missing_echo_is_stuck_after_threshold_and_logged_once()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteSent(Mac, "01020304", 1_000);
        watch.Check(3_999, Bound, log.Add);
        Assert.Empty(log);
        watch.Check(4_000, Bound, log.Add);
        watch.Check(5_000, Bound, log.Add);
        Assert.Single(log);
        Assert.Contains("STUCK", log[0]);
    }

    [Fact]
    public void Superseded_uploads_do_not_reset_the_stuck_clock()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteSent(Mac, "01020301", 1_000);
        watch.NoteSent(Mac, "01020302", 2_500);
        watch.Check(4_000, Bound, log.Add);
        Assert.Single(log);
    }

    [Fact]
    public void Late_echo_recovers_with_duration_and_counts_overtaken_uploads()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteSent(Mac, "01020301", 1_000);
        watch.NoteSent(Mac, "01020302", 2_000);
        watch.Check(4_500, Bound, log.Add);
        watch.NoteReported(Mac, "01020302", 6_000, log.Add);
        var events = log.FindAll(l => l.Contains("STUCK") || l.Contains("RECOVERED"));
        Assert.Equal(2, events.Count);
        Assert.Contains("RECOVERED", events[1]);
        Assert.Contains("5000 ms", events[1]);
        var s = watch.Take(Mac, 6_000)!.Value;
        Assert.Equal(1, s.Confirmed);
        Assert.Equal(1, s.Unconfirmed);
        Assert.Equal(0, s.PendingMs);
    }

    [Fact]
    public void Unrelated_device_index_is_not_a_confirmation()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteSent(Mac, "01020304", 1_000);
        watch.NoteReported(Mac, "FFFFFFFF", 1_200, log.Add);
        watch.Check(4_100, Bound, log.Add);
        Assert.Single(log);
        Assert.False(watch.HasUnechoedRegular(Mac));
        Assert.Equal(0, watch.Take(Mac, 4_100)!.Value.Confirmed);
    }

    [Fact]
    public void Dropped_stuck_chain_logs_end()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteSent(Mac, "01020304", 1_000);
        watch.Check(4_100, Bound, log.Add);
        watch.Remove(Mac, 40_000, log.Add);
        Assert.Contains("dropped", log[^1]);
        Assert.Null(watch.Take(Mac, 40_000));
    }

    [Fact]
    public void Clear_forgets_pending_uploads_so_a_reconnect_is_not_stuck()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteSent(Mac, "01020304", 1_000);
        watch.Clear();
        watch.Check(60_000, Bound, log.Add);
        Assert.Empty(log);
        Assert.Null(watch.Take(Mac, 60_000));
    }

    [Fact]
    public void Unbound_chain_is_never_flagged()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteSent(Mac, "01020304", 1_000);
        watch.Check(9_000, _ => false, log.Add);
        Assert.Empty(log);
    }

    [Fact]
    public void Flapping_chain_logs_three_episodes_then_suppresses_and_counts()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            var t = 1_000 + i * 8_000;
            watch.NoteSent(Mac, $"0102030{i}", t);
            watch.Check(t + 3_100, Bound, log.Add);
            watch.NoteReported(Mac, $"0102030{i}", t + 3_500, log.Add);
        }
        Assert.Equal(6, log.FindAll(l => l.Contains("STUCK") || l.Contains("RECOVERED")).Count);
        Assert.Equal(3, log.FindAll(l => l.Contains("STUCK at")).Count);
        Assert.Equal(3, log.FindAll(l => l.Contains("RECOVERED")).Count);
        Assert.Equal(3, watch.Take(Mac, 60_000)!.Value.Suppressed);
    }

    [Fact]
    public void Suppression_ends_after_the_window()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            var t = 1_000 + i * 8_000;
            watch.NoteSent(Mac, $"0102030{i}", t);
            watch.Check(t + 3_100, Bound, log.Add);
            watch.NoteReported(Mac, $"0102030{i}", t + 3_500, log.Add);
        }
        log.Clear();
        watch.NoteSent(Mac, "010203AA", 200_000);
        watch.Check(203_100, Bound, log.Add);
        Assert.Single(log);
    }

    [Fact]
    public void Pending_age_follows_the_oldest_unconfirmed_upload()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteSent(Mac, "01020301", 1_000);
        watch.NoteSent(Mac, "01020302", 2_000);
        watch.NoteSent(Mac, "01020303", 2_500);
        watch.NoteReported(Mac, "01020302", 3_000, log.Add);
        Assert.Equal(500, watch.Take(Mac, 3_000)!.Value.PendingMs);
    }

    [Fact]
    public void Failed_writes_are_counted_and_not_treated_as_sent()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteSendFailed(Mac);
        watch.Check(60_000, Bound, log.Add);
        Assert.Empty(log);
        var s = watch.Take(Mac, 60_000)!.Value;
        Assert.Equal(1, s.SendFailed);
        Assert.Equal(0, s.Sent);
    }

    [Fact]
    public void Gap_of_one_second_logs_start_end_duration_and_both_indexes()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteSent(Mac, "0A0B0C0D", 10_000);
        watch.Check(10_999, Bound, log.Add);
        watch.Check(11_000, Bound, log.Add);
        Assert.Empty(log);
        watch.NoteSent(Mac, "0A0B0C0E", 11_100);
        watch.NoteReported(Mac, "0A0B0C0E", 11_400, log.Add);
        var gap = Assert.Single(log, l => l.StartsWith("[slv3-gap]"));
        Assert.Contains("durMs=1400", gap);
        Assert.Contains("sentIdx=0A0B0C0D", gap);
        Assert.Contains("confirmedIdx=0A0B0C0E", gap);
        Assert.Contains("endedBy=echo", gap);
        Assert.Contains("sentInGap=1", gap);
        Assert.DoesNotContain(log, l => l.Contains("STUCK"));
    }

    [Fact]
    public void Echo_line_pairs_send_time_with_landing_time()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteSent(Mac, "01020304", 1_000);
        watch.NoteReported(Mac, "01020304", 2_250, log.Add);
        var echo = Assert.Single(log, l => l.StartsWith("[slv3-echo]"));
        Assert.Contains("ok idx=01020304", echo);
        Assert.Contains("latMs=1250", echo);
    }

    [Fact]
    public void Prompt_echo_is_counted_but_not_logged()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteSent(Mac, "01020304", 1_000);
        watch.NoteReported(Mac, "01020304", 1_250, log.Add);
        Assert.Empty(log);
        var summary = watch.Take(Mac, 2_000);
        Assert.Equal(1, summary!.Value.Confirmed);
        Assert.Equal(250, summary.Value.LatencyMaxMs);
    }

    [Fact]
    public void Overtaken_upload_is_logged_as_superseded()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteSent(Mac, "01020301", 1_000);
        watch.NoteSent(Mac, "01020302", 1_500);
        watch.NoteReported(Mac, "01020302", 1_800, log.Add);
        Assert.Contains(log, l => l.Contains("superseded idx=01020301"));
        Assert.DoesNotContain(log, l => l.Contains("ok idx=01020302"));
    }

    [Fact]
    public void Overtaken_live_pushes_are_counted_but_not_logged()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteSent(Mac, "01020301", 1_000, live: true);
        watch.NoteSent(Mac, "01020302", 1_500);
        watch.NoteReported(Mac, "01020302", 1_800, log.Add);
        Assert.DoesNotContain(log, l => l.Contains("superseded"));
        Assert.Equal(1, watch.Take(Mac, 2_000)!.Value.Unconfirmed);
    }

    [Fact]
    public void Gap_lines_are_rate_limited_per_chain()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        long t = 1_000;
        for (var i = 0; i < 40; i++)
        {
            var idx = $"0000{i:X4}";
            watch.NoteSent(Mac, idx, t);
            t += 1_000;
            watch.Check(t, Bound, log.Add);
            t += 100;
            watch.NoteReported(Mac, idx, t, log.Add);
        }
        var gaps = log.FindAll(l => l.StartsWith("[slv3-gap]"));
        Assert.Equal(20, gaps.Count);
    }

    [Fact]
    public void Open_gap_closes_when_the_chain_drops()
    {
        var watch = new Slv3DeviceWatch();
        var log = new List<string>();
        watch.NoteSent(Mac, "01020304", 1_000);
        watch.Check(2_500, Bound, log.Add);
        watch.Remove(Mac, 3_000, log.Add);
        Assert.Contains(log, l => l.StartsWith("[slv3-gap]") && l.Contains("endedBy=drop") && l.Contains("durMs=2000"));
    }

    private static Slv3DeviceWatch ShowingWindow(List<string> log)
    {
        var watch = new Slv3DeviceWatch();
        watch.NoteSent(Mac, "02080801", 900);
        watch.NoteReported(Mac, "02080801", 1_000, log.Add);
        return watch;
    }

    [Fact]
    public void A_regular_upload_without_an_echo_is_a_rescue_candidate_until_it_echoes()
    {
        var log = new List<string>();
        var watch = ShowingWindow(log);
        Assert.False(watch.HasUnechoedRegular(Mac));
        watch.NoteSent(Mac, "02080802", 5_000);
        Assert.True(watch.HasUnechoedRegular(Mac));
        watch.NoteReported(Mac, "02080802", 6_900, log.Add);
        Assert.False(watch.HasUnechoedRegular(Mac));
    }

    [Fact]
    public void A_fast_echo_that_is_never_logged_still_clears_the_candidate()
    {
        var log = new List<string>();
        var watch = ShowingWindow(log);
        watch.NoteSent(Mac, "02080802", 5_000);
        watch.NoteReported(Mac, "02080802", 5_100, log.Add);
        Assert.Empty(log);
        Assert.False(watch.HasUnechoedRegular(Mac));
    }

    [Fact]
    public void A_priority_upload_is_not_a_rescue_candidate()
    {
        var log = new List<string>();
        var watch = ShowingWindow(log);
        watch.NoteSent(Mac, "02080802", 5_000);
        watch.NoteForcedStart(Mac, "02080802", 12, "done-priority", 5_000, log.Add);
        Assert.False(watch.HasUnechoedRegular(Mac));
    }

    [Fact]
    public void A_live_frame_or_a_reverted_chain_is_not_a_rescue_candidate()
    {
        var log = new List<string>();
        var watch = ShowingWindow(log);
        watch.NoteSent(Mac, "FF000001", 5_000, live: true);
        Assert.False(watch.HasUnechoedRegular(Mac));
        watch.NoteSent(Mac, "02080802", 5_100);
        Assert.True(watch.HasUnechoedRegular(Mac));
        watch.NoteReported(Mac, "00000000", 5_200, log.Add);
        Assert.False(watch.HasUnechoedRegular(Mac));
    }

    [Fact]
    public void Rescues_stop_after_three_without_an_echo_until_the_chain_echoes()
    {
        var log = new List<string>();
        var watch = ShowingWindow(log);
        for (var i = 0; i < Slv3DeviceWatch.MaxRescuesWithoutEcho; i++)
        {
            Assert.True(watch.RescueAllowed(Mac));
            watch.NoteRescueStart(Mac, 2_000 + i, "02080801", 900);
            watch.NoteRescueUpload(Mac, "0208080" + (2 + i), 2_000 + i, log.Add);
        }
        Assert.False(watch.RescueAllowed(Mac));
        Assert.Equal(Slv3DeviceWatch.MaxRescuesWithoutEcho, log.FindAll(l => l.StartsWith("[slv3-rescue]")).Count);
        watch.NoteSent(Mac, "02080802", 6_000);
        watch.NoteReported(Mac, "02080802", 6_300, log.Add);
        Assert.True(watch.RescueAllowed(Mac));
    }

    [Fact]
    public void Rescue_log_lines_are_rate_limited()
    {
        var log = new List<string>();
        var watch = ShowingWindow(log);
        for (var i = 0; i < 40; i++)
        {
            watch.NoteRescueStart(Mac, 2_000 + i, "02080801", 900);
            watch.NoteRescueUpload(Mac, "02080802", 2_000 + i, log.Add);
        }
        Assert.Equal(10, log.FindAll(l => l.StartsWith("[slv3-rescue]")).Count);
    }

    [Fact]
    public void The_unechoed_upload_reports_when_it_finished_sending()
    {
        var log = new List<string>();
        var watch = ShowingWindow(log);
        watch.NoteSent(Mac, "02080802", 5_000);
        Assert.True(watch.TryGetUnechoedRegular(Mac, out var sentMs, out var idx));
        Assert.Equal(5_000, sentMs);
        Assert.Equal("02080802", idx);
    }

    [Fact]
    public void A_rescue_upload_is_marked_without_a_resend_line_or_forced_state()
    {
        var log = new List<string>();
        var watch = ShowingWindow(log);
        watch.NoteSent(Mac, "02080802", 5_000);
        watch.NoteRescueUpload(Mac, "02080802", 5_000, log.Add);
        Assert.False(watch.HasUnechoedRegular(Mac));
        Assert.DoesNotContain(log, l => l.StartsWith("[slv3-resend]"));
        watch.NoteSent(Mac, "02080803", 9_000);
        Assert.DoesNotContain(log, l => l.Contains("not echoed before the next upload"));
    }

    // The original upload goes out at 5000, its rescue at 6600.
    private static Slv3DeviceWatch RescuedOnce(List<string> log)
    {
        var watch = ShowingWindow(log);
        watch.NoteSent(Mac, "02080802", 5_000);
        watch.NoteRescueStart(Mac, 6_600, "02080802", 5_000);
        watch.NoteSent(Mac, "02080803", 6_600);
        watch.NoteRescueUpload(Mac, "02080803", 6_600, log.Add);
        return watch;
    }

    [Fact]
    public void The_rescue_line_names_the_age_the_original_idx_and_the_rescue_idx()
    {
        var log = new List<string>();
        RescuedOnce(log);
        Assert.Contains(log, l => l.StartsWith("[slv3-rescue]") && l.Contains("age=1600 ms") && l.Contains("original idx=02080802") && l.Contains("rescue idx=02080803"));
    }

    [Fact]
    public void A_rescue_echoing_first_is_saved_and_a_late_original_echo_is_spurious()
    {
        var log = new List<string>();
        var saved = RescuedOnce(log);
        saved.NoteReported(Mac, "02080803", 7_000, log.Add);
        Assert.Contains(log, l => l.Contains("rescue idx=02080803 echoed after 400 ms, saved"));
        Assert.Equal((1, 1, 0, 0), saved.TakeRescueStats(Mac));

        log.Clear();
        var spurious = RescuedOnce(log);
        spurious.NoteReported(Mac, "02080802", 6_900, log.Add);
        Assert.Contains(log, l => l.Contains("spurious, original idx=02080802 echoed 1900 ms after its send"));
        Assert.Equal((1, 0, 1, 0), spurious.TakeRescueStats(Mac));
        spurious.NoteReported(Mac, "02080803", 7_100, log.Add);
        Assert.Equal((0, 0, 0, 0), spurious.TakeRescueStats(Mac));
    }

    [Fact]
    public void A_rescue_the_next_upload_overtakes_is_lost_and_a_revert_names_the_rescue_state()
    {
        var log = new List<string>();
        var overtaken = RescuedOnce(log);
        overtaken.NoteSent(Mac, "02080804", 12_000, log.Add);
        Assert.Contains(log, l => l.Contains("neither the original nor the rescue echoed before the next upload"));
        Assert.Equal((1, 0, 0, 1), overtaken.TakeRescueStats(Mac));

        log.Clear();
        var reverted = RescuedOnce(log);
        reverted.NoteReported(Mac, "00000000", 8_000, log.Add);
        Assert.Contains(log, l => l.StartsWith("[slv3-revert]") && l.EndsWith("rescue=lost"));
        Assert.Equal((1, 0, 0, 1), reverted.TakeRescueStats(Mac));

        log.Clear();
        var quick = RescuedOnce(log);
        quick.NoteReported(Mac, "00000000", 6_900, log.Add);
        Assert.Contains(log, l => l.StartsWith("[slv3-revert]") && l.EndsWith("rescue=pending"));

        log.Clear();
        var echoed = RescuedOnce(log);
        echoed.NoteReported(Mac, "02080803", 7_000, log.Add);
        echoed.NoteReported(Mac, "00000000", 9_000, log.Add);
        Assert.Contains(log, l => l.StartsWith("[slv3-revert]") && l.EndsWith("rescue=echoed"));

        log.Clear();
        var none = ShowingWindow(log);
        none.NoteReported(Mac, "00000000", 2_000, log.Add);
        Assert.Contains(log, l => l.StartsWith("[slv3-revert]") && l.EndsWith("rescue=none"));
    }

    [Fact]
    public void A_blind_resend_is_no_echo_candidate_and_never_pushes_the_unechoed_upload_out_of_the_ring()
    {
        var log = new List<string>();
        var watch = ShowingWindow(log);
        watch.NoteSent(Mac, "02080802", 5_000);
        for (var i = 0; i < 12; i++)
        {
            watch.NoteSent(Mac, "0208090" + (i % 10), 7_000 + i * 10_000, log.Add, blind: true);
        }
        Assert.True(watch.TryGetUnechoedNewest(Mac, out var sentMs, out var idx, out var blindAfter, out _));
        Assert.Equal((5_000, "02080802", true), (sentMs, idx, blindAfter));
        Assert.True(watch.TryGetUnechoedRegular(Mac, out _, out var regularIdx));
        Assert.Equal("02080802", regularIdx);
        var summary = watch.Take(Mac, 130_000);
        Assert.Equal(2, summary!.Value.Sent);
        Assert.DoesNotContain(log, l => l.Contains("never"));
    }

    [Fact]
    public void A_blind_resend_echo_ends_the_unechoed_streak_without_entering_the_echo_statistics()
    {
        var log = new List<string>();
        var watch = ShowingWindow(log);
        watch.Take(Mac, 1_000);
        watch.NoteSent(Mac, "02080802", 5_000);
        watch.NoteSent(Mac, "02080809", 7_000, log.Add, blind: true);
        Assert.True(watch.TryGetUnechoedNewest(Mac, out _, out _, out _, out _));
        watch.NoteReported(Mac, "02080809", 9_000, log.Add);
        Assert.False(watch.TryGetUnechoedNewest(Mac, out _, out _, out _, out _));
        var summary = watch.Take(Mac, 9_000)!.Value;
        Assert.Equal(1, summary.Sent);
        Assert.Equal(0, summary.Confirmed);
        Assert.Equal(0, summary.PendingMs);
    }

    [Fact]
    public void An_unechoed_newest_upload_counts_for_blind_resends_even_when_it_was_a_priority_upload_and_a_never_echoing_chain_does_not()
    {
        var log = new List<string>();
        var watch = ShowingWindow(log);
        watch.NoteSent(Mac, "02080802", 5_000);
        watch.NoteForcedStart(Mac, "02080802", 12, "done-priority", 5_000, log.Add);
        Assert.False(watch.HasUnechoedRegular(Mac));
        Assert.True(watch.TryGetUnechoedNewest(Mac, out _, out _, out var blindAfter, out _));
        Assert.False(blindAfter);

        var deaf = new Slv3DeviceWatch();
        deaf.NoteSent(Mac, "02080801", 900);
        Assert.True(deaf.TryGetUnechoedNewest(Mac, out _, out _, out _, out var everEchoed));
        Assert.False(everEchoed);
    }

    [Fact]
    public void Blind_resend_start_lines_carry_the_spell_age_and_are_rate_limited()
    {
        var log = new List<string>();
        var watch = ShowingWindow(log);
        for (var i = 0; i < 30; i++)
        {
            watch.NoteBlindUpload(Mac, "02080809", 10_000 + i, 4_000, log.Add);
        }
        var lines = log.FindAll(l => l.StartsWith("[slv3-blind-resend]"));
        Assert.Equal(10, lines.Count);
        Assert.Contains("spellAgeMs=4000", lines[0]);
    }
}
