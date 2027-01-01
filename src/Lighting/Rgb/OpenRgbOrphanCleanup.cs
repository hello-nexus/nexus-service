using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Nexus.Service.Platform;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>
/// Cross-platform orphan detection for Nexus-owned OpenRGB-headless processes.
/// Avoids indiscriminate name-only matching on macOS/Windows and 15-character
/// /proc/pid/comm truncation on Linux, and verifies ownership (bundled path or
/// Nexus config dir) so a user's separate OpenRGB install is never stopped.
/// </summary>
internal static class OpenRgbOrphanCleanup
{
    private const string DeletedSuffix = " (deleted)";

    internal static void Cleanup(string expectedExePath, string expectedConfigDir)
    {
        try
        {
            var pids = FindOrphanPids(expectedExePath, expectedConfigDir);
            foreach (var pid in pids)
            {
                KillOrphanPid(pid);
            }
        }
        catch { }
    }

    internal static bool IsOpenRgbHeadlessFileName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var clean = StripLinuxDeletedSuffix(path);
        var sep = clean.LastIndexOfAny(new[] { '/', '\\' });
        var name = sep >= 0 ? clean[(sep + 1)..] : clean;
        return name.Equals("OpenRGB-headless", StringComparison.OrdinalIgnoreCase)
            || name.Equals("OpenRGB-headless.exe", StringComparison.OrdinalIgnoreCase);
    }

    internal static string StripLinuxDeletedSuffix(string path)
        => path.EndsWith(DeletedSuffix, StringComparison.Ordinal)
            ? path[..^DeletedSuffix.Length]
            : path;

    internal static bool IsNexusOwnedOpenRgbProcess(
        string? candidateExePath,
        IReadOnlyList<string>? candidateArgs,
        string expectedExePath,
        string expectedConfigDir,
        bool ignoreCase)
    {
        if (string.IsNullOrWhiteSpace(candidateExePath))
            return false;

        var cleanExe = StripLinuxDeletedSuffix(candidateExePath);
        if (!IsOpenRgbHeadlessFileName(cleanExe))
            return false;

        var cmp = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.IsNullOrWhiteSpace(expectedExePath))
        {
            var normCandidate = NormalizePathForComparison(cleanExe);
            var normExpected = NormalizePathForComparison(expectedExePath);
            if (string.Equals(normCandidate, normExpected, cmp))
                return true;
        }

        if (candidateArgs is not null && !string.IsNullOrWhiteSpace(expectedConfigDir))
        {
            var argConfig = TryGetConfigArg(candidateArgs);
            if (!string.IsNullOrWhiteSpace(argConfig))
            {
                var normArgConfig = NormalizePathForComparison(argConfig);
                var normExpectedConfig = NormalizePathForComparison(expectedConfigDir);
                if (string.Equals(normArgConfig, normExpectedConfig, cmp)
                    || string.Equals(normArgConfig, OpenRgbStuckRunConfig.DirFor(normExpectedConfig), cmp))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static string? TryGetConfigArg(IReadOnlyList<string> args)
    {
        for (int i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--config", StringComparison.Ordinal) && i + 1 < args.Count)
                return args[i + 1];
            if (arg.StartsWith("--config=", StringComparison.Ordinal))
                return arg["--config=".Length..];
        }
        return null;
    }

    internal static IReadOnlyList<string> ParseLinuxCmdline(ReadOnlySpan<byte> raw)
    {
        var result = new List<string>();
        int start = 0;
        for (int i = 0; i <= raw.Length; i++)
        {
            if (i == raw.Length || raw[i] == 0)
            {
                if (i > start)
                    result.Add(Encoding.UTF8.GetString(raw[start..i]));
                start = i + 1;
            }
        }
        return result;
    }

    /// <summary>
    /// Parses a macOS KERN_PROCARGS2 buffer: int32 argc, NUL-terminated exec_path,
    /// zero or more NUL padding bytes, then argc NUL-terminated argv strings.
    /// </summary>
    internal static IReadOnlyList<string>? ParseMacProcArgs2(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < sizeof(int))
            return null;

        var argc = MemoryMarshal.Read<int>(raw);
        if (argc <= 0 || argc > 1024)
            return null;

        int pos = sizeof(int);
        // Skip exec_path up to its terminating NUL.
        while (pos < raw.Length && raw[pos] != 0) pos++;
        // Skip NUL alignment padding between exec_path and argv[0].
        while (pos < raw.Length && raw[pos] == 0) pos++;

        var args = new List<string>(argc);
        while (args.Count < argc && pos < raw.Length)
        {
            int start = pos;
            while (pos < raw.Length && raw[pos] != 0) pos++;
            args.Add(Encoding.UTF8.GetString(raw[start..pos]));
            pos++;
        }
        return args;
    }

    /// <summary>
    /// Scans a Linux /proc root without relying on /proc/pid/comm (which truncates
    /// 16-char "openrgb-headless" to "openrgb-headles").
    /// </summary>
    internal static List<int> FindLinuxOrphanPids(
        string procRoot,
        string expectedExePath,
        string expectedConfigDir,
        int selfPid)
    {
        var matches = new List<int>();
        if (!Directory.Exists(procRoot))
            return matches;

        foreach (var procDir in Directory.EnumerateDirectories(procRoot))
        {
            var dirName = Path.GetFileName(procDir);
            if (!int.TryParse(dirName, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)
                || pid <= 0
                || pid == selfPid)
            {
                continue;
            }

            string? exeTarget = null;
            try
            {
                exeTarget = File.ResolveLinkTarget(Path.Combine(procDir, "exe"), returnFinalTarget: false)?.FullName;
            }
            catch { }

            if (!IsOpenRgbHeadlessFileName(exeTarget))
                continue;

            IReadOnlyList<string>? args = null;
            try
            {
                var cmdlinePath = Path.Combine(procDir, "cmdline");
                if (File.Exists(cmdlinePath))
                    args = ParseLinuxCmdline(File.ReadAllBytes(cmdlinePath));
            }
            catch { }

            if (IsNexusOwnedOpenRgbProcess(exeTarget, args, expectedExePath, expectedConfigDir, ignoreCase: false))
                matches.Add(pid);
        }

        return matches;
    }

    internal static string NormalizePathForComparison(string path)
    {
        var trimmed = path.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return string.Empty;

        // Preserve synthetic Windows paths (e.g. unit tests running off-Windows).
        if (!OperatingSystem.IsWindows() && IsWindowsDriveOrUncPath(trimmed))
            return trimmed.Replace('/', '\\').TrimEnd('\\');

        string resolved;
        if (!OperatingSystem.IsWindows())
        {
            resolved = ResolveUnixCanonicalPath(trimmed);
        }
        else
        {
            try { resolved = Path.GetFullPath(trimmed); }
            catch { resolved = trimmed; }
        }

        return Path.TrimEndingDirectorySeparator(resolved);
    }

    private static bool IsWindowsDriveOrUncPath(string path)
        => (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/'))
            || path.StartsWith(@"\\", StringComparison.Ordinal);

    private static string ResolveUnixCanonicalPath(string path)
    {
#if MACOS || LINUX
        if (TryRealpath(path) is { } direct)
            return direct;

        // Canonicalize the deepest existing ancestor so symlinked roots like
        // /var -> /private/var or Contents/MacOS/openrgb -> ../Resources/openrgb
        // still match when the leaf was deleted or has not been created yet.
        try
        {
            var tail = new Stack<string>();
            var current = Path.GetFullPath(path);
            while (!string.IsNullOrEmpty(current))
            {
                if (TryRealpath(current) is { } resolved)
                {
                    while (tail.Count > 0)
                        resolved = Path.Combine(resolved, tail.Pop());
                    return resolved;
                }
                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
                    break;
                tail.Push(Path.GetFileName(current));
                current = parent;
            }
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
#else
        try { return Path.GetFullPath(path); }
        catch { return path; }
#endif
    }

    private static List<int> FindOrphanPids(string expectedExePath, string expectedConfigDir)
    {
        var selfPid = Environment.ProcessId;
#if MACOS
        if (OperatingSystem.IsMacOS())
            return FindMacOrphanPids(expectedExePath, expectedConfigDir, selfPid);
#elif LINUX
        if (OperatingSystem.IsLinux())
            return FindLinuxOrphanPids("/proc", expectedExePath, expectedConfigDir, selfPid);
#elif WINDOWS
        if (OperatingSystem.IsWindows())
            return FindWindowsOrphanPids(expectedExePath, expectedConfigDir, selfPid);
#endif
        return new List<int>();
    }

    private static void KillOrphanPid(int pid)
    {
        Process? proc = null;
        try
        {
            proc = Process.GetProcessById(pid);
            proc.Kill(entireProcessTree: true);
            if (proc.WaitForExit(1000))
            {
                ServiceLog.Info($"[openrgb-proc] killed orphan PID {pid}");
                SmbusMutexReclaimer.Reclaim("after orphan kill");
            }
            else
            {
                ServiceLog.Warn($"[openrgb-proc] orphan PID {pid} still alive 1s after kill");
            }
        }
        catch (ArgumentException)
        {
            // Already exited between enumeration and kill.
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[openrgb-proc] orphan PID {pid} kill failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            proc?.Dispose();
        }
    }

#if MACOS
    private const uint ProcUidOnly = 4;
    private const int CtlKern = 1;
    private const int KernProcArgs2 = 49;

    private static unsafe List<int> FindMacOrphanPids(string expectedExePath, string expectedConfigDir, int selfPid)
    {
        var matches = new List<int>();
        var myUid = geteuid();
        var bytesNeeded = proc_listpids(ProcUidOnly, myUid, IntPtr.Zero, 0);
        if (bytesNeeded <= 0)
            return matches;

        var capacity = (bytesNeeded / sizeof(int)) + 64;
        var pids = new int[capacity];
        int actualBytes;
        fixed (int* pPids = pids)
        {
            actualBytes = proc_listpids(ProcUidOnly, myUid, (IntPtr)pPids, capacity * sizeof(int));
        }
        if (actualBytes <= 0)
            return matches;

        var count = actualBytes / sizeof(int);
        var pathBuf = new byte[4096];
        for (int i = 0; i < count; i++)
        {
            var pid = pids[i];
            if (pid <= 0 || pid == selfPid)
                continue;

            string? exePath = null;
            fixed (byte* pPath = pathBuf)
            {
                var pathLen = proc_pidpath(pid, (IntPtr)pPath, (uint)pathBuf.Length);
                if (pathLen > 0)
                    exePath = Encoding.UTF8.GetString(pathBuf, 0, pathLen);
            }

            if (!IsOpenRgbHeadlessFileName(exePath))
                continue;

            var args = TryReadMacProcessArgs(pid);
            if (IsNexusOwnedOpenRgbProcess(exePath, args, expectedExePath, expectedConfigDir, ignoreCase: true))
                matches.Add(pid);
        }

        return matches;
    }

    internal static unsafe IReadOnlyList<string>? TryReadMacProcessArgs(int pid)
    {
        int* mib = stackalloc int[3];
        mib[0] = CtlKern;
        mib[1] = KernProcArgs2;
        mib[2] = pid;

        nuint size = 0;
        if (sysctl((IntPtr)mib, 3, IntPtr.Zero, ref size, IntPtr.Zero, 0) != 0 || size == 0 || size > 1024 * 1024)
            return null;

        var buf = new byte[(int)size];
        fixed (byte* pBuf = buf)
        {
            if (sysctl((IntPtr)mib, 3, (IntPtr)pBuf, ref size, IntPtr.Zero, 0) != 0 || size == 0)
                return null;
        }
        return ParseMacProcArgs2(buf.AsSpan(0, (int)size));
    }

    [DllImport("libproc.dylib")]
    private static extern int proc_listpids(uint type, uint typeinfo, IntPtr buffer, int buffersize);

    [DllImport("libproc.dylib")]
    private static extern int proc_pidpath(int pid, IntPtr buffer, uint buffersize);

    [DllImport("libc")]
    private static extern uint geteuid();

    [DllImport("libc")]
    private static extern int sysctl(IntPtr name, uint namelen, IntPtr oldp, ref nuint oldlenp, IntPtr newp, nuint newlen);
#endif

#if MACOS || LINUX
    private static string? TryRealpath(string path)
    {
        var ptr = realpath(path, IntPtr.Zero);
        if (ptr == IntPtr.Zero)
            return null;
        try
        {
            var resolved = Marshal.PtrToStringUTF8(ptr);
            return string.IsNullOrEmpty(resolved) ? null : resolved;
        }
        finally
        {
            free(ptr);
        }
    }

    [DllImport("libc")]
    private static extern IntPtr realpath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr resolvedPath);

    [DllImport("libc")]
    private static extern void free(IntPtr ptr);
#endif

#if WINDOWS
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private static List<int> FindWindowsOrphanPids(string expectedExePath, string expectedConfigDir, int selfPid)
    {
        var matches = new List<int>();
        foreach (var proc in Process.GetProcessesByName("OpenRGB-headless"))
        {
            try
            {
                var pid = proc.Id;
                if (pid <= 0 || pid == selfPid)
                    continue;
                var (exePath, args) = TryGetWindowsProcessPathAndArgs((uint)pid);
                if (IsNexusOwnedOpenRgbProcess(exePath, args, expectedExePath, expectedConfigDir, ignoreCase: true))
                    matches.Add(pid);
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }
        return matches;
    }

    private static (string? ExePath, IReadOnlyList<string>? Args) TryGetWindowsProcessPathAndArgs(uint pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
            return (null, null);
        try
        {
            var buf = new char[1024];
            uint len = (uint)buf.Length;
            var exePath = QueryFullProcessImageNameW(handle, 0, buf, ref len) && len > 0
                ? new string(buf, 0, (int)len)
                : null;
            return (exePath, TryReadWindowsCommandLineArgs(handle));
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>Reads another process's command line (ProcessCommandLineInformation, Windows 8.1+) and splits it the way the C runtime does.</summary>
    internal static IReadOnlyList<string>? TryReadWindowsCommandLineArgs(IntPtr processHandle)
    {
        NtQueryInformationProcess(processHandle, ProcessCommandLineInformation, IntPtr.Zero, 0, out var needed);
        if (needed <= 0 || needed > 1 << 20)
            return null;
        var buffer = Marshal.AllocHGlobal(needed);
        try
        {
            if (NtQueryInformationProcess(processHandle, ProcessCommandLineInformation, buffer, needed, out _) != 0)
                return null;
            // UNICODE_STRING: ushort Length (bytes), ushort MaximumLength, pointer-aligned PWSTR Buffer.
            var byteLength = (ushort)Marshal.ReadInt16(buffer);
            var text = Marshal.ReadIntPtr(buffer, IntPtr.Size);
            if (byteLength == 0 || text == IntPtr.Zero)
                return null;
            return SplitWindowsCommandLine(Marshal.PtrToStringUni(text, byteLength / 2));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    internal static IReadOnlyList<string>? SplitWindowsCommandLine(string commandLine)
    {
        var argv = CommandLineToArgvW(commandLine, out var count);
        if (argv == IntPtr.Zero)
            return null;
        try
        {
            var args = new List<string>(count);
            for (var i = 0; i < count; i++)
                args.Add(Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)) ?? string.Empty);
            return args;
        }
        finally
        {
            LocalFree(argv);
        }
    }

    private const int ProcessCommandLineInformation = 60;

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr processHandle, int processInformationClass, IntPtr processInformation, int processInformationLength, out int returnLength);

    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CommandLineToArgvW(string lpCmdLine, out int pNumArgs);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
#endif
}
