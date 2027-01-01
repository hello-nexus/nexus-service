using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Peripherals.Corsair.Galleon;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.Hyte.Np50;
using Xunit;

namespace Nexus.Service.Tests.Corsair;

/// <summary>Hub sequencing on a scripted HID layer: what goes on the wire, in what order, and that onboard resources are never touched.</summary>
public class GalleonSdHubTests
{
    private sealed class ScriptedDevice : IHidDevice
    {
        public List<byte[]> Writes { get; } = new();
        public Queue<byte[]> Replies { get; } = new();
        /// <summary>Replies delivered only on the second empty read after <see cref="ArmLate"/>, so they arrive after the first exchange timed out.</summary>
        public Queue<byte[]> LateReplies { get; } = new();
        private int _emptyReads;
        public void ArmLate(byte[] reply) { LateReplies.Enqueue(reply); _emptyReads = 0; }
        public Func<byte[], byte[]?>? OnWrite { get; set; }
        public bool FailWrites { get; set; }
        public bool FailWritesAfterRecording { get; set; }
        public bool Disposed { get; private set; }

        public int VendorId => GalleonSdProtocol.VendorId;
        public int ProductId => GalleonSdProtocol.ProductId;
        public string Path => "galleon";
        public string? Serial => "SN1";
        public int UsagePage => GalleonSdProtocol.VendorUsagePage;
        public int Usage => 1;

        public bool Write(ReadOnlySpan<byte> report)
        {
            if (FailWrites) return false;
            var wire = report[1..].ToArray();
            Writes.Add(wire);
            if (FailWritesAfterRecording)
            {
                OnWrite?.Invoke(wire);
                return false;
            }
            var reply = OnWrite?.Invoke(wire);
            if (reply is not null) Replies.Enqueue(reply);
            return true;
        }

        public int Read(Span<byte> buffer, int timeoutMs)
        {
            if (!Replies.TryDequeue(out var r))
            {
                if (LateReplies.Count == 0 || ++_emptyReads < 2) return 0;
                r = LateReplies.Dequeue();
            }
            r.CopyTo(buffer);
            return r.Length;
        }

        public bool SetFeature(ReadOnlySpan<byte> report) => true;
        public bool GetFeature(Span<byte> buffer) => false;
        public bool GetInputReport(Span<byte> buffer) => false;
        public bool SetOutputReport(ReadOnlySpan<byte> report) => true;
        public void Dispose() => Disposed = true;
    }

    private sealed class ScriptedHid : IHidEnumerator
    {
        public ScriptedDevice Device { get; } = new();
        public int OutLen { get; set; } = 129;
        public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId) => FindAll();
        public IReadOnlyList<HidDeviceInfo> FindAll() => new[]
        {
            new HidDeviceInfo { VendorId = 0x1B1C, ProductId = 0x2B0C, Path = "galleon", Serial = "SN1", UsagePage = 0xFF42, OutputReportByteLength = OutLen, InputReportByteLength = OutLen },
            new HidDeviceInfo { VendorId = 0x1B1C, ProductId = 0x2B0C, Path = "kbd", Serial = "SN1", UsagePage = 1, OutputReportByteLength = 2 },
        };
        public IHidDevice? Open(string path, bool forInput = false) => path == "galleon" ? Device : null;
    }

    private long _clock;

    private GalleonSdHub NewHub(ScriptedHid hid, List<string>? logs = null) =>
        new(hid, () => _clock, matchOnLinux: true, store: null, logSink: logs is null ? null : line => logs.Add(line));

    private static IEnumerable<byte[]> Commands(ScriptedDevice d, byte cmd) => d.Writes.Where(w => w[3] == cmd);

    private static readonly RgbColor[] Frame = Enumerable.Repeat(new RgbColor(10, 20, 30), GalleonSdProtocol.LedCount).ToArray();

    [Fact]
    public void Linux_attaches_nothing_by_default_until_the_report_length_is_validated_there()
    {
        using var hub = new GalleonSdHub(new ScriptedHid(), () => _clock);

        Assert.Equal(!OperatingSystem.IsLinux(), hub.Reconcile(true));
        Assert.Equal(!OperatingSystem.IsLinux(), hub.IsConnected);
    }

    [Fact]
    public void Reconcile_opens_only_the_128_byte_command_interface_and_probes_identity_with_gets()
    {
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);

        Assert.True(hub.Reconcile(true));

        Assert.Equal("corsair-galleon:SN1", hub.Attached!.DeviceId);
        Assert.All(hid.Device.Writes, w => Assert.Equal(GalleonSdProtocol.CmdGet, w[3]));
        Assert.Equal(new byte[] { 0x12, 0x11, 0x41, 0x5F, 0xE1 }, hid.Device.Writes.Select(w => w[4]));
    }

    [Fact]
    public void First_frame_enters_software_mode_then_opens_only_the_direct_resource()
    {
        _clock = 1_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.Writes.Clear();

        Assert.True(hub.WriteFrame(Frame));

        var w = hid.Device.Writes;
        Assert.Equal(new byte[] { 0, 1, 0, 0x01, 0x03, 0x00, 0x02 }, w[0][..7]);
        Assert.Equal(new byte[] { 0, 1, 0, 0x0D, 0x00, 0x22, 0x00 }, w[1][..7]);
        Assert.Equal(GalleonSdProtocol.CmdBlockFirst, w[2][3]);
        Assert.Equal(new[] { GalleonSdProtocol.CmdBlockNext }, w.Skip(3).Take(1).Select(x => x[3]).Distinct());
        Assert.Equal(GalleonSdProtocol.CmdStopTx, w[^1][3]);
        Assert.Equal(1 + 1 + 4 + 1, w.Count);
        foreach (var start in Commands(hid.Device, GalleonSdProtocol.CmdStartTx))
        {
            Assert.Equal(0x22, start[5]);
            Assert.Equal(0x00, start[6]);
        }
        Assert.Empty(Commands(hid.Device, 0x0C));
    }

    [Fact]
    public void Release_returns_to_hardware_mode_and_never_writes_onboard_resources()
    {
        _clock = 2_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Frame);

        hub.ReleaseToHardware();

        var last = hid.Device.Writes[^1];
        Assert.Equal(new byte[] { 0, 1, 0, 0x01, 0x03, 0x00, 0x01 }, last[..7]);
        Assert.All(Commands(hid.Device, GalleonSdProtocol.CmdStartTx), s => Assert.Equal(0x0022, s[5] | (s[6] << 8)));
        Assert.All(Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst), b => Assert.Equal(0, b[4]));
    }

    [Fact]
    public void Release_without_ever_taking_the_board_sends_nothing()
    {
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        var before = hid.Device.Writes.Count;

        hub.ReleaseToHardware();
        hub.Reconcile(false);

        Assert.Equal(before, hid.Device.Writes.Count);
        Assert.Null(hub.Attached);
        Assert.True(hid.Device.Disposed);
    }

    [Fact]
    public void Gate_off_after_streaming_hands_the_board_back_before_closing()
    {
        _clock = 3_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Frame);

        hub.Reconcile(false);

        Assert.Equal(GalleonSdProtocol.ModeHardware, hid.Device.Writes[^1][6]);
        Assert.True(hid.Device.Disposed);
    }

    [Fact]
    public void Rejected_start_reply_retries_the_next_handle_without_stopping_the_rejected_one()
    {
        _clock = 4_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        var dev = hid.Device;
        dev.Writes.Clear();
        dev.OnWrite = wire =>
        {
            var reply = new byte[128];
            reply[3] = wire[3];
            if (wire[3] == GalleonSdProtocol.CmdStartTx && wire[4] == 0) reply[4] = 3;
            return reply;
        };

        hub.WriteFrame(Frame);

        var starts = Commands(dev, GalleonSdProtocol.CmdStartTx).ToList();
        Assert.Equal(new byte[] { 0, 1 }, starts.Select(x => x[4]));
        Assert.Equal(1, Commands(dev, GalleonSdProtocol.CmdBlockFirst).Single()[4]);
        Assert.Equal(new byte[] { 1 }, Commands(dev, GalleonSdProtocol.CmdStopTx).Select(x => x[5]));
    }

    [Fact]
    public void Start_rejected_on_every_handle_writes_no_data_and_renegotiates_later()
    {
        _clock = 4_500_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        var dev = hid.Device;
        dev.Writes.Clear();
        dev.OnWrite = wire =>
        {
            var reply = new byte[128];
            reply[3] = wire[3];
            if (wire[3] == GalleonSdProtocol.CmdStartTx) reply[4] = 3;
            return reply;
        };

        Assert.True(hub.WriteFrame(Frame));

        Assert.Equal(GalleonSdProtocol.MaxHandle + 1, Commands(dev, GalleonSdProtocol.CmdStartTx).Count());
        Assert.Empty(Commands(dev, GalleonSdProtocol.CmdBlockFirst));
        Assert.Empty(Commands(dev, GalleonSdProtocol.CmdBlockNext));
        Assert.Empty(Commands(dev, GalleonSdProtocol.CmdStopTx));

        dev.OnWrite = wire =>
        {
            var ok = new byte[128];
            ok[3] = wire[3];
            return ok;
        };
        _clock += 10 * System.Diagnostics.Stopwatch.Frequency;
        Assert.True(hub.WriteFrame(Frame));
        Assert.Single(Commands(dev, GalleonSdProtocol.CmdBlockFirst));
    }

    [Fact]
    public void Unchanged_frames_inside_the_keepalive_window_are_not_resent()
    {
        _clock = 5_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Frame);
        var count = hid.Device.Writes.Count;

        _clock += System.Diagnostics.Stopwatch.Frequency;
        Assert.True(hub.WriteFrame(Frame));

        Assert.Equal(count, hid.Device.Writes.Count);
    }

    [Fact]
    public void Five_consecutive_write_failures_drop_the_interface()
    {
        _clock = 6_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.FailWrites = true;

        for (var i = 0; i < 5; i++)
        {
            _clock += System.Diagnostics.Stopwatch.Frequency;
            Assert.False(hub.WriteFrame(Frame));
        }

        Assert.Null(hub.Attached);
    }

    [Fact]
    public void Dropping_after_io_failures_attempts_a_hardware_mode_handback_first()
    {
        _clock = 7_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Frame);
        var dev = hid.Device;
        var attempted = 0;
        dev.OnWrite = wire =>
        {
            if (wire[3] == GalleonSdProtocol.CmdSet && wire[6] == GalleonSdProtocol.ModeHardware) attempted++;
            return null;
        };
        dev.FailWritesAfterRecording = true;

        for (var i = 0; i < 5; i++)
        {
            _clock += System.Diagnostics.Stopwatch.Frequency;
            hub.WriteFrame(Enumerable.Repeat(new RgbColor((byte)(i + 50), 0, 0), GalleonSdProtocol.LedCount).ToArray());
        }

        Assert.Null(hub.Attached);
        Assert.Equal(1, attempted);
    }

    private static Func<byte[], byte[]?> RejectStarts(Func<bool> reject) => wire =>
    {
        var reply = new byte[128];
        reply[3] = wire[3];
        if (reject() && wire[3] == GalleonSdProtocol.CmdStartTx) reply[4] = 3;
        return reply;
    };

    [Fact]
    public void Settled_handle_rejected_mid_stream_backs_off_then_renegotiates()
    {
        _clock = 8_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        var rejecting = false;
        hid.Device.OnWrite = RejectStarts(() => rejecting);
        hub.WriteFrame(Frame);
        hid.Device.Writes.Clear();

        rejecting = true;
        _clock += System.Diagnostics.Stopwatch.Frequency * 11;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(1, 1, 1), GalleonSdProtocol.LedCount).ToArray());
        Assert.Empty(Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst));
        var startsAfterReject = Commands(hid.Device, GalleonSdProtocol.CmdStartTx).Count();

        _clock += System.Diagnostics.Stopwatch.Frequency / 2;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(2, 2, 2), GalleonSdProtocol.LedCount).ToArray());
        Assert.Equal(startsAfterReject, Commands(hid.Device, GalleonSdProtocol.CmdStartTx).Count());

        rejecting = false;
        _clock += System.Diagnostics.Stopwatch.Frequency * 3;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(3, 3, 3), GalleonSdProtocol.LedCount).ToArray());
        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst));
    }

    [Fact]
    public void A_healthy_stream_never_rewrites_software_mode_after_the_first_frame()
    {
        _clock = 20_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.OnWrite = RejectStarts(() => false);
        hub.WriteFrame(Frame);
        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdSet));

        for (var i = 1; i <= 130; i++)
        {
            _clock += System.Diagnostics.Stopwatch.Frequency;
            hub.WriteFrame(Enumerable.Repeat(new RgbColor((byte)i, 0, 0), GalleonSdProtocol.LedCount).ToArray());
        }

        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdSet));
        Assert.NotEmpty(Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst));
    }

    [Fact]
    public void A_refused_start_re_enters_software_mode_after_the_backoff()
    {
        _clock = 21_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        var rejecting = false;
        hid.Device.OnWrite = RejectStarts(() => rejecting);
        hub.WriteFrame(Frame);
        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdSet));

        rejecting = true;
        _clock += System.Diagnostics.Stopwatch.Frequency * 11;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(1, 1, 1), GalleonSdProtocol.LedCount).ToArray());
        rejecting = false;
        _clock += System.Diagnostics.Stopwatch.Frequency / 2;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(3, 3, 3), GalleonSdProtocol.LedCount).ToArray());
        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdSet));
        _clock += System.Diagnostics.Stopwatch.Frequency * 3;
        var blocks = Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst).Count();
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(2, 2, 2), GalleonSdProtocol.LedCount).ToArray());

        Assert.Equal(2, Commands(hid.Device, GalleonSdProtocol.CmdSet).Count());
        Assert.Equal(blocks + 1, Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst).Count());
    }

    // Windows input report as Web Hub's get 11 reply arrived on the customer's board: report id, then host byte 01.
    private static byte[] ForeignReport(byte cmd)
    {
        var r = new byte[129];
        r[3] = 0x01;
        r[4] = cmd;
        return r;
    }

    private static byte[] ModeReply(byte mode)
    {
        var r = new byte[128];
        r[3] = GalleonSdProtocol.CmdGet;
        r[5] = mode;
        return r;
    }

    [Fact]
    public void Web_hub_active_steps_aside_with_zero_mode_writes_readbacks_retakes_or_frames()
    {
        _clock = 24_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.OnWrite = w => w[3] == GalleonSdProtocol.CmdGet && w[4] == GalleonSdProtocol.PropMode
            ? ModeReply(GalleonSdProtocol.ModeHardware)
            : null;
        hub.WriteFrame(Frame);
        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdSet));
        hid.Device.Writes.Clear();

        for (var i = 0; i < 30; i++)
        {
            var foreign = ForeignReport(GalleonSdProtocol.CmdGet);
            if (i % 2 == 1) foreign[6] = GalleonSdProtocol.ModeHardware;
            hid.Device.Replies.Enqueue(foreign);
            _clock += System.Diagnostics.Stopwatch.Frequency * 2;
            Assert.True(hub.WriteFrame(Enumerable.Repeat(new RgbColor((byte)(i + 1), 0, 0), GalleonSdProtocol.LedCount).ToArray()));
        }

        Assert.Empty(hid.Device.Writes);
        Assert.Empty(hid.Device.Replies);
    }

    [Fact]
    public void A_hardware_readback_after_another_apps_report_re_enters_software_mode_at_most_once_per_gap()
    {
        _clock = 24_500_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.OnWrite = w => w[3] == GalleonSdProtocol.CmdGet && w[4] == GalleonSdProtocol.PropMode
            ? ModeReply(GalleonSdProtocol.ModeHardware)
            : null;
        hub.WriteFrame(Frame);
        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdSet));

        hid.Device.Replies.Enqueue(ForeignReport(GalleonSdProtocol.CmdGet));
        _clock += System.Diagnostics.Stopwatch.Frequency;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(1, 1, 1), GalleonSdProtocol.LedCount).ToArray());
        _clock += System.Diagnostics.Stopwatch.Frequency * 4;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(2, 2, 2), GalleonSdProtocol.LedCount).ToArray());
        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdSet));
        Assert.Equal(0, Commands(hid.Device, GalleonSdProtocol.CmdGet).Count(w => w[4] == GalleonSdProtocol.PropMode));

        _clock += System.Diagnostics.Stopwatch.Frequency;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(3, 3, 3), GalleonSdProtocol.LedCount).ToArray());
        Assert.Equal(1, Commands(hid.Device, GalleonSdProtocol.CmdGet).Count(w => w[4] == GalleonSdProtocol.PropMode));
        Assert.Equal(2, Commands(hid.Device, GalleonSdProtocol.CmdSet).Count());

        hid.Device.Replies.Enqueue(ForeignReport(GalleonSdProtocol.CmdGet));
        _clock += System.Diagnostics.Stopwatch.Frequency;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(4, 4, 4), GalleonSdProtocol.LedCount).ToArray());
        _clock += System.Diagnostics.Stopwatch.Frequency * 5;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(5, 5, 5), GalleonSdProtocol.LedCount).ToArray());
        Assert.Equal(2, Commands(hid.Device, GalleonSdProtocol.CmdSet).Count());

        _clock += System.Diagnostics.Stopwatch.Frequency * 30;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(6, 6, 6), GalleonSdProtocol.LedCount).ToArray());
        Assert.Equal(3, Commands(hid.Device, GalleonSdProtocol.CmdSet).Count());
    }

    // Another app keeps reporting and taking the board back into hardware mode; returns the seconds at which Nexus wrote software mode.
    private List<int> RunHandBackLoop(GalleonSdHub hub, ScriptedHid hid, int seconds)
    {
        var retakes = new List<int>();
        for (var s = 1; s <= seconds; s++)
        {
            if (s % 10 == 1) hid.Device.Replies.Enqueue(ForeignReport(GalleonSdProtocol.CmdGet));
            var before = Commands(hid.Device, GalleonSdProtocol.CmdSet).Count();
            _clock += System.Diagnostics.Stopwatch.Frequency;
            hub.WriteFrame(Frame);
            if (Commands(hid.Device, GalleonSdProtocol.CmdSet).Count() > before) retakes.Add(s);
        }
        return retakes;
    }

    [Fact]
    public void A_persistent_hand_back_loop_is_retaken_at_a_growing_gap_until_resume_resets_it()
    {
        _clock = 24_800_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.OnWrite = w => w[3] == GalleonSdProtocol.CmdGet && w[4] == GalleonSdProtocol.PropMode
            ? ModeReply(GalleonSdProtocol.ModeHardware)
            : null;
        hub.WriteFrame(Frame);

        var retakes = RunHandBackLoop(hub, hid, 6 * 3600);

        var gaps = retakes.Zip(retakes.Skip(1), (a, b) => b - a).ToList();
        for (var i = 0; i < gaps.Count; i++)
        {
            Assert.True(gaps[i] >= Math.Min(3600, 30 << Math.Min(i, 7)), $"gap {i} was {gaps[i]}s");
        }
        Assert.True(retakes.Count <= 13);

        hub.OnSystemResumed();
        var after = RunHandBackLoop(hub, hid, 120);
        Assert.True(after.Count >= 2);
        Assert.InRange(after[1] - after[0], 30, 40);
    }

    [Fact]
    public void Falling_back_from_saved_mode_drops_a_grown_hand_back_gap()
    {
        _clock = 24_900_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.OnWrite = w => w[3] == GalleonSdProtocol.CmdGet && w[4] == GalleonSdProtocol.PropMode
            ? ModeReply(GalleonSdProtocol.ModeHardware)
            : null;
        hub.WriteFrame(Frame);
        RunHandBackLoop(hub, hid, 1000);
        hub.SetSavedToDevice(true);

        hub.FallBackToLive();

        var retakes = RunHandBackLoop(hub, hid, 120);
        Assert.True(retakes.Count >= 2);
        Assert.InRange(retakes[^1] - retakes[^2], 30, 70);
    }

    [Fact]
    public void Another_app_present_while_the_board_stays_in_software_mode_costs_a_readback_not_a_mode_write()
    {
        _clock = 26_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.OnWrite = w => w[3] == GalleonSdProtocol.CmdGet && w[4] == GalleonSdProtocol.PropMode
            ? ModeReply(GalleonSdProtocol.ModeSoftware)
            : null;
        hub.WriteFrame(Frame);
        var framesBefore = Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst).Count();

        for (var i = 0; i < 10; i++)
        {
            hid.Device.Replies.Enqueue(ForeignReport(GalleonSdProtocol.CmdGet));
            _clock += System.Diagnostics.Stopwatch.Frequency * 2;
            hub.WriteFrame(Enumerable.Repeat(new RgbColor((byte)(i + 1), 0, 0), GalleonSdProtocol.LedCount).ToArray());
        }

        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdSet));
        Assert.Equal(0, Commands(hid.Device, GalleonSdProtocol.CmdGet).Count(w => w[4] == GalleonSdProtocol.PropMode));
        Assert.Equal(framesBefore, Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst).Count());

        _clock += System.Diagnostics.Stopwatch.Frequency * 5;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(99, 0, 0), GalleonSdProtocol.LedCount).ToArray());

        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdSet));
        Assert.Equal(1, Commands(hid.Device, GalleonSdProtocol.CmdGet).Count(w => w[4] == GalleonSdProtocol.PropMode));
        Assert.Equal(framesBefore + 1, Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst).Count());
    }

    [Fact]
    public void A_hardware_mode_readback_after_another_apps_report_retakes_and_renegotiates_from_handle_0()
    {
        _clock = 27_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        var rejectHandle0 = true;
        hid.Device.OnWrite = w =>
        {
            if (w[3] == GalleonSdProtocol.CmdGet && w[4] == GalleonSdProtocol.PropMode)
                return ModeReply(GalleonSdProtocol.ModeHardware);
            var reply = new byte[128];
            reply[3] = w[3];
            if (rejectHandle0 && w[3] == GalleonSdProtocol.CmdStartTx && w[4] == 0) reply[4] = 3;
            return reply;
        };
        hub.WriteFrame(Frame);
        Assert.Equal(1, Commands(hid.Device, GalleonSdProtocol.CmdStartTx).Last()[4]);
        var framesBefore = Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst).Count();

        hid.Device.Replies.Enqueue(ForeignReport(GalleonSdProtocol.CmdGet));
        _clock += System.Diagnostics.Stopwatch.Frequency;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(1, 1, 1), GalleonSdProtocol.LedCount).ToArray());
        Assert.Equal(framesBefore, Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst).Count());

        rejectHandle0 = false;
        _clock += System.Diagnostics.Stopwatch.Frequency * 5;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(2, 2, 2), GalleonSdProtocol.LedCount).ToArray());

        Assert.Equal(1, Commands(hid.Device, GalleonSdProtocol.CmdGet).Count(w => w[4] == GalleonSdProtocol.PropMode));
        Assert.Equal(2, Commands(hid.Device, GalleonSdProtocol.CmdSet).Count());
        Assert.Equal(0, Commands(hid.Device, GalleonSdProtocol.CmdStartTx).Last()[4]);
        Assert.Equal(framesBefore + 1, Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst).Count());
    }

    [Fact]
    public void An_unanswered_mode_readback_never_writes_the_mode()
    {
        _clock = 28_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Frame);
        var framesBefore = Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst).Count();

        hid.Device.Replies.Enqueue(ForeignReport(GalleonSdProtocol.CmdGet));
        _clock += System.Diagnostics.Stopwatch.Frequency;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(1, 0, 0), GalleonSdProtocol.LedCount).ToArray());
        Assert.Equal(0, Commands(hid.Device, GalleonSdProtocol.CmdGet).Count(w => w[4] == GalleonSdProtocol.PropMode));

        _clock += System.Diagnostics.Stopwatch.Frequency * 5;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(2, 0, 0), GalleonSdProtocol.LedCount).ToArray());

        Assert.Equal(1, Commands(hid.Device, GalleonSdProtocol.CmdGet).Count(w => w[4] == GalleonSdProtocol.PropMode));
        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdSet));
        Assert.Equal(framesBefore + 1, Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst).Count());
    }

    [Fact]
    public void Releasing_to_hardware_ends_another_apps_episode_so_the_dials_resume()
    {
        _clock = 24_700_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Frame);
        hid.Device.Replies.Enqueue(ForeignReport(GalleonSdProtocol.CmdGet));
        _clock += System.Diagnostics.Stopwatch.Frequency;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(1, 1, 1), GalleonSdProtocol.LedCount).ToArray());
        Assert.True(hub.IsAnotherAppActive);

        hub.ReleaseToHardware();

        Assert.False(hub.IsAnotherAppActive);
        var framesBefore = Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst).Count();
        _clock += System.Diagnostics.Stopwatch.Frequency;
        hub.WriteFrame(Frame);
        Assert.Equal(framesBefore + 1, Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst).Count());
    }

    [Fact]
    public void A_stream_with_no_foreign_reports_sends_one_mode_write()
    {
        _clock = 25_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        for (var i = 0; i < 10; i++)
        {
            _clock += System.Diagnostics.Stopwatch.Frequency * 10;
            hub.WriteFrame(Enumerable.Repeat(new RgbColor((byte)(i + 1), 0, 0), GalleonSdProtocol.LedCount).ToArray());
        }
        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdSet));
    }

    [Fact]
    public void Evidence_driven_re_entry_is_limited_to_one_mode_write_per_gap_on_a_flaky_link()
    {
        _clock = 22_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Frame);
        var modeSets = Commands(hid.Device, GalleonSdProtocol.CmdSet).Count();

        for (var i = 0; i < 20; i++)
        {
            _clock += System.Diagnostics.Stopwatch.Frequency;
            hid.Device.FailWrites = i % 2 == 0;
            hub.WriteFrame(Enumerable.Repeat(new RgbColor((byte)(i + 1), 0, 0), GalleonSdProtocol.LedCount).ToArray());
        }

        Assert.True(Commands(hid.Device, GalleonSdProtocol.CmdSet).Count() - modeSets <= 1);
    }

    [Fact]
    public void Resume_re_enters_software_mode_on_the_next_frame()
    {
        _clock = 23_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Frame);
        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdSet));

        hub.OnSystemResumed();
        _clock += System.Diagnostics.Stopwatch.Frequency;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(5, 5, 5), GalleonSdProtocol.LedCount).ToArray());

        Assert.Equal(2, Commands(hid.Device, GalleonSdProtocol.CmdSet).Count());
    }

    [Fact]
    public void Repeated_failed_negotiations_hand_the_board_back_and_stop_reasserting_software_mode()
    {
        _clock = 9_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.OnWrite = RejectStarts(() => true);
        var dev = hid.Device;

        for (var i = 0; i < 3; i++)
        {
            _clock += System.Diagnostics.Stopwatch.Frequency * 3;
            hub.WriteFrame(Enumerable.Repeat(new RgbColor((byte)(i + 1), 0, 0), GalleonSdProtocol.LedCount).ToArray());
        }

        Assert.Equal(GalleonSdProtocol.ModeHardware, dev.Writes[^1][6]);
        var modeSets = Commands(dev, GalleonSdProtocol.CmdSet).Count();
        _clock += System.Diagnostics.Stopwatch.Frequency / 2;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(9, 0, 0), GalleonSdProtocol.LedCount).ToArray());
        Assert.Equal(modeSets, Commands(dev, GalleonSdProtocol.CmdSet).Count());
        Assert.Empty(Commands(dev, GalleonSdProtocol.CmdBlockFirst));
    }

    [Fact]
    public void Replies_that_arrive_but_never_parse_fail_the_start_closed()
    {
        _clock = 10_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.OnWrite = wire => new byte[128];
        hid.Device.Writes.Clear();

        hub.WriteFrame(Frame);

        Assert.Empty(Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst));
        Assert.Empty(Commands(hid.Device, GalleonSdProtocol.CmdBlockNext));
    }

    [Fact]
    public void A_late_reply_from_before_the_start_is_drained_and_not_read_as_its_ok()
    {
        _clock = 11_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        var staleOk = new byte[128];
        staleOk[3] = GalleonSdProtocol.CmdStartTx;
        hid.Device.Replies.Enqueue(staleOk);
        hid.Device.OnWrite = RejectStarts(() => true);
        hid.Device.Writes.Clear();

        hub.WriteFrame(Frame);

        Assert.Empty(Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst));
    }

    private void HandBack(ScriptedHid hid, GalleonSdHub hub, Func<bool> rejecting)
    {
        hid.Device.OnWrite = RejectStarts(rejecting);
        for (var i = 0; i < 3; i++)
        {
            _clock += System.Diagnostics.Stopwatch.Frequency * 3;
            hub.WriteFrame(Enumerable.Repeat(new RgbColor((byte)(i + 1), 0, 0), GalleonSdProtocol.LedCount).ToArray());
        }
    }

    [Fact]
    public void Retries_after_a_handback_back_off_with_doubling_waits()
    {
        _clock = 12_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        HandBack(hid, hub, () => true);
        var freq = System.Diagnostics.Stopwatch.Frequency;
        var sets = Commands(hid.Device, GalleonSdProtocol.CmdSet).Count();

        _clock += freq * 5 / 2;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(7, 0, 0), GalleonSdProtocol.LedCount).ToArray());
        Assert.Equal(sets, Commands(hid.Device, GalleonSdProtocol.CmdSet).Count());

        _clock += freq * 2;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(8, 0, 0), GalleonSdProtocol.LedCount).ToArray());
        var afterRetry = Commands(hid.Device, GalleonSdProtocol.CmdSet).Count();
        Assert.True(afterRetry > sets);

        _clock += freq * 5;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(9, 0, 0), GalleonSdProtocol.LedCount).ToArray());
        Assert.Equal(afterRetry, Commands(hid.Device, GalleonSdProtocol.CmdSet).Count());

        _clock += freq * 4;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(10, 0, 0), GalleonSdProtocol.LedCount).ToArray());
        Assert.True(Commands(hid.Device, GalleonSdProtocol.CmdSet).Count() > afterRetry);
    }

    [Fact]
    public void Streaming_resumes_once_the_board_accepts_a_start_after_a_handback()
    {
        _clock = 13_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        var rejecting = true;
        HandBack(hid, hub, () => rejecting);
        Assert.Empty(Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst));

        rejecting = false;
        _clock += System.Diagnostics.Stopwatch.Frequency * 5;
        hub.WriteFrame(Enumerable.Repeat(new RgbColor(50, 0, 0), GalleonSdProtocol.LedCount).ToArray());

        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst));
        Assert.Equal(GalleonSdProtocol.ModeSoftware, Commands(hid.Device, GalleonSdProtocol.CmdSet).Last()[6]);
    }

    [Fact]
    public void Dispose_for_shutdown_hands_back_hardware_mode_and_blocks_a_reconnect()
    {
        _clock = 14_000_000_000;
        var hid = new ScriptedHid();
        var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Frame);

        hub.Dispose();

        Assert.Equal(GalleonSdProtocol.ModeHardware, hid.Device.Writes[^1][6]);
        Assert.True(hid.Device.Disposed);
        hid.Device.Writes.Clear();
        Assert.False(hub.Reconcile(true));
        Assert.False(hub.WriteFrame(Frame));
        Assert.Empty(hid.Device.Writes);
    }

    private static byte[] Reply(byte cmd, params byte[] body)
    {
        var r = new byte[128];
        r[1] = 1;
        r[3] = cmd;
        body.CopyTo(r, 8);
        return r;
    }

    private static readonly byte[] Registry = { 0x13, 0x00, 0x02, 0x00, 0x60, 0x6D, 0x65, 0x6D };
    private static readonly byte[] Profile = { 0x1E, 0xF1, 1, 2, 3, 4, 0x66, 0x6D, 0x61, 0x6D, 0, 0, 0x62, 0x6D, 0x63, 0x6D, 0, 0 };
    private static readonly byte[] LayerList = { 0x69, 0x6C, 0x02, 0x00, 0x08, 0x00, 0x6B, 0x6D, 0x08, 0x00, 0x6F, 0x6D };

    // Replays the board's object store: reads answer with the object last opened.
    private static Func<byte[], byte[]?> ObjectStore(List<ushort> opened)
    {
        ushort current = 0;
        return wire =>
        {
            switch (wire[3])
            {
                case GalleonSdProtocol.CmdStartTx:
                    current = (ushort)(wire[5] | (wire[6] << 8));
                    opened.Add(current);
                    return Reply(wire[3]);
                case GalleonSdProtocol.CmdRead:
                    return current switch
                    {
                        0x000F => Reply(wire[3], Registry),
                        0x6D60 => Reply(wire[3], Profile),
                        0x6D62 => Reply(wire[3], LayerList),
                        _ => Reply(wire[3], 0x7E, 0x20),
                    };
                default:
                    return Reply(wire[3]);
            }
        };
    }

    private static readonly byte[] ForbiddenCommands = { 0x06, 0x07, 0x0B, 0x0C };

    [Fact]
    public void Saved_mode_sends_no_direct_frames_and_holds_hardware_mode()
    {
        _clock = 5_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.Writes.Clear();

        hub.SetSavedToDevice(true);
        Assert.True(hub.WriteFrame(Frame));
        hub.SetSavedToDevice(true);

        Assert.DoesNotContain(Commands(hid.Device, GalleonSdProtocol.CmdStartTx), w => (w[5] | (w[6] << 8)) == GalleonSdProtocol.DirectResource);
        Assert.DoesNotContain(hid.Device.Writes, w => w[3] is 0x06 or 0x07);
        var modes = Commands(hid.Device, GalleonSdProtocol.CmdSet).Select(w => w[6]).ToArray();
        Assert.Equal(GalleonSdProtocol.ModeHardware, modes[0]);
        Assert.Equal(GalleonSdProtocol.ModeHardware, modes[^1]);
    }

    [Fact]
    public void Saved_mode_writes_software_mode_only_inside_the_probe_bracket()
    {
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.Writes.Clear();

        hub.SetSavedToDevice(true);
        hub.SetSavedToDevice(true);

        var sets = hid.Device.Writes.Select((w, i) => (w, i)).Where(x => x.w[3] == GalleonSdProtocol.CmdSet).ToList();
        var software = sets.Where(x => x.w[6] == GalleonSdProtocol.ModeSoftware).ToList();
        Assert.Single(software);
        var bracketStart = software[0].i;
        var bracketEnd = sets.Last(x => x.w[6] == GalleonSdProtocol.ModeHardware).i;
        Assert.True(bracketEnd > bracketStart);
        Assert.Equal(GalleonSdProtocol.ModeHardware, sets[^1].w[6]);
        Assert.Equal(1, hid.Device.Writes.Count(w => w[3] == GalleonSdProtocol.CmdGet && w[4] == 0x6E));
    }

    [Fact]
    public void Probe_sends_only_read_commands_and_follows_registry_profile_layer_list_and_layers()
    {
        var hid = new ScriptedHid();
        var opened = new List<ushort>();
        hid.Device.OnWrite = ObjectStore(opened);
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.Writes.Clear();

        hub.SetSavedToDevice(true);

        Assert.DoesNotContain(hid.Device.Writes, w => ForbiddenCommands.Contains(w[3]));
        var allowed = new byte[] { GalleonSdProtocol.CmdSet, GalleonSdProtocol.CmdGet, GalleonSdProtocol.CmdStartTx, GalleonSdProtocol.CmdSize, GalleonSdProtocol.CmdRead, GalleonSdProtocol.CmdStopTx };
        Assert.All(hid.Device.Writes, w => Assert.Contains(w[3], allowed));
        Assert.Equal(new ushort[] { 0x000F, 0x6D60, 0x6D62, 0x6D6B, 0x6D6F, 0x6D65 }, opened);
    }

    [Fact]
    public void Probe_runs_once_per_session()
    {
        var hid = new ScriptedHid();
        var opened = new List<ushort>();
        hid.Device.OnWrite = ObjectStore(opened);
        using var hub = NewHub(hid);
        hub.Reconcile(true);

        hub.SetSavedToDevice(true);
        var after = opened.Count;
        hub.SetSavedToDevice(false);
        hub.SetSavedToDevice(true);

        Assert.True(after > 0);
        Assert.Equal(after, opened.Count);
    }

    [Fact]
    public void Turning_saved_mode_off_resumes_the_live_stream_immediately()
    {
        _clock = 6_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.SetSavedToDevice(true);
        hid.Device.Writes.Clear();

        hub.SetSavedToDevice(false);
        Assert.True(hub.WriteFrame(Frame));

        var w = hid.Device.Writes;
        Assert.Equal(GalleonSdProtocol.CmdSet, w[0][3]);
        Assert.Equal(GalleonSdProtocol.ModeSoftware, w[0][6]);
        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst));
    }

    [Fact]
    public void Saved_mode_after_streaming_hands_the_board_back_and_stops_frames()
    {
        _clock = 7_000_000_000;
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Frame);
        hid.Device.Writes.Clear();

        hub.SetSavedToDevice(true);
        _clock += 5_000_000_000;
        hub.WriteFrame(Frame);

        Assert.Equal(GalleonSdProtocol.ModeHardware, Commands(hid.Device, GalleonSdProtocol.CmdSet).First()[6]);
        Assert.DoesNotContain(hid.Device.Writes, w => w[3] is 0x06 or 0x07);
    }

    [Fact]
    public void Refused_open_is_followed_by_no_size_read_or_close_and_hardware_is_restored()
    {
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.OnWrite = wire =>
        {
            var r = Reply(wire[3]);
            if (wire[3] == GalleonSdProtocol.CmdStartTx) r[4] = 3;
            return r;
        };
        hid.Device.Writes.Clear();

        hub.SetSavedToDevice(true);

        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdStartTx));
        Assert.DoesNotContain(hid.Device.Writes, w => w[3] is GalleonSdProtocol.CmdSize or GalleonSdProtocol.CmdRead or GalleonSdProtocol.CmdStopTx);
        Assert.Equal(GalleonSdProtocol.ModeHardware, Commands(hid.Device, GalleonSdProtocol.CmdSet).Last()[6]);
    }

    [Fact]
    public void Unanswered_open_sends_no_close_and_stops_the_probe()
    {
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.Writes.Clear();

        hub.SetSavedToDevice(true);

        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdStartTx));
        Assert.Empty(Commands(hid.Device, GalleonSdProtocol.CmdStopTx));
        Assert.DoesNotContain(hid.Device.Writes, w => w[3] is GalleonSdProtocol.CmdSize or GalleonSdProtocol.CmdRead);
    }

    [Fact]
    public void Foreign_unparsed_input_during_the_open_means_no_close()
    {
        var hid = new ScriptedHid();
        hid.Device.OnWrite = wire =>
        {
            if (wire[3] == GalleonSdProtocol.CmdStartTx) hid.Device.Replies.Enqueue(Reply(0x77, Registry));
            return null;
        };
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.Writes.Clear();

        hub.SetSavedToDevice(true);

        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdStartTx));
        Assert.Empty(Commands(hid.Device, GalleonSdProtocol.CmdStopTx));
    }

    [Fact]
    public void A_late_ok_inside_the_drain_window_gets_exactly_one_close()
    {
        var hid = new ScriptedHid();
        hid.Device.OnWrite = wire =>
        {
            if (wire[3] == GalleonSdProtocol.CmdStartTx) hid.Device.ArmLate(Reply(GalleonSdProtocol.CmdStartTx));
            return null;
        };
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.Writes.Clear();

        hub.SetSavedToDevice(true);

        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdStartTx));
        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdStopTx));
        Assert.DoesNotContain(hid.Device.Writes, w => w[3] is GalleonSdProtocol.CmdSize or GalleonSdProtocol.CmdRead);
        Assert.Equal(GalleonSdProtocol.ModeHardware, Commands(hid.Device, GalleonSdProtocol.CmdSet).Last()[6]);
    }

    [Fact]
    public void A_settled_handle_other_than_zero_skips_the_probe()
    {
        _clock = 10_000_000_000;
        var hid = new ScriptedHid();
        var opened = new List<ushort>();
        var store = ObjectStore(opened);
        hid.Device.OnWrite = wire =>
        {
            var r = store(wire);
            if (r is not null && wire[3] == GalleonSdProtocol.CmdStartTx && wire[4] == 0 && (wire[5] | (wire[6] << 8)) == GalleonSdProtocol.DirectResource) r[4] = 3;
            return r;
        };
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Frame);
        opened.Clear();

        hub.SetSavedToDevice(true);
        hub.SetSavedToDevice(true);

        Assert.Empty(opened);
    }

    [Fact]
    public void Failures_reset_after_a_confirmed_hold_so_later_stream_failures_start_from_zero()
    {
        _clock = 11_000_000_000;
        var hid = new ScriptedHid();
        var errors = 3;
        hid.Device.OnWrite = wire =>
        {
            var r = Reply(wire[3]);
            if (wire[3] == GalleonSdProtocol.CmdSet && errors > 0)
            {
                errors--;
                r[4] = 3;
            }
            return r;
        };
        using var hub = NewHub(hid);
        hub.Reconcile(true);

        for (var i = 0; i < 4; i++) hub.SetSavedToDevice(true);
        Assert.NotNull(hub.Attached);
        hub.SetSavedToDevice(false);
        hid.Device.FailWrites = true;
        for (var i = 0; i < 4; i++) hub.WriteFrame(Frame);

        Assert.NotNull(hub.Attached);
    }

    [Fact]
    public void Every_open_has_a_matching_close_in_order()
    {
        var hid = new ScriptedHid();
        hid.Device.OnWrite = ObjectStore(new List<ushort>());
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.Writes.Clear();

        hub.SetSavedToDevice(true);

        var txn = hid.Device.Writes.Where(w => w[3] is GalleonSdProtocol.CmdStartTx or GalleonSdProtocol.CmdStopTx).Select(w => w[3]).ToArray();
        Assert.NotEmpty(txn);
        for (var i = 0; i < txn.Length; i++)
        {
            Assert.Equal(i % 2 == 0 ? GalleonSdProtocol.CmdStartTx : GalleonSdProtocol.CmdStopTx, txn[i]);
        }
        Assert.Equal(0, txn.Length % 2);
    }

    [Fact]
    public void Unsolicited_input_report_during_a_read_is_not_used_as_the_body()
    {
        var hid = new ScriptedHid();
        var opened = new List<ushort>();
        var store = ObjectStore(opened);
        hid.Device.OnWrite = wire =>
        {
            if (wire[3] == GalleonSdProtocol.CmdRead)
            {
                var noise = Reply(0x77, Registry);
                hid.Device.Replies.Enqueue(noise);
                return Reply(wire[3]);
            }
            return store(wire);
        };
        using var hub = NewHub(hid);
        hub.Reconcile(true);

        hub.SetSavedToDevice(true);

        Assert.Equal(new ushort[] { 0x000F }, opened);
    }

    [Fact]
    public void A_failed_hardware_restore_is_retried_and_release_still_writes_hardware_mode()
    {
        var hid = new ScriptedHid();
        var store = ObjectStore(new List<ushort>());
        hid.Device.OnWrite = wire =>
        {
            var reply = store(wire);
            if (wire[3] == GalleonSdProtocol.CmdStopTx) hid.Device.FailWrites = true;
            return reply;
        };
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.Writes.Clear();

        hub.SetSavedToDevice(true);
        var modesAfterProbe = Commands(hid.Device, GalleonSdProtocol.CmdSet).Select(w => w[6]).ToArray();
        Assert.Equal(GalleonSdProtocol.ModeSoftware, modesAfterProbe[^1]);

        hid.Device.FailWrites = false;
        hub.ReleaseToHardware();

        Assert.Equal(GalleonSdProtocol.ModeHardware, Commands(hid.Device, GalleonSdProtocol.CmdSet).Last()[6]);
    }

    [Fact]
    public void A_failing_interface_in_saved_mode_is_dropped_instead_of_retried_forever()
    {
        var hid = new ScriptedHid();
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.FailWrites = true;

        for (var i = 0; i < 10; i++) hub.SetSavedToDevice(true);

        Assert.Null(hub.Attached);
    }

    [Fact]
    public void Probe_is_skipped_when_the_direct_resource_was_contended()
    {
        _clock = 8_000_000_000;
        var hid = new ScriptedHid();
        var opened = new List<ushort>();
        hid.Device.OnWrite = wire =>
        {
            var r = ObjectStore(opened)(wire);
            if (r is not null && wire[3] == GalleonSdProtocol.CmdStartTx) r[4] = 3;
            return r;
        };
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hub.WriteFrame(Frame);
        opened.Clear();

        hub.SetSavedToDevice(true);

        Assert.Empty(opened);
    }

    [Fact]
    public void Error_status_to_the_saved_mode_hold_is_counted_and_the_interface_dropped_not_resent_forever()
    {
        var hid = new ScriptedHid();
        hid.Device.OnWrite = wire =>
        {
            var r = Reply(wire[3]);
            if (wire[3] == GalleonSdProtocol.CmdSet) r[4] = 3;
            return r;
        };
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.Writes.Clear();

        for (var i = 0; i < 20; i++) hub.SetSavedToDevice(true);

        Assert.Null(hub.Attached);
        Assert.True(Commands(hid.Device, GalleonSdProtocol.CmdSet).Count() <= 6);
        Assert.Empty(Commands(hid.Device, GalleonSdProtocol.CmdStartTx));
    }

    [Fact]
    public void Probe_never_starts_on_an_unconfirmed_restore_and_a_retry_that_also_errors_is_bounded()
    {
        var hid = new ScriptedHid();
        var opened = new List<ushort>();
        var store = ObjectStore(opened);
        var bracket = false;
        hid.Device.OnWrite = wire =>
        {
            var r = store(wire);
            if (wire[3] == GalleonSdProtocol.CmdSet && wire[6] == GalleonSdProtocol.ModeSoftware) bracket = true;
            else if (wire[3] == GalleonSdProtocol.CmdSet && bracket && r is not null) r[4] = 3;
            return r;
        };
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.Writes.Clear();

        for (var i = 0; i < 20; i++) hub.SetSavedToDevice(true);

        Assert.Equal(1, opened.Count(r => r == 0x000F));
        Assert.Equal(1, Commands(hid.Device, GalleonSdProtocol.CmdSet).Count(w => w[6] == GalleonSdProtocol.ModeSoftware));
        Assert.Null(hub.Attached);
        Assert.True(Commands(hid.Device, GalleonSdProtocol.CmdSet).Count(w => w[6] == GalleonSdProtocol.ModeHardware) <= 12);
    }

    [Fact]
    public void Disconnect_between_resources_stops_the_walk_and_writes_hardware_mode_once()
    {
        var hid = new ScriptedHid();
        var opened = new List<ushort>();
        var store = ObjectStore(opened);
        GalleonSdHub? hubRef = null;
        var fired = false;
        hid.Device.OnWrite = wire =>
        {
            var r = store(wire);
            if (wire[3] == GalleonSdProtocol.CmdStopTx && !fired)
            {
                fired = true;
                hubRef!.Disconnect();
            }
            return r;
        };
        using var hub = NewHub(hid);
        hubRef = hub;
        hub.Reconcile(true);
        hid.Device.Writes.Clear();

        hub.SetSavedToDevice(true);

        Assert.Equal(new ushort[] { 0x000F }, opened);
        Assert.Null(hub.Attached);
        var afterClose = hid.Device.Writes.SkipWhile(w => w[3] != GalleonSdProtocol.CmdStopTx).Where(w => w[3] == GalleonSdProtocol.CmdSet).ToList();
        Assert.Single(afterClose);
        Assert.Equal(GalleonSdProtocol.ModeHardware, afterClose[0][6]);
    }

    [Fact]
    public void Probe_stops_at_its_time_budget_and_still_closes_and_restores()
    {
        _clock = 9_000_000_000;
        var hid = new ScriptedHid();
        var opened = new List<ushort>();
        var store = ObjectStore(opened);
        hid.Device.OnWrite = wire =>
        {
            _clock += System.Diagnostics.Stopwatch.Frequency * 4 / 10;
            return store(wire);
        };
        using var hub = NewHub(hid);
        hub.Reconcile(true);
        hid.Device.Writes.Clear();

        hub.SetSavedToDevice(true);

        Assert.Equal(new ushort[] { 0x000F }, opened);
        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdStopTx));
        Assert.DoesNotContain(hid.Device.Writes, w => w[3] is GalleonSdProtocol.CmdSize or GalleonSdProtocol.CmdRead);
        Assert.Equal(GalleonSdProtocol.ModeHardware, Commands(hid.Device, GalleonSdProtocol.CmdSet).Last()[6]);
    }

    private static byte[] Host00Reply(byte cmd, byte status = 0)
    {
        var r = new byte[129];
        r[4] = cmd;
        r[5] = status;
        return r;
    }

    private static RgbColor[] FrameWith(byte v) =>
        Enumerable.Repeat(new RgbColor(v, v, v), GalleonSdProtocol.LedCount).ToArray();

    [Fact]
    public void Unsolicited_host_00_vendor_reply_between_frames_steps_aside_and_logs_trigger()
    {
        _clock = 30_000_000_000;
        var hid = new ScriptedHid();
        hid.Device.OnWrite = w =>
        {
            if (w[3] == GalleonSdProtocol.CmdGet && w[4] == GalleonSdProtocol.PropMode)
                return ModeReply(GalleonSdProtocol.ModeHardware);
            return Reply(w[3]);
        };
        var logs = new List<string>();
        using var hub = NewHub(hid, logs);
        hub.Reconcile(true);
        hub.WriteFrame(FrameWith(1));
        Assert.False(hub.IsAnotherAppActive);
        hid.Device.Writes.Clear();

        // Five unsolicited host-00 replies between frames: episode logs cap at 3, zero writes while active.
        for (var i = 0; i < 5; i++)
        {
            hid.Device.Replies.Enqueue(Host00Reply(GalleonSdProtocol.CmdGet));
            _clock += System.Diagnostics.Stopwatch.Frequency;
            Assert.True(hub.WriteFrame(FrameWith((byte)(i + 2))));
        }

        Assert.True(hub.IsAnotherAppActive);
        Assert.Empty(hid.Device.Writes);
        Assert.Equal(3, logs.Count(l => l.StartsWith("[galleon-sd] another app detected (unsolicited) raw=")));

        // After quiet period, reads mode once and retakes on hardware mode.
        _clock += System.Diagnostics.Stopwatch.Frequency * 5;
        Assert.True(hub.WriteFrame(FrameWith(99)));
        Assert.False(hub.IsAnotherAppActive);
        Assert.Equal(1, Commands(hid.Device, GalleonSdProtocol.CmdGet).Count(w => w[4] == GalleonSdProtocol.PropMode));
        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdSet));
        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst));
    }

    [Fact]
    public void Mismatched_command_host_00_reply_in_exchange_steps_aside_without_reasserting()
    {
        _clock = 31_000_000_000;
        var hid = new ScriptedHid();
        var logs = new List<string>();
        using var hub = NewHub(hid, logs);
        hub.Reconcile(true);
        var modeReply = GalleonSdProtocol.ModeHardware;
        var injectMismatch = false;
        hid.Device.OnWrite = w =>
        {
            if (w[3] == GalleonSdProtocol.CmdGet && w[4] == GalleonSdProtocol.PropMode)
                return ModeReply(modeReply);
            if (injectMismatch && w[3] == GalleonSdProtocol.CmdStartTx)
                return Host00Reply(GalleonSdProtocol.CmdBlockNext);
            return Reply(w[3]);
        };
        hub.WriteFrame(FrameWith(1));
        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdSet));
        hid.Device.Writes.Clear();

        // Trigger via mismatched 07 reply during start tx (exact pattern from alpha.3 Web Hub capture).
        injectMismatch = true;
        _clock += System.Diagnostics.Stopwatch.Frequency;
        Assert.True(hub.WriteFrame(FrameWith(2)));

        Assert.True(hub.IsAnotherAppActive);
        Assert.Single(logs, l => l.StartsWith("[galleon-sd] another app detected (unexpected-cmd:07/expected:0D) raw="));
        // Only the single start tx that received the mismatched reply was sent; no mode re-assert, no block writes.
        Assert.Single(hid.Device.Writes);
        Assert.Empty(Commands(hid.Device, GalleonSdProtocol.CmdSet));
        Assert.Empty(Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst));

        // Even past RejectBackoffMs (2 s), while another app remains active, zero mode writes or start tx retries occur.
        injectMismatch = false;
        for (var i = 0; i < 6; i++)
        {
            hid.Device.Replies.Enqueue(Host00Reply(GalleonSdProtocol.CmdGet));
            _clock += System.Diagnostics.Stopwatch.Frequency * 2;
            Assert.True(hub.WriteFrame(FrameWith((byte)(10 + i))));
        }
        Assert.Empty(Commands(hid.Device, GalleonSdProtocol.CmdSet));
        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdStartTx));

        // After quiet, reads mode once and retakes cleanly.
        _clock += System.Diagnostics.Stopwatch.Frequency * 5;
        Assert.True(hub.WriteFrame(FrameWith(99)));
        Assert.False(hub.IsAnotherAppActive);
        Assert.Equal(1, Commands(hid.Device, GalleonSdProtocol.CmdGet).Count(w => w[4] == GalleonSdProtocol.PropMode));
        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdSet));
    }

    [Fact]
    public void Repeated_status_06_within_window_steps_aside()
    {
        _clock = 32_000_000_000;
        var hid = new ScriptedHid();
        var logs = new List<string>();
        using var hub = NewHub(hid, logs);
        hub.Reconcile(true);
        var returnStatus06 = false;
        hid.Device.OnWrite = w =>
        {
            if (w[3] == GalleonSdProtocol.CmdGet && w[4] == GalleonSdProtocol.PropMode)
                return ModeReply(GalleonSdProtocol.ModeSoftware);
            if (returnStatus06 && w[3] == GalleonSdProtocol.CmdBlockFirst)
                return Host00Reply(GalleonSdProtocol.CmdBlockFirst, GalleonSdProtocol.StatusHandleError);
            return Reply(w[3]);
        };
        hub.WriteFrame(FrameWith(1));
        Assert.False(hub.IsAnotherAppActive);

        // First status 06 does not trigger.
        returnStatus06 = true;
        _clock += System.Diagnostics.Stopwatch.Frequency;
        hub.WriteFrame(FrameWith(2));
        Assert.False(hub.IsAnotherAppActive);
        Assert.DoesNotContain(logs, l => l.Contains("another app detected"));

        // Second status 06 within 3 s window triggers step-aside.
        _clock += System.Diagnostics.Stopwatch.Frequency;
        hub.WriteFrame(FrameWith(3));
        Assert.True(hub.IsAnotherAppActive);
        Assert.Single(logs, l => l.StartsWith("[galleon-sd] another app detected (repeated-status-06) raw="));

        // While active, no frames are sent.
        returnStatus06 = false;
        hid.Device.Writes.Clear();
        _clock += System.Diagnostics.Stopwatch.Frequency * 2;
        hub.WriteFrame(FrameWith(4));
        Assert.Empty(hid.Device.Writes);

        // After quiet, mode readback runs and streaming resumes.
        _clock += System.Diagnostics.Stopwatch.Frequency * 3;
        hub.WriteFrame(FrameWith(5));
        Assert.False(hub.IsAnotherAppActive);
        Assert.Equal(1, Commands(hid.Device, GalleonSdProtocol.CmdGet).Count(w => w[4] == GalleonSdProtocol.PropMode));
        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst));
    }

    [Fact]
    public void Status_06_paired_with_unsolicited_reply_in_window_steps_aside()
    {
        _clock = 33_000_000_000;
        var hid = new ScriptedHid();
        var injectPair = false;
        hid.Device.OnWrite = w =>
        {
            if (injectPair && w[3] == GalleonSdProtocol.CmdBlockFirst)
            {
                // An unsolicited reply arrives first, then the expected 06 reply with status 06 in the same window.
                hid.Device.Replies.Enqueue(Host00Reply(GalleonSdProtocol.CmdGet));
                return Host00Reply(GalleonSdProtocol.CmdBlockFirst, GalleonSdProtocol.StatusHandleError);
            }
            return Reply(w[3]);
        };
        var logs = new List<string>();
        using var hub = NewHub(hid, logs);
        hub.Reconcile(true);
        hub.WriteFrame(FrameWith(1));
        Assert.False(hub.IsAnotherAppActive);

        injectPair = true;
        _clock += System.Diagnostics.Stopwatch.Frequency;
        hub.WriteFrame(FrameWith(2));

        Assert.True(hub.IsAnotherAppActive);
        Assert.Contains(logs, l => l.StartsWith("[galleon-sd] another app detected (status-06+unsolicited) raw="));
    }

    [Fact]
    public void Single_status_06_and_widely_spaced_status_06_do_not_trigger()
    {
        _clock = 34_000_000_000;
        var hid = new ScriptedHid();
        var logs = new List<string>();
        using var hub = NewHub(hid, logs);
        hub.Reconcile(true);
        var status06Now = false;
        hid.Device.OnWrite = w =>
        {
            if (status06Now && w[3] == GalleonSdProtocol.CmdBlockFirst)
            {
                status06Now = false;
                return Host00Reply(GalleonSdProtocol.CmdBlockFirst, GalleonSdProtocol.StatusHandleError);
            }
            return Reply(w[3]);
        };
        hub.WriteFrame(FrameWith(1));

        // First status 06 at t+1s.
        status06Now = true;
        _clock += System.Diagnostics.Stopwatch.Frequency;
        hub.WriteFrame(FrameWith(2));
        Assert.False(hub.IsAnotherAppActive);

        // Second status 06 at t+5s (outside 3 s window).
        status06Now = true;
        _clock += System.Diagnostics.Stopwatch.Frequency * 4;
        hub.WriteFrame(FrameWith(3));
        Assert.False(hub.IsAnotherAppActive);
        Assert.DoesNotContain(logs, l => l.Contains("another app detected"));
    }

    [Fact]
    public void Key_media_and_dial_input_reports_between_frames_never_trigger()
    {
        _clock = 35_000_000_000;
        var hid = new ScriptedHid();
        var logs = new List<string>();
        using var hub = NewHub(hid, logs);
        hub.Reconcile(true);
        hid.Device.OnWrite = w => Reply(w[3]);
        hub.WriteFrame(FrameWith(1));
        var blocksBefore = Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst).Count();

        // Standard 8-byte key report, 4-byte media report, 65-byte Corsair event/dial report,
        // 129-byte non-zero report id, 128-byte non-00-00 header, and 129-byte all-zero report.
        hid.Device.Replies.Enqueue(new byte[] { 0, 0, 0, 0x04, 0, 0, 0, 0 });
        hid.Device.Replies.Enqueue(new byte[] { 0x02, 0xE9, 0x00, 0x00 });
        var dialEvent = new byte[65];
        dialEvent[3] = 0x01;
        hid.Device.Replies.Enqueue(dialEvent);
        var nonZeroId = new byte[129];
        nonZeroId[0] = 0x01;
        nonZeroId[4] = GalleonSdProtocol.CmdGet;
        hid.Device.Replies.Enqueue(nonZeroId);
        var nonZeroHeader = new byte[128];
        nonZeroHeader[1] = 0x01;
        nonZeroHeader[3] = GalleonSdProtocol.CmdGet;
        hid.Device.Replies.Enqueue(nonZeroHeader);
        hid.Device.Replies.Enqueue(new byte[129]);

        _clock += System.Diagnostics.Stopwatch.Frequency;
        Assert.True(hub.WriteFrame(FrameWith(2)));

        Assert.False(hub.IsAnotherAppActive);
        Assert.Equal(blocksBefore + 1, Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst).Count());
        Assert.DoesNotContain(logs, l => l.Contains("another app detected"));
    }

    [Fact]
    public void Normal_healthy_long_stream_never_triggers_and_logs_zero_unsolicited_and_status06()
    {
        _clock = 36_000_000_000;
        var hid = new ScriptedHid();
        var logs = new List<string>();
        using var hub = NewHub(hid, logs);
        hub.Reconcile(true);
        hid.Device.OnWrite = w => Reply(w[3]);

        for (var i = 0; i < 40; i++)
        {
            _clock += System.Diagnostics.Stopwatch.Frequency;
            Assert.True(hub.WriteFrame(FrameWith((byte)((i % 200) + 1))));
        }

        Assert.False(hub.IsAnotherAppActive);
        Assert.Single(Commands(hid.Device, GalleonSdProtocol.CmdSet));
        Assert.DoesNotContain(logs, l => l.Contains("another app detected"));
        Assert.Contains(logs, l => l.Contains("stream stats:") && l.Contains("foreign=0 unsolicited=0 status06=0"));
    }

    [Fact]
    public void Sleep_and_resume_handshake_and_replies_never_trigger()
    {
        _clock = 37_000_000_000;
        var hid = new ScriptedHid();
        var logs = new List<string>();
        using var hub = NewHub(hid, logs);
        hub.Reconcile(true);
        hid.Device.OnWrite = w => Reply(w[3]);

        hub.WriteFrame(FrameWith(1));
        _clock += System.Diagnostics.Stopwatch.Frequency;
        hub.WriteFrame(FrameWith(2));

        // System sleeps and resumes; board answers the resume mode-set + start/block/stop handshake normally.
        hub.OnSystemResumed();
        _clock += System.Diagnostics.Stopwatch.Frequency * 60;
        Assert.True(hub.WriteFrame(FrameWith(3)));
        _clock += System.Diagnostics.Stopwatch.Frequency;
        Assert.True(hub.WriteFrame(FrameWith(4)));

        Assert.False(hub.IsAnotherAppActive);
        Assert.Equal(2, Commands(hid.Device, GalleonSdProtocol.CmdSet).Count());
        Assert.DoesNotContain(logs, l => l.Contains("another app detected"));
    }

    [Fact]
    public void Block_next_07_replies_arriving_before_stop_tx_never_trigger()
    {
        // Real Galleon 100 SD hardware (bundle-1212) queues 00 00 00 00 07 replies for each block next packet,
        // which are drained during the subsequent stop tx Exchange ahead of the 05 reply.
        _clock = 38_000_000_000;
        var hid = new ScriptedHid();
        var logs = new List<string>();
        using var hub = NewHub(hid, logs);
        hub.Reconcile(true);
        hid.Device.OnWrite = w => Host00Reply(w[3]);

        for (var i = 0; i < 40; i++)
        {
            _clock += System.Diagnostics.Stopwatch.Frequency;
            Assert.True(hub.WriteFrame(FrameWith((byte)((i % 200) + 1))));
        }

        Assert.False(hub.IsAnotherAppActive);
        Assert.DoesNotContain(logs, l => l.Contains("another app detected"));
        Assert.Contains(logs, l => l.Contains("stream stats:") && l.Contains("foreign=0 unsolicited=0 status06=0"));
    }

    [Fact]
    public void Timeout_followed_by_late_reply_drained_between_frames_does_not_trigger()
    {
        _clock = 39_000_000_000;
        var hid = new ScriptedHid();
        var logs = new List<string>();
        using var hub = NewHub(hid, logs);
        hub.Reconcile(true);
        var dropStopReply = false;
        hid.Device.OnWrite = w =>
        {
            if (w[3] == GalleonSdProtocol.CmdBlockNext) return null;
            if (dropStopReply && w[3] == GalleonSdProtocol.CmdStopTx)
            {
                dropStopReply = false;
                return null;
            }
            return Host00Reply(w[3]);
        };

        // Frame 1 establishes baseline; frame 2 times out on stop tx.
        hub.WriteFrame(FrameWith(1));
        dropStopReply = true;
        _clock += System.Diagnostics.Stopwatch.Frequency;
        Assert.True(hub.WriteFrame(FrameWith(2)));

        // The timed-out stop tx reply arrives late and is drained between frames within LateReplyWindowMs.
        hid.Device.Replies.Enqueue(Host00Reply(GalleonSdProtocol.CmdStopTx));
        _clock += System.Diagnostics.Stopwatch.Frequency / 2;
        var blocksBefore = Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst).Count();
        Assert.True(hub.WriteFrame(FrameWith(3)));

        Assert.False(hub.IsAnotherAppActive);
        Assert.Equal(blocksBefore + 1, Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst).Count());
        Assert.DoesNotContain(logs, l => l.Contains("another app detected"));

        // Roll stats window to verify late=1 and unsolicited=0.
        _clock += System.Diagnostics.Stopwatch.Frequency * 31;
        Assert.True(hub.WriteFrame(FrameWith(4)));
        Assert.Contains(logs, l => l.Contains("stream stats:") && l.Contains("unsolicited=0 status06=0 late=1"));
    }

    [Fact]
    public void Timeout_followed_by_late_reply_arriving_in_next_exchange_does_not_trigger()
    {
        _clock = 40_000_000_000;
        var hid = new ScriptedHid();
        var logs = new List<string>();
        using var hub = NewHub(hid, logs);
        hub.Reconcile(true);
        var dropBlockFirst = false;
        var deliverLateBlockFirstOnStop = false;
        hid.Device.OnWrite = w =>
        {
            if (w[3] == GalleonSdProtocol.CmdBlockNext) return null;
            if (dropBlockFirst && w[3] == GalleonSdProtocol.CmdBlockFirst)
            {
                dropBlockFirst = false;
                deliverLateBlockFirstOnStop = true;
                return null;
            }
            if (deliverLateBlockFirstOnStop && w[3] == GalleonSdProtocol.CmdStopTx)
            {
                deliverLateBlockFirstOnStop = false;
                hid.Device.Replies.Enqueue(Host00Reply(GalleonSdProtocol.CmdBlockFirst));
                return Host00Reply(GalleonSdProtocol.CmdStopTx);
            }
            return Host00Reply(w[3]);
        };

        hub.WriteFrame(FrameWith(1));
        dropBlockFirst = true;
        _clock += System.Diagnostics.Stopwatch.Frequency;
        Assert.True(hub.WriteFrame(FrameWith(2)));

        Assert.False(hub.IsAnotherAppActive);
        Assert.DoesNotContain(logs, l => l.Contains("another app detected"));

        _clock += System.Diagnostics.Stopwatch.Frequency * 31;
        Assert.True(hub.WriteFrame(FrameWith(3)));
        Assert.Contains(logs, l => l.Contains("stream stats:") && l.Contains("unsolicited=0 status06=0 late=1"));
    }

    [Fact]
    public void Timeout_followed_by_different_command_reply_still_triggers()
    {
        _clock = 41_000_000_000;
        var hid = new ScriptedHid();
        var dropStopReply = false;
        hid.Device.OnWrite = w =>
        {
            if (w[3] == GalleonSdProtocol.CmdBlockNext) return null;
            if (dropStopReply && w[3] == GalleonSdProtocol.CmdStopTx)
            {
                dropStopReply = false;
                return null;
            }
            return Host00Reply(w[3]);
        };
        var logs = new List<string>();
        using var hub = NewHub(hid, logs);
        hub.Reconcile(true);

        hub.WriteFrame(FrameWith(1));
        dropStopReply = true;
        _clock += System.Diagnostics.Stopwatch.Frequency;
        Assert.True(hub.WriteFrame(FrameWith(2)));

        // A host-00 reply for a different command (CmdGet, not the timed-out CmdStopTx) still triggers.
        hid.Device.Replies.Enqueue(Host00Reply(GalleonSdProtocol.CmdGet));
        _clock += System.Diagnostics.Stopwatch.Frequency / 2;
        Assert.True(hub.WriteFrame(FrameWith(3)));

        Assert.True(hub.IsAnotherAppActive);
        Assert.Single(logs, l => l.StartsWith("[galleon-sd] another app detected (unsolicited) raw="));
    }

    [Fact]
    public void Unchecked_exchange_timeout_followed_by_late_reply_between_frames_does_not_trigger()
    {
        _clock = 42_000_000_000;
        var hid = new ScriptedHid();
        var dropModeReadback = false;
        hid.Device.OnWrite = w =>
        {
            if (w[3] == GalleonSdProtocol.CmdBlockNext) return null;
            if (dropModeReadback && w[3] == GalleonSdProtocol.CmdGet && w[4] == GalleonSdProtocol.PropMode)
            {
                dropModeReadback = false;
                return null;
            }
            return Host00Reply(w[3]);
        };
        var logs = new List<string>();
        using var hub = NewHub(hid, logs);
        hub.Reconcile(true);

        // Stream frame 1, then trigger another-app episode so the quiet-time mode readback (check: false) runs.
        hub.WriteFrame(FrameWith(1));
        hid.Device.Replies.Enqueue(ForeignReport(GalleonSdProtocol.CmdGet));
        _clock += System.Diagnostics.Stopwatch.Frequency;
        Assert.True(hub.WriteFrame(FrameWith(2)));
        Assert.True(hub.IsAnotherAppActive);

        // After quiet, the unchecked mode readback (CmdGet) times out with noReply; Nexus resumes streaming.
        dropModeReadback = true;
        _clock += System.Diagnostics.Stopwatch.Frequency * 5;
        Assert.True(hub.WriteFrame(FrameWith(3)));
        Assert.False(hub.IsAnotherAppActive);
        logs.Clear();

        // The late CmdGet reply from the timed-out unchecked readback arrives between frames within LateReplyWindowMs.
        hid.Device.Replies.Enqueue(ModeReply(GalleonSdProtocol.ModeSoftware));
        _clock += System.Diagnostics.Stopwatch.Frequency / 2;
        var blocksBefore = Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst).Count();
        Assert.True(hub.WriteFrame(FrameWith(4)));

        Assert.False(hub.IsAnotherAppActive);
        Assert.Equal(blocksBefore + 1, Commands(hid.Device, GalleonSdProtocol.CmdBlockFirst).Count());
        Assert.DoesNotContain(logs, l => l.Contains("another app detected"));

        // Roll stats window to verify late=1 and unsolicited=0.
        _clock += System.Diagnostics.Stopwatch.Frequency * 31;
        Assert.True(hub.WriteFrame(FrameWith(5)));
        Assert.Contains(logs, l => l.Contains("stream stats:") && l.Contains("unsolicited=0 status06=0 late=1"));
    }
}
