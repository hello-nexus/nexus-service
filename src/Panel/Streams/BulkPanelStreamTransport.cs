using System;
using System.IO;
using System.Threading;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Platform;

namespace Nexus.Service.Panel.Streams;

/// <summary>
/// Byte sink turning the overlay's raw BGRA stream into frames on a bulk-pipe cooler LCD.
/// Buffers to exactly one frame before handing it to the driver, which owns whatever
/// encoding its panel wants.
/// </summary>
public sealed class BulkPanelStreamTransport : IStreamedPanelTransport, IOrientablePanelTransport, IBrightnessPanelTransport, ISecondaryMonitorTransport, ITouchPanelTransport
{
    private const long BrightnessTtlMs = 500;

    private readonly BulkPanelHub _hub;
    private readonly byte[] _frame;
    // The geometry the overlay renders for. A renegotiated hub (a portrait toggle) runs at
    // another one, with the same byte count, until the coordinator re-mints the session.
    private readonly int _width;
    private readonly int _height;
    // The glass's own size the frames go out at. It differs from the render size when the page
    // renders turned a quarter: each frame is then turned back before the driver sees it.
    private readonly int _nativeWidth;
    private readonly int _nativeHeight;
    private readonly bool _renderTurned;
    private int _filled;
    private volatile bool _disposed;
    private bool _opened;
    private bool _dropLogged;
    private readonly PanelOrientationFilter _orientation = new();

    internal PanelOrientationFilter Orientation => _orientation;
    private Func<(int Rotation, bool Mirror)> _orientationSource = () => (0, false);
    private readonly object _pushLock = new();

    // A static page produces no captured frames, and some panels fall back to their own
    // screen after a few seconds without one; the timer re-sends the last frame meanwhile.
    private Timer? _keepalive;
    private long _lastSendMs;
    private int _keepaliveBusy;

    private readonly object _brightnessLock = new();
    private Func<int?>? _brightness;
    private int _brightnessApplied = -1;
    private readonly BacklightLog _backlightLog = new();
    private int _brightnessPrevious = -1;
    // A re-attached panel has forgotten its backlight command, so it is owed one again.
    private int _brightnessSeenAttach = -1;
    private int _brightnessSentAttach = -1;
    private long _brightnessNextReadMs;
    private bool _brightnessFaultLogged;

    private readonly IVirtualMonitorHost? _monitors;
    private readonly object _monitorLock = new();
    // Held across a whole apply, including stopping the old monitor, so an "on" that races an
    // "off" starts only after the previous monitor is gone.
    private readonly object _applyLock = new();
    private Func<bool>? _wantsMonitor;
    private SecondaryMonitorFeed? _monitor;
    private long _monitorStartedMs;
    // A monitor that failed to come up or died is retried at this pace while the setting is on.
    private const long MonitorRetryMs = 30_000;
    private const int MonitorPollMs = 1000;
    private const int RenegotiateAfterRejects = 3;
    private const long RenegotiateGapMs = 5_000;
    private int _rejectedRun;
    private long _lastRenegotiateMs;

    // The rendered page's touch reader; the secondary monitor runs its own, and only one may hold the pipe.
    private readonly object _touchLock = new();
    private Action<PanelTouchContact>? _touchSink;
    private BulkPanelTouchReader? _touchReader;

    /// <param name="renderTurned">The overlay renders the glass's size with its sides swapped (a quarter-turned record on non-square glass).</param>
    public BulkPanelStreamTransport(BulkPanelHub hub, string serial, IVirtualMonitorHost? monitors = null, bool renderTurned = false)
    {
        _hub = hub;
        Serial = serial;
        _monitors = hub.Driver.SupportsSecondaryMonitor ? monitors : null;
        // Fixed at construction from the geometry the driver negotiated; discovery only
        // reports a panel once that is known.
        _frame = new byte[Math.Max(0, hub.FrameBytes)];
        _nativeWidth = hub.Width;
        _nativeHeight = hub.Height;
        // A glass with a portrait mode of its own renegotiates its geometry instead.
        _renderTurned = renderTurned && !hub.Driver.SupportsPortrait && _nativeWidth != _nativeHeight;
        _width = _renderTurned ? _nativeHeight : _nativeWidth;
        _height = _renderTurned ? _nativeWidth : _nativeHeight;
        _orientation.QuarterOnRectangles = _renderTurned;
    }

    public bool IsOpen => !_disposed && _hub.IsConnected;

    public void BindOrientation(Func<(int Rotation, bool Mirror)> source)
    {
        if (_hub.Driver.SupportsPortrait)
        {
            // The quarter turn is the glass's own portrait mode (the driver rotates it); only the
            // half turn on top of it is left to the frame.
            var requested = source;
            source = () =>
            {
                var (rotation, mirror) = requested();
                return (rotation >= 180 ? 180 : 0, mirror);
            };
        }
        else if (_renderTurned)
        {
            // The render size is fixed for this session, so the quarter is too: a record that has just
            // turned back keeps this session's quarter until the coordinator re-mints it.
            var requested = source;
            var last = (Rotation: 90, Mirror: false);
            // Seeded now so a first read that fails later still has the record's own turn and mirror.
            try
            {
                var (seedRotation, seedMirror) = requested();
                last = (seedRotation >= 180 ? 270 : 90, seedMirror);
            }
            catch (Exception)
            {
            }
            source = () =>
            {
                // A read that throws keeps the last answer: identity here would send a frame of the wrong shape.
                try
                {
                    var (rotation, mirror) = requested();
                    last = (rotation >= 180 ? 270 : 90, mirror);
                }
                catch (Exception)
                {
                }
                return last;
            };
        }
        _orientationSource = source;
        _orientation.Bind(source);
    }

    private Func<int?>? _fpsCapSource;

    /// <summary>Supplies the panel record's frame cap, which paces the secondary-monitor feed.</summary>
    public void BindFpsCap(Func<int?> source) => _fpsCapSource = source;

    public event Action? SecondaryMonitorStateChanged;

    public string? SecondaryMonitorState => Volatile.Read(ref _monitor)?.State;

    /// <summary>Ignored for a panel whose driver cannot show a monitor.</summary>
    public void BindSecondaryMonitor(Func<bool> source)
    {
        if (_monitors is not null)
        {
            _wantsMonitor = source;
        }
    }

    public void ApplySecondaryMonitor()
    {
        if (_monitors is not { } monitors)
        {
            return;
        }
        lock (_applyLock)
        {
            ApplySecondaryMonitorLocked(monitors);
        }
    }

    private void ApplySecondaryMonitorLocked(IVirtualMonitorHost monitors)
    {
        bool want = !_disposed && _hub.IsConnected && SafeWantsMonitor();
        SecondaryMonitorFeed? stopped = null;
        bool changed = false;
        lock (_monitorLock)
        {
            // Dispose may have run since want was read; a feed started now would never be stopped.
            want &= !_disposed;
            if (want && _monitor is { Finished: true } finished
                && Environment.TickCount64 - _monitorStartedMs >= MonitorRetryMs)
            {
                // Removed on this tick and restarted on the next: both would use the one device.
                stopped = finished;
                Volatile.Write(ref _monitor, null);
            }
            else if (want && _monitor is null)
            {
                var feed = new SecondaryMonitorFeed(monitors, _hub, PushFrame, () => _orientationSource(), () => SecondaryMonitorStateChanged?.Invoke(), () => _fpsCapSource?.Invoke(), _renderTurned ? _width : 0, _renderTurned ? _height : 0);
                Volatile.Write(ref _monitor, feed);
                // The monitor reads touch itself; the page's reader lets go of the pipe first.
                UpdateTouchReader();
                _monitorStartedMs = Environment.TickCount64;
                feed.Start();
                changed = true;
            }
            else if (!want && _monitor is not null)
            {
                stopped = _monitor;
                Volatile.Write(ref _monitor, null);
                changed = true;
            }
        }
        stopped?.Dispose();
        UpdateTouchReader();
        if (changed)
        {
            ServiceLog.Info($"[{_hub.Driver.HandlerId}] secondary monitor {(want ? "on" : "off")}");
            SecondaryMonitorStateChanged?.Invoke();
        }
    }

    /// <summary>Ignored for a panel whose glass reports no touch.</summary>
    public void BindTouch(Action<PanelTouchContact> sink)
    {
        if (!_hub.Driver.HasTouch)
        {
            return;
        }
        lock (_touchLock)
        {
            _touchSink = sink;
        }
        UpdateTouchReader();
    }

    // Runs the page's reader while the stream is open and the monitor is off.
    private void UpdateTouchReader()
    {
        BulkPanelTouchReader? stopped = null;
        lock (_touchLock)
        {
            bool want = _opened && !_disposed && _touchSink is not null && Volatile.Read(ref _monitor) is null;
            if (want && _touchReader is null)
            {
                var sink = _touchSink!;
                _touchReader = new BulkPanelTouchReader(_hub, _nativeWidth, _nativeHeight, _width, _height, () => _orientationSource(), injection =>
                {
                    sink(new PanelTouchContact(injection.PointerId, injection.Phase, (injection.X + 0.5) / _width, (injection.Y + 0.5) / _height));
                    return true;
                }, "panel-touch");
                _touchReader.Start();
            }
            else if (!want && _touchReader is not null)
            {
                stopped = _touchReader;
                _touchReader = null;
            }
        }
        stopped?.Dispose();
    }

    private bool SafeWantsMonitor()
    {
        try { return _wantsMonitor?.Invoke() == true; }
        catch { return false; }
    }

    /// <summary>Ignored for a panel with no backlight command.</summary>
    public void BindBrightness(Func<int?> source)
    {
        if (!_hub.Driver.SupportsBrightness)
        {
            return;
        }
        lock (_brightnessLock)
        {
            _brightness = source;
            _brightnessApplied = -1;
            _brightnessNextReadMs = 0;
        }
    }

    public int? PreviousBrightness
    {
        get { lock (_brightnessLock) { return _brightnessPrevious >= 0 ? _brightnessPrevious : null; } }
    }

    public int? CurrentBrightness
    {
        get { lock (_brightnessLock) { return _brightnessApplied >= 0 ? _brightnessApplied : null; } }
    }

    public bool ApplyBrightness()
    {
        lock (_brightnessLock)
        {
            _brightnessNextReadMs = 0;
            return TryApplyBrightnessLocked();
        }
    }

    private bool TryApplyBrightnessLocked()
    {
        long nowMs = Environment.TickCount64;
        int attach = _hub.AttachGeneration;
        if (_brightness is null || (attach == _brightnessSeenAttach && nowMs < _brightnessNextReadMs))
        {
            return false;
        }
        _brightnessSeenAttach = attach;
        _brightnessNextReadMs = nowMs + BrightnessTtlMs;
        int? wanted;
        try { wanted = _brightness(); }
        catch (Exception ex)
        {
            if (!_brightnessFaultLogged)
            {
                _brightnessFaultLogged = true;
                ServiceLog.Warn($"[{_hub.Driver.HandlerId}] backlight source threw: {ex.GetType().Name}: {ex.Message}");
            }
            return false;
        }
        // With neither a record value nor a driver level, the panel keeps what it powered up with.
        wanted ??= _hub.Driver.UnsetBrightness;
        if (wanted is not int percent || (percent == _brightnessApplied && attach == _brightnessSentAttach))
        {
            _backlightLog.Settled(_hub.Driver.HandlerId, nowMs);
            return true;
        }
        if (_hub.SetBrightness(percent))
        {
            if (percent != _brightnessApplied)
            {
                _brightnessPrevious = _brightnessApplied;
            }
            _brightnessApplied = percent;
            _brightnessSentAttach = attach;
            _backlightLog.Applied(_hub.Driver.HandlerId, percent, nowMs);
            return true;
        }
        return false;
    }

    public string Serial { get; }

    public void Open()
    {
        if (!_hub.IsConnected)
        {
            throw new IOException($"{_hub.Driver.Name} not connected");
        }
        if (_frame.Length <= 0)
        {
            // A zero-length frame would make Write spin forever consuming nothing.
            throw new IOException($"{_hub.Driver.Name} panel size unknown");
        }
        _filled = 0;
        _opened = true;
        _hub.Driver.StreamOpened(this);
        UpdateTouchReader();
        Volatile.Write(ref _lastSendMs, Environment.TickCount64);
        int keepaliveMs = _hub.Driver.KeepaliveMs;
        if (keepaliveMs > 0)
        {
            _keepalive = new Timer(_ => Keepalive(keepaliveMs), null, keepaliveMs / 2, keepaliveMs / 2);
        }
        else if (_monitors is not null)
        {
            // No keepalive to piggyback on, but a record that already has the monitor on must
            // start it, and a refused or failed monitor must be retried. The first tick runs
            // after the coordinator has published this transport, so its state change is seen.
            _keepalive = new Timer(_ => PollSecondaryMonitor(), null, MonitorPollMs, MonitorPollMs);
        }
    }

    private void PollSecondaryMonitor()
    {
        if (Interlocked.Exchange(ref _keepaliveBusy, 1) == 1)
        {
            return;
        }
        try
        {
            ApplySecondaryMonitor();
        }
        finally
        {
            Volatile.Write(ref _keepaliveBusy, 0);
        }
    }

    private void Keepalive(int keepaliveMs)
    {
        // Timer ticks keep coming while a stalled resend holds the hub; run one at a time.
        if (Interlocked.Exchange(ref _keepaliveBusy, 1) == 1)
        {
            return;
        }
        try
        {
            ApplySecondaryMonitor();
            // A static page pushes no frames to carry the backlight to a re-attached panel.
            lock (_brightnessLock)
            {
                TryApplyBrightnessLocked();
            }
            if (_disposed || Environment.TickCount64 - Volatile.Read(ref _lastSendMs) < keepaliveMs)
            {
                return;
            }
            if (_hub.Resend())
            {
                Volatile.Write(ref _lastSendMs, Environment.TickCount64);
            }
        }
        finally
        {
            Volatile.Write(ref _keepaliveBusy, 0);
        }
    }

    public void StartPlayer()
    {
    }

    public void Write(ReadOnlySpan<byte> payload)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_frame.Length <= 0)
        {
            return;
        }
        while (!payload.IsEmpty)
        {
            // Raw payloads arrive one whole frame each; those go out without the copy into _frame.
            if (_filled == 0 && payload.Length >= _frame.Length)
            {
                if (Volatile.Read(ref _monitor) is null)
                {
                    PushFrame(payload[.._frame.Length]);
                }
                payload = payload[_frame.Length..];
                continue;
            }
            int take = Math.Min(_frame.Length - _filled, payload.Length);
            payload[..take].CopyTo(_frame.AsSpan(_filled));
            _filled += take;
            payload = payload[take..];

            if (_filled < _frame.Length)
            {
                continue;
            }
            _filled = 0;
            // The desktop owns the glass while the monitor is on; a frame the overlay was
            // still rendering when it switched is dropped.
            if (Volatile.Read(ref _monitor) is null)
            {
                PushFrame(_frame);
            }
        }
    }

    private bool PushFrame(byte[] frame) => PushFrame((ReadOnlySpan<byte>)frame);

    private bool PushFrame(ReadOnlySpan<byte> frame)
    {
        lock (_pushLock)
        {
            if (_hub.Width != _nativeWidth || _hub.Height != _nativeHeight)
            {
                if (!_dropLogged)
                {
                    _dropLogged = true;
                    ServiceLog.Warn($"[{_hub.Driver.HandlerId}] frame rejected: panel runs {_hub.Width}x{_hub.Height}, stream is {_nativeWidth}x{_nativeHeight}");
                }
                return false;
            }
            if (_hub.SendFrame(_orientation.Apply(frame, _width, _height), _nativeWidth, _nativeHeight))
            {
                Volatile.Write(ref _lastSendMs, Environment.TickCount64);
                _dropLogged = false;
                _rejectedRun = 0;
                lock (_brightnessLock)
                {
                    TryApplyBrightnessLocked();
                }
                return true;
            }
            if (!_dropLogged)
            {
                _dropLogged = true;
                ServiceLog.Warn($"[{_hub.Driver.HandlerId}] frame rejected: the panel did not take the write; retrying");
            }
            // A panel whose driver opts in and keeps refusing frames gets its handshake run again on the open pipe.
            if (_hub.Driver.RenegotiateOnRejectedFrames && ++_rejectedRun >= RenegotiateAfterRejects && Environment.TickCount64 - _lastRenegotiateMs >= RenegotiateGapMs)
            {
                _rejectedRun = 0;
                _lastRenegotiateMs = Environment.TickCount64;
                ServiceLog.Warn($"[{_hub.Driver.HandlerId}] frames keep being rejected; running the panel handshake again");
                _hub.Renegotiate();
            }
            return false;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        try
        {
            _keepalive?.Dispose();
            _keepalive = null;
            SecondaryMonitorFeed? monitor;
            lock (_monitorLock)
            {
                monitor = _monitor;
                Volatile.Write(ref _monitor, null);
            }
            monitor?.Dispose();
            UpdateTouchReader();
        }
        finally
        {
            if (_opened)
            {
                _opened = false;
                _hub.Driver.StreamClosed(this);
            }
        }
    }
}
