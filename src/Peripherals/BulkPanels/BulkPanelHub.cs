using System;
using System.Threading;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.BulkPanels;

/// <summary>
/// Holds the open pipes for one bulk-pipe panel and serialises frame pushes onto its
/// driver. One instance per <see cref="IBulkPanelDriver"/>; the worker attaches and
/// detaches it as the panel comes and goes.
/// </summary>
public sealed class BulkPanelHub : IDisposable
{
    private readonly object _lock = new();
    private readonly IBulkPanelDriver _driver;

    private IBulkUsbPipe? _pipe;
    private IHidDevice? _hid;
    private volatile string? _serial;
    private volatile bool _attached;
    private int _attachGeneration;
    private int _width;
    private int _height;
    private bool _disposed;
    private volatile bool _openAccessDenied;
    private volatile bool _openFailed;

    public BulkPanelHub(IBulkPanelDriver driver)
    {
        _driver = driver;
    }

    public IBulkPanelDriver Driver => _driver;

    /// <summary>Held by the one thread reading the IN pipe; a second reader would split reports.</summary>
    internal SemaphoreSlim InputReaderGate { get; } = new(1, 1);

    private int _inputReadersWaiting;

    /// <summary>Readers blocked at <see cref="InputReaderGate"/>.</summary>
    internal int InputReadersWaiting => Volatile.Read(ref _inputReadersWaiting);

    internal void WaitForInputReader(CancellationToken ct)
    {
        Interlocked.Increment(ref _inputReadersWaiting);
        try
        {
            InputReaderGate.Wait(ct);
        }
        finally
        {
            Interlocked.Decrement(ref _inputReadersWaiting);
        }
    }

    public bool IsConnected => _attached;

    /// <summary>Raised outside the hub lock after <see cref="IsConnected"/> or <see cref="IsRemoved"/> flips.</summary>
    public event Action? ConnectionChanged;

    private int _removed;

    /// <summary>The device left enumeration; a detach the service makes for a reboot or reopen leaves this false.</summary>
    public bool IsRemoved => Volatile.Read(ref _removed) == 1;

    public void SetRemoved(bool removed)
    {
        // No hub lock: a hung frame write holds it.
        int value = removed ? 1 : 0;
        if (Interlocked.Exchange(ref _removed, value) != value)
        {
            RaiseConnectionChanged();
        }
    }

    private void RaiseConnectionChanged()
    {
        try
        {
            ConnectionChanged?.Invoke();
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[{_driver.HandlerId}] connection change handler threw: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Monotonically incremented on each successful attach so loops can detect a detach/re-attach that completes between ticks.</summary>
    public int AttachGeneration => Volatile.Read(ref _attachGeneration);

    /// <summary>True while the last open of a present panel failed because the OS denied access.</summary>
    public bool OpenAccessDenied => _openAccessDenied;

    public void SetOpenAccessDenied(bool denied) => _openAccessDenied = denied;

    private volatile string? _openAccessHolder;

    /// <summary>Conflict app id likely holding the device after a denied open; diagnostic only, null when unknown.</summary>
    public string? OpenAccessHolder => _openAccessHolder;

    public void SetOpenAccessHolder(string? appId) => _openAccessHolder = appId;

    /// <summary>True once an open of the present panel was attempted and failed, until it opens or Nexus Control or the panel goes away.</summary>
    public bool OpenFailed => _openFailed;

    public void SetOpenFailed(bool failed) => _openFailed = failed;

    /// <summary>Panel width the driver negotiated, or 0 while nothing is attached.</summary>
    public int Width { get { lock (_lock) { return _width; } } }

    public int Height { get { lock (_lock) { return _height; } } }

    /// <summary>Bytes in one captured BGRA frame at the attached panel's size.</summary>
    public int FrameBytes { get { lock (_lock) { return _width * _height * 4; } } }

    /// <summary>USB product id of the attached panel, or 0 while nothing is attached or the transport does not report one.</summary>
    public int ProductId
    {
        get
        {
            lock (_lock)
            {
                var pid = _pipe?.ProductId ?? 0;
                return pid != 0 ? pid : _hid?.ProductId ?? 0;
            }
        }
    }

    public string? Serial { get { lock (_lock) { return _hid?.Serial; } } }

    /// <summary>The key the streamed panel is stored under: fixed for a one-per-PC panel, else its USB serial. Lock-free so RF ticks do not block on USB I/O.</summary>
    public string StreamSerial => _driver.SingleUnitPerPc ? _driver.HandlerId : _serial ?? _driver.HandlerId;

    public bool PipeGone { get { lock (_lock) { return _pipe?.IsGone ?? false; } } }

    /// <summary>
    /// Takes ownership of the pipes and runs the driver's handshake. Returns false when the
    /// panel is not usable, and disposes whatever it was handed so the caller never has to.
    /// </summary>
    public bool Attach(IBulkUsbPipe pipe, IHidDevice? hid) => NotifyingFlip(() => AttachLocked(pipe, hid));

    private bool NotifyingFlip(Func<bool> change)
    {
        bool was = false;
        bool now = false;
        try
        {
            lock (_lock)
            {
                was = _attached;
                try
                {
                    return change();
                }
                finally
                {
                    now = _attached;
                }
            }
        }
        finally
        {
            if (was != now)
            {
                RaiseConnectionChanged();
            }
        }
    }

    private bool AttachLocked(IBulkUsbPipe pipe, IHidDevice? hid)
    {
        DetachLocked();
        _pipe = pipe;
        _hid = hid;
        _serial = hid?.Serial;

        var geometry = _driver.Connect(pipe, hid);
        if (geometry is null)
        {
            DetachLocked();
            return false;
        }
        (_width, _height) = geometry.Value;
        _attached = _width > 0 && _height > 0;
        if (!_attached)
        {
            DetachLocked();
        }
        else
        {
            Interlocked.Increment(ref _attachGeneration);
            Volatile.Write(ref _removed, 0);
        }
        return _attached;
    }

    /// <summary>Re-runs the handshake on the open pipe for new geometry, without the release a detach sends; false detaches.</summary>
    public bool Renegotiate() => NotifyingFlip(RenegotiateLocked);

    private bool RenegotiateLocked()
    {
        if (!_attached || _pipe is null)
        {
            return false;
        }
        var geometry = _driver.Connect(_pipe, _hid);
        if (geometry is not { Width: > 0, Height: > 0 })
        {
            DetachLocked();
            return false;
        }
        (_width, _height) = geometry.Value;
        return true;
    }

    /// <summary>Pushes a frame rendered at the given size; false once the panel runs another geometry.</summary>
    public bool SendFrame(ReadOnlySpan<byte> bgra, int width, int height)
    {
        lock (_lock)
        {
            if (!_attached || _pipe is null || _width != width || _height != height)
            {
                return false;
            }
            return _driver.SendFrame(_pipe, _hid, bgra);
        }
    }

    public bool SendFrame(ReadOnlySpan<byte> bgra)
    {
        lock (_lock)
        {
            if (!_attached || _pipe is null)
            {
                return false;
            }
            return _driver.SendFrame(_pipe, _hid, bgra);
        }
    }

    /// <summary>Reads the panel's IN pipe without holding up frame pushes. -1 when nothing is attached.</summary>
    public int ReadInput(Span<byte> buffer, int timeoutMs)
    {
        IBulkUsbPipe? pipe;
        lock (_lock)
        {
            pipe = _attached ? _pipe : null;
        }
        return pipe?.Read(buffer, timeoutMs) ?? -1;
    }

    public bool Resend()
    {
        lock (_lock)
        {
            return _attached && _pipe is not null && _driver.Resend(_pipe, _hid);
        }
    }

    public bool SetBrightness(int percent)
    {
        lock (_lock)
        {
            return _attached && _pipe is not null && _driver.SetBrightness(_pipe, _hid, percent);
        }
    }

    /// <summary>A frame or command is on the pipe right now. Never waits for it.</summary>
    public bool IsWriting
    {
        get
        {
            if (!Monitor.TryEnter(_lock)) return true;
            Monitor.Exit(_lock);
            return false;
        }
    }

    /// <summary>Runs <paramref name="exchange"/> on the open pipe between frames; <paramref name="fallback"/> while nothing is attached.</summary>
    public T Exchange<T>(Func<IBulkUsbPipe, T> exchange, T fallback)
    {
        lock (_lock)
        {
            return _attached && _pipe is not null ? exchange(_pipe) : fallback;
        }
    }

    public void Detach()
    {
        bool was;
        lock (_lock)
        {
            was = _attached;
            DetachLocked();
        }
        if (was)
        {
            RaiseConnectionChanged();
        }
    }

    private void DetachLocked()
    {
        if (_pipe is not null)
        {
            try { _driver.Disconnect(_pipe, _hid); }
            catch { /* the panel is usually already gone */ }
        }
        _attached = false;
        _openAccessDenied = false;
        _width = 0;
        _height = 0;
        _pipe?.Dispose();
        _pipe = null;
        _hid?.Dispose();
        _hid = null;
        _serial = null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            DetachLocked();
        }
    }
}
