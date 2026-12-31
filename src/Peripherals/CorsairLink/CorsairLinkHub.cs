using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.CorsairLink;

/// <summary>
/// Owns the iCUE LINK System Hub HID device and serializes all access. Holds the
/// hub in software/direct mode for its connected lifetime (handing control back
/// to firmware on detach), enumerates the daisy chain, reads speed/temperature
/// telemetry, sets fan duty, and streams per-LED color. Every public operation
/// runs the full close->open->io->close endpoint sequence under <see cref="_lock"/>.
/// </summary>
public sealed class CorsairLinkHub : IDisposable
{
    private const int ReadTimeoutMs = 250;

    // Drain reads pull reports the hub has already queued, so they return at once
    // or the queue is empty; a short timeout caps how long a no-ack write holds
    // _lock (shared with the 30Hz SendColors) while realigning the stream.
    private const int ResyncReadTimeoutMs = 50;
    // Caps the detach drain while another program keeps the hub answering.
    private const int DrainReads = 8;

    private readonly object _lock = new();
    private readonly byte[] _write = new byte[CorsairLinkProtocol.WriteBufferLength];
    // _readRaw receives the interrupt-IN report as the OS returns it (report-id byte at
    // [0] on Windows only); _read holds the bare report, the layout the parsers expect.
    private readonly byte[] _readRaw = new byte[CorsairLinkProtocol.WriteBufferLength];
    private readonly byte[] _read = new byte[CorsairLinkProtocol.ReportLength];
    // Color stream scratch: 6-byte inner header + the concatenated RGB. 8192 caps
    // the chain at ~2728 LEDs, far above a full 24-device chain; SendColors drops
    // a frame that would overflow it rather than corrupt the stream.
    private readonly byte[] _colorInner = new byte[8192];

    private IHidDevice? _device;
    private bool _softwareMode;
    // Firmware major byte from getFirmware; gates the LED port-power split
    // (channel >=13 on fw >=2, >=7 on fw <2, lsh.go:3982).
    private int _firmwareMajor;
    // Streaming is primed (Initialize ran, hub connected).
    private bool _colorPrimed;
    // The hub refused a colour write; the handle answers 03 until reopened.
    private bool _colorReopenDue;
    private long _colorReopenAfterMs;
    internal const int ColorReopenBackoffMs = 1000;
    internal Func<long> NowMs { get; set; } = () => Environment.TickCount64;
    internal int DetectionPollMs { get; set; } = CorsairLinkProtocol.DetectionPollMs;
    private bool _disposed;
    private bool _devicesLogged;
    private int _loggedDevicesKey;
    // A re-detection owns the hub: colour, duty and telemetry I/O stand down.
    private bool _redetecting;
    private volatile bool _redetectRequested;

    /// <param name="idPrefix">"corsair:" keeps the single-hub ids; other hubs carry their serial.</param>
    /// <param name="number">1-based display number; 1 for the hub holding the unqualified ids.</param>
    /// <param name="modeCycleWaitMs">Hardware-mode dwell of the takeover cycle.</param>
    public CorsairLinkHub(string idPrefix = "corsair:", int number = 1, int modeCycleWaitMs = CorsairLinkProtocol.ModeCycleWaitMs)
    {
        IdPrefix = idPrefix;
        Number = number;
        ModeCycleWaitMs = modeCycleWaitMs;
    }

    /// <summary>The Nexus Control / device-row id every hub shares.</summary>
    public string DeviceId => "corsair";

    public string IdPrefix { get; }
    public int Number { get; }

    /// <summary>"corsair" for the first hub, "corsair:&lt;serial&gt;" for the others.</summary>
    public string HubId => IdPrefix.TrimEnd(':');

    public string ChannelId(int channel) => $"{IdPrefix}ch{channel}";

    public string PortLabel(int channel) => Number == 1 ? $"Port {channel}" : $"Hub {Number} Port {channel}";

    public bool Redetecting
    {
        get { lock (_lock) return _redetecting; }
    }

    public bool RedetectRequested => _redetectRequested;

    /// <summary>Queues a re-detection; the hub's connection worker runs it on its next poll.</summary>
    public bool RequestRedetect()
    {
        if (!IsConnected || Redetecting || _redetectRequested) return false;
        _redetectRequested = true;
        return true;
    }

    public CorsairLinkState State { get; } = new();

    public bool IsConnected => State.IsConnected;

    private const int TraceReplyBytes = 20;
    private const int TraceMaxChars = 1500;
    // Upper bound on how long a timed-out command is still owed a late reply.
    private const long OwedReplyMaxAgeMs = 30_000;
    private const int OwedReplyMaxCount = 4;

    // Commands whose reply timed out on Nexus's side, by command byte; survives Detach and Attach.
    private readonly int[] _owedReplies = new int[256];
    private readonly long[] _owedSinceMs = new long[256];
    private bool _traceQuiet;
    private bool _listDiagLogged;
    private bool _truncationLogged;
    internal int TruncationWarnings { get; private set; }
    // Last device list that parsed completely; stands in when a later continuation read fails.
    private (int Channels, List<CorsairLinkProtocol.DiscoveredDevice> Devices)? _lastCompleteList;

    private sealed class DeviceListRead
    {
        public List<CorsairLinkProtocol.DiscoveredDevice> Devices = new();
        public CorsairLinkProtocol.DeviceListInfo Info;
        public bool Continued;
        public bool ContinuationRejected;
    }

    /// <summary>Listens without writing for the whole window. A report echoing a command whose reply Nexus is still owed is discounted once and its hex put in <paramref name="ownHeard"/>; any other report is another host and its hex goes in <paramref name="heard"/>.</summary>
    public bool HearsOtherHost(IHidDevice device, int listenMs, out string heard, out string ownHeard)
    {
        var buffer = new byte[CorsairLinkProtocol.WriteBufferLength];
        var deadline = Environment.TickCount64 + listenMs;
        heard = "";
        ownHeard = "";
        while (true)
        {
            var remaining = (int)Math.Max(1, deadline - Environment.TickCount64);
            var n = device.Read(buffer, remaining);
            if (n <= 0) return false;
            var off = CorsairLinkProtocol.ReportIdOffset(n);
            var hex = $"n={n} {Hex(buffer.AsSpan(off), Math.Min(n - off, TraceReplyBytes))}";
            var echo = n > off + CorsairLinkProtocol.ResponseCommandOffset ? buffer[off + CorsairLinkProtocol.ResponseCommandOffset] : (byte)0;
            if (!TakeOwedReply(echo))
            {
                heard = hex;
                return true;
            }
            if (ownHeard.Length == 0) ownHeard = hex;
            if (Environment.TickCount64 >= deadline) return false;
        }
    }

    private bool TakeOwedReply(byte echo)
    {
        lock (_lock) return TakeOwedLocked(echo);
    }

    private bool TakeOwedLocked(byte echo)
    {
        if (echo == 0 || _owedReplies[echo] <= 0) return false;
        if (NowMs() - _owedSinceMs[echo] > OwedReplyMaxAgeMs)
        {
            _owedReplies[echo] = 0;
            return false;
        }
        _owedReplies[echo]--;
        return true;
    }

    private static string Hex(ReadOnlySpan<byte> bytes, int count)
    {
        count = Math.Min(count, bytes.Length);
        var sb = new System.Text.StringBuilder(count * 3);
        for (var i = 0; i < count; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(bytes[i].ToString("x2"));
        }
        return sb.ToString();
    }

    private System.Text.StringBuilder? _trace;

    /// <summary>Request/reply hex of the last <see cref="Initialize"/>, with the step that ended it.</summary>
    public string LastInitTrace { get; private set; } = "";

    /// <summary>Hex of the reply that marked another program, empty when none.</summary>
    public string ForeignReplyHex { get; private set; } = "";

    // The takeover or hand-back command sequence is running: probes and mode reads are
    // ours, and the trace keeps every step.
    private bool _sequencing;
    // Initialize is mid-takeover; the lock is released during the mode-cycle wait, so
    // other entry points stand down meanwhile.
    private bool _initializing;
    // Handle 0 holds the colour resource opened by Nexus.
    private bool _colorHandleOpen;
    private long _lastCycleMs = long.MinValue / 2;

    /// <summary>Minimum time between two takeover mode cycles on this hub, so a failing connect does not repeat the dwell every retry.</summary>
    internal const long CycleMinIntervalMs = 60_000;

    internal int ModeCycleWaitMs { get; set; }

    // Set by the service-stop release: no later Attach or Initialize takes the hub again.
    private bool _retired;

    private void TraceNote(string note)
    {
        if (_trace is { } t && (_sequencing || t.Length < TraceMaxChars || note.StartsWith("step=", StringComparison.Ordinal) || note.StartsWith("color open", StringComparison.Ordinal))) t.Append(" | ").Append(note);
    }

    /// <summary>Another program answered on the hub; every write is refused from then on, since the hub's handles are shared by all hosts.</summary>
    public bool ForeignHostSeen { get; private set; }

    public void Attach(IHidDevice device)
    {
        lock (_lock)
        {
            if (_retired)
            {
                device.Dispose();
                return;
            }
            _device = device;
            ForeignHostSeen = false;
            ForeignReplyHex = "";
            _softwareMode = false;
            _firmwareMajor = 0;
            _colorPrimed = false;
            _colorHandleOpen = false;
            _colorReopenDue = false;
            _redetecting = false;
            _redetectRequested = false;
            _listDiagLogged = false;
            _truncationLogged = false;
            _lastCompleteList = null;
        }
    }

    /// <param name="handBack">False when a vendor app now owns the hub: switching it to hardware mode would cut that app off.</param>
    public void Detach(bool handBack = true)
    {
        lock (_lock)
        {
            var remaining = DrainReads;
            if (_device != null && _softwareMode && handBack && !ForeignHostSeen)
            {
                remaining = HandBackLocked();
            }
            // Drain replies still queued for this handle, or the next session's
            // listen hears them as another program.
            for (var i = 0; i < remaining && ReadStrippedLocked() > 0; i++) { }
            _device?.Dispose();
            _device = null;
            State.IsConnected = false;
            State.Firmware = "";
            State.Devices = Array.Empty<CorsairLinkDevice>();
            State.UnmappedChannels = Array.Empty<int>();
            _softwareMode = false;
            _colorPrimed = false;
            _colorHandleOpen = false;
            // Wakes a takeover waiting out the dwell.
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>Service stop: hands the hub back and refuses every later Attach and Initialize.</summary>
    public void Retire(bool handBack)
    {
        lock (_lock) _retired = true;
        Detach(handBack);
    }

    // Close what Nexus opened, return the chain to firmware so the fans keep running on
    // the hub's own curve, and read the mode back to confirm. The leading mode read
    // keeps the measured order of another host's hand-back.
    private int HandBackLocked()
    {
        _sequencing = true;
        try
        {
            Transfer(CorsairLinkProtocol.CmdGetMode);
            if (_colorHandleOpen)
            {
                CloseHandleLocked(0);
                _colorHandleOpen = false;
            }
            for (byte h = 1; h < CorsairLinkProtocol.TakeoverHandleCount; h++) CloseHandleIfOpenLocked(h);
            var set = Transfer(CorsairLinkProtocol.CmdHardwareMode);
            var displaced = set == 0 || (set > CorsairLinkProtocol.ResponseStatusOffset
                && _read[CorsairLinkProtocol.ResponseCommandOffset] is 0x09 or 0x05);
            var n = Transfer(CorsairLinkProtocol.CmdGetMode);
            var remaining = DrainReads;
            if (displaced && Accepted(CorsairLinkProtocol.CmdHardwareMode, n) && _read[CorsairLinkProtocol.ResponseBusyOffset] == 0)
            {
                // A late SET displaced the GET. Interpret the first cleanup read while the GET is still ours.
                n = ReadStrippedLocked();
                remaining = n > 0 ? DrainReads - 1 : 0;
            }
            const int modeOffset = CorsairLinkProtocol.ResponseStatusOffset + 1;
            var mode = n > modeOffset && Accepted(CorsairLinkProtocol.CmdGetMode, n) && _read[CorsairLinkProtocol.ResponseBusyOffset] == 0
                ? _read[modeOffset] : -1;
            if (mode != CorsairLinkProtocol.ModeHardware)
            {
                ServiceLog.Warn($"[corsair] hand-back: hub reports mode {(mode < 0 ? "unreadable" : mode.ToString())} after the hardware mode command");
            }
            return remaining;
        }
        finally
        {
            _sequencing = false;
        }
    }

    /// <summary>
    /// Take control of the hub, read firmware, enumerate the chain, and open the color
    /// endpoint. Marks the hub connected on success. Returns false if the device
    /// stops responding mid-init. Blocks for the mode-cycle dwell on a first takeover.
    /// </summary>
    public bool Initialize()
    {
        lock (_lock)
        {
            if (_retired) return false;
            _trace = new System.Text.StringBuilder();
            _initializing = true;
            _sequencing = true;
            try
            {
                var ok = InitializeLocked();
                _trace.Append(" | ").Append(ok ? "init ok" : "init failed");
                return ok;
            }
            finally
            {
                _initializing = false;
                _sequencing = false;
                LastInitTrace = _trace.ToString();
                _trace = null;
            }
        }
    }

    private bool InitializeLocked()
    {
        if (_device == null) return false;

        TraceNote("step=mode");
        var startMode = ReadModeLocked(out var silent);
        if (silent)
        {
            TraceNote("hub silent");
            return false;
        }
        TraceNote($"mode={(startMode < 0 ? "unreadable" : startMode.ToString())}");

        TraceNote("step=handles");
        CloseOpenHandlesLocked();

        TraceNote("step=software-mode");
        var softwareN = Transfer(CorsairLinkProtocol.CmdSoftwareMode);
        var refused = softwareN > CorsairLinkProtocol.ResponseStatusOffset && Refused(CorsairLinkProtocol.CmdSoftwareMode);
        if (refused) TraceNote("software mode refused");
        _softwareMode = true;

        // A timed-out reply arrives late and would answer the firmware read, shifting every later reply by one.
        for (var i = 0; softwareN <= 0 && i < 2 && !ForeignHostSeen && _owedReplies[CorsairLinkProtocol.CmdSoftwareMode[0]] > 0; i++)
        {
            if (ReadStrippedLocked(ReadTimeoutMs) <= 0) break;
            if (_read[CorsairLinkProtocol.ResponseCommandOffset] == CorsairLinkProtocol.CmdSoftwareMode[0]) TraceNote("drained late software-mode reply");
        }

        TraceNote("step=firmware");
        var fw = Transfer(CorsairLinkProtocol.CmdGetFirmware);
        // A stray reply answered the read and the firmware major gates the port mapping. The real reply may already be queued behind it, so read that first; ask again only when nothing is queued.
        if (fw >= 8 && _read[CorsairLinkProtocol.ResponseCommandOffset] != CorsairLinkProtocol.CmdGetFirmware[0])
        {
            var queued = ReadStrippedLocked(ReadTimeoutMs);
            fw = queued > 0 ? queued : Transfer(CorsairLinkProtocol.CmdGetFirmware);
        }
        if (fw >= 8 && _read[CorsairLinkProtocol.ResponseCommandOffset] == CorsairLinkProtocol.CmdGetFirmware[0])
        {
            State.Firmware = $"{_read[4]}.{_read[5]}.{_read[6] | (_read[7] << 8)}";
            _firmwareMajor = _read[4];
        }
        TraceNote($"fw={State.Firmware}");

        // Hardware then software again lets the fans spool on firmware control and frees a
        // hub a killed host left refusing. The dwell, ModeCycleWaitMs, is the gap measured in a
        // capture of another host's takeover.
        if (NowMs() - _lastCycleMs >= CycleMinIntervalMs)
        {
            _lastCycleMs = NowMs();
            TraceNote("step=cycle");
            Transfer(CorsairLinkProtocol.CmdHardwareMode);
            WaitReleasingLockLocked(ModeCycleWaitMs);
            if (_device == null) return false;
            // Nothing of ours is outstanding after the dwell, so any report in the queue is another program's: stop before closing a handle it may hold.
            if (AbsorbDwellTrafficLocked()) return false;
            ReadModeLocked();
            CloseOpenHandlesLocked();
            Transfer(CorsairLinkProtocol.CmdSoftwareMode);
            if (Refused(CorsairLinkProtocol.CmdSoftwareMode)) TraceNote("software mode refused after cycle");
        }

        var mode = AwaitModeLocked(CorsairLinkProtocol.ModeSoftware);
        TraceNote(mode == CorsairLinkProtocol.ModeSoftware ? "software mode confirmed" : $"software mode not confirmed (mode={(mode < 0 ? "unreadable" : mode.ToString())})");

        TraceNote("step=refresh");
        if (!RefreshLocked()) return false;

        TraceNote("step=color-handle");
        // The takeover closed every handle, and it then stays open for the whole session.
        if (!OpenColorHandleLocked(closeFirst: false))
        {
            ServiceLog.Warn("[corsair] colour handle open refused");
            return false;
        }
        // Mixed QX+RX chains drop QX lighting without a 40 ms settle after the
        // first color endpoint open (OpenLinkHub lsh.go:4454).
        Thread.Sleep(40);
        _colorPrimed = true;
        _colorReopenDue = false;

        State.IsConnected = true;
        return true;
    }

    // Releases _lock for the wait so a Detach is not held off by the dwell; the entry
    // points that touch the hub stand down on _initializing meanwhile.
    private void WaitReleasingLockLocked(int ms)
    {
        if (ms <= 0) return;
        Monitor.Wait(_lock, ms);
    }

    // Reads whatever queued up during the dwell; a report that is not a late reply to a timed-out command of ours marks another program.
    private bool AbsorbDwellTrafficLocked()
    {
        if (ForeignHostSeen) return true;
        for (var i = 0; i < DrainReads; i++)
        {
            var n = _device?.Read(_readRaw, ResyncReadTimeoutMs) ?? 0;
            if (n <= 0) return false;
            var off = CorsairLinkProtocol.ReportIdOffset(n);
            if (n <= off + CorsairLinkProtocol.ResponseCommandOffset) continue;
            var echo = _readRaw[off + CorsairLinkProtocol.ResponseCommandOffset];
            if (echo == 0 || TakeOwedLocked(echo)) continue;
            ForeignHostSeen = true;
            ForeignReplyHex = $"dwell echo={echo:x2} reply={Hex(_readRaw.AsSpan(off), TraceReplyBytes)}";
            TraceNote($"foreign {ForeignReplyHex}");
            return true;
        }
        return false;
    }

    // The mode property, or -1 when the reply is missing or not an answer to the read.
    private int ReadModeLocked() => ReadModeLocked(out _);

    private int ReadModeLocked(out bool silent)
    {
        var n = Transfer(CorsairLinkProtocol.CmdGetMode);
        silent = n <= 0;
        return Accepted(CorsairLinkProtocol.CmdGetMode, n) ? _read[CorsairLinkProtocol.ResponseStatusOffset + 1] : -1;
    }

    // Reads the mode until it equals want, replacing a fixed settle sleep.
    private int AwaitModeLocked(byte want)
    {
        var mode = -1;
        for (var i = 0; i < CorsairLinkProtocol.ModeVerifyTries; i++)
        {
            mode = ReadModeLocked(out var silent);
            if (mode == want || silent || _device == null) return mode;
            Monitor.Wait(_lock, CorsairLinkProtocol.ModeVerifyStepMs);
        }
        return mode;
    }

    private bool Accepted(ReadOnlySpan<byte> cmd, int n) =>
        n > CorsairLinkProtocol.ResponseStatusOffset
        && _read[CorsairLinkProtocol.ResponseCommandOffset] == cmd[0]
        && _read[CorsairLinkProtocol.ResponseStatusOffset] == 0;

    // Probes handles 0..2 and closes only the ones that answer open.
    private void CloseOpenHandlesLocked()
    {
        for (byte h = 0; h < CorsairLinkProtocol.TakeoverHandleCount; h++) CloseHandleIfOpenLocked(h);
    }

    private void CloseHandleIfOpenLocked(byte handle)
    {
        Span<byte> h = stackalloc byte[] { handle };
        var n = Transfer(CorsairLinkProtocol.CmdProbeHandle, h);
        if (Accepted(CorsairLinkProtocol.CmdProbeHandle, n)) CloseHandleLocked(handle);
    }

    private void CloseHandleLocked(byte handle)
    {
        Span<byte> h = stackalloc byte[] { handle };
        Transfer(CorsairLinkProtocol.CmdCloseHandle, h);
    }

    /// <summary>Re-enumerate the chain and refresh speed/temperature telemetry. Catches hot-plug.</summary>
    public bool Poll()
    {
        lock (_lock)
        {
            if (_device == null || _redetecting || _initializing) return false;
            return RefreshLocked();
        }
    }

    /// <summary>
    /// Re-maps the daisy chain (see <see cref="CorsairLinkProtocol.CmdStartDetection"/>)
    /// and re-reads it. False when the hub refused, never finished, or went away.
    /// </summary>
    public async Task<bool> RedetectAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            _redetectRequested = false;
            if (_device == null || _redetecting || _initializing) return false;
            _redetecting = true;
            var n = Transfer(CorsairLinkProtocol.CmdStartDetection);
            // A timed-out read may still have started detection; the pings below tell.
            if (n < 0 || (n > CorsairLinkProtocol.ResponseStatusOffset && Refused(CorsairLinkProtocol.CmdStartDetection)))
            {
                // Drain a late 1a echo while it still counts as ours, or it reads as another host.
                for (var i = 0; i < DrainReads && ReadStrippedLocked() > 0; i++) { }
                _redetecting = false;
                return false;
            }
        }
        try
        {
            var finished = false;
            for (var i = 0; i < CorsairLinkProtocol.DetectionMaxPolls && !finished; i++)
            {
                await Task.Delay(DetectionPollMs, ct).ConfigureAwait(false);
                lock (_lock)
                {
                    if (_device == null) return false;
                    var n = Transfer(CorsairLinkProtocol.CmdPing);
                    finished = n > CorsairLinkProtocol.ResponseStatusOffset
                        && _read[CorsairLinkProtocol.ResponseCommandOffset] == CorsairLinkProtocol.CmdPing[0]
                        && _read[CorsairLinkProtocol.ResponseBusyOffset] == 0;
                }
            }
            lock (_lock)
            {
                if (_device == null) return false;
                // The chain re-powered under the colour handle; reopen it on the next frame.
                _colorReopenDue = true;
                _colorReopenAfterMs = 0;
                return RefreshLocked() && finished;
            }
        }
        finally
        {
            lock (_lock) _redetecting = false;
        }
    }

    /// <summary>Set duty percent for the given channels in one packet. Retries on rejection.</summary>
    public bool SetDuties(IReadOnlyList<(int channel, int duty)> items)
    {
        lock (_lock)
        {
            if (_device == null || _redetecting || _initializing || items.Count == 0) return false;
            var count = Math.Min(items.Count, CorsairLinkProtocol.MaxChannels);
            Span<byte> payload = stackalloc byte[1 + CorsairLinkProtocol.MaxChannels * 4];
            payload[0] = (byte)count;
            for (var i = 0; i < count; i++)
            {
                var (channel, duty) = items[i];
                var clamped = Math.Clamp(duty, 0, 100);
                var o = 1 + i * 4;
                payload[o] = (byte)channel;
                payload[o + 1] = 0x00;
                payload[o + 2] = (byte)clamped;
                payload[o + 3] = 0x00;
            }
            return WriteEndpointLocked(CorsairLinkProtocol.ModeSetSpeed,
                CorsairLinkProtocol.DataSetSpeed, payload.Slice(0, 1 + count * 4));
        }
    }

    /// <summary>
    /// Stream one frame of per-LED color. <paramref name="rgb"/> is every RGB
    /// device's LEDs concatenated in channel order, 3 bytes (R,G,B) each.
    /// </summary>
    public bool SendColors(ReadOnlySpan<byte> rgb)
    {
        lock (_lock)
        {
            if (_device == null || !_colorPrimed || _redetecting || _initializing) return false;

            if (_colorReopenDue)
            {
                if (NowMs() < _colorReopenAfterMs) return false;
                if (!OpenColorHandleLocked())
                {
                    _colorReopenAfterMs = NowMs() + ColorReopenBackoffMs;
                    return false;
                }
                _colorReopenDue = false;
            }

            var len = 6 + rgb.Length;
            if (len > _colorInner.Length) return false;

            var bodyLen = rgb.Length + 2;
            _colorInner[0] = (byte)(bodyLen & 0xFF);
            _colorInner[1] = (byte)((bodyLen >> 8) & 0xFF);
            _colorInner[2] = 0x00;
            _colorInner[3] = 0x00;
            _colorInner[4] = CorsairLinkProtocol.DataSetColor[0];
            _colorInner[5] = CorsairLinkProtocol.DataSetColor[1];
            rgb.CopyTo(_colorInner.AsSpan(6));

            var offset = 0;
            var first = true;
            while (offset < len)
            {
                var chunk = Math.Min(CorsairLinkProtocol.MaxColorChunk, len - offset);
                var cmd = first ? CorsairLinkProtocol.CmdWriteColor : CorsairLinkProtocol.CmdWriteSubColor;
                if (Transfer(cmd, _colorInner.AsSpan(offset, chunk)) <= 0) return false;
                if (Refused(cmd))
                {
                    _colorReopenDue = true;
                    _colorReopenAfterMs = NowMs() + ColorReopenBackoffMs;
                    return false;
                }
                offset += chunk;
                first = false;
            }
            return true;
        }
    }

    // Close then open handle 0 on the colour resource; true when the open is accepted.
    private bool OpenColorHandleLocked(bool closeFirst = true)
    {
        Span<byte> mode = stackalloc byte[] { CorsairLinkProtocol.ModeSetColor };
        if (closeFirst) Transfer(CorsairLinkProtocol.CmdCloseColorEndpoint);
        var n = Transfer(CorsairLinkProtocol.CmdOpenColorEndpoint, mode);
        var ok = n > CorsairLinkProtocol.ResponseStatusOffset && !Refused(CorsairLinkProtocol.CmdOpenColorEndpoint);
        _colorHandleOpen = ok;
        TraceNote($"color open ok={ok} status={_read[CorsairLinkProtocol.ResponseStatusOffset]:x2}");
        return ok;
    }

    // The last response answers this command with a non-zero status. A response
    // for another command (a stale queued report) is not read as a refusal.
    private bool Refused(ReadOnlySpan<byte> cmd) =>
        _read[CorsairLinkProtocol.ResponseCommandOffset] == cmd[0]
        && _read[CorsairLinkProtocol.ResponseStatusOffset] != 0;

    // ── internals (caller holds _lock) ──

    private bool RefreshLocked()
    {
        var listRead = new DeviceListRead();
        var devResp = ReadEndpointLocked(CorsairLinkProtocol.ModeGetDevices, CorsairLinkProtocol.DataGetDevices, listRead);
        if (devResp == null)
        {
            TraceNote("0x36 read returned no device list");
            return false;
        }
        var discovered = listRead.Devices;
        var listInfo = listRead.Info;
        if (listInfo.Truncated && !_truncationLogged)
        {
            _truncationLogged = true;
            TruncationWarnings++;
            ServiceLog.Warn($"[corsair] device list cut off after ch{listInfo.LastChannel} of {listInfo.Channels} channels; later channels stay dark");
        }
        if (!listInfo.Truncated)
        {
            _lastCompleteList = (listInfo.Channels, discovered);
        }
        else if (_lastCompleteList is { } previous && previous.Channels == listInfo.Channels)
        {
            discovered = previous.Devices;
        }
        TraceNote($"0x36 devices={discovered.Count}");
        if (!_listDiagLogged)
        {
            _listDiagLogged = true;
            var continuation = listRead.Continued ? "read" : listRead.ContinuationRejected ? "failed" : "none";
            ServiceLog.Info($"[corsair] device list: channels={listInfo.Channels} bytes={listInfo.BytesUsed}/{listInfo.BytesAvailable} continuation={continuation}");
        }

        // Resolve dynamic LED counts for variable-LED devices (adapters, Commander Duo).
        var ledCounts = new int[CorsairLinkProtocol.SensorArrayLength];
        var ledsResp = ReadEndpointRawLocked(CorsairLinkProtocol.ModeGetLeds);
        if (ledsResp != null)
        {
            CorsairLinkProtocol.ParseLeds(ledsResp, ledCounts);
        }

        var speeds = new int[CorsairLinkProtocol.SensorArrayLength];
        var temps = new float[CorsairLinkProtocol.SensorArrayLength];
        Array.Fill(speeds, -1);
        Array.Fill(temps, float.NaN);

        var spResp = ReadEndpointLocked(CorsairLinkProtocol.ModeGetSpeeds, CorsairLinkProtocol.DataGetSpeeds);
        if (spResp != null) CorsairLinkProtocol.ParseSpeeds(spResp, speeds);
        var tpResp = ReadEndpointLocked(CorsairLinkProtocol.ModeGetTemperatures, CorsairLinkProtocol.DataGetTemperatures);
        if (tpResp != null) CorsairLinkProtocol.ParseTemperatures(tpResp, temps);

        var hasLcd = false;
        var list = new List<CorsairLinkDevice>(discovered.Count);
        var unmapped = new List<int>();
        foreach (var d in discovered)
        {
            var meta = CorsairLinkModels.Lookup(d.Type, d.Model);
            if (d.Type == 6 || d.Type == 14) hasLcd = true;
            // A hot-plugged device stays listed without a sensor/LED slot until the
            // chain is re-mapped; its speed sensor is the one slot readable for it.
            if (spResp != null && meta.HasSpeed && d.Channel < speeds.Length && speeds[d.Channel] < 0)
            {
                unmapped.Add(d.Channel);
            }
            var dynamicLeds = d.Channel < ledCounts.Length ? ledCounts[d.Channel] : 0;
            var dev = new CorsairLinkDevice
            {
                Channel = d.Channel,
                Type = d.Type,
                Model = d.Model,
                Name = meta.Name,
                Class = meta.Class,
                LedCount = meta.LedCount > 0 ? meta.LedCount : dynamicLeds,
                HasSpeed = meta.HasSpeed,
                HasTemperature = meta.HasTemperature,
                FanProbe = meta.FanProbe,
                Serial = d.Serial,
                PortId = CorsairLinkProtocol.PortIdForChannel(d.Channel, _firmwareMajor),
                Rpm = d.Channel < speeds.Length ? speeds[d.Channel] : -1,
                TempC = d.Channel < temps.Length ? temps[d.Channel] : float.NaN,
            };
            list.Add(dev);
        }
        LogDevicesIfChanged(list);
        State.Devices = list;
        State.HasLcd = hasLcd;
        State.UnmappedChannels = unmapped;
        return true;
    }

    // One line per device-list change (connect, hot-plug), never per refresh.
    private void LogDevicesIfChanged(List<CorsairLinkDevice> list)
    {
        var hash = new HashCode();
        hash.Add(list.Count);
        foreach (var d in list)
        {
            hash.Add(d.Channel);
            hash.Add(d.Type);
            hash.Add(d.Model);
            hash.Add(d.Name);
            hash.Add(d.LedCount);
        }
        var key = hash.ToHashCode();
        if (_devicesLogged && key == _loggedDevicesKey) return;
        _devicesLogged = true;
        _loggedDevicesKey = key;
        var sb = new System.Text.StringBuilder();
        var totalLeds = 0;
        foreach (var d in list)
        {
            if (sb.Length > 0) sb.Append("; ");
            sb.Append("ch").Append(d.Channel).Append(" type=").Append(d.Type)
                .Append(" model=").Append(d.Model).Append(" \"").Append(d.Name).Append("\" leds=").Append(d.LedCount);
            totalLeds += d.LedCount;
        }
        var line = $"[corsair] hub devices ({list.Count}): {sb}; color bytes per frame={totalLeds * 3}";
        ServiceLog.Info(line);
    }

    // close -> open -> read without dataType validation; for endpoints whose response
    // tag is undocumented (ModeGetLeds). Returns a copy or null on failure.
    private byte[]? ReadEndpointRawLocked(byte mode)
    {
        Span<byte> m = stackalloc byte[] { mode };
        _traceQuiet = true;
        Transfer(CorsairLinkProtocol.CmdCloseEndpoint, m);
        Transfer(CorsairLinkProtocol.CmdOpenEndpoint, m);
        var n = Transfer(CorsairLinkProtocol.CmdRead, m);
        byte[]? copy = null;
        if (n > 0) copy = _read.AsSpan(0, CorsairLinkProtocol.ReportLength).ToArray();
        Transfer(CorsairLinkProtocol.CmdCloseEndpoint, m);
        _traceQuiet = false;
        return copy;
    }

    // close -> open -> read one endpoint; returns a copy of the response (the
    // shared _read buffer is clobbered by the trailing close), or null on failure.
    // With a list, a first report whose device list runs past its end is followed
    // by a second read whose data past the header is appended; a list that fits
    // sends no extra command.
    private byte[]? ReadEndpointLocked(byte mode, ReadOnlySpan<byte> dataType, DeviceListRead? list = null)
    {
        Span<byte> m = stackalloc byte[] { mode };
        _traceQuiet = mode != CorsairLinkProtocol.ModeGetDevices;
        Transfer(CorsairLinkProtocol.CmdCloseEndpoint, m);
        Transfer(CorsairLinkProtocol.CmdOpenEndpoint, m);
        var n = Transfer(CorsairLinkProtocol.CmdRead, m);
        n = ResyncToDataType(n, dataType);
        byte[]? copy = null;
        if (n > 0 && _read[4] == dataType[0] && _read[5] == dataType[1])
        {
            copy = _read.AsSpan(0, CorsairLinkProtocol.ReportLength).ToArray();
            if (list != null)
            {
                list.Devices = CorsairLinkProtocol.ParseDevices(copy, out var first);
                list.Info = first;
                if (first.Truncated)
                {
                    var n2 = Transfer(CorsairLinkProtocol.CmdRead, m);
                    var accepted = n2 > CorsairLinkProtocol.ContinuationHeaderSize
                        && _read[CorsairLinkProtocol.ResponseCommandOffset] == CorsairLinkProtocol.CmdRead[0]
                        && _read[CorsairLinkProtocol.ResponseStatusOffset] == 0;
                    if (accepted)
                    {
                        var extra = CorsairLinkProtocol.ReportLength - CorsairLinkProtocol.ContinuationHeaderSize;
                        var joined = new byte[CorsairLinkProtocol.ReportLength + extra];
                        copy.CopyTo(joined, 0);
                        _read.AsSpan(CorsairLinkProtocol.ContinuationHeaderSize, extra).CopyTo(joined.AsSpan(CorsairLinkProtocol.ReportLength));
                        copy = joined;
                        list.Devices = CorsairLinkProtocol.ParseDevices(copy, out var joinedInfo);
                        list.Info = joinedInfo;
                        list.Continued = true;
                    }
                    else
                    {
                        list.ContinuationRejected = true;
                    }
                }
            }
        }
        else
        {
            if (_trace != null) TraceNote($"mode={mode:x2} want={Hex(dataType, 2)} got n={n} busy={_read[CorsairLinkProtocol.ResponseBusyOffset]:x2} status={_read[CorsairLinkProtocol.ResponseStatusOffset]:x2}");
        }
        Transfer(CorsairLinkProtocol.CmdCloseEndpoint, m);
        _traceQuiet = false;
        return copy;
    }

    // The matching response echoes its data-type at [4:6]; a mismatch is a stale
    // report queued by an earlier command. Drain with bare reads (no new command)
    // until it matches or the budget runs out. Mirrors OpenRGB's waitForDataType.
    private int ResyncToDataType(int n, ReadOnlySpan<byte> dataType)
    {
        var tries = 0;
        while (n > 0 && (_read[4] != dataType[0] || _read[5] != dataType[1])
               && tries < CorsairLinkProtocol.ReadResyncTries)
        {
            n = ReadStrippedLocked();
            tries++;
        }
        return n;
    }

    // Bare interrupt-IN read with no command write, report-id stripped like Transfer.
    private int ReadStrippedLocked(int timeoutMs = ResyncReadTimeoutMs)
    {
        if (_device == null) return -1;
        var n = _device.Read(_readRaw, timeoutMs);
        if (n <= 0) return n;
        var off = CorsairLinkProtocol.ReportIdOffset(n);
        if (_trace != null) TraceNote(_traceQuiet ? $"drain n={n}" : $"drain n={n} {Hex(_readRaw.AsSpan(off), TraceReplyBytes)}");
        _readRaw.AsSpan(off, CorsairLinkProtocol.ReportLength).CopyTo(_read);
        NoteEcho(0);
        return n - off;
    }

    // Every open HID handle receives every input report, so another program's
    // replies reach this one. Nexus sends only these commands after Initialize's
    // 02 13, whose reply can arrive late after a timed-out read; the takeover and the
    // hand-back add mode reads (02) and handle probes (09), whose replies shift the same way.
    private bool IsOwnCommand(byte cmd) =>
        cmd is 0x01 or 0x05 or 0x06 or 0x07 or 0x08 or 0x0D
        || (cmd == 0x02 && !_colorPrimed)
        || (cmd is 0x12 or 0x1A && _redetecting)
        || (cmd is 0x02 or 0x09 && _sequencing);

    private void NoteEcho(byte sent)
    {
        var echo = _read[CorsairLinkProtocol.ResponseCommandOffset];
        var owed = echo != 0 && echo != sent && _owedReplies[echo] > 0;
        if (owed) _owedReplies[echo]--;
        if (echo != 0 && echo != sent && !owed && !IsOwnCommand(echo))
        {
            ForeignHostSeen = true;
            ForeignReplyHex = $"sent={sent:x2} echo={echo:x2} reply={Hex(_read, TraceReplyBytes)}";
            if (_trace != null) TraceNote($"foreign {ForeignReplyHex}");
        }
    }

    // close -> open -> write(inner) -> close. Inner = [len_lo, len_hi, 0, 0,
    // dataType(2), data]. The hub applies a speed set on delivery and returns no
    // matchable ack, so success is not gated on the response; the trailing drain
    // realigns the shared response stream for the next telemetry read.
    private bool WriteEndpointLocked(byte mode, ReadOnlySpan<byte> dataType, ReadOnlySpan<byte> data)
    {
        Span<byte> m = stackalloc byte[] { mode };
        var len = 6 + data.Length;
        Span<byte> inner = stackalloc byte[1 + CorsairLinkProtocol.MaxChannels * 4 + 6];
        if (len > inner.Length) return false;
        var bodyLen = data.Length + 2;
        inner[0] = (byte)(bodyLen & 0xFF);
        inner[1] = (byte)((bodyLen >> 8) & 0xFF);
        inner[2] = 0x00;
        inner[3] = 0x00;
        inner[4] = dataType[0];
        inner[5] = dataType[1];
        data.CopyTo(inner.Slice(6));
        var frame = inner.Slice(0, len);

        Transfer(CorsairLinkProtocol.CmdCloseEndpoint, m);
        Transfer(CorsairLinkProtocol.CmdOpenEndpoint, m);
        var n = Transfer(CorsairLinkProtocol.CmdWrite, frame);
        if (n < 0) return false;
        ResyncToDataType(n, dataType);
        Transfer(CorsairLinkProtocol.CmdCloseEndpoint, m);
        return true;
    }

    private int Transfer(ReadOnlySpan<byte> command) => Transfer(command, default);

    private int Transfer(ReadOnlySpan<byte> command, ReadOnlySpan<byte> payload)
    {
        if (_device == null || ForeignHostSeen) return -1;
        Array.Clear(_write);
        _write[1] = 0x00;
        _write[2] = 0x01;
        var off = CorsairLinkProtocol.HeaderSize;
        command.CopyTo(_write.AsSpan(off));
        off += command.Length;
        if (!payload.IsEmpty) payload.CopyTo(_write.AsSpan(off));
        if (_trace != null) TraceNote($"out {Hex(_write.AsSpan(CorsairLinkProtocol.HeaderSize), command.Length + payload.Length > 8 ? 8 : command.Length + payload.Length)}");
        if (!_device.Write(_write))
        {
            if (_trace != null) TraceNote("write failed");
            return -1;
        }
        var n = _device.Read(_readRaw, ReadTimeoutMs);
        if (n <= 0)
        {
            if (_trace != null) TraceNote($"read n={n}");
            var now = NowMs();
            if (_owedReplies[command[0]] > 0 && now - _owedSinceMs[command[0]] > OwedReplyMaxAgeMs) _owedReplies[command[0]] = 0;
            if (_owedReplies[command[0]] == 0) _owedSinceMs[command[0]] = now;
            if (_owedReplies[command[0]] < OwedReplyMaxCount) _owedReplies[command[0]]++;
            return n;
        }
        var idOff = CorsairLinkProtocol.ReportIdOffset(n);
        if (_trace != null)
        {
            TraceNote(_traceQuiet ? $"in n={n} status={_readRaw[idOff + CorsairLinkProtocol.ResponseStatusOffset]:x2}" : $"in n={n} {Hex(_readRaw.AsSpan(idOff), TraceReplyBytes)}");
        }
        // Windows ReadFile returns the report with the report-id byte at [0]; hidraw,
        // IOHIDDevice and hidapi (which the parsers mirror) drop it. Strip it when
        // present and report the bare length.
        _readRaw.AsSpan(idOff, CorsairLinkProtocol.ReportLength).CopyTo(_read);
        NoteEcho(command[0]);
        return n - idOff;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _device?.Dispose();
            _device = null;
        }
    }
}
