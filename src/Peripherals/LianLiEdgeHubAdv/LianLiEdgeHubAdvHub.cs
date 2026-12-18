using System;
using System.Threading;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.LianLiEdgeHubAdv;

/// <summary>
/// Read-only HID poller for the Lian Li EDGE Hub ADV. Opens shared so L-Connect can poll
/// concurrently, accepts any well-formed reply, and publishes readings via a volatile snapshot.
/// </summary>
public sealed class LianLiEdgeHubAdvHub : IDisposable
{
    public const int DefaultPollIntervalMs = 1000;
    public const int DefaultAbsentCheckIntervalMs = 2000;
    public const int DefaultReadTimeoutMs = 250;
    public const int DefaultStaleAfterMs = 10_000;
    public const int DefaultMaxBackoffMs = 30_000;
    public const int ReopenAfterConsecutiveTimeouts = 5;

    private const int MaxPreDrainReads = 8;
    private const int MaxPostWriteReads = 4;

    private enum DiagnosticState
    {
        None,
        NoMatch,
        OpenFailed,
        WriteRejected,
        Timeout,
        Healthy,
    }

    private sealed record Snapshot(LianLiEdgeHubAdvReading Reading, long UpdatedAtMs);

    private readonly IHidEnumerator _hid;
    private readonly HardwarePresence _presence;
    private readonly Func<long> _nowMs;
    private readonly int _pollIntervalMs;
    private readonly int _absentCheckIntervalMs;
    private readonly int _readTimeoutMs;
    private readonly int _staleAfterMs;
    private readonly int _maxBackoffMs;
    private readonly byte[] _pollReport = LianLiEdgeHubAdvProtocol.BuildHidOutputReport();
    private readonly byte[] _readBuffer = new byte[LianLiEdgeHubAdvProtocol.WindowsReportLength];

    private readonly object _handleLock = new();
    private IHidDevice? _device;
    private Snapshot? _snapshot;
    private int _ioFailures;
    private int _consecutiveTimeouts;
    private DiagnosticState _diagState;
    private int _lastLoggedWriteError;
    private volatile bool _disposed;

    public LianLiEdgeHubAdvHub(
        IHidEnumerator hid,
        HardwarePresence presence,
        Func<long>? nowMs = null,
        int pollIntervalMs = DefaultPollIntervalMs,
        int absentCheckIntervalMs = DefaultAbsentCheckIntervalMs,
        int readTimeoutMs = DefaultReadTimeoutMs,
        int staleAfterMs = DefaultStaleAfterMs,
        int maxBackoffMs = DefaultMaxBackoffMs)
    {
        _hid = hid;
        _presence = presence;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        _pollIntervalMs = pollIntervalMs;
        _absentCheckIntervalMs = absentCheckIntervalMs;
        _readTimeoutMs = readTimeoutMs;
        _staleAfterMs = staleAfterMs;
        _maxBackoffMs = maxBackoffMs;
    }

    public bool IsConnected => Volatile.Read(ref _device) is not null;

    public LianLiEdgeHubAdvReading? CurrentReading
    {
        get
        {
            var snap = Volatile.Read(ref _snapshot);
            if (snap is null)
            {
                return null;
            }
            return _nowMs() - snap.UpdatedAtMs <= _staleAfterMs ? snap.Reading : null;
        }
    }

    /// <summary>Closes any open handle and clears cached readings without disposing the hub.</summary>
    public void Disconnect()
    {
        CloseHandle();
        Volatile.Write(ref _snapshot, null);
        _ioFailures = 0;
        _consecutiveTimeouts = 0;
        _diagState = DiagnosticState.None;
    }

    /// <summary>Runs one poll cycle and returns the delay until the next cycle.</summary>
    public TimeSpan PollOnce()
    {
        if (_disposed)
        {
            return TimeSpan.FromMilliseconds(_absentCheckIntervalMs);
        }

        if (!_presence.UsbPresent(LianLiEdgeHubAdvProtocol.VendorId, LianLiEdgeHubAdvProtocol.ProductId))
        {
            Disconnect();
            return TimeSpan.FromMilliseconds(_absentCheckIntervalMs);
        }

        if (_device is null && !TryOpen())
        {
            _ioFailures++;
            return BackoffDelay(_ioFailures);
        }

        var dev = _device;
        if (dev is null || _disposed)
        {
            CloseHandle();
            return TimeSpan.FromMilliseconds(_absentCheckIntervalMs);
        }

        var gotValid = false;
        LianLiEdgeHubAdvReading latest = default;

        // Drain replies already queued (e.g. from L-Connect's concurrent polls) without waiting.
        for (var i = 0; i < MaxPreDrainReads; i++)
        {
            var n = SafeRead(dev, timeoutMs: 0);
            if (n < 0)
            {
                HandleIoFailure();
                return BackoffDelay(_ioFailures);
            }
            if (n == 0)
            {
                break;
            }
            if (LianLiEdgeHubAdvProtocol.TryParseReport(_readBuffer.AsSpan(0, n), out var parsed))
            {
                latest = parsed;
                gotValid = true;
            }
        }

        if (!SafeWrite(dev, _pollReport))
        {
            LogWriteRejected(dev.LastWriteError);
            HandleIoFailure();
            return BackoffDelay(_ioFailures);
        }

        for (var i = 0; i < MaxPostWriteReads; i++)
        {
            var timeout = (i == 0 || !gotValid) ? _readTimeoutMs : 0;
            var n = SafeRead(dev, timeout);
            if (n < 0)
            {
                HandleIoFailure();
                return BackoffDelay(_ioFailures);
            }
            if (n == 0)
            {
                break;
            }
            if (LianLiEdgeHubAdvProtocol.TryParseReport(_readBuffer.AsSpan(0, n), out var parsed))
            {
                latest = parsed;
                gotValid = true;
            }
        }

        if (gotValid)
        {
            Volatile.Write(ref _snapshot, new Snapshot(latest, _nowMs()));
            _consecutiveTimeouts = 0;
            _ioFailures = 0;
            LogHealthy(latest);
            return TimeSpan.FromMilliseconds(_pollIntervalMs);
        }

        LogTimeout();
        _consecutiveTimeouts++;
        if (_consecutiveTimeouts >= ReopenAfterConsecutiveTimeouts)
        {
            CloseHandle();
            _consecutiveTimeouts = 0;
        }
        return BackoffDelay(_consecutiveTimeouts > 0 ? _consecutiveTimeouts : 1);
    }

    public void Dispose()
    {
        IHidDevice? dev;
        lock (_handleLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            dev = Interlocked.Exchange(ref _device, null);
        }
        if (dev is not null)
        {
            try { dev.Dispose(); }
            catch { /* teardown */ }
        }
        Volatile.Write(ref _snapshot, null);
    }

    private bool TryOpen()
    {
        try
        {
            var devices = _hid.Find(LianLiEdgeHubAdvProtocol.VendorId, LianLiEdgeHubAdvProtocol.ProductId);
            HidDeviceInfo? match = null;
            foreach (var info in devices)
            {
                if (!LianLiEdgeHubAdvProtocol.IsSupported(info.VendorId, info.ProductId))
                {
                    continue;
                }
                if (info.UsagePage != 0 &&
                    (info.UsagePage != LianLiEdgeHubAdvProtocol.UsagePage || info.Usage != LianLiEdgeHubAdvProtocol.Usage))
                {
                    continue;
                }
                match = info;
                break;
            }

            if (match is null)
            {
                LogState(DiagnosticState.NoMatch, "[edge-hub-adv] USB present but no matching HID interface found");
                return false;
            }

            // OpenQuiet avoids per-reopen Info log spam when writes fail repeatedly.
            var opened = _hid.OpenQuiet(match.Path, forInput: true);
            if (opened is null)
            {
                LogState(DiagnosticState.OpenFailed, "[edge-hub-adv] failed to open HID interface");
                return false;
            }

            bool disposeImmediately;
            lock (_handleLock)
            {
                disposeImmediately = _disposed;
                if (!disposeImmediately)
                {
                    Volatile.Write(ref _device, opened);
                }
            }
            if (disposeImmediately)
            {
                try { opened.Dispose(); }
                catch { /* teardown */ }
                return false;
            }

            _consecutiveTimeouts = 0;
            return true;
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[edge-hub-adv] HID open failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private int SafeRead(IHidDevice dev, int timeoutMs)
    {
        try
        {
            return dev.Read(_readBuffer, timeoutMs);
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[edge-hub-adv] HID read failed: {ex.GetType().Name}: {ex.Message}");
            return -1;
        }
    }

    private static bool SafeWrite(IHidDevice dev, ReadOnlySpan<byte> report)
    {
        try
        {
            return dev.Write(report);
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[edge-hub-adv] HID write failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private void HandleIoFailure()
    {
        CloseHandle();
        _ioFailures++;
    }

    private void CloseHandle()
    {
        var dev = Interlocked.Exchange(ref _device, null);
        if (dev is not null)
        {
            try { dev.Dispose(); }
            catch { /* teardown */ }
        }
    }

    private TimeSpan BackoffDelay(int failures)
    {
        var shift = Math.Clamp(failures, 1, 5);
        var ms = Math.Min(_maxBackoffMs, _pollIntervalMs * (1 << shift));
        return TimeSpan.FromMilliseconds(Math.Max(_pollIntervalMs, ms));
    }

    private void LogState(DiagnosticState state, string message)
    {
        if (_diagState == state)
        {
            return;
        }
        _diagState = state;
        ServiceLog.Warn(message);
    }

    private void LogWriteRejected(int error)
    {
        if (_diagState == DiagnosticState.WriteRejected && _lastLoggedWriteError == error)
        {
            return;
        }
        _diagState = DiagnosticState.WriteRejected;
        _lastLoggedWriteError = error;
        ServiceLog.Warn($"[edge-hub-adv] poll write failed (err={error})");
    }

    private void LogTimeout()
    {
        LogState(DiagnosticState.Timeout, "[edge-hub-adv] poll unanswered (timeout)");
    }

    private void LogHealthy(LianLiEdgeHubAdvReading reading)
    {
        if (_diagState == DiagnosticState.Healthy)
        {
            return;
        }
        _diagState = DiagnosticState.Healthy;
        ServiceLog.Info($"[edge-hub-adv] reading temperatures ({reading.Temp1C:F1} C, {reading.Temp2C:F1} C)");
    }
}
