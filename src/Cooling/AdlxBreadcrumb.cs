using System;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Threading;

namespace Nexus.Service.Cooling;

/// <summary>Snapshot read from the previous run's memory-mapped ADLX breadcrumb file.</summary>
internal readonly record struct AdlxBreadcrumbSnapshot(
    string Operation,
    bool LhmGpuPollInFlight,
    long TimestampUtcMs,
    bool Active,
    ulong BootHash = 0);

/// <summary>
/// Per-call ADLX crash breadcrumb backed by a memory-mapped file.
/// Writes are plain memory stores into the mapped page (no per-call file I/O syscalls) so
/// an uncatchable native abort leaves the exact sub-operation, LHM GPU poll state,
/// and UTC timestamp in the OS page cache for the next startup.
/// Only static operation names, a boolean flag, a boot hash, and a UTC timestamp are stored
/// (no tokens, user names, paths, or personal data).
/// </summary>
internal static unsafe class AdlxBreadcrumb
{
    internal const string FileName = "adlx-breadcrumb.bin";

    private const int FileSize = 256;
    private const uint Magic = 0x42444C58; // "XLDB"
    private const uint Version = 1;

    private const int MagicOffset = 0;
    private const int VersionOffset = 4;
    private const int TimestampOffset = 8;
    private const int LhmInFlightOffset = 16;
    private const int ActiveOffset = 20;
    private const int OpLengthOffset = 24;
    private const int OpOffset = 28;
    private const int MaxOpBytes = 128;
    private const int BootHashOffset = 160; // 8-byte aligned for ARM64 Volatile.Write<ulong>

    private static readonly object MapLock = new();
    private static string? _mappedDir;
    private static ulong _mappedBootHash;
    private static MemoryMappedFile? _mmf;
    private static MemoryMappedViewAccessor? _view;
    private static byte* _ptr;
    private static int _lhmInFlight;

    /// <summary>Maps <see cref="FileName"/> under <paramref name="dir"/> for subsequent zero-syscall writes.</summary>
    internal static void Configure(string dir, string? boot = null)
    {
        if (string.IsNullOrWhiteSpace(dir))
        {
            return;
        }
        var bootHash = ComputeBootHash(boot);
        lock (MapLock)
        {
            if (string.Equals(_mappedDir, dir, StringComparison.Ordinal) && _ptr is not null)
            {
                if (_mappedBootHash != bootHash)
                {
                    _mappedBootHash = bootHash;
                    Volatile.Write(ref *(ulong*)(_ptr + BootHashOffset), bootHash);
                }
                return;
            }
            DisposeLocked();
            FileStream? stream = null;
            try
            {
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, FileName);
                stream = new FileStream(
                    path,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length != FileSize)
                {
                    stream.SetLength(FileSize);
                }
                _mmf = MemoryMappedFile.CreateFromFile(
                    stream,
                    mapName: null,
                    capacity: FileSize,
                    access: MemoryMappedFileAccess.ReadWrite,
                    inheritability: HandleInheritability.None,
                    leaveOpen: false);
                stream = null; // owned by _mmf now
                _view = _mmf.CreateViewAccessor(0, FileSize, MemoryMappedFileAccess.ReadWrite);
                byte* raw = null;
                _view.SafeMemoryMappedViewHandle.AcquirePointer(ref raw);
                _ptr = raw + _view.PointerOffset;
                _mappedDir = dir;
                _mappedBootHash = bootHash;

                // Initialize header and clear stale Active flag from any earlier run.
                new Span<byte>(_ptr, FileSize).Clear();
                Volatile.Write(ref *(uint*)(_ptr + MagicOffset), Magic);
                Volatile.Write(ref *(uint*)(_ptr + VersionOffset), Version);
                Volatile.Write(ref *(int*)(_ptr + LhmInFlightOffset), Volatile.Read(ref _lhmInFlight));
                Volatile.Write(ref *(int*)(_ptr + ActiveOffset), 0);
                Volatile.Write(ref *(ulong*)(_ptr + BootHashOffset), bootHash);
            }
            catch (Exception)
            {
                stream?.Dispose();
                DisposeLocked();
            }
        }
    }

    internal static void EnterScope(string? operation, long? nowUtcMs = null)
    {
        lock (MapLock)
        {
            if (_ptr is null)
            {
                return;
            }
            Volatile.Write(ref *(int*)(_ptr + ActiveOffset), 1);
            if (!string.IsNullOrEmpty(operation))
            {
                WriteOpLocked(operation, nowUtcMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            }
            else
            {
                Volatile.Write(ref *(long*)(_ptr + TimestampOffset), nowUtcMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            }
        }
    }

    internal static void WriteOp(string operation, long? nowUtcMs = null)
    {
        if (string.IsNullOrEmpty(operation))
        {
            return;
        }
        lock (MapLock)
        {
            if (_ptr is null)
            {
                return;
            }
            WriteOpLocked(operation, nowUtcMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
    }

    internal static void ExitScope()
    {
        lock (MapLock)
        {
            if (_ptr is null)
            {
                return;
            }
            Volatile.Write(ref *(int*)(_ptr + ActiveOffset), 0);
        }
    }

    internal static void SetLhmGpuPollInFlight(bool inFlight)
    {
        var value = inFlight ? 1 : 0;
        Volatile.Write(ref _lhmInFlight, value);
        lock (MapLock)
        {
            if (_ptr is not null)
            {
                Volatile.Write(ref *(int*)(_ptr + LhmInFlightOffset), value);
            }
        }
    }

    /// <summary>Reads the breadcrumb file written by a previous run, or null when missing or invalid.</summary>
    internal static AdlxBreadcrumbSnapshot? TryRead(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
        {
            return null;
        }
        try
        {
            var path = Path.Combine(dir, FileName);
            if (!File.Exists(path))
            {
                return null;
            }
            var buffer = new byte[FileSize];
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var read = 0;
                while (read < FileSize)
                {
                    var n = stream.Read(buffer, read, FileSize - read);
                    if (n <= 0)
                    {
                        break;
                    }
                    read += n;
                }
                if (read < OpOffset)
                {
                    return null;
                }
            }
            return Parse(buffer);
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static AdlxBreadcrumbSnapshot? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < OpOffset)
        {
            return null;
        }
        var magic = BitConverter.ToUInt32(data.Slice(MagicOffset, 4));
        var version = BitConverter.ToUInt32(data.Slice(VersionOffset, 4));
        if (magic != Magic || version != Version)
        {
            return null;
        }
        var timestampUtcMs = BitConverter.ToInt64(data.Slice(TimestampOffset, 8));
        var lhmInFlight = BitConverter.ToInt32(data.Slice(LhmInFlightOffset, 4)) != 0;
        var active = BitConverter.ToInt32(data.Slice(ActiveOffset, 4)) != 0;
        var opLen = BitConverter.ToInt32(data.Slice(OpLengthOffset, 4));
        if (opLen < 0 || opLen > MaxOpBytes || OpOffset + opLen > data.Length)
        {
            return null;
        }
        var op = opLen > 0 ? Encoding.UTF8.GetString(data.Slice(OpOffset, opLen)) : "";
        var bootHash = data.Length >= BootHashOffset + 8
            ? BitConverter.ToUInt64(data.Slice(BootHashOffset, 8))
            : 0UL;
        return new AdlxBreadcrumbSnapshot(op, lhmInFlight, timestampUtcMs, active, bootHash);
    }

    internal static ulong ComputeBootHash(string? boot)
    {
        if (string.IsNullOrEmpty(boot))
        {
            return 0;
        }
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offsetBasis;
        foreach (var ch in boot)
        {
            hash ^= ch;
            hash *= prime;
        }
        return hash == 0 ? 1UL : hash;
    }

    internal static string FormatAge(long ageMs)
    {
        if (ageMs < 0)
        {
            ageMs = 0;
        }
        if (ageMs < 1_000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{ageMs}ms");
        }
        var totalSeconds = ageMs / 1_000;
        if (totalSeconds < 60)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{totalSeconds}s");
        }
        var minutes = totalSeconds / 60;
        var seconds = totalSeconds % 60;
        if (minutes < 60)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{minutes}m{seconds:D2}s");
        }
        var hours = minutes / 60;
        var remMinutes = minutes % 60;
        return string.Create(CultureInfo.InvariantCulture, $"{hours}h{remMinutes:D2}m");
    }

    /// <summary>Unmaps and disposes the active view; used by tests and clean teardown.</summary>
    internal static void Reset()
    {
        lock (MapLock)
        {
            DisposeLocked();
            Volatile.Write(ref _lhmInFlight, 0);
        }
    }

    private static void WriteOpLocked(string operation, long timestampUtcMs)
    {
        Span<byte> encoded = stackalloc byte[MaxOpBytes];
        var len = EncodeTruncatedUtf8(operation, encoded);
        encoded[..len].CopyTo(new Span<byte>(_ptr + OpOffset, MaxOpBytes));
        Volatile.Write(ref *(int*)(_ptr + OpLengthOffset), len);
        Volatile.Write(ref *(long*)(_ptr + TimestampOffset), timestampUtcMs);
    }

    private static int EncodeTruncatedUtf8(string value, Span<byte> destination)
    {
        var maxChars = Math.Min(value.Length, destination.Length);
        while (maxChars > 0)
        {
            var span = value.AsSpan(0, maxChars);
            if (Encoding.UTF8.GetByteCount(span) <= destination.Length)
            {
                return Encoding.UTF8.GetBytes(span, destination);
            }
            maxChars--;
        }
        return 0;
    }

    private static void DisposeLocked()
    {
        if (_view is not null)
        {
            if (_ptr is not null)
            {
                _view.SafeMemoryMappedViewHandle.ReleasePointer();
                _ptr = null;
            }
            _view.Dispose();
            _view = null;
        }
        _mmf?.Dispose();
        _mmf = null;
        _mappedDir = null;
        _mappedBootHash = 0;
    }
}
