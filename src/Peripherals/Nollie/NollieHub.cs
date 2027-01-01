using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.Nollie;

/// <summary>One attached controller; owns its link and scratch buffers so writes never allocate on the frame path.</summary>
public sealed class NollieController : IDisposable
{
    private readonly object _lock = new();
    private readonly byte[] _report;
    private INollieLink? _device;
    private int _consecutiveWriteFailures;
    private bool _disposed;
    private bool _released;

    // Serial transport only: the frame SendChannel fills, and the thread that writes it.
    private readonly byte[] _serialFrame = Array.Empty<byte>();
    private int _serialFirstChannelLeds;
    private readonly NollieSerialSender? _serialSender;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public NollieController(IHidDevice device, NollieDevice spec)
        : this(new HidNollieLink(device), spec)
    {
    }

    /// <param name="clock">Stopwatch ticks; tests pass their own with <paramref name="sleep"/>.</param>
    /// <param name="serialThread">False leaves serial sends to <see cref="SerialSender"/>.SendPending, for tests that step them.</param>
    public NollieController(INollieLink device, NollieDevice spec, Func<long>? clock = null, Action<TimeSpan>? sleep = null, bool serialThread = true)
    {
        _device = device;
        Spec = spec;
        Serial = device.Serial ?? "";
        Path = device.Path;
        DeviceId = BuildDeviceId(Serial, device.Path);
        switch (spec.Transport)
        {
            case NollieTransport.Wide:
                _report = new byte[NollieProtocol.WideReportSize];
                break;
            case NollieTransport.Serial:
                _report = new byte[NollieProtocol.SerialPacketCapacity(spec)];
                _serialFrame = new byte[NollieProtocol.SerialFrameBytes(spec)];
                _serialSender = new NollieSerialSender(device, spec, clock ?? Stopwatch.GetTimestamp, sleep ?? Thread.Sleep, NoteWrite, serialThread);
                break;
            default:
                _report = new byte[NollieProtocol.ChunkedReportSize];
                break;
        }
    }

    public NollieDevice Spec { get; }

    internal NollieSerialSender? SerialSender => _serialSender;

    /// <summary>Completes once the link is closed, which for a serial port is on the thread pool after <see cref="Dispose"/>.</summary>
    internal Task Closed => _closed.Task;
    public string Serial { get; }
    public string Path { get; }

    /// <summary>Stable card-id prefix. Serial-derived where the device reports one, so ids survive a replug onto another port.</summary>
    public string DeviceId { get; private set; }

    /// <summary>Switches to the path-derived id after a serial clash; the path is unique per attached unit.</summary>
    internal void UsePathDerivedId() => DeviceId = $"nollie-p-{Sanitize(Path)}";

    public int ConsecutiveWriteFailures => Volatile.Read(ref _consecutiveWriteFailures);

    public bool IsAttached
    {
        get { lock (_lock) { return _device is not null; } }
    }

    internal static string BuildDeviceId(string serial, string path)
        => !string.IsNullOrEmpty(serial) ? $"nollie-s-{Sanitize(serial)}" : $"nollie-p-{Sanitize(path)}";

    private static string Sanitize(string s)
    {
        var buf = new char[s.Length];
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            buf[i] = char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_';
        }
        return new string(buf);
    }

    /// <summary>True once <see cref="Release"/> handed the strips to the firmware; colour writes stop so a late frame cannot take them back.</summary>
    public bool IsReleased
    {
        get { lock (_lock) { return _released; } }
    }

    /// <summary>Pushes one card's packed RGB triples; the protocol layer reorders per transport.</summary>
    public bool SendChannel(int cardIndex, ReadOnlySpan<byte> rgb)
    {
        var hardwareChannel = Spec.HardwareChannel(cardIndex);
        var ok = SendChannelLocked(hardwareChannel, rgb);

        // 8 ms settle after a flag-channel write, per OpenRGB
        // NollieController::SendPacket. Outside the lock: holding it here would
        // stall Dispose and the LED-count handshake behind the writer's tick.
        // Unverified on hardware; no wide-transport board has been bench-tested.
        if (ok && NollieProtocol.IsFlagChannel(Spec, hardwareChannel))
        {
            Thread.Sleep(NollieProtocol.FlagChannelSettleMs);
        }
        return ok;
    }

    private bool SendChannelLocked(int hardwareChannel, ReadOnlySpan<byte> rgb)
    {
        lock (_lock)
        {
            if (_device is null || _released) return false;

            // Buffered; the latch sends the whole frame.
            if (Spec.Transport == NollieTransport.Serial)
            {
                var leds = NollieProtocol.WriteSerialChannel(_serialFrame, Spec, hardwareChannel, rgb);
                if (hardwareChannel == 0) _serialFirstChannelLeds = leds;
                return true;
            }

            if (Spec.Transport == NollieTransport.Wide)
            {
                NollieProtocol.WriteWide(_report, Spec, hardwareChannel, rgb);
                return Write();
            }

            var ledCount = rgb.Length / 3;
            var chunks = ledCount / NollieProtocol.LedsPerChunk
                + (ledCount % NollieProtocol.LedsPerChunk > 0 ? 1 : 0);
            var allOk = true;
            for (var chunk = 0; chunk < chunks; chunk++)
            {
                var start = chunk * NollieProtocol.LedsPerChunk * 3;
                var len = Math.Min(NollieProtocol.LedsPerChunk * 3, rgb.Length - start);
                NollieProtocol.WriteChunk(_report, Spec, hardwareChannel, chunk, rgb.Slice(start, len));
                if (!Write()) allOk = false;
            }
            return allOk;
        }
    }

    /// <summary>Latches a chunked update, or queues the buffered serial frame; the wide transport applies on receipt and takes no latch.</summary>
    public bool SendLatch()
    {
        lock (_lock)
        {
            if (_device is null || _released || Spec.Transport == NollieTransport.Wide) return false;
            if (Spec.Transport == NollieTransport.Serial) return SendSerialFrame();
            NollieProtocol.WriteLatch(_report);
            return Write();
        }
    }

    /// <summary>Packs the frame for the sender thread, then blanks it so a channel the next tick does not send goes dark. Caller holds _lock.</summary>
    private bool SendSerialFrame()
    {
        var length = NollieProtocol.WriteSerialFrame(_report, Spec, _serialFrame, _serialFirstChannelLeds);
        _serialSender!.Post(_report.AsSpan(0, length), _serialFirstChannelLeds);
        Array.Clear(_serialFrame);
        _serialFirstChannelLeds = 0;
        return true;
    }

    /// <summary>
    /// Tells the firmware what to run on its own: a colour to hold, or its
    /// built-in effect. False when this firmware takes none.
    /// </summary>
    public bool SendStandalone(bool builtIn, bool mos, byte r, byte g, byte b)
    {
        lock (_lock)
        {
            if (_device is null) return false;
            if (!NollieProtocol.WriteStandalone(_report, Spec, builtIn, mos, r, g, b)) return false;
            return Write();
        }
    }

    /// <summary>
    /// Hands the strips to the firmware for good: the standalone settings go
    /// out once more so the hand-off carries them, then the release command.
    /// Colour writes are refused from here on. False when this firmware has
    /// no hand-off, in which case nothing is sent and frames keep flowing.
    /// </summary>
    public bool Release(bool builtIn, bool mos, byte r, byte g, byte b)
    {
        lock (_lock)
        {
            if (_device is null || _released) return false;
            if (!NollieProtocol.WriteStandalone(_report, Spec, builtIn, mos, r, g, b)) return false;
            Write();
            // Settle between the two, per the vendor driver. Held under the
            // lock on purpose: no colour frame may land between the settings
            // and the hand-off.
            Thread.Sleep(NollieProtocol.ReleaseSettleMs);
            NollieProtocol.WriteRelease(_report, Spec);
            var ok = Write();
            _released = true;
            return ok;
        }
    }

    /// <summary>Declares per-channel LED counts, for the one controller whose firmware takes them.</summary>
    public bool SendLedCounts(ReadOnlySpan<int> countsPerChannel)
    {
        lock (_lock)
        {
            if (_device is null || !Spec.WantsLedCountHandshake) return false;
            NollieProtocol.WriteLedCounts(_report, countsPerChannel);
            return Write();
        }
    }

    // Caller holds _lock.
    private bool Write() => Write(_report);

    // Caller holds _lock.
    private bool Write(ReadOnlySpan<byte> data)
    {
        var ok = _device!.Write(data);
        NoteWrite(ok);
        return ok;
    }

    private void NoteWrite(bool ok)
    {
        if (ok)
        {
            Volatile.Write(ref _consecutiveWriteFailures, 0);
            Nexus.Service.Lighting.LightingWriteHealth.Shared.NoteSuccess(DeviceId, NollieConnectionWorker.HandlerId);
        }
        else
        {
            Interlocked.Increment(ref _consecutiveWriteFailures);
            Nexus.Service.Lighting.LightingWriteHealth.Shared.NoteFailure(DeviceId, NollieConnectionWorker.HandlerId);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_serialSender is not null && _device is { } link)
            {
                // Closed off the caller's thread: the sender may still be inside a write on this port.
                _serialSender.Dispose();
                ThreadPool.QueueUserWorkItem(static s =>
                {
                    try { s.link.Dispose(); }
                    finally { s.closed.TrySetResult(); }
                }, (link, closed: _closed), preferLocal: false);
            }
            else
            {
                try { _device?.Dispose(); }
                finally { _closed.TrySetResult(); }
            }
            _device = null;
        }
    }
}

/// <summary>The attached controllers, keyed by <see cref="NollieController.DeviceId"/> since several commonly share a machine.</summary>
public sealed class NollieHub : IDisposable
{
    private readonly object _lock = new();
    private readonly Dictionary<string, NollieController> _controllers = new(StringComparer.Ordinal);
    private NollieController[] _snapshot = Array.Empty<NollieController>();
    private readonly List<NollieController> _closing = new();
    private readonly TimeSpan _closeWarnAfter;
    private bool _disposed;

    public NollieHub() : this(TimeSpan.FromSeconds(10))
    {
    }

    /// <param name="closeWarnAfter">How long a port close may stay pending before it is logged as hung.</param>
    internal NollieHub(TimeSpan closeWarnAfter) => _closeWarnAfter = closeWarnAfter;

    public bool IsConnected
    {
        get { lock (_lock) { return _controllers.Count > 0; } }
    }

    /// <summary>Attached controllers. Snapshot array so the 30 Hz writer iterates without holding the lock.</summary>
    public IReadOnlyList<NollieController> Controllers => Volatile.Read(ref _snapshot);

    /// <summary>True when this HID path or serial port already backs an attached controller.</summary>
    public bool HasPath(string path)
    {
        lock (_lock)
        {
            foreach (var c in _controllers.Values)
            {
                if (string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }

    /// <summary>True while a detached controller on this path has not finished closing its port, which a reopen would fail on.</summary>
    public bool IsClosing(string path)
    {
        lock (_lock)
        {
            foreach (var c in _closing)
            {
                if (!c.Closed.IsCompleted && string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Adds a controller. An id already held by a DIFFERENT path means two
    /// units share a serial, so the newcomer falls back to its path-derived id
    /// rather than collapsing both onto one card and re-opening every poll.
    /// </summary>
    public void Attach(NollieController controller)
    {
        lock (_lock)
        {
            if (_controllers.TryGetValue(controller.DeviceId, out var existing))
            {
                if (string.Equals(existing.Path, controller.Path, StringComparison.OrdinalIgnoreCase))
                {
                    Close(existing);
                }
                else
                {
                    controller.UsePathDerivedId();
                    if (_controllers.TryGetValue(controller.DeviceId, out var samePath))
                    {
                        Close(samePath);
                    }
                }
            }
            _controllers[controller.DeviceId] = controller;
            Resnapshot();
        }
    }

    /// <param name="deviceLeft">False when Nexus hands the board to its firmware or shuts down, which is no drop worth a snapshot.</param>
    public void Detach(string deviceId, bool deviceLeft = true)
    {
        lock (_lock)
        {
            if (_controllers.Remove(deviceId, out var controller))
            {
                Close(controller);
                Nexus.Service.Lighting.LightingWriteHealth.Shared.Forget(deviceId, deviceLeft);
                Resnapshot();
            }
        }
    }

    public void DetachAll(bool deviceLeft = true)
    {
        lock (_lock)
        {
            foreach (var c in _controllers.Values)
            {
                Close(c);
                Nexus.Service.Lighting.LightingWriteHealth.Shared.Forget(c.DeviceId, deviceLeft);
            }
            _controllers.Clear();
            Resnapshot();
        }
    }

    public NollieController? Find(string deviceId)
    {
        lock (_lock)
        {
            return _controllers.TryGetValue(deviceId, out var c) ? c : null;
        }
    }

    /// <summary>Disposes before any Forget, so no write outcome lands after the key is dropped. Caller holds _lock.</summary>
    private void Close(NollieController controller)
    {
        controller.Dispose();
        if (controller.Closed.IsCompleted) return;
        _closing.Add(controller);
        _ = WatchClose(controller);
    }

    /// <summary>Drops the entry once the port has closed, and logs a close that hangs past the bound once.</summary>
    private async Task WatchClose(NollieController controller)
    {
        var closed = controller.Closed;
        if (await Task.WhenAny(closed, Task.Delay(_closeWarnAfter)).ConfigureAwait(false) != closed)
        {
            ServiceLog.Warn($"[nollie] {controller.Path} is still closing after {_closeWarnAfter.TotalSeconds:0} s; it is not reopened until the close finishes");
            await closed.ConfigureAwait(false);
        }
        lock (_lock) _closing.Remove(controller);
    }

    /// <summary>Detached controllers whose port has not closed yet.</summary>
    internal int ClosingCount
    {
        get { lock (_lock) return _closing.Count; }
    }

    // Caller holds _lock.
    private void Resnapshot()
    {
        var array = new NollieController[_controllers.Count];
        _controllers.Values.CopyTo(array, 0);
        Array.Sort(array, static (a, b) => string.CompareOrdinal(a.DeviceId, b.DeviceId));
        Volatile.Write(ref _snapshot, array);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var c in _controllers.Values)
            {
                c.Dispose();
                Nexus.Service.Lighting.LightingWriteHealth.Shared.Forget(c.DeviceId, deviceLeft: false);
            }
            _controllers.Clear();
            _closing.Clear();
            Volatile.Write(ref _snapshot, Array.Empty<NollieController>());
        }
    }
}
