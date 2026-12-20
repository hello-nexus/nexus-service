using System;
using System.Collections.Generic;
using System.Threading;
using Nexus.Service.Peripherals.Hid;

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
    private volatile bool _attached;
    private int _attachGeneration;
    private int _width;
    private int _height;
    private bool _disposed;
    private volatile bool _openAccessDenied;
    private volatile bool _openFailed;
    private readonly Func<long> _clock;
    private long _failingSinceMs;
    private long _lastFailureMs;
    private int _failedWrites;
    private bool _wroteSinceAttach;

    /// <summary>A run of pushes whose pipe transfers failed, at least this long with no success in between, ends the session like a gone pipe.</summary>
    internal const long FailingWritesReopenMs = 10_000;

    /// <summary>Failed pushes the run also needs, so one slow write across the window does not count as sustained.</summary>
    internal const int FailedWritesToReopen = 5;

    /// <summary>The run's newest failure must be this recent, and an idle gap this long before a push starts a new run; three transfer timeouts cover a driver that retries a timed-out write or waits on the hub lock.</summary>
    internal const long RecentFailureMs = 3L * BulkPipeLiveness.TransferTimeoutMs;

    public BulkPanelHub(IBulkPanelDriver driver, Func<long>? clock = null)
    {
        _driver = driver;
        _clock = clock ?? (() => Environment.TickCount64);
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

    public bool PipeGone { get { lock (_lock) { return _pipe?.IsGone ?? false; } } }

    /// <summary>True while pipe transfers keep failing, a stale handle some transports cannot see as gone; never for a driver that opts out.</summary>
    public bool WritesFailing
    {
        get
        {
            lock (_lock)
            {
                var now = _clock();
                return _attached && _driver.ReopenOnFailingWrites
                    && _failedWrites >= FailedWritesToReopen
                    && now - _failingSinceMs >= FailingWritesReopenMs
                    && now - _lastFailureMs <= RecentFailureMs;
            }
        }
    }

    /// <summary>True once a push succeeded since the panel was attached.</summary>
    public bool WroteSinceAttach { get { lock (_lock) { return _wroteSinceAttach; } } }

    /// <summary>OS error of the attached pipe's most recent failed write; 0 when none or nothing is attached.</summary>
    public int LastWriteError { get { lock (_lock) { return _pipe?.LastWriteError ?? 0; } } }

    /// <summary>The attached pipe's removal keys, read before a detach so a waiter can watch the same device afterwards.</summary>
    public IReadOnlyList<string> PipeRemovalKeys { get { lock (_lock) { return _pipe?.RemovalKeys ?? Array.Empty<string>(); } } }

    /// <summary>What the attached pipe recorded about its device at open, for the connect log; "" when it records nothing.</summary>
    public string PipeDiagnostics { get { lock (_lock) { return _pipe?.Diagnostics ?? ""; } } }

    /// <summary>Counts a failed push only when the pipe saw a failed transfer, so a driver refusing for its own reasons (a missed ack) never counts.</summary>
    private bool TrackWrite(long pushStartMs, int pipeFailuresBefore, bool ok)
    {
        if (ok)
        {
            _failedWrites = 0;
            _wroteSinceAttach = true;
        }
        else if (_pipe is not null && _pipe.WriteFailures != pipeFailuresBefore)
        {
            // The gap runs from the last failure's end to this push's start, so a slow failing push never splits the run.
            if (_failedWrites == 0 || pushStartMs - _lastFailureMs > RecentFailureMs)
            {
                _failedWrites = 0;
                _failingSinceMs = pushStartMs;
            }
            _failedWrites++;
            _lastFailureMs = _clock();
        }
        return ok;
    }

    /// <summary>
    /// Takes ownership of the pipes and runs the driver's handshake. Returns false when the
    /// panel is not usable, and disposes whatever it was handed so the caller never has to.
    /// </summary>
    public bool Attach(IBulkUsbPipe pipe, IHidDevice? hid)
    {
        lock (_lock)
        {
            DetachLocked();
            _pipe = pipe;
            _hid = hid;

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
            }
            return _attached;
        }
    }

    /// <summary>Re-runs the handshake on the open pipe for new geometry, without the release a detach sends; false detaches.</summary>
    public bool Renegotiate()
    {
        lock (_lock)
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
            var failures = _pipe.WriteFailures;
            var started = _clock();
            return TrackWrite(started, failures, _driver.SendFrame(_pipe, _hid, bgra));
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
            var failures = _pipe.WriteFailures;
            var started = _clock();
            return TrackWrite(started, failures, _driver.SendFrame(_pipe, _hid, bgra));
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
            if (!_attached || _pipe is null)
            {
                return false;
            }
            var failures = _pipe.WriteFailures;
            var started = _clock();
            return TrackWrite(started, failures, _driver.Resend(_pipe, _hid));
        }
    }

    public bool SetBrightness(int percent)
    {
        lock (_lock)
        {
            return _attached && _pipe is not null && _driver.SetBrightness(_pipe, _hid, percent);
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
        lock (_lock)
        {
            DetachLocked();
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
        _failedWrites = 0;
        _wroteSinceAttach = false;
        _openAccessDenied = false;
        _width = 0;
        _height = 0;
        _pipe?.Dispose();
        _pipe = null;
        _hid?.Dispose();
        _hid = null;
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
