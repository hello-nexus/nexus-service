using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.DependencyInjection;
using Nexus.Service.Peripherals.Corsair.Galleon;
using Nexus.Service.Peripherals.Hyte.Np50;
using Xunit;

namespace Nexus.Service.Tests.Corsair;

/// <summary>Dial hub sequencing on a scripted LampArray; covers the fake HID layer only, not a real device.</summary>
public class GalleonSdDialsHubTests
{
    private long _clock = 1_000_000_000;

    private GalleonSdDialsHub NewHub(FakeLampArrayHid hid, List<string>? logs = null, List<int>? sleeps = null, GalleonSdHub? keyboard = null) =>
        new(hid, () => _clock, ms => sleeps?.Add(ms), logs is null ? null : line => logs.Add(line), keyboard);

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
            Advance(3600);
            Assert.True(hub.WriteFrame(Solid(10)));
        }

        Assert.Equal(ctrlBefore + GalleonSdDialsHub.MaxTakeoverLogs + 5, Sent(hid.Device, FakeLampArrayDevice.Ctrl).Count());
        var takeoverLines = logs.Where(l => l.StartsWith("[galleon-sd-dials] found on own lighting ")).ToList();
        Assert.Equal(GalleonSdDialsHub.MaxTakeoverLogs, takeoverLines.Count);
        Assert.EndsWith("(further takeover lines suppressed)", takeoverLines[^1]);
    }

    // The dials are handed straight back before every frame; returns the seconds at which Nexus took them again.
    private List<int> RunHandBackLoop(GalleonSdDialsHub hub, FakeLampArrayHid hid, int seconds)
    {
        var retakes = new List<int>();
        for (var s = 1; s <= seconds; s++)
        {
            hid.Device.Autonomous = true;
            var before = Sent(hid.Device, FakeLampArrayDevice.Ctrl).Count();
            Advance(1);
            hub.WriteFrame(Solid(10));
            if (Sent(hid.Device, FakeLampArrayDevice.Ctrl).Count() > before) retakes.Add(s);
        }
        return retakes;
    }

    private GalleonSdDialsHub TakenHub(FakeLampArrayHid hid)
    {
        var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Solid(10));
        Advance(4);
        hub.WriteFrame(Solid(10));
        return hub;
    }

    [Fact]
    public void A_persistent_hand_back_loop_is_retaken_at_a_doubling_gap_up_to_the_cap()
    {
        var hid = new FakeLampArrayHid();
        using var hub = TakenHub(hid);

        var retakes = RunHandBackLoop(hub, hid, 6 * 3600);

        var gaps = retakes.Zip(retakes.Skip(1), (a, b) => b - a).ToList();
        Assert.Equal(new[] { 30, 60, 120, 240, 480, 960, 1920, 3600, 3600, 3600 }, gaps.Take(10));
        Assert.All(gaps.Skip(10), g => Assert.Equal(3600, g));
        Assert.True(retakes.Count <= 13);
    }

    [Theory]
    [InlineData("resume")]
    [InlineData("dynamic-lighting")]
    [InlineData("reconnect")]
    [InlineData("release")]
    [InlineData("quiet")]
    public void The_hand_back_gap_starts_over_after_a_real_event_or_a_quiet_spell(string reason)
    {
        var hid = new FakeLampArrayHid();
        using var hub = TakenHub(hid);
        RunHandBackLoop(hub, hid, 1000);
        hid.Device.Autonomous = false;

        switch (reason)
        {
            case "resume": hub.OnSystemResumed(); break;
            case "dynamic-lighting": hub.OnDynamicLightingReleased(); break;
            case "reconnect": hub.Disconnect(); hub.Reconcile(true); break;
            case "release": hub.ReleaseToHardware(); break;
            default: Advance(2 * 3600); break;
        }
        hub.WriteFrame(Solid(10));
        Advance(4);
        hub.WriteFrame(Solid(10));
        var retakes = RunHandBackLoop(hub, hid, 120);

        Assert.True(retakes.Count >= 2);
        Assert.Equal(30, retakes[1] - retakes[0]);
    }

    private sealed class WebHubRig : IDisposable
    {
        private readonly GalleonSdDialsHubTests _test;
        public MinimalKeyboardHid KeyboardHid { get; } = new();
        public FakeLampArrayHid DialsHid { get; } = new();
        public GalleonSdHub Keyboard { get; }
        public GalleonSdDialsHub Dials { get; }
        public List<string> Logs { get; } = new();
        public List<int> ModeWrites { get; } = new();
        public List<int> ControlWrites { get; } = new();
        private int _second;
        private int _modeSets;

        public WebHubRig(GalleonSdDialsHubTests test)
        {
            _test = test;
            KeyboardHid.Device.OnWrite = w =>
            {
                if (w[3] == GalleonSdProtocol.CmdSet) _modeSets++;
                if (w[3] == GalleonSdProtocol.CmdBlockNext) return null;
                return w[3] == GalleonSdProtocol.CmdGet && w[4] == GalleonSdProtocol.PropMode
                    ? KbdReply(GalleonSdProtocol.CmdGet, GalleonSdProtocol.ModeHardware)
                    : KbdReply(w[3]);
            };
            Keyboard = new GalleonSdHub(KeyboardHid, () => test._clock, matchOnLinux: true, store: null, logSink: Logs.Add);
            Keyboard.Reconcile(true);
            Dials = test.NewHub(DialsHid, Logs, keyboard: Keyboard);
            Dials.Reconcile(true);
            Run(5, _ => false);
        }

        /// <summary>One frame a second on both hubs; the other app's report arrives, and the dials are handed back, where <paramref name="report"/> says so.</summary>
        public void Run(int seconds, Func<int, bool> report)
        {
            var frame = Enumerable.Repeat(new RgbColor(10, 20, 30), GalleonSdProtocol.LedCount).ToArray();
            for (var i = 0; i < seconds; i++)
            {
                if (report(i))
                {
                    KeyboardHid.Device.Replies.Enqueue(KbdReply(GalleonSdProtocol.CmdGet));
                    DialsHid.Device.Autonomous = true;
                }
                _second++;
                _test.Advance(1);
                var modeBefore = _modeSets;
                var controlBefore = Sent(DialsHid.Device, FakeLampArrayDevice.Ctrl).Count();
                Keyboard.WriteFrame(frame);
                Dials.WriteFrame(Solid(10));
                if (_modeSets > modeBefore) ModeWrites.Add(_second);
                if (Sent(DialsHid.Device, FakeLampArrayDevice.Ctrl).Count() > controlBefore) ControlWrites.Add(_second);
            }
        }

        public int Now => _second;

        public void Dispose()
        {
            Dials.Dispose();
            Keyboard.Dispose();
        }
    }

    private static bool InUse(int i) => i % 10 == 0;

    [Fact]
    public void Closing_the_other_app_after_an_hour_of_use_retakes_keyboard_and_dials_within_two_minutes()
    {
        using var rig = new WebHubRig(this);
        rig.Run(2 * 3600, InUse);
        Assert.True(rig.ModeWrites[^1] - rig.ModeWrites[^2] >= 1920);
        var closed = rig.Now;

        rig.Run(120, _ => false);

        Assert.Single(rig.ModeWrites, s => s > closed);
        Assert.Contains(rig.ControlWrites, s => s > closed);
        Assert.False(rig.Keyboard.IsAnotherAppActive);
    }

    [Fact]
    public void A_refused_quiet_retake_returns_to_the_grown_gap()
    {
        using var rig = new WebHubRig(this);
        rig.Run(2 * 3600, InUse);
        var closed = rig.Now;
        rig.Run(120, _ => false);
        var quietRetake = Assert.Single(rig.ModeWrites, s => s > closed);

        rig.Run(1800, InUse);
        rig.Run(600, _ => false);

        Assert.Equal(quietRetake, rig.ModeWrites[^1]);
    }

    [Fact]
    public void An_app_that_reports_in_bursts_gets_at_most_two_mode_writes_per_capped_gap()
    {
        using var rig = new WebHubRig(this);

        rig.Run(12 * 3600, i => i % 180 < 30 && i % 10 == 0);

        Assert.InRange(rig.ModeWrites.Count(s => s > 6 * 3600), 1, 12);
    }

    [Fact]
    public void A_postponed_retake_is_logged_once_per_gap_step_with_the_next_attempt()
    {
        using var rig = new WebHubRig(this);

        rig.Run(2 * 3600, InUse);

        var lines = rig.Logs.Where(l => l.StartsWith("[galleon-sd] retake postponed:")).ToList();
        Assert.InRange(lines.Count, 2, rig.ModeWrites.Count);
        Assert.All(lines, l => Assert.Matches(@"next attempt in \d+ s", l));
    }

    [Fact]
    public void A_postponed_dial_retake_is_logged_once_per_gap_step()
    {
        var hid = new FakeLampArrayHid();
        var logs = new List<string>();
        using var hub = NewHub(hid, logs);
        hub.Reconcile(true);
        hub.WriteFrame(Solid(10));
        Advance(4);
        hub.WriteFrame(Solid(10));

        var retakes = RunHandBackLoop(hub, hid, 2 * 3600);

        var lines = logs.Where(l => l.StartsWith("[galleon-sd-dials] retake postponed:")).ToList();
        Assert.InRange(lines.Count, 2, retakes.Count);
        Assert.All(lines, l => Assert.Matches(@"next attempt in \d+ s", l));
    }

    [Fact]
    public void An_idle_pc_gets_only_the_color_keep_alive()
    {
        using var rig = new WebHubRig(this);
        var keyboardWrites = new List<byte>();
        var reply = rig.KeyboardHid.Device.OnWrite!;
        rig.KeyboardHid.Device.OnWrite = w => { keyboardWrites.Add(w[3]); return reply(w); };
        var setsBefore = rig.DialsHid.Device.Sets.Count;
        var modeBefore = rig.ModeWrites.Count;
        var controlBefore = rig.ControlWrites.Count;

        rig.Run(3600, _ => false);

        Assert.Equal(modeBefore, rig.ModeWrites.Count);
        Assert.Equal(controlBefore, rig.ControlWrites.Count);
        Assert.DoesNotContain(GalleonSdProtocol.CmdSet, keyboardWrites);
        Assert.DoesNotContain(GalleonSdProtocol.CmdGet, keyboardWrites);
        Assert.InRange(keyboardWrites.Count(c => c == GalleonSdProtocol.CmdBlockFirst), 300, 360);
        var dialSets = rig.DialsHid.Device.Sets.Skip(setsBefore).ToList();
        Assert.All(dialSets, s => Assert.Equal(FakeLampArrayDevice.Range, s[0]));
        Assert.InRange(dialSets.Count, 300, 360);
    }

    private sealed class MinimalKeyboardDevice : Nexus.Service.Peripherals.Hid.IHidDevice
    {
        public Queue<byte[]> Replies { get; } = new();
        public System.Func<byte[], byte[]?>? OnWrite { get; set; }
        public int VendorId => GalleonSdProtocol.VendorId;
        public int ProductId => GalleonSdProtocol.ProductId;
        public string Path => "galleon";
        public string? Serial => "SN1";
        public int UsagePage => GalleonSdProtocol.VendorUsagePage;
        public int Usage => 1;
        public bool Write(System.ReadOnlySpan<byte> report)
        {
            var r = OnWrite?.Invoke(report[1..].ToArray());
            if (r is not null) Replies.Enqueue(r);
            return true;
        }
        public int Read(System.Span<byte> buffer, int timeoutMs)
        {
            if (!Replies.TryDequeue(out var r)) return 0;
            r.CopyTo(buffer);
            return r.Length;
        }
        public bool SetFeature(System.ReadOnlySpan<byte> report) => true;
        public bool GetFeature(System.Span<byte> buffer) => false;
        public bool GetInputReport(System.Span<byte> buffer) => false;
        public bool SetOutputReport(System.ReadOnlySpan<byte> report) => true;
        public void Dispose() { }
    }

    private sealed class MinimalKeyboardHid : Nexus.Service.Peripherals.Hid.IHidEnumerator
    {
        public MinimalKeyboardDevice Device { get; } = new();
        public IReadOnlyList<Nexus.Service.Peripherals.Hid.HidDeviceInfo> Find(int vendorId, int productId) => FindAll();
        public IReadOnlyList<Nexus.Service.Peripherals.Hid.HidDeviceInfo> FindAll() => new[]
        {
            new Nexus.Service.Peripherals.Hid.HidDeviceInfo
            {
                VendorId = GalleonSdProtocol.VendorId,
                ProductId = GalleonSdProtocol.ProductId,
                Path = "galleon",
                Serial = "SN1",
                UsagePage = GalleonSdProtocol.VendorUsagePage,
                OutputReportByteLength = 129,
                InputReportByteLength = 129,
            },
        };
        public Nexus.Service.Peripherals.Hid.IHidDevice? Open(string path, bool forInput = false) => path == "galleon" ? Device : null;
    }

    private static byte[] KbdReply(byte cmd, byte value = 0)
    {
        var r = new byte[129];
        r[4] = cmd;
        r[6] = value;
        return r;
    }

    [Fact]
    public void Dials_step_aside_while_keyboard_sees_another_app_and_retake_jointly_after_quiet()
    {
        var kbdHid = new MinimalKeyboardHid();
        kbdHid.Device.OnWrite = w =>
        {
            if (w[3] == GalleonSdProtocol.CmdBlockNext) return null;
            return w[3] == GalleonSdProtocol.CmdGet && w[4] == GalleonSdProtocol.PropMode
                ? KbdReply(GalleonSdProtocol.CmdGet, GalleonSdProtocol.ModeHardware)
                : KbdReply(w[3]);
        };
        using var kbdHub = new GalleonSdHub(kbdHid, () => _clock, matchOnLinux: true);
        kbdHub.Reconcile(true);

        var dialsHid = new FakeLampArrayHid();
        var logs = new List<string>();
        using var dialsHub = NewHub(dialsHid, logs, keyboard: kbdHub);
        dialsHub.Reconcile(true);

        var kbdFrame = Enumerable.Repeat(new RgbColor(10, 20, 30), GalleonSdProtocol.LedCount).ToArray();
        kbdHub.WriteFrame(kbdFrame);
        dialsHub.WriteFrame(Solid(10));
        Advance(4);
        dialsHub.WriteFrame(Solid(10)); // finishes post-connect re-send
        var setsBefore = dialsHid.Device.Sets.Count;
        var ctrlGetsBefore = dialsHid.Device.CtrlGets;

        // Another app appears on the keyboard (host-00 unsolicited reply between frames) and dials flip autonomous.
        dialsHid.Device.Autonomous = true;
        for (var i = 0; i < 6; i++)
        {
            kbdHid.Device.Replies.Enqueue(KbdReply(GalleonSdProtocol.CmdGet));
            Advance(2); // total 12 s > ControlReadIntervalMs (10 s)
            kbdHub.WriteFrame(kbdFrame);
            Assert.True(kbdHub.IsAnotherAppActive);
            Assert.True(dialsHub.WriteFrame(Solid((byte)(20 + i))));
        }

        // Zero dial color writes, zero autonomous writes, zero control reads while active.
        Assert.Equal(setsBefore, dialsHid.Device.Sets.Count);
        Assert.Equal(ctrlGetsBefore, dialsHid.Device.CtrlGets);
        Assert.Single(logs, l => l == "[galleon-sd-dials] another app active on keyboard, stepping aside");

        // Keyboard goes quiet for ForeignQuietMs (5 s), reads back hardware mode, and retakes.
        Advance(5);
        kbdHub.WriteFrame(kbdFrame);
        Assert.False(kbdHub.IsAnotherAppActive);

        // Next dials tick retakes together (autonomous off + current frame, even when frame is unchanged).
        var ctrlBeforeRetake = Sent(dialsHid.Device, FakeLampArrayDevice.Ctrl).Count();
        var rangeBeforeRetake = Sent(dialsHid.Device, FakeLampArrayDevice.Range).Count();
        Assert.True(dialsHub.WriteFrame(Solid(10)));

        Assert.Equal(ctrlBeforeRetake + 1, Sent(dialsHid.Device, FakeLampArrayDevice.Ctrl).Count());
        Assert.Equal(new byte[] { FakeLampArrayDevice.Ctrl, 0 }, Sent(dialsHid.Device, FakeLampArrayDevice.Ctrl).Last());
        Assert.Equal(rangeBeforeRetake + 1, Sent(dialsHid.Device, FakeLampArrayDevice.Range).Count());
        Assert.Contains("[galleon-sd-dials] another app quiet on keyboard, retaking", logs);
    }

    [Fact]
    public void Dials_resume_without_extra_retake_when_keyboard_quiet_check_finds_software_mode()
    {
        var kbdHid = new MinimalKeyboardHid();
        kbdHid.Device.OnWrite = w =>
        {
            if (w[3] == GalleonSdProtocol.CmdBlockNext) return null;
            return w[3] == GalleonSdProtocol.CmdGet && w[4] == GalleonSdProtocol.PropMode
                ? KbdReply(GalleonSdProtocol.CmdGet, GalleonSdProtocol.ModeSoftware)
                : KbdReply(w[3]);
        };
        using var kbdHub = new GalleonSdHub(kbdHid, () => _clock, matchOnLinux: true);
        kbdHub.Reconcile(true);

        var dialsHid = new FakeLampArrayHid();
        using var dialsHub = NewHub(dialsHid, keyboard: kbdHub);
        dialsHub.Reconcile(true);

        var kbdFrame = Enumerable.Repeat(new RgbColor(10, 20, 30), GalleonSdProtocol.LedCount).ToArray();
        kbdHub.WriteFrame(kbdFrame);
        dialsHub.WriteFrame(Solid(10));
        Advance(4);
        dialsHub.WriteFrame(Solid(10));
        var ctrlBefore = Sent(dialsHid.Device, FakeLampArrayDevice.Ctrl).Count();

        kbdHid.Device.Replies.Enqueue(KbdReply(GalleonSdProtocol.CmdGet));
        Advance(1);
        kbdHub.WriteFrame(kbdFrame);
        dialsHub.WriteFrame(Solid(20));

        Advance(5);
        kbdHub.WriteFrame(kbdFrame);
        Assert.False(kbdHub.IsAnotherAppActive);
        Assert.True(dialsHub.WriteFrame(Solid(30)));

        Assert.Equal(ctrlBefore, Sent(dialsHid.Device, FakeLampArrayDevice.Ctrl).Count());
    }

    [Fact]
    public void First_control_read_logs_raw_bytes_and_later_failures_are_rate_limited_to_once_per_minute()
    {
        var hid = new FakeLampArrayHid();
        var logs = new List<string>();
        using var hub = NewHub(hid, logs);
        hub.Reconcile(true);
        hub.WriteFrame(Solid(10));
        Advance(4);
        hub.WriteFrame(Solid(10));

        // First control read at t=10 s succeeds and logs raw bytes once.
        Advance(6);
        hub.WriteFrame(Solid(11));
        Assert.Single(logs, l => l == "[galleon-sd-dials] first control read ok=True raw=06 00");

        // Subsequent reads fail every 10 s for 70 s: logged at t=20 s and again at t=80 s (once per minute).
        hid.Device.FailCtrlGets = true;
        for (var i = 0; i < 7; i++)
        {
            Advance(10);
            hub.WriteFrame(Solid((byte)(20 + i)));
        }

        Assert.Single(logs, l => l.StartsWith("[galleon-sd-dials] first control read "));
        Assert.Equal(2, logs.Count(l => l.StartsWith("[galleon-sd-dials] control read failed (")));
    }

    [Fact]
    public void Control_read_leaving_sentinel_untouched_is_detected_as_unsupported()
    {
        var hid = new FakeLampArrayHid();
        hid.Device.LeaveCtrlSentinelUntouched = true;
        var logs = new List<string>();
        using var hub = NewHub(hid, logs);
        hub.Reconcile(true);
        hub.WriteFrame(Solid(10));
        Advance(4);
        hub.WriteFrame(Solid(10));

        Advance(6);
        hub.WriteFrame(Solid(11));
        Advance(10);
        hub.WriteFrame(Solid(12));

        Assert.Equal(1, hid.Device.CtrlGets);
        Assert.Single(logs, l => l == "[galleon-sd-dials] first control read ok=True raw=06 FF");
        Assert.Single(logs, l => l == "[galleon-sd-dials] control read unsupported (unexpected reply raw=06 FF)");
    }

    [Fact]
    public void Di_wiring_injects_the_GalleonSdHub_singleton_into_GalleonSdDialsHub()
    {
        var services = new ServiceCollection();
        services.AddNexusCore().AddNexusSensors().AddNexusCooling().AddNexusBenchmarks().AddNexusLighting().AddNexusDevices()
            .AddNexusPeripherals().AddNexusActivity().AddNexusNetwork().AddNexusLifecycle().AddNexusWeather()
            .AddNexusPanel(servicePort: 9400).AddNexusLinuxDBus().AddNexusHelper();
        services.AddLogging();
        services.AddHttpClient();
        using var sp = services.BuildServiceProvider();

        var keyboard = sp.GetRequiredService<GalleonSdHub>();
        var dials = sp.GetRequiredService<GalleonSdDialsHub>();

        Assert.Same(keyboard, dials.KeyboardHub);
    }
}
