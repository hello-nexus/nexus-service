using System;
using System.Threading;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.LianLiEdgeHubAdv;

/// <summary>
/// Read-only HID poller for the Lian Li EDGE Hub ADV. Opens the handle shared so L-Connect can
/// poll concurrently, accepts any well-formed 0x01 0x01 reply, backs off on timeouts/disconnects,
/// and publishes readings lock-free via a volatile snapshot.
/// </summary>
public sealed class LianLiEdgeHubAdvHub : IDisposable
{
    public const int DefaultPollIntervalMs = 1000;
    public const int DefaultAbsentCheckIntervalMs = 2000;
    public const int DefaultReadTimeoutMs = 250;
    public const int DefaultStaleAfterMs = 10_000;
    public const int DefaultMaxBackoffMs = 5000;
    public const int ReopenAfterConsecutiveTimeouts = 5;

    private const int MaxPreDrainReads = 8;
    private const int MaxPostWriteReads = 4;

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

    private IHidDevice? _device;
    private Snapshot? _snapshot;
    private int _openFailures;
    private int _consecutiveTimeouts;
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

    /// <summary>Latest valid temperature reading if fresh within the staleness window, else null.</summary>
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

    /// <summary>
    /// Runs one poll cycle (presence check, shared open if needed, poll write, bounded read/drain)
    /// and returns the delay before the next cycle. Never throws on I/O errors.
    /// </summary>
    public TimeSpan PollOnce()
    {
        if (_disposed)
        {
            return TimeSpan.FromMilliseconds(_absentCheckIntervalMs);
        }

        if (!_presence.UsbPresent(LianLiEdgeHubAdvProtocol.VendorId, LianLiEdgeHubAdvProtocol.ProductId))
        {
            CloseHandle();
            Volatile.Write(ref _snapshot, null);
            _openFailures = 0;
            _consecutiveTimeouts = 0;
            return TimeSpan.FromMilliseconds(_absentCheckIntervalMs);
        }

        if (_device is null && !TryOpen())
        {
            _openFailures++;
            return BackoffDelay(_openFailures);
        }

        var dev = _device!;
        var gotValid = false;
        LianLiEdgeHubAdvReading latest = default;

        // Drain replies already queued (e.g. from L-Connect's concurrent polls) without waiting.
        for (var i = 0; i < MaxPreDrainReads; i++)
        {
            var n = SafeRead(dev, timeoutMs: 0);
            if (n < 0)
            {
                HandleIoFailure();
                return BackoffDelay(_openFailures);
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

        // Read-only protocol: the 0x01 poll report is the only write ever sent.
        if (!SafeWrite(dev, _pollReport))
        {
            HandleIoFailure();
            return BackoffDelay(_openFailures);
        }

        for (var i = 0; i < MaxPostWriteReads; i++)
        {
            // Wait up to _readTimeoutMs until we have a reply, then drain any extra queued reply with 0 ms.
            var timeout = (i == 0 || !gotValid) ? _readTimeoutMs : 0;
            var n = SafeRead(dev, timeout);
            if (n < 0)
            {
                HandleIoFailure();
                return BackoffDelay(_openFailures);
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
            _openFailures = 0;
            return TimeSpan.FromMilliseconds(_pollIntervalMs);
        }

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
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        CloseHandle();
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
                return false;
            }

            var opened = _hid.Open(match.Path, forInput: true);
            if (opened is null)
            {
                return false;
            }

            Volatile.Write(ref _device, opened);
            _openFailures = 0;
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
        _openFailures++;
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
        var shift = Math.Clamp(failures, 1, 3);
        var ms = Math.Min(_maxBackoffMs, _pollIntervalMs * (1 << shift));
        return TimeSpan.FromMilliseconds(Math.Max(_pollIntervalMs, ms));
    }
}
