using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.JpegPanels;
using Nexus.Service.Peripherals.PixelFormats;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.BulkPanels;

/// <summary>
/// The HydroShift II OLED Curved glass. Its pump, LEDs and head motors sit on a separate
/// USB function that <see cref="HydroShift2CurveBoard"/> drives.
/// </summary>
public sealed class HydroShift2CurveLcdDriver : IBulkPanelDriver
{
    public const string Id = "lianli-hydroshift2-curve";

    private const int ReplyTimeoutMs = 1000;
    private const int FrameRate = 30;

    /// <summary>The glass takes frames at ~7 MB/s whatever their content (measured), so frame size sets the frame rate.</summary>
    private const int JpegQuality = 70;

    /// <summary>A booting display raises its own screen seconds in (measured), over any handshake sent before it.</summary>
    private const long BootSettleMs = 12_000;

    /// <summary>Larger than one 512-byte reply, so the zero-length packet that ends it completes the same read.</summary>
    private readonly byte[] _reply = new byte[1024];

    private readonly Stopwatch _clock = new();
    private readonly Func<long> _now;
    private uint _lastTimestamp;
    private BgraJpegEncoder? _jpeg;
    private byte[] _portrait = Array.Empty<byte>();

    public string HandlerId => Id;
    public string Name => "Lian Li HydroShift II OLED Curved";
    public int VendorId => 0x1CBE;
    public IReadOnlyList<int> ProductIds { get; } = new[] { HydroShift2CurveProtocol.GlassProductId };
    public string Surface => Models.Panel.PanelSurfaces.LcdWide;
    public int Fps => FrameRate;
    public byte WritePipeId => 0x01;
    public byte ReadPipeId => 0x81;
    public bool NeedsHidChannel => false;
    public bool SupportsBrightness => true;

    public bool SupportsSecondaryMonitor => true;

    /// <summary>Firmware string read at connect, or null before it.</summary>
    public string? Firmware { get; private set; }

    private volatile bool _videoOwnsGlass;
    private volatile bool _retired;
    private bool _sessionUp;
    private long _settledAt;
    private int _resumed;

    /// <summary>The user's Offline Mode, or null while never set in Nexus (the glass's own flag is then left as found).</summary>
    public Func<bool?>? OfflineModeSource { get; set; }

    public HydroShift2CurveLcdDriver(Func<long>? now = null)
    {
        _now = now ?? (() => Environment.TickCount64);
    }

    /// <summary>A display that lost power in sleep reboots to its own screen behind a pipe that stays open.</summary>
    public void OnSystemResumed()
    {
        Volatile.Write(ref _settledAt, _now() + BootSettleMs);
        Volatile.Write(ref _resumed, 1);
        ServiceLog.Info($"[{HandlerId}] resumed; handshake again once the display settles");
    }

    /// <summary>A resume is waiting on its handshake; the player holds off video until it runs.</summary>
    public bool ResumePending => Volatile.Read(ref _resumed) == 1;

    public bool GeometryStale => ResumePending && !VideoOwnsGlass && _now() >= Volatile.Read(ref _settledAt);

    /// <summary>How long a reboot request waits for a session; past it a later connect is not rebooted.</summary>
    internal const long RebootRequestMs = 60_000;

    private long _rebootRequestedAt = long.MinValue;

    /// <summary>A display back from desktop mode keeps its own screen under the frames until a reboot; the next session reboots it once.</summary>
    public void RequestReboot()
    {
        Volatile.Write(ref _rebootRequestedAt, _now());
        ServiceLog.Info($"[{HandlerId}] back from desktop mode; rebooting the display once connected");
    }

    private bool RebootRequested
    {
        get
        {
            var at = Volatile.Read(ref _rebootRequestedAt);
            return at != long.MinValue && _now() - at < RebootRequestMs;
        }
    }

    public bool RebootWanted
    {
        get
        {
            var wanted = RebootRequested && Volatile.Read(ref _sessionUp);
            if (wanted)
            {
                // The worker acts on this answer, so Disconnect must see the same one when the window lapses in between.
                Volatile.Write(ref _rebootLatched, true);
            }
            return wanted;
        }
    }

    private bool _rebootLatched;

    /// <summary>Set at shutdown once the glass is let go: no reconnect may take it back.</summary>
    public void Retire() => _retired = true;

    /// <summary>While set, the glass plays a video on its own decoder and streamed frames are dropped.</summary>
    public bool VideoOwnsGlass { get => _videoOwnsGlass; set => _videoOwnsGlass = value; }

    /// <summary>The backlight percent last set, restored after a screen saver dimmed it.</summary>
    public int Brightness { get; private set; } = 100;

    /// <summary>Milliseconds since connect, clamped to strictly increase: the firmware drops a repeated stamp.</summary>
    private uint NextTimestamp()
    {
        var now = (uint)_clock.ElapsedMilliseconds;
        _lastTimestamp = now > _lastTimestamp ? now : _lastTimestamp + 1;
        return _lastTimestamp;
    }

    public (int Width, int Height)? Connect(IBulkUsbPipe pipe, IHidDevice? hid)
    {
        // A refused renegotiate leaves the live session up, so the detach that follows still reboots.
        if (_retired || _now() < Volatile.Read(ref _settledAt))
        {
            return null;
        }
        _sessionUp = false;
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

        // L-Connect's apply sequence. StopClock takes down the firmware's own coolant/pump
        // screen; until it goes, pushed frames are acknowledged and never shown.
        Command(pipe, HydroShift2Protocol.CommandStopPlay, ReadOnlySpan<byte>.Empty);
        Command(pipe, HydroShift2CurveProtocol.CommandWarnSwitch, stackalloc byte[] { 0 });
        Command(pipe, HydroShift2CurveProtocol.CommandHideShow, new byte[32]);
        // L-Connect re-sends its current Offline Mode on connect (its first SetClock carried mode 0 before any
        // toggle). Nexus does so only for a mode the user set here, and the sync-only SetClock below leaves the flag alone.
        if (OfflineModeSource?.Invoke() is { } offline)
        {
            SetOfflineMode(pipe, offline);
        }
        Exchange(pipe, HydroShift2Protocol.CommandSetClock, HydroShift2Protocol.EncodeSetClock(DateTime.Now, NextTimestamp()));
        Command(pipe, HydroShift2Protocol.CommandStopClock, stackalloc byte[] { 0 });
        Command(pipe, HydroShift2CurveProtocol.CommandClearPng, ReadOnlySpan<byte>.Empty);
        Command(pipe, HydroShift2CurveProtocol.CommandClearPng, ReadOnlySpan<byte>.Empty);

        _jpeg?.Dispose();
        _jpeg = new BgraJpegEncoder(HydroShift2CurveProtocol.Height, HydroShift2CurveProtocol.Width, JpegQuality);
        _portrait = new byte[HydroShift2CurveProtocol.Width * HydroShift2CurveProtocol.Height * 4];
        if (Interlocked.Exchange(ref _resumed, 0) == 1)
        {
            // The streamed panel only sends a backlight that changed, and the boot reset it.
            SetBacklight(pipe, Brightness);
        }
        ServiceLog.Info($"[{HandlerId}] firmware {Firmware ?? "unknown"}");
        _sessionUp = true;
        return (HydroShift2CurveProtocol.Width, HydroShift2CurveProtocol.Height);
    }

    public bool SendFrame(IBulkUsbPipe pipe, IHidDevice? hid, ReadOnlySpan<byte> bgra)
    {
        if (VideoOwnsGlass)
        {
            return true;
        }
        if (_jpeg is null)
        {
            return false;
        }
        BgraQuarterTurn.RotateCw(bgra, HydroShift2CurveProtocol.Width, HydroShift2CurveProtocol.Height, _portrait);
        var packet = HydroShift2Protocol.EncodeImage(
            HydroShift2Protocol.CommandPushJpeg, _jpeg.Encode(_portrait), NextTimestamp());
        if (!pipe.Write(packet))
        {
            return false;
        }
        ReadReply(pipe, HydroShift2Protocol.CommandPushJpeg);
        return true;
    }

    /// <summary>The glass takes half the percent (L-Connect sends 50 for 100%).</summary>
    public bool SetBrightness(IBulkUsbPipe pipe, IHidDevice? hid, int percent)
    {
        Brightness = Math.Clamp(percent, 0, 100);
        return SetBacklight(pipe, Brightness);
    }

    /// <summary>Sets the backlight without changing the remembered <see cref="Brightness"/>.</summary>
    public bool SetBacklight(IBulkUsbPipe pipe, int percent) =>
        Command(pipe, HydroShift2Protocol.CommandBrightness, stackalloc byte[] { (byte)(Math.Clamp(percent, 0, 100) / 2) });

    /// <summary>Sets the firmware flag that shows the date and time while the PC is off, as L-Connect's toggle does.</summary>
    public bool SetOfflineMode(IBulkUsbPipe pipe, bool on) =>
        Exchange(pipe, HydroShift2Protocol.CommandSetClock, HydroShift2Protocol.EncodeSetClock(
            DateTime.Now, NextTimestamp(), on ? HydroShift2Protocol.ClockOfflineOn : HydroShift2Protocol.ClockOfflineOff)) is not null;

    /// <summary>
    /// A live toggle: the mode, then the sync-only SetClock and StopClock the connect sequence ends with,
    /// so the firmware clock face can never come up over Nexus's output.
    /// </summary>
    public bool ApplyOfflineMode(IBulkUsbPipe pipe, bool on)
    {
        bool sent = SetOfflineMode(pipe, on);
        Exchange(pipe, HydroShift2Protocol.CommandSetClock, HydroShift2Protocol.EncodeSetClock(DateTime.Now, NextTimestamp()));
        Command(pipe, HydroShift2Protocol.CommandStopClock, stackalloc byte[] { 0 });
        return sent;
    }

    /// <summary>Readies the decoder for a video and returns the chunk size the glass takes, 0 when it did not answer.</summary>
    public int BeginVideo(IBulkUsbPipe pipe, int frameRate)
    {
        Command(pipe, HydroShift2Protocol.CommandStopPlay, ReadOnlySpan<byte>.Empty);
        Command(pipe, HydroShift2Protocol.CommandStopClock, stackalloc byte[] { 0 });
        Command(pipe, HydroShift2Protocol.CommandFrameRate, stackalloc byte[] { (byte)frameRate });
        var reply = Exchange(pipe, HydroShift2CurveProtocol.CommandGetH264Block, HydroShift2Protocol.EncodeCommand(
            HydroShift2CurveProtocol.CommandGetH264Block, ReadOnlySpan<byte>.Empty, NextTimestamp()));
        return reply is null ? 0 : HydroShift2CurveProtocol.DecodeH264Block(reply);
    }

    /// <summary>Queues one chunk of video; returns the blocks the glass now holds, or null when it did not answer.</summary>
    public int? SendVideoChunk(IBulkUsbPipe pipe, ReadOnlySpan<byte> chunk, bool last, uint sessionTick)
    {
        var reply = Exchange(pipe, HydroShift2CurveProtocol.CommandStartPlay,
            HydroShift2CurveProtocol.EncodeVideoChunk(chunk, last, sessionTick, NextTimestamp()));
        return reply is null ? null : HydroShift2CurveProtocol.DecodeBufferedBlocks(reply);
    }

    public int? QueryVideoBuffer(IBulkUsbPipe pipe)
    {
        var reply = Exchange(pipe, HydroShift2CurveProtocol.CommandQueryBlock, HydroShift2Protocol.EncodeCommand(
            HydroShift2CurveProtocol.CommandQueryBlock, ReadOnlySpan<byte>.Empty, NextTimestamp()));
        return reply is null ? null : HydroShift2CurveProtocol.DecodeBufferedBlocks(reply);
    }

    /// <summary>Stops a video and readies the glass for pushed frames again (L-Connect's apply sequence).</summary>
    public void EndVideo(IBulkUsbPipe pipe)
    {
        Command(pipe, HydroShift2Protocol.CommandStopPlay, ReadOnlySpan<byte>.Empty);
        Command(pipe, HydroShift2Protocol.CommandStopClock, stackalloc byte[] { 0 });
        Command(pipe, HydroShift2CurveProtocol.CommandClearPng, ReadOnlySpan<byte>.Empty);
        Command(pipe, HydroShift2CurveProtocol.CommandClearPng, ReadOnlySpan<byte>.Empty);
    }

    /// <summary>Disconnect reboots the display.</summary>
    public bool ReopenOnFailingWrites => false;

    /// <summary>
    /// Hands the glass back to its own screen, which only a reboot brings back. With Offline Mode on it
    /// sends StopPlay and a SetClock instead, as L-Connect does, since a reboot resets the glass clock.
    /// A handshake that never completed sends no reboot, so a glass still coming back is not sent round again.
    /// </summary>
    public void Disconnect(IBulkUsbPipe pipe, IHidDevice? hid)
    {
        if (!_sessionUp && (_retired || _now() < Volatile.Read(ref _settledAt)))
        {
            return;
        }
        pipe.Write(HydroShift2Protocol.EncodeCommand(
            HydroShift2Protocol.CommandStopPlay, ReadOnlySpan<byte>.Empty, NextTimestamp()));
        var reboot = _sessionUp && (RebootRequested || Volatile.Read(ref _rebootLatched));
        Volatile.Write(ref _rebootLatched, false);
        if (_sessionUp && !reboot && OfflineModeSource?.Invoke() == true)
        {
            // L-Connect's exit sends StopPlay alone (captured), and a reboot resets the glass's clock to its default.
            pipe.Write(HydroShift2Protocol.EncodeSetClock(DateTime.Now, NextTimestamp(), HydroShift2Protocol.ClockOfflineOn));
        }
        else if (_sessionUp)
        {
            pipe.Write(HydroShift2Protocol.EncodeCommand(
                HydroShift2CurveProtocol.CommandReboot, ReadOnlySpan<byte>.Empty, NextTimestamp()));
            Volatile.Write(ref _settledAt, _now() + BootSettleMs);
            Volatile.Write(ref _rebootRequestedAt, long.MinValue);
        }
        _sessionUp = false;
        _jpeg?.Dispose();
        _jpeg = null;
    }

    private bool Command(IBulkUsbPipe pipe, byte command, ReadOnlySpan<byte> parameters) =>
        Exchange(pipe, command, HydroShift2Protocol.EncodeCommand(command, parameters, NextTimestamp())) is not null;

    /// <summary>Writes one command and returns its reply, or null when the write failed or nothing answered.</summary>
    private byte[]? Exchange(IBulkUsbPipe pipe, byte command, byte[] packet) =>
        pipe.Write(packet) ? ReadReply(pipe, command) : null;

    /// <summary>The reply to <paramref name="command"/>, skipping stale replies from commands that timed out.</summary>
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
