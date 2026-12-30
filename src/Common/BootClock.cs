using System;
using System.Runtime.InteropServices;

namespace Nexus.Service.Common;

/// <summary>Monotonic time since boot that keeps counting through suspend on every OS, unlike the Linux monotonic clock and the macOS absolute-time clock.</summary>
internal static partial class BootClock
{
    private const int LinuxClockBoottime = 7;

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public nint Seconds;
        public nint Nanoseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MachTimebase
    {
        public uint Numerator;
        public uint Denominator;
    }

    [LibraryImport("libc", EntryPoint = "clock_gettime")]
    private static partial int LinuxClockGetTime(int clockId, out Timespec ts);

    [LibraryImport("libSystem.dylib", EntryPoint = "mach_continuous_time")]
    private static partial ulong MachContinuousTime();

    [LibraryImport("libSystem.dylib", EntryPoint = "mach_absolute_time")]
    private static partial ulong MachAbsoluteTime();

    [LibraryImport("libSystem.dylib", EntryPoint = "mach_timebase_info")]
    private static partial int MachTimebaseInfo(out MachTimebase info);

    private static readonly Lazy<(uint Numerator, uint Denominator)> MacTimebase = new(ReadMacTimebase);

    private static (uint, uint) ReadMacTimebase() =>
        MachTimebaseInfo(out var info) == 0 && info.Numerator != 0 && info.Denominator != 0 ? (info.Numerator, info.Denominator) : (1, 1);

    // Probed once so a mid-run failure cannot switch the source and make readings jump.
    private static readonly bool LinuxBoottimeUsable = OperatingSystem.IsLinux() && LinuxClockGetTime(LinuxClockBoottime, out _) == 0;

    /// <summary>Nanoseconds since boot, suspend included.</summary>
    internal static long NowNanoseconds()
    {
        if (LinuxBoottimeUsable)
        {
            if (LinuxClockGetTime(LinuxClockBoottime, out var ts) == 0)
            {
                return (long)ts.Seconds * 1_000_000_000L + ts.Nanoseconds;
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            var (numerator, denominator) = MacTimebase.Value;
            return MachToNanoseconds(MachContinuousTime(), numerator, denominator);
        }
        // The Windows boot tick count includes sleep; it is also the source when the first native read fails.
        return Nexus.Service.Lifecycle.SystemUptime.BootElapsedMs * 1_000_000L;
    }

    /// <summary>
    /// Total time this Mac has spent asleep since boot: the continuous clock counts sleep, the absolute clock does not,
    /// so their difference only ever grows when the machine sleeps and ignores wall-clock changes. Zero off macOS.
    /// </summary>
    internal static long MacSleepNanoseconds()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return 0;
        }
        var (numerator, denominator) = MacTimebase.Value;
        var continuous = MachContinuousTime();
        var absolute = MachAbsoluteTime();
        return continuous > absolute ? MachToNanoseconds(continuous - absolute, numerator, denominator) : 0;
    }

    /// <summary>Mach ticks to nanoseconds through the timebase ratio, widened so the product cannot overflow.</summary>
    internal static long MachToNanoseconds(ulong ticks, uint numerator, uint denominator) =>
        (long)(((UInt128)ticks * numerator) / denominator);
}
