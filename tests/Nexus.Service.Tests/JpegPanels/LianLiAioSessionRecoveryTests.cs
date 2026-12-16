using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.JpegPanels;
using Xunit;

namespace Nexus.Service.Tests.JpegPanels;

/// <summary>
/// Fault-injection tests for PR 1: Lian Li AIO session recovery state machine.
/// Covers Win32 error 31/995 mid-frame failures, half-frame flood suppression,
/// soft reclaim without unnecessary MCU reset, bounded reset escalation, and
/// clean handle teardown when both frame and control writes fail.
/// </summary>
public class LianLiAioSessionRecoveryTests
{
    private const int ReportLength = 1024;

    private static (JpegPanelHub Hub, LianLiAioHandshake Handshake, FaultInjectableHidDevice Device, Action<long> AdvanceClock)
        CreateAttachedHub(List<int>? sleeps = null)
    {
        long now = 10_000;
        var handshake = new LianLiAioHandshake(
            "lianli-hydroshift-lcd",
            24,
            referenceSession: true,
            (ms, _) => sleeps?.Add(ms),
            () => now);
        var model = JpegPanelModel.HydroShiftLcd with { Handshake = handshake };
        var hub = new JpegPanelHub(model) { Clock = () => now };
        var device = new FaultInjectableHidDevice();
        Assert.True(hub.Attach(device));
        device.Writes.Clear();
        sleeps?.Clear();
        return (hub, handshake, device, delta => now += delta);
    }

    [Fact]
    public void Fatal_error_31_mid_frame_pauses_subsequent_frames_and_prevents_flooding()
    {
        var (hub, handshake, device, advance) = CreateAttachedHub();
        using var _ = hub;

        // 4500 bytes = 5 chunks (1013B payload per B-report). Fail on chunk 2 with Win32 Error 31.
        var frame = new byte[4500];
        Array.Fill(frame, (byte)0xAB);
        device.FailWriteAtCount = 2;
        device.NextWriteError = 31; // ERROR_GEN_FAILURE

        advance(42);
        Assert.False(hub.SendFrame(frame));
        Assert.Equal(LianLiSessionHealth.Degraded, handshake.SessionHealth);
        Assert.Equal(1, handshake.ConsecutiveFrameFailures);
        Assert.Equal(31, handshake.LastFrameWriteError);
        int writesAfterFault = device.Writes.Count;
        Assert.Equal(3, writesAfterFault); // chunks 0, 1 succeeded; chunk 2 failed

        // Subsequent frame pushes must be refused immediately without writing any chunks.
        for (int i = 0; i < 5; i++)
        {
            advance(42);
            Assert.False(hub.SendFrame(frame));
        }

        Assert.Equal(writesAfterFault, device.Writes.Count);
        Assert.Equal(6, hub.FrameFailures);
    }

    [Fact]
    public void Fatal_error_995_on_chunk_0_drops_dead_handle_without_mcu_reset()
    {
        var (hub, handshake, device, advance) = CreateAttachedHub();
        using var _ = hub;

        var frame = new byte[2500];
        device.FailAllWrites = true;
        device.NextWriteError = 995; // ERROR_OPERATION_ABORTED

        advance(42);
        Assert.False(hub.SendFrame(frame));
        Assert.Equal(LianLiSessionHealth.Degraded, handshake.SessionHealth);
        Assert.Equal(995, handshake.LastFrameWriteError);

        // Next keepalive tick also fails write -> immediate clean teardown, NO 0x8E MCU reset.
        advance(1000);
        hub.Tick();

        Assert.False(hub.IsConnected);
        Assert.Equal(LianLiSessionHealth.Dead, handshake.SessionHealth);
        Assert.DoesNotContain(device.Writes, w => w[0] == 0x01 && w[1] == 0x8E);
    }

    [Fact]
    public void Transient_frame_error_with_live_control_path_recovers_via_soft_reclaim_without_mcu_reset()
    {
        var sleeps = new List<int>();
        var (hub, handshake, device, advance) = CreateAttachedHub(sleeps);
        using var _ = hub;

        var frame = new byte[3500];
        device.FailWriteAtCount = 1;
        device.NextWriteError = 31;

        advance(42);
        Assert.False(hub.SendFrame(frame));
        Assert.Equal(LianLiSessionHealth.Degraded, handshake.SessionHealth);

        // Transport recovers; control channel answers 0x81 and 0x17 (LCD available = 0).
        device.FailWriteAtCount = null;
        device.NextWriteError = 0;
        device.Writes.Clear();

        advance(1000);
        hub.Tick();

        Assert.True(hub.IsConnected);
        Assert.Equal(LianLiSessionHealth.Healthy, handshake.SessionHealth);
        Assert.Equal(0, handshake.ConsecutiveFrameFailures);
        Assert.Equal(0, handshake.LastFrameWriteError);
        Assert.Contains(device.Writes, w => w[0] == 0x02 && w[1] == 0x17);
        Assert.Contains(device.Writes, w => w[0] == 0x02 && w[1] == 0x0C && w[11] == 0x01);
        Assert.DoesNotContain(device.Writes, w => w[0] == 0x01 && w[1] == 0x8E);
        Assert.Empty(sleeps);

        // Frames flow again and update LastFrameTransportSuccessMs.
        advance(42);
        Assert.True(hub.SendFrame(frame));
        Assert.True(handshake.LastFrameTransportSuccessMs > 0);
    }

    [Fact]
    public void Repeated_failed_frame_attempts_do_not_mask_recovery_in_tick()
    {
        var (hub, handshake, device, advance) = CreateAttachedHub();
        using var _ = hub;

        var frame = new byte[1500];
        device.FailWriteAtCount = 0;
        device.NextWriteError = 31;

        // First frame fails with Error 31 -> Degraded.
        advance(42);
        Assert.False(hub.SendFrame(frame));

        // Frame pump keeps trying every 42ms while degraded (like Nexus's 24fps renderer).
        device.FailWriteAtCount = null;
        for (int i = 0; i < 20; i++)
        {
            advance(42);
            Assert.False(hub.SendFrame(frame));
        }

        // Tick must NOT treat failed frame attempts as a healthy active stream; it must probe 0x17 and recover.
        advance(200);
        hub.Tick();

        Assert.Equal(LianLiSessionHealth.Healthy, handshake.SessionHealth);
        Assert.Contains(device.Writes, w => w[0] == 0x02 && w[1] == 0x17);
        Assert.Contains(device.Writes, w => w[0] == 0x02 && w[1] == 0x0C && w[11] == 0x01);
    }

    [Fact]
    public void Degraded_session_with_unavailable_lcd_bounds_reset_attempts_then_drops_handle()
    {
        var sleeps = new List<int>();
        var (hub, handshake, device, advance) = CreateAttachedHub(sleeps);
        using var _ = hub;

        var frame = new byte[1500];
        device.LcdUnavailable = true;

        // Attempt 1: fault -> tick triggers bounded reset #1 (reclaim succeeds).
        device.FailWriteAtCount = 0;
        device.NextWriteError = 31;
        advance(42);
        Assert.False(hub.SendFrame(frame));
        device.FailWriteAtCount = null;

        advance(1000);
        hub.Tick();
        Assert.True(hub.IsConnected);
        Assert.Equal(1, device.Writes.Count(w => w[0] == 0x01 && w[1] == 0x8E));

        // Attempt 2: fault again (no successful frame in between) -> bounded reset #2.
        device.FailWriteAtCount = device.Writes.Count;
        device.NextWriteError = 31;
        advance(42);
        Assert.False(hub.SendFrame(frame));
        device.FailWriteAtCount = null;

        advance(2500);
        hub.Tick();
        Assert.True(hub.IsConnected);
        Assert.Equal(2, device.Writes.Count(w => w[0] == 0x01 && w[1] == 0x8E));

        // Attempt 3: still wedged after 2 resets -> exceeds MaxRecoveryAttempts, drops handle cleanly without 3rd reset.
        device.FailWriteAtCount = device.Writes.Count;
        device.NextWriteError = 31;
        advance(42);
        Assert.False(hub.SendFrame(frame));
        device.FailWriteAtCount = null;

        advance(2500);
        hub.Tick();
        Assert.False(hub.IsConnected);
        Assert.Equal(LianLiSessionHealth.Dead, handshake.SessionHealth);
        Assert.Equal(2, device.Writes.Count(w => w[0] == 0x01 && w[1] == 0x8E));
    }

    [Fact]
    public void Healthy_streaming_updates_success_timestamp_and_skips_availability_checks()
    {
        var (hub, handshake, device, advance) = CreateAttachedHub();
        using var _ = hub;

        var frame = new byte[1500];
        for (int i = 0; i < 6; i++)
        {
            advance(1000);
            Assert.True(hub.SendFrame(frame));
            hub.Tick();
        }

        Assert.Equal(LianLiSessionHealth.Healthy, handshake.SessionHealth);
        Assert.Equal(0, handshake.ConsecutiveFrameFailures);
        Assert.True(handshake.LastFrameTransportSuccessMs > 0);
        Assert.DoesNotContain(device.Writes, w => w[0] == 0x02 && w[1] == 0x17);
    }

    [Fact]
    public void Single_non_fatal_timeout_keeps_streaming_while_two_consecutive_pause_for_recovery()
    {
        var (hub, handshake, device, advance) = CreateAttachedHub();
        using var _ = hub;

        var frame = new byte[1500];
        device.FailWriteAtCount = 0;
        device.NextWriteError = 1460; // ERROR_TIMEOUT (non-fatal)

        // Single transient timeout does not immediately pause.
        advance(42);
        Assert.False(hub.SendFrame(frame));
        Assert.Equal(LianLiSessionHealth.Healthy, handshake.SessionHealth);
        Assert.Equal(1, handshake.ConsecutiveFrameFailures);

        // Next frame succeeds -> failure counter resets.
        device.FailWriteAtCount = null;
        advance(42);
        Assert.True(hub.SendFrame(frame));
        Assert.Equal(0, handshake.ConsecutiveFrameFailures);

        // Two consecutive timeouts pause frame stream for recovery.
        device.FailAllWrites = true;
        device.NextWriteError = 1460;
        advance(42);
        Assert.False(hub.SendFrame(frame));
        Assert.Equal(LianLiSessionHealth.Healthy, handshake.SessionHealth);
        advance(42);
        Assert.False(hub.SendFrame(frame));
        Assert.Equal(LianLiSessionHealth.Degraded, handshake.SessionHealth);
    }

    [Fact]
    public void Negative_read_in_before_frame_marks_session_degraded_and_stops_writes()
    {
        var (hub, handshake, device, advance) = CreateAttachedHub();
        using var _ = hub;

        var frame = new byte[1500];
        device.ReadResult = -1;

        advance(42);
        Assert.False(hub.SendFrame(frame));
        Assert.Equal(LianLiSessionHealth.Degraded, handshake.SessionHealth);
        Assert.Empty(device.Writes);
    }

    [Fact]
    public void First_mid_frame_1460_timeout_immediately_pauses_subsequent_frames()
    {
        var (hub, handshake, device, advance) = CreateAttachedHub();
        using var _ = hub;

        // 4500B = 5 chunks; fail chunk 2 (mid-frame) with non-fatal ERROR_TIMEOUT (1460).
        var frame = new byte[4500];
        device.FailWriteAtCount = 2;
        device.NextWriteError = 1460;

        advance(42);
        Assert.False(hub.SendFrame(frame));
        Assert.Equal(LianLiSessionHealth.Degraded, handshake.SessionHealth);
        int writesAtPause = device.Writes.Count;
        Assert.Equal(3, writesAtPause);

        // Next frame must NOT start from chunk 0 until recovery runs.
        device.FailWriteAtCount = null;
        advance(42);
        Assert.False(hub.SendFrame(frame));
        Assert.Equal(writesAtPause, device.Writes.Count);
    }

    [Fact]
    public void Non_reference_galahad_session_never_latches_into_permanent_degraded_state()
    {
        long now = 1000;
        var handshake = new LianLiAioHandshake("lianli-galahad2-lcd", 24, referenceSession: false, (_, _) => { }, () => now);
        var model = JpegPanelModel.GalahadIiLcd with { Handshake = handshake };
        using var hub = new JpegPanelHub(model) { Clock = () => now };
        var device = new FaultInjectableHidDevice();
        Assert.True(hub.Attach(device));
        device.Writes.Clear();

        var frame = new byte[2500];
        device.FailWriteAtCount = 1;
        device.NextWriteError = 31;

        now += 42;
        Assert.False(hub.SendFrame(frame));
        Assert.Equal(LianLiSessionHealth.Healthy, handshake.SessionHealth);

        // Because Galahad II has no periodic Tick(), it must remain able to send subsequent frames.
        device.FailWriteAtCount = null;
        now += 42;
        Assert.True(hub.SendFrame(frame));
        Assert.Equal(0, handshake.ConsecutiveFrameFailures);
    }

    [Fact]
    public void Silent_0x17_during_degraded_recovery_does_not_soft_reclaim_or_reset_and_drops_after_bounded_probes()
    {
        var (hub, handshake, device, advance) = CreateAttachedHub();
        using var _ = hub;

        var frame = new byte[1500];
        device.FailWriteAtCount = 0;
        device.NextWriteError = 31;
        advance(42);
        Assert.False(hub.SendFrame(frame));
        Assert.Equal(LianLiSessionHealth.Degraded, handshake.SessionHealth);

        // Control writes work, but device returns 0 (silence) to 0x17 -> must NOT soft-reclaim or blast 0x8E.
        device.FailWriteAtCount = null;
        device.ReadResult = 0;
        device.Writes.Clear();

        advance(1000);
        hub.Tick();

        Assert.Equal(0, handshake.SoftReclaimAttempts);
        Assert.Equal(0, handshake.ConsecutiveRecoveryAttempts);
        Assert.Equal(LianLiSessionHealth.Degraded, handshake.SessionHealth);
        Assert.DoesNotContain(device.Writes, w => w[0] == 0x01 && w[1] == 0x8E);

        // Second silent probe after cooldown drops handle cleanly without MCU reset.
        advance(2500);
        hub.Tick();

        Assert.False(hub.IsConnected);
        Assert.Equal(LianLiSessionHealth.Dead, handshake.SessionHealth);
        Assert.DoesNotContain(device.Writes, w => w[0] == 0x01 && w[1] == 0x8E);
    }

    [Fact]
    public void Negative_read_during_0x17_probe_drops_handle_immediately_without_mcu_reset()
    {
        var (hub, handshake, device, advance) = CreateAttachedHub();
        using var _ = hub;

        var frame = new byte[1500];
        device.FailWriteAtCount = 0;
        device.NextWriteError = 31;
        advance(42);
        Assert.False(hub.SendFrame(frame));

        device.FailWriteAtCount = null;
        device.ReadResult = -1;
        device.Writes.Clear();

        advance(1000);
        hub.Tick();

        Assert.False(hub.IsConnected);
        Assert.Equal(LianLiSessionHealth.Dead, handshake.SessionHealth);
        Assert.DoesNotContain(device.Writes, w => w[0] == 0x01 && w[1] == 0x8E);
    }

    [Fact]
    public void Silent_keepalive_write_does_not_update_last_successful_control_exchange_timestamp()
    {
        var (hub, handshake, device, advance) = CreateAttachedHub();
        using var _ = hub;

        long afterAttach = handshake.LastSuccessfulControlExchangeMs;
        Assert.True(afterAttach > 0);

        // Keepalive writes succeed, but reads return silence (0) -> no validated control reply.
        device.ReadResult = 0;
        advance(1500);
        hub.Tick();

        Assert.Equal(afterAttach, handshake.LastSuccessfulControlExchangeMs);
    }

    [Fact]
    public void Post_recovery_probe_frame_sets_and_clears_flag_and_re_pauses_on_immediate_timeout()
    {
        var (hub, handshake, device, advance) = CreateAttachedHub();
        using var _ = hub;

        long initialGen = handshake.RecoveryGeneration;
        var frame = new byte[1500];

        // Trigger fault -> soft reclaim sets AwaitingPostRecoveryFrame and increments RecoveryGeneration.
        device.FailWriteAtCount = 0;
        device.NextWriteError = 31;
        advance(42);
        Assert.False(hub.SendFrame(frame));
        device.FailWriteAtCount = null;

        advance(1000);
        hub.Tick();

        Assert.True(handshake.AwaitingPostRecoveryFrame);
        Assert.Equal(initialGen + 1, handshake.RecoveryGeneration);

        // If the very first probe frame fails even with chunk-0 non-fatal timeout (1460), immediately re-pause.
        device.FailWriteAtCount = device.Writes.Count;
        device.NextWriteError = 1460;
        advance(42);
        Assert.False(hub.SendFrame(frame));
        Assert.Equal(LianLiSessionHealth.Degraded, handshake.SessionHealth);
        Assert.False(handshake.AwaitingPostRecoveryFrame);

        // Recover again and land a successful frame -> clears AwaitingPostRecoveryFrame.
        device.FailWriteAtCount = null;
        advance(2500);
        hub.Tick();
        Assert.True(handshake.AwaitingPostRecoveryFrame);
        Assert.Equal(initialGen + 2, handshake.RecoveryGeneration);

        advance(42);
        Assert.True(hub.SendFrame(frame));
        Assert.False(handshake.AwaitingPostRecoveryFrame);
    }

    [Fact]
    public void First_error_trace_snapshot_captures_more_than_32_entries_up_to_128()
    {
        var ring = new HidIoTraceRing(256);
        for (int i = 0; i < 100; i++)
        {
            ring.Record(new HidIoTraceEntry
            {
                TimestampUs = 1000 + i * 125,
                ThreadId = 1,
                HandleGeneration = 1,
                Op = HidIoOp.Write,
                Phase = HidIoPhase.CompletedAsync,
                ReportId = 0x02,
                CommandByte = 0x0E,
                LogicalLength = 1024,
                ApiBufferLength = 1024,
                TransferredBytes = 1024,
            });
        }
        ring.Record(new HidIoTraceEntry
        {
            TimestampUs = 50_000,
            ThreadId = 1,
            HandleGeneration = 1,
            Op = HidIoOp.Write,
            Phase = HidIoPhase.OverlappedError,
            ReportId = 0x02,
            CommandByte = 0x0E,
            LogicalLength = 1024,
            ApiBufferLength = 1024,
            Win32Error = 31,
        });

        Assert.NotNull(ring.FirstErrorSnapshot);
        int entryCount = ring.FirstErrorSnapshot!.Split(" | ").Length;
        Assert.Equal(101, entryCount);
    }

    [Fact]
    public void Idle_0x17_probe_draining_many_stale_replies_does_not_drop_healthy_handle()
    {
        var (hub, handshake, device, advance) = CreateAttachedHub();
        using var _ = hub;

        // Simulate 25 stale status packets queued ahead of the 0x17 availability reply
        // (more than the old 16-read cap, within the 64-entry Windows HID IN ring buffer).
        device.StaleStatusReadsBeforeReply = 25;

        for (int i = 0; i < 4; i++)
        {
            advance(2500);
            hub.Tick();
        }

        Assert.True(hub.IsConnected);
        Assert.Equal(LianLiSessionHealth.Healthy, handshake.SessionHealth);
    }

    [Fact]
    public void Dead_handle_detach_skips_local_ui_write()
    {
        var (hub, handshake, device, advance) = CreateAttachedHub();
        using var _ = hub;

        var frame = new byte[1500];
        device.FailAllWrites = true;
        device.NextWriteError = 31;
        advance(42);
        Assert.False(hub.SendFrame(frame));

        advance(1000);
        hub.Tick();
        Assert.False(hub.IsConnected);
        Assert.Equal(LianLiSessionHealth.Dead, handshake.SessionHealth);

        device.Writes.Clear();
        hub.Detach();
        Assert.Empty(device.Writes);
    }

    [Fact]
    public void Soft_reclaim_budget_is_not_reset_by_single_frame_and_resets_after_30s_stability()
    {
        var (hub, handshake, device, advance) = CreateAttachedHub();
        using var _ = hub;
        var frame = new byte[1500];

        // Trigger 1st fault -> soft reclaim #1.
        device.FailWriteAtCount = 0;
        device.NextWriteError = 31;
        advance(42);
        Assert.False(hub.SendFrame(frame));
        device.FailWriteAtCount = null;
        advance(1000);
        hub.Tick();
        Assert.Equal(1, handshake.SoftReclaimAttempts);

        // Single successful frame must NOT reset soft-reclaim budget.
        advance(42);
        Assert.True(hub.SendFrame(frame));
        Assert.Equal(1, handshake.SoftReclaimAttempts);

        // Sustained healthy streaming across 30s resets the recovery budget cleanly.
        advance(LianLiAioHandshake.RecoveryBudgetResetMs);
        Assert.True(hub.SendFrame(frame));
        Assert.Equal(0, handshake.SoftReclaimAttempts);
    }

    private static byte[] AResponse(byte cmd, string text)
    {
        var frame = new byte[64];
        frame[0] = 0x01;
        frame[1] = cmd;
        var payload = Encoding.ASCII.GetBytes(text);
        frame[5] = (byte)payload.Length;
        payload.CopyTo(frame, 6);
        return frame;
    }

    private sealed class FaultInjectableHidDevice : IHidDevice
    {
        public List<byte[]> Writes { get; } = new();
        public int? FailWriteAtCount { get; set; }
        public bool FailAllWrites { get; set; }
        public int NextWriteError { get; set; }
        public int ReadResult { get; set; } = 64;
        public bool LcdUnavailable { get; set; }
        public int StaleStatusReadsBeforeReply { get; set; }

        private int _lastWriteError;
        public int LastWriteError => _lastWriteError;

        public int VendorId => 0x0416;
        public int ProductId => 0x7398;
        public string Path => @"\\?\hid#vid_0416&pid_7398#fault-test";
        public string? Serial => "FAULT-TEST";
        public int UsagePage => 0xFF1A;
        public int Usage => 0x93;

        public bool Write(ReadOnlySpan<byte> report)
        {
            int index = Writes.Count;
            Writes.Add(report.ToArray());
            if (FailAllWrites || (FailWriteAtCount is { } at && index == at))
            {
                _lastWriteError = NextWriteError;
                return false;
            }
            _lastWriteError = 0;
            return true;
        }

        public int Read(Span<byte> buffer, int timeoutMs)
        {
            if (ReadResult <= 0)
            {
                return ReadResult;
            }
            var reply = BuildReply();
            int copy = Math.Min(reply.Length, buffer.Length);
            reply.AsSpan(0, copy).CopyTo(buffer);
            return copy;
        }

        private byte[] BuildReply()
        {
            var last = Writes.Count > 0 ? Writes[^1] : new byte[ReportLength];
            if (last[0] == 0x01 && last[1] == 0x8E)
            {
                var reset = AResponse(0x8E, "x");
                reset[6] = 1;
                return reset;
            }
            if (last[0] == 0x01)
            {
                return AResponse(last[1], "N9,01,HS,SQ,HydroShift,V3.0C.013,1.3");
            }
            if (last[0] == 0x02 && last[1] == 0x17)
            {
                if (StaleStatusReadsBeforeReply > 0)
                {
                    StaleStatusReadsBeforeReply--;
                    return AResponse(0x81, "stale");
                }
                var b = new byte[512];
                b[0] = 0x02;
                b[1] = 0x17;
                b[10] = 1;
                b[11] = (byte)(LcdUnavailable ? 1 : 0);
                return b;
            }
            return AResponse(0x0C, "");
        }

        public bool SetFeature(ReadOnlySpan<byte> report) => true;
        public bool GetFeature(Span<byte> buffer) => false;
        public bool GetInputReport(Span<byte> buffer) => false;
        public bool SetOutputReport(ReadOnlySpan<byte> report) => false;
        public void Dispose() { }
    }
}
