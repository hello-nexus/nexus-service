using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.JpegPanels;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.BulkPanels;

/// <summary>
/// The HydroShift II LCD-S or LCD-C pump head. The glass, pump, fan headers and ring all share
/// this one WinUSB pipe, so <see cref="HydroShift2Aio"/> drives the AIO half through
/// <see cref="BulkPanelHub.Exchange{T}"/> between frames.
/// </summary>
public sealed class HydroShift2LcdDriver : IBulkPanelDriver
{
    public const string Id = "lianli-hydroshift2";

    private const int ReplyTimeoutMs = 1000;
    private const int FrameRate = 30;

    /// <summary>Larger than one 512-byte reply, so the zero-length packet that ends it completes the same read.</summary>
    private readonly byte[] _reply = new byte[1024];

    private readonly Stopwatch _clock = new();
    private uint _lastTimestamp;
    private BgraJpegEncoder? _jpeg;

    /// <summary>The last pump/fan write was a Nexus-driven target, so disconnecting must hand back the defaults.</summary>
    private bool _handBack;

    private volatile bool _round;

    /// <summary>The switches in force, read per operation; tests replace it.</summary>
    internal Func<HydroShift2Switches> SwitchSource { get; set; } = () => HydroShift2Switches.Current;

    /// <summary>Waits for switch E; tests replace it.</summary>
    internal Action<int> Sleep { get; set; } = ms => Thread.Sleep(ms);

    /// <summary>Tracks the LCD traffic for switch E and for the upload log line; tests give it a clock.</summary>
    internal HydroShift2LcdPacer Pacer { get; set; } = new(() => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency);

    private long _pacedMs;

    /// <summary>Milliseconds the pacing has made frames wait since the last call, so the writer's stall check can leave them out.</summary>
    public long TakePacedMs() => Interlocked.Exchange(ref _pacedMs, 0);

    private void Wait(long ms)
    {
        if (ms > 0)
        {
            var before = Pacer.Now;
            Sleep((int)ms);
            Interlocked.Add(ref _pacedMs, Math.Max(0, Pacer.Now - before));
        }
    }

    /// <summary>Outside the hub's lock, so a frame that waits for the frame spacing or a ring upload's trail never holds up an exchange.</summary>
    public void BeforeFrame()
    {
        var switches = SwitchSource();
        if (switches.LcdPacing && !switches.LcdStreamOff)
        {
            Wait(Pacer.FrameWaitMs(includeRate: true));
        }
    }

    private bool _streamOff;

    /// <summary>Raised from the frame path when switch F turns off and frames flow again.</summary>
    internal event Action? StreamResumed;

    /// <summary>Tests replace it to capture the switch F transition lines.</summary>
    internal Action<string> Log { get; set; } = message => ServiceLog.Info(message);

    private bool NoteStreamOff(bool off)
    {
        if (off != _streamOff)
        {
            _streamOff = off;
            if (!off)
            {
                // After a long frame gap the firmware may have put its own screen back, so the owner wipes it as after a reconnect.
                StreamResumed?.Invoke();
            }
            Log($"[{Id}] LCD stream {(off ? "stopped" : "resumed")} by switch F");
        }
        return off;
    }

    /// <summary>Set by the first connect; until then the device row cannot tell the heads apart.</summary>
    private volatile bool _identified;

    public string HandlerId => Id;
    public string Name => !_identified ? "Lian Li HydroShift II" : _round ? "Lian Li HydroShift II LCD-C" : "Lian Li HydroShift II LCD-S";
    public int VendorId => HydroShift2Protocol.VendorId;
    public IReadOnlyList<int> ProductIds { get; } = new[] { HydroShift2Protocol.ProductIdSquare, HydroShift2Protocol.ProductIdCircle };
    public string Surface => _round ? Models.Panel.PanelSurfaces.LcdRound : Models.Panel.PanelSurfaces.LcdSquare;

    /// <summary>The connected head is the round LCD-C, set at connect.</summary>
    public bool Round => _round;
    public int Fps => FrameRate;
    public byte WritePipeId => 0x01;
    public byte ReadPipeId => 0x81;
    public bool NeedsHidChannel => false;
    public bool SupportsBrightness => true;

    /// <summary>Firmware string read at connect, or null before it.</summary>
    public string? Firmware { get; private set; }

    /// <summary>Milliseconds since connect, clamped to strictly increase: the firmware drops a repeated stamp.</summary>
    private uint NextTimestamp()
    {
        var now = (uint)_clock.ElapsedMilliseconds;
        _lastTimestamp = now > _lastTimestamp ? now : _lastTimestamp + 1;
        return _lastTimestamp;
    }

    public (int Width, int Height)? Connect(IBulkUsbPipe pipe, IHidDevice? hid)
    {
        _round = pipe.ProductId == HydroShift2Protocol.ProductIdCircle;
        _identified = true;
        _clock.Restart();
        _lastTimestamp = 0;

        HydroShift2Protocol.DrainStaleReplies(pipe, _reply);

        var version = Exchange(pipe, HydroShift2Protocol.CommandGetVersion, HydroShift2Protocol.EncodeCommand(
            HydroShift2Protocol.CommandGetVersion, ReadOnlySpan<byte>.Empty, NextTimestamp()));
        if (version is null)
        {
            ServiceLog.Warn($"[{HandlerId}] no reply to GetVersion");
            return null;
        }
        Firmware = HydroShift2Protocol.DecodeVersion(version);

        // StopPlay ends any video the panel was looping; SetClock sync-only plus StopClock
        // keep the firmware clock face off the glass.
        LcdCommand(pipe, HydroShift2Protocol.CommandStopPlay, ReadOnlySpan<byte>.Empty);
        LcdCommand(pipe, HydroShift2Protocol.CommandFrameRate, stackalloc byte[] { FrameRate });
        Exchange(pipe, HydroShift2Protocol.CommandSetClock, HydroShift2Protocol.EncodeSetClock(DateTime.Now, NextTimestamp()));
        Pacer.NoteLcdCommand(Pacer.Now);
        LcdCommand(pipe, HydroShift2Protocol.CommandStopClock, stackalloc byte[] { 0 });
        if (!ClearOverlay(pipe))
        {
            ServiceLog.Warn($"[{HandlerId}] overlay wipe at connect unanswered");
        }

        _jpeg?.Dispose();
        _jpeg = new BgraJpegEncoder(HydroShift2Protocol.Width, HydroShift2Protocol.Height);
        ServiceLog.Info($"[{HandlerId}] firmware {Firmware ?? "unknown"}");
        return (HydroShift2Protocol.Width, HydroShift2Protocol.Height);
    }

    public bool SendFrame(IBulkUsbPipe pipe, IHidDevice? hid, ReadOnlySpan<byte> bgra)
    {
        if (_jpeg is null)
        {
            return false;
        }
        var switches = SwitchSource();
        if (NoteStreamOff(switches.LcdStreamOff))
        {
            // Reported as taken so the stream does not log a rejected-frame warning and keeps applying brightness after each frame.
            return true;
        }
        if (switches.LcdPacing)
        {
            // A ring upload may have run between BeforeFrame and the lock; only its short trail is waited out here.
            Wait(Pacer.FrameWaitMs(includeRate: false));
        }
        var packet = HydroShift2Protocol.EncodeImage(
            HydroShift2Protocol.CommandPushJpeg, _jpeg.Encode(bgra), NextTimestamp());
        var start = Pacer.Now;
        var written = pipe.Write(packet);
        if (written)
        {
            ReadReply(pipe, HydroShift2Protocol.CommandPushJpeg);
        }
        Pacer.NoteFrame(start, Pacer.Now);
        return written;
    }

    public bool SetBrightness(IBulkUsbPipe pipe, IHidDevice? hid, int percent) =>
        LcdCommand(pipe, HydroShift2Protocol.CommandBrightness, stackalloc byte[] { (byte)Math.Clamp(percent, 0, 100) });

    public void Disconnect(IBulkUsbPipe pipe, IHidDevice? hid)
    {
        if (_handBack)
        {
            Span<byte> fans = stackalloc byte[HydroShift2Protocol.FanSlots];
            fans.Fill(HydroShift2Protocol.DefaultFanByte);
            SyncPumpFan(pipe, HydroShift2Protocol.DefaultPumpRpm, fans, driven: false);
        }
        pipe.Write(HydroShift2Protocol.EncodeCommand(
            HydroShift2Protocol.CommandStopPlay, ReadOnlySpan<byte>.Empty, NextTimestamp()));
        _jpeg?.Dispose();
        _jpeg = null;
    }

    /// <summary>Reads pump, fan and coolant telemetry. Call only under the hub's lock.</summary>
    public HydroShift2Params? ReadParams(IBulkUsbPipe pipe)
    {
        var reply = Exchange(pipe, HydroShift2Protocol.CommandGetParams, HydroShift2Protocol.EncodeCommand(
            HydroShift2Protocol.CommandGetParams, ReadOnlySpan<byte>.Empty, NextTimestamp()));
        return reply is null ? null : HydroShift2Protocol.DecodeParams(reply);
    }

    /// <summary>Sets the pump target and raw fan bytes; <paramref name="driven"/> marks a Nexus target rather than the defaults. Call only under the hub's lock.</summary>
    public bool SyncPumpFan(IBulkUsbPipe pipe, int pumpRpm, ReadOnlySpan<byte> fans, bool driven)
    {
        var answered = Exchange(pipe, HydroShift2Protocol.CommandSyncPumpFan,
            HydroShift2Protocol.EncodeSyncPumpFan(pumpRpm, fans, NextTimestamp(), _round)) is not null;
        // A driven target is assumed latched even unanswered; a hand-back only counts once answered.
        if (driven || answered)
        {
            _handBack = driven;
        }
        return answered;
    }

    /// <summary>
    /// Pushes a transparent overlay, which wipes what the firmware draws over the frames: its
    /// coolant readout, or its own wireless screen after a switch to RF control. Call only
    /// under the hub's lock.
    /// </summary>
    public bool ClearOverlay(IBulkUsbPipe pipe)
    {
        var answered = Exchange(pipe, HydroShift2Protocol.CommandPushPng, HydroShift2Protocol.EncodeImage(
            HydroShift2Protocol.CommandPushPng, HydroShift2Protocol.EmptyOverlayPng(), NextTimestamp())) is not null;
        Pacer.NoteLcdCommand(Pacer.Now);
        return answered;
    }

    /// <summary>
    /// Uploads a ring animation (packed RGB frames) for the firmware to loop. True only for a reply carrying the vendor's
    /// acknowledgement status; <see cref="LastRingReplyStatus"/> tells an unanswered upload from a refused one. Call only under the hub's lock.
    /// </summary>
    public bool PushRing(IBulkUsbPipe pipe, ReadOnlySpan<byte> frames, int frameCount, byte intervalTicks, int ledCount = HydroShift2Protocol.RingLedCount, HydroShift2Switches? switches = null)
    {
        var effective = switches ?? SwitchSource();
        var packet = HydroShift2Protocol.EncodeRing(frames, frameCount, intervalTicks, NextTimestamp(), out HydroShift2Protocol.RingUpload upload, effective, ledCount);
        LastRingCompressedBytes = upload.Compressed.Length;
        LastRingUpload = upload;
        LastRingReplyStatus = null;
        var paced = effective.LcdPacing;
        var waited = paced ? Pacer.RingWaitMs() : 0;
        if (waited > 0)
        {
            Sleep((int)waited);
        }
        LastRingLcdWaitedMs = waited;
        LastRingLcdIdleMs = Pacer.LcdIdleMs();
        var reply = Exchange(pipe, HydroShift2Protocol.CommandPushRgb, packet);
        if (paced)
        {
            Pacer.NoteRingEnd();
        }
        if (reply is null)
        {
            return false;
        }
        LastRingReplyStatus = reply.AsSpan(1, Math.Min(RingReplyStatusBytes, Math.Max(0, reply.Length - 1))).ToArray();
        return LastRingReplyStatus.Length > 0 && LastRingReplyStatus[0] == HydroShift2Protocol.ReplyStatusOk;
    }

    private const int RingReplyStatusBytes = 5;

    /// <summary>How long the last ring upload had waited since the last LCD command when it was written, or null when none had been sent.</summary>
    public long? LastRingLcdIdleMs { get; private set; }

    /// <summary>How long switch E made the last ring upload wait for its lead after the LCD.</summary>
    public long LastRingLcdWaitedMs { get; private set; }

    /// <summary>Compressed colour bytes of the last ring upload built, for the upload log line.</summary>
    public int LastRingCompressedBytes { get; private set; }

    /// <summary>The last ring upload built, with its stream statistics and hashes.</summary>
    internal HydroShift2Protocol.RingUpload LastRingUpload { get; private set; }

    /// <summary>Reply bytes 1 to 5 of the last ring upload, or null when nothing answered it.</summary>
    public byte[]? LastRingReplyStatus { get; private set; }

    /// <summary>A command the LCD handles, so a ring upload that follows leaves its lead after it.</summary>
    private bool LcdCommand(IBulkUsbPipe pipe, byte command, ReadOnlySpan<byte> parameters)
    {
        var answered = Command(pipe, command, parameters);
        Pacer.NoteLcdCommand(Pacer.Now);
        return answered;
    }

    private bool Command(IBulkUsbPipe pipe, byte command, ReadOnlySpan<byte> parameters) =>
        Exchange(pipe, command, HydroShift2Protocol.EncodeCommand(command, parameters, NextTimestamp())) is not null;

    /// <summary>Writes one command and returns its reply, or null when the write failed or nothing answered.</summary>
    private byte[]? Exchange(IBulkUsbPipe pipe, byte command, byte[] packet) =>
        pipe.Write(packet) ? ReadReply(pipe, command) : null;

    /// <summary>
    /// The reply to <paramref name="command"/>. Replies from earlier commands that timed out
    /// can still be queued on the IN pipe, so anything that does not echo the command is skipped.
    /// </summary>
    private byte[]? ReadReply(IBulkUsbPipe pipe, byte command)
    {
        var deadline = Environment.TickCount64 + ReplyTimeoutMs;
        while (true)
        {
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0)
            {
                return null;
            }
            int read = pipe.Read(_reply, (int)remaining);
            if (read < 0)
            {
                return null;
            }
            if (read > 0 && _reply[0] == command)
            {
                return _reply.AsSpan(0, read).ToArray();
            }
        }
    }
}
