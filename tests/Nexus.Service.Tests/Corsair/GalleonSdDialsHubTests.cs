using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Peripherals.Corsair.Galleon;
using Nexus.Service.Peripherals.Hyte.Np50;
using Xunit;

namespace Nexus.Service.Tests.Corsair;

/// <summary>Dial hub sequencing on a scripted LampArray; covers the fake HID layer only, not a real device.</summary>
public class GalleonSdDialsHubTests
{
    private long _clock = 1_000_000_000;

    private GalleonSdDialsHub NewHub(FakeLampArrayHid hid, List<string>? logs = null, List<int>? sleeps = null) =>
        new(hid, () => _clock, ms => sleeps?.Add(ms), logs is null ? null : line => logs.Add(line));

    private void Advance(double seconds) => _clock += (long)(seconds * System.Diagnostics.Stopwatch.Frequency);

    private static RgbColor[] Solid(byte v, int n = 4) => Enumerable.Repeat(new RgbColor(v, v, v), n).ToArray();

    private static IEnumerable<byte[]> Sent(FakeLampArrayDevice d, int report) => d.Sets.Where(s => s[0] == report);

    [Fact]
    public void Reconcile_opens_only_the_lamp_array_collection_and_reads_every_lamp()
    {
        var hid = new FakeLampArrayHid();
        using var hub = NewHub(hid);

        Assert.True(hub.Reconcile(true));

        Assert.Equal(1, hid.Opens);
        var unit = hub.Attached!;
        Assert.Equal(4, unit.LampCount);
        Assert.Equal(new[] { 0, 1, 2, 3 }, unit.Lamps.Select(l => l.LampId));
        Assert.Equal(new[] { 0, 10, 20, 30 }, unit.Lamps.Select(l => l.XUm));
        Assert.Equal(4, Sent(hid.Device, FakeLampArrayDevice.Req).Count());
        Assert.Empty(Sent(hid.Device, FakeLampArrayDevice.Multi));
        Assert.Empty(Sent(hid.Device, FakeLampArrayDevice.Ctrl));
    }

    [Fact]
    public void Nothing_opens_without_a_lamp_array_collection()
    {
        var hid = new FakeLampArrayHid { UsagePage = 0xFF42 };
        using var hub = NewHub(hid);
        Assert.False(hub.Reconcile(true));
        Assert.Equal(0, hid.Opens);
    }

    [Fact]
    public void Unreadable_caps_fail_closed_and_close_the_handle()
    {
        var hid = new FakeLampArrayHid();
        hid.Device.CapsOverride = new List<Nexus.Service.Peripherals.Hid.HidValueCap>();
        using var hub = NewHub(hid);
        Assert.False(hub.Reconcile(true));
        Assert.True(hid.Device.Disposed);
        Assert.Null(hub.Attached);
    }

    [Fact]
    public void Unreadable_lamp_attributes_fail_closed()
    {
        var hid = new FakeLampArrayHid();
        hid.Device.FailGets = true;
        using var hub = NewHub(hid);
        Assert.False(hub.Reconcile(true));
        Assert.True(hid.Device.Disposed);
    }

    [Fact]
    public void An_out_of_range_lamp_count_fails_closed()
    {
        var hid = new FakeLampArrayHid();
        hid.Device.LampCount = 0;
        using var hub = NewHub(hid);
        Assert.False(hub.Reconcile(true));
    }

    [Fact]
    public void First_frame_turns_autonomous_mode_off_then_sends_a_uniform_frame_as_one_range_update()
    {
        var hid = new FakeLampArrayHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.Sets.Clear();

        Assert.True(hub.WriteFrame(Solid(40)));

        Assert.Equal(new byte[] { FakeLampArrayDevice.Ctrl, 0 }, hid.Device.Sets[0]);
        var range = Assert.Single(Sent(hid.Device, FakeLampArrayDevice.Range));
        Assert.Equal(new byte[] { 5, 1, 0, 0, 3, 0, 40, 40, 40, 255 }, range);
        Assert.Empty(Sent(hid.Device, FakeLampArrayDevice.Multi));
    }

    [Fact]
    public void A_mixed_frame_is_chunked_into_multi_updates_with_only_the_last_one_complete()
    {
        var hid = new FakeLampArrayHid();
        hid.Device.LampCount = 10;
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.Sets.Clear();
        var frame = Enumerable.Range(0, 10).Select(i => new RgbColor((byte)i, 0, 0)).ToArray();

        hub.WriteFrame(frame);

        var multi = Sent(hid.Device, FakeLampArrayDevice.Multi).ToList();
        Assert.Equal(2, multi.Count);
        Assert.Equal((8, 0), (multi[0][1], multi[0][2]));
        Assert.Equal((2, 1), (multi[1][1], multi[1][2]));
        Assert.Equal(8, multi[1][3]);
    }

    [Fact]
    public void A_healthy_stream_sends_autonomous_off_once_and_never_again()
    {
        var hid = new FakeLampArrayHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);

        for (var i = 1; i <= 130; i++)
        {
            Advance(1);
            hub.WriteFrame(Solid((byte)i));
        }

        // Initial take + single 3 s post-connect re-send; no periodic control writes after that.
        Assert.Equal(2, Sent(hid.Device, FakeLampArrayDevice.Ctrl).Count());
        Assert.True(hid.Device.CtrlGets >= 12);
    }

    [Fact]
    public void A_failed_write_takes_the_lamps_again_on_the_next_frame()
    {
        var hid = new FakeLampArrayHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Solid(10));
        Assert.Single(Sent(hid.Device, FakeLampArrayDevice.Ctrl));

        hid.Device.FailSets = true;
        Advance(1);
        Assert.False(hub.WriteFrame(Solid(20)));
        hid.Device.FailSets = false;
        Advance(1);
        Assert.True(hub.WriteFrame(Solid(30)));

        Assert.Equal(2, Sent(hid.Device, FakeLampArrayDevice.Ctrl).Count());
    }

    [Fact]
    public void Resume_retakes_the_lamps_on_the_next_frame()
    {
        var hid = new FakeLampArrayHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Solid(10));

        hub.OnSystemResumed();
        Advance(1);
        hub.WriteFrame(Solid(20));

        Assert.Equal(2, Sent(hid.Device, FakeLampArrayDevice.Ctrl).Count());
    }

    [Fact]
    public void Dynamic_lighting_release_retakes_once_even_when_the_frame_is_unchanged()
    {
        var hid = new FakeLampArrayHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Solid(10));
        Assert.Single(Sent(hid.Device, FakeLampArrayDevice.Ctrl));

        hub.OnDynamicLightingReleased();
        Advance(1);
        hub.WriteFrame(Solid(10));
        for (var i = 0; i < 30; i++)
        {
            Advance(1);
            hub.WriteFrame(Solid((byte)(20 + i)));
        }

        // Initial take + Dynamic Lighting release retake + single 3 s post-connect re-send.
        Assert.Equal(3, Sent(hid.Device, FakeLampArrayDevice.Ctrl).Count());
    }

    [Fact]
    public void A_failure_retake_still_waits_out_the_keep_alive_for_an_unchanged_frame()
    {
        var hid = new FakeLampArrayHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Solid(10));

        hid.Device.FailSets = true;
        Advance(1);
        Assert.False(hub.WriteFrame(Solid(20)));
        hid.Device.FailSets = false;
        Advance(1);
        hub.WriteFrame(Solid(10));

        Assert.Single(Sent(hid.Device, FakeLampArrayDevice.Ctrl));
    }

    [Fact]
    public void Dynamic_lighting_release_without_taken_dials_sends_nothing()
    {
        var hid = new FakeLampArrayHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);

        hub.OnDynamicLightingReleased();
        Advance(1);
        hub.WriteFrame(Solid(10));

        Assert.Single(Sent(hid.Device, FakeLampArrayDevice.Ctrl));
    }

    [Fact]
    public void Autonomous_is_restored_on_disconnect_after_a_transient_failure()
    {
        var hid = new FakeLampArrayHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Solid(10));
        hid.Device.FailSets = true;
        Advance(1);
        hub.WriteFrame(Solid(20));
        hid.Device.FailSets = false;
        var ctrl = Sent(hid.Device, FakeLampArrayDevice.Ctrl).Count();

        hub.Disconnect();

        Assert.Equal(ctrl + 1, Sent(hid.Device, FakeLampArrayDevice.Ctrl).Count());
    }

    [Fact]
    public void Unchanged_frames_and_frames_inside_the_gap_are_not_resent()
    {
        var hid = new FakeLampArrayHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Solid(10));
        var count = hid.Device.Sets.Count;

        Advance(0.01);
        hub.WriteFrame(Solid(20));
        Assert.Equal(count, hid.Device.Sets.Count);

        Advance(0.1);
        hub.WriteFrame(Solid(20));
        Assert.Equal(count + 1, hid.Device.Sets.Count);

        Advance(1);
        hub.WriteFrame(Solid(20));
        Assert.Equal(count + 1, hid.Device.Sets.Count);

        Advance(11);
        hub.WriteFrame(Solid(20));
        // Keep-alive color frame + single 3 s post-connect autonomous-off re-send.
        Assert.Equal(count + 3, hid.Device.Sets.Count);
    }

    [Fact]
    public void Release_restores_autonomous_mode_once_and_only_after_taking_the_dials()
    {
        var hid = new FakeLampArrayHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.ReleaseToHardware();
        Assert.Empty(Sent(hid.Device, FakeLampArrayDevice.Ctrl));

        hub.WriteFrame(Solid(5));
        hub.ReleaseToHardware();
        hub.ReleaseToHardware();

        var ctrl = Sent(hid.Device, FakeLampArrayDevice.Ctrl).ToList();
        Assert.Equal(new byte[] { 6, 0 }, ctrl[0]);
        Assert.Equal(new byte[] { 6, 1 }, ctrl[1]);
        Assert.Equal(2, ctrl.Count);
    }

    [Fact]
    public void Gate_off_hands_the_dials_back_before_closing()
    {
        var hid = new FakeLampArrayHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Solid(5));

        Assert.True(hub.Reconcile(false));

        Assert.Equal(new byte[] { 6, 1 }, hid.Device.Sets[^1]);
        Assert.True(hid.Device.Disposed);
        Assert.False(hub.IsConnected);
    }

    [Fact]
    public void Five_consecutive_write_failures_drop_the_interface()
    {
        var hid = new FakeLampArrayHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.FailSets = true;
        for (var i = 0; i < 5; i++)
        {
            Advance(1);
            Assert.False(hub.WriteFrame(Solid((byte)(i + 1))));
        }
        Assert.False(hub.IsConnected);
        Assert.True(hid.Device.Disposed);
    }

    [Fact]
    public void Per_usage_count_one_caps_still_connect()
    {
        var hid = new FakeLampArrayHid();
        var multi = new List<Nexus.Service.Peripherals.Hid.HidValueCap>
        {
            FakeLampArrayDevice.Cap(4, 0x50, 0x03, 8, 1), FakeLampArrayDevice.Cap(4, 0x50, 0x55, 8, 1),
        };
        for (var i = 0; i < 8; i++) multi.Add(FakeLampArrayDevice.Cap(4, 0x50, 0x21, 16, 1));
        foreach (var u in new[] { 0x51, 0x52, 0x53, 0x54 })
        {
            for (var i = 0; i < 8; i++) multi.Add(FakeLampArrayDevice.Cap(4, 0x50, u, 8, 1));
        }
        hid.Device.CapsOverride = hid.Device.ReadFeatureValueCaps()!.Where(c => c.ReportId != 4).Concat(multi).ToList();
        using var hub = NewHub(hid);
        Assert.True(hub.Reconcile(true));
    }

    [Fact]
    public void Dispose_for_shutdown_restores_autonomous_mode_and_blocks_a_reconnect()
    {
        var hid = new FakeLampArrayHid();
        var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Solid(5));

        hub.Dispose();

        Assert.Equal(new byte[] { 6, 1 }, hid.Device.Sets[^1]);
        Assert.False(hub.Reconcile(true));
        Assert.False(hub.WriteFrame(Solid(9)));
        Assert.Equal(1, hid.Opens);
    }

    [Fact]
    public void Control_read_finding_autonomous_retakes_once_and_logs_time_since_connect()
    {
        var hid = new FakeLampArrayHid();
        var logs = new List<string>();
        using var hub = NewHub(hid, logs);
        hub.Reconcile(true);
        hub.WriteFrame(Solid(10));
        Advance(4);
        hub.WriteFrame(Solid(10));
        var ctrlBefore = Sent(hid.Device, FakeLampArrayDevice.Ctrl).Count();
        var rangeBefore = Sent(hid.Device, FakeLampArrayDevice.Range).Count();

        // Another app switches the dials back to autonomous mode.
        hid.Device.Autonomous = true;
        Advance(6); // t=10 s after connect
        Assert.True(hub.WriteFrame(Solid(10)));

        Assert.Equal(1, hid.Device.CtrlGets);
        Assert.Equal(ctrlBefore + 1, Sent(hid.Device, FakeLampArrayDevice.Ctrl).Count());
        Assert.Equal(new byte[] { FakeLampArrayDevice.Ctrl, 0 }, Sent(hid.Device, FakeLampArrayDevice.Ctrl).Last());
        Assert.Equal(rangeBefore + 1, Sent(hid.Device, FakeLampArrayDevice.Range).Count());
        Assert.Contains("[galleon-sd-dials] found on own lighting 10 s after connect, retaking", logs);

        // Rate-limited: flipping back immediately does not read or retake until the next read interval.
        hid.Device.Autonomous = true;
        Advance(1);
        Assert.True(hub.WriteFrame(Solid(10)));
        Assert.Equal(1, hid.Device.CtrlGets);
        Assert.Equal(ctrlBefore + 1, Sent(hid.Device, FakeLampArrayDevice.Ctrl).Count());
    }

    [Fact]
    public void Control_read_finding_autonomous_zero_sends_no_write()
    {
        var hid = new FakeLampArrayHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Solid(10));
        Advance(4);
        hub.WriteFrame(Solid(10)); // completes post-connect re-send at t=4 s
        var setsBefore = hid.Device.Sets.Count;

        // At t=10 s: control read is due (10 s since take), frame is unchanged and inside KeepAliveMs (6 s since t=4 s).
        Advance(6);
        Assert.True(hub.WriteFrame(Solid(10)));

        Assert.Equal(1, hid.Device.CtrlGets);
        Assert.Equal(setsBefore, hid.Device.Sets.Count);
    }

    [Fact]
    public void Failed_first_control_read_disables_further_reads_and_logs_unsupported_once()
    {
        var hid = new FakeLampArrayHid();
        hid.Device.FailCtrlGets = true;
        var logs = new List<string>();
        using var hub = NewHub(hid, logs);
        hub.Reconcile(true);
        hub.WriteFrame(Solid(10));
        Advance(4);
        hub.WriteFrame(Solid(10));
        var ctrlBefore = Sent(hid.Device, FakeLampArrayDevice.Ctrl).Count();

        for (var i = 0; i < 4; i++)
        {
            Advance(10);
            Assert.True(hub.WriteFrame(Solid((byte)(20 + i))));
        }

        Assert.Equal(1, hid.Device.CtrlGets);
        Assert.Equal(ctrlBefore, Sent(hid.Device, FakeLampArrayDevice.Ctrl).Count());
        Assert.Single(logs, l => l.StartsWith("[galleon-sd-dials] control read unsupported ("));
    }

    [Fact]
    public void Unparseable_first_control_read_disables_further_reads_and_logs_unsupported_once()
    {
        var hid = new FakeLampArrayHid();
        hid.Device.CtrlGetOverride = new byte[] { FakeLampArrayDevice.Ctrl, 0xFF };
        var logs = new List<string>();
        using var hub = NewHub(hid, logs);
        hub.Reconcile(true);
        hub.WriteFrame(Solid(10));
        Advance(4);
        hub.WriteFrame(Solid(10));
        var ctrlBefore = Sent(hid.Device, FakeLampArrayDevice.Ctrl).Count();

        for (var i = 0; i < 3; i++)
        {
            Advance(10);
            Assert.True(hub.WriteFrame(Solid((byte)(30 + i))));
        }

        Assert.Equal(1, hid.Device.CtrlGets);
        Assert.Equal(ctrlBefore, Sent(hid.Device, FakeLampArrayDevice.Ctrl).Count());
        Assert.Single(logs, l => l.StartsWith("[galleon-sd-dials] control read unsupported (unexpected reply"));
    }

    [Fact]
    public void Post_connect_resend_happens_exactly_once_even_for_unchanged_frames()
    {
        var hid = new FakeLampArrayHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);

        hub.WriteFrame(Solid(10));
        Assert.Single(Sent(hid.Device, FakeLampArrayDevice.Ctrl));

        Advance(2);
        hub.WriteFrame(Solid(10));
        Assert.Single(Sent(hid.Device, FakeLampArrayDevice.Ctrl));

        Advance(1); // 3 s after first take
        hub.WriteFrame(Solid(10));
        Assert.Equal(2, Sent(hid.Device, FakeLampArrayDevice.Ctrl).Count());

        for (var i = 0; i < 10; i++)
        {
            Advance(5);
            hub.WriteFrame(Solid(10));
        }
        Assert.Equal(2, Sent(hid.Device, FakeLampArrayDevice.Ctrl).Count());
    }

    [Fact]
    public void Probe_retries_mismatched_lamp_id_and_succeeds_when_it_recovers()
    {
        var hid = new FakeLampArrayHid();
        var lamp0Calls = 0;
        hid.Device.LampIdOverride = requested =>
        {
            if (requested == 0 && ++lamp0Calls <= 2) return 1;
            return requested;
        };
        var sleeps = new List<int>();
        using var hub = NewHub(hid, sleeps: sleeps);

        Assert.True(hub.Reconcile(true));
        Assert.Equal(new[] { 0, 1, 2, 3 }, hub.Attached!.Lamps.Select(l => l.LampId));
        Assert.Equal(2, sleeps.Count);
    }

    [Fact]
    public void Probe_fails_without_duplicate_ids_on_persistent_lamp_id_mismatch()
    {
        var hid = new FakeLampArrayHid();
        hid.Device.LampIdOverride = requested => requested == 0 ? 1 : requested;
        var sleeps = new List<int>();
        using var hub = NewHub(hid, sleeps: sleeps);

        Assert.False(hub.Reconcile(true));
        Assert.Null(hub.Attached);
        Assert.True(hid.Device.Disposed);
        Assert.Equal(GalleonSdDialsHub.ProbeLampMaxAttempts - 1, sleeps.Count);
    }

    [Fact]
    public void Long_healthy_period_sends_no_periodic_control_writes_only_reads()
    {
        var hid = new FakeLampArrayHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Solid(1));

        for (var s = 1; s <= 300; s++)
        {
            Advance(1);
            hub.WriteFrame(Solid((byte)((s % 200) + 1)));
        }

        // Initial take + single 3 s post-connect re-send; zero periodic control writes over 5 minutes.
        Assert.Equal(2, Sent(hid.Device, FakeLampArrayDevice.Ctrl).Count());
        Assert.Equal(30, hid.Device.CtrlGets);
    }

    [Fact]
    public void Takeover_log_caps_at_fifty_per_connection_while_retakes_continue()
    {
        var hid = new FakeLampArrayHid();
        var logs = new List<string>();
        using var hub = NewHub(hid, logs);
        hub.Reconcile(true);
        hub.WriteFrame(Solid(10));
        Advance(4);
        hub.WriteFrame(Solid(10));
        var ctrlBefore = Sent(hid.Device, FakeLampArrayDevice.Ctrl).Count();

        for (var i = 0; i < GalleonSdDialsHub.MaxTakeoverLogs + 5; i++)
        {
            hid.Device.Autonomous = true;
            Advance(10);
            Assert.True(hub.WriteFrame(Solid(10)));
        }

        Assert.Equal(ctrlBefore + GalleonSdDialsHub.MaxTakeoverLogs + 5, Sent(hid.Device, FakeLampArrayDevice.Ctrl).Count());
        var takeoverLines = logs.Where(l => l.StartsWith("[galleon-sd-dials] found on own lighting ")).ToList();
        Assert.Equal(GalleonSdDialsHub.MaxTakeoverLogs, takeoverLines.Count);
        Assert.EndsWith("(further takeover lines suppressed)", takeoverLines[^1]);
    }
}
