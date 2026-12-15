using System;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace Nexus.Service.Peripherals.Hid;

public enum HidIoOp : byte
{
    Write = 1,
    Read = 2,
    SetFeature = 3,
    GetFeature = 4,
    SetOutputReport = 5,
    GetInputReport = 6,
}

public enum HidIoPhase : byte
{
    CompletedSync = 1,
    CompletedAsync = 2,
    ImmediateError = 3,
    OverlappedError = 4,
    TimeoutCancelled = 5,
    CompletedDuringCancel = 6,
    WaitFailed = 7,
    GateClosed = 8,
}

public readonly struct HidIoTraceEntry
{
    public long TimestampUs { get; init; }
    public int ThreadId { get; init; }
    public long HandleGeneration { get; init; }
    public HidIoOp Op { get; init; }
    public HidIoPhase Phase { get; init; }
    public byte ReportId { get; init; }
    public byte CommandByte { get; init; }
    public int LogicalLength { get; init; }
    public int ApiBufferLength { get; init; }
    public int TransferredBytes { get; init; }
    public int Win32Error { get; init; }
}

/// <summary>
/// Optional diagnostic hook implemented by HID transports that keep a low-overhead
/// in-memory I/O ring buffer for post-mortem logging on fatal Win32 errors (31/995).
/// </summary>
public interface IHidDiagnosticTrace
{
    long HandleGeneration { get; }
    string FormatRecentIoTrace(int maxEntries = 24);
}

/// <summary>
/// Fixed-capacity, allocation-free circular buffer of recent HID I/O operations.
/// Designed to run silently on the hot frame path and dump microsecond-resolution
/// history only when a rate-limited failure log fires.
/// </summary>
public sealed class HidIoTraceRing
{
    private readonly HidIoTraceEntry[] _entries;
    private readonly object _sync = new();
    private int _writeIndex;
    private int _count;

    public HidIoTraceRing(int capacity = 128)
    {
        if (capacity < 4)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }
        _entries = new HidIoTraceEntry[capacity];
    }

    public int Count
    {
        get { lock (_sync) { return _count; } }
    }

    public void Record(in HidIoTraceEntry entry)
    {
        lock (_sync)
        {
            _entries[_writeIndex] = entry;
            _writeIndex = (_writeIndex + 1) % _entries.Length;
            if (_count < _entries.Length)
            {
                _count++;
            }
        }
    }

    public HidIoTraceEntry[] Snapshot(int maxEntries = 128)
    {
        lock (_sync)
        {
            int take = Math.Min(Math.Max(maxEntries, 0), _count);
            if (take == 0)
            {
                return Array.Empty<HidIoTraceEntry>();
            }
            var result = new HidIoTraceEntry[take];
            int start = (_writeIndex - take + _entries.Length) % _entries.Length;
            for (int i = 0; i < take; i++)
            {
                result[i] = _entries[(start + i) % _entries.Length];
            }
            return result;
        }
    }

    public string FormatRecent(int maxEntries = 24)
    {
        var items = Snapshot(maxEntries);
        if (items.Length == 0)
        {
            return "(empty)";
        }
        long baseUs = items[0].TimestampUs;
        var sb = new StringBuilder(items.Length * 72);
        for (int i = 0; i < items.Length; i++)
        {
            ref readonly var e = ref items[i];
            if (i > 0)
            {
                sb.Append(" | ");
            }
            sb.Append('+').Append(e.TimestampUs - baseUs).Append("us ")
              .Append("g").Append(e.HandleGeneration)
              .Append(" t").Append(e.ThreadId).Append(' ')
              .Append(e.Op).Append('[').Append(e.Phase).Append(']')
              .Append(" r=").Append(e.ReportId.ToString("X2"))
              .Append('/').Append(e.CommandByte.ToString("X2"))
              .Append(" len=").Append(e.LogicalLength).Append('/').Append(e.ApiBufferLength)
              .Append(" xfer=").Append(e.TransferredBytes);
            if (e.Win32Error != 0)
            {
                sb.Append(" err=").Append(e.Win32Error);
            }
        }
        return sb.ToString();
    }

    public static long NowUs() =>
        (long)(Stopwatch.GetTimestamp() * (1_000_000.0 / Stopwatch.Frequency));
}
