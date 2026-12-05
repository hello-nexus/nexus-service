#if WINDOWS
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Nexus.Service.Platform;

namespace Nexus.Service.Lifecycle;

[SupportedOSPlatform("windows")]
internal static partial class UserSessionReadiness
{
    private static readonly object s_logGate = new();
    private static readonly HashSet<(int Session, long Logon)> s_logged = new();

    /// <summary>
    /// Returns once the session's shell is up, at once for a session that did not just log on, and false on
    /// timeout or cancellation (the caller launches anyway on timeout, and re-checks its stop state either way).
    /// Logs at most once per logon.
    /// </summary>
    internal static async Task<bool> WaitForShellAsync(int sessionId, CancellationToken ct = default, Func<bool>? stopping = null)
    {
        var info = ReadLogon(sessionId);
        if (!ShouldWait(info is { } i ? LogonAge(i.Logon, i.Current) : null, RecentLogon))
        {
            return true;
        }
        var shell = ShellProcessName(ReadShellValue());
        var userinitSeen = false;
        bool Ready() => stopping?.Invoke() == true
            || ShellReady(ProcessInSession(shell, sessionId), ProcessInSession("userinit", sessionId), ref userinitSeen);
        if (Ready()) return true;

        var first = LogOnce(sessionId, info!.Value.Logon);
        if (first) ServiceLog.Info($"[session-ready] waiting for the shell ({shell}) in session {sessionId}");
        var ok = await WaitUntilAsync(Ready, ShellWait, ShellPoll, ct).ConfigureAwait(false);
        if (!ok && first && !ct.IsCancellationRequested)
        {
            ServiceLog.Warn($"[session-ready] no shell in session {sessionId} after {ShellWait.TotalSeconds:0}s; launching anyway");
        }
        return ok;
    }

    private static bool LogOnce(int sessionId, long logon)
    {
        lock (s_logGate)
        {
            if (s_logged.Count > 64) s_logged.Clear();
            return s_logged.Add((sessionId, logon));
        }
    }

    private static string? ReadShellValue()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon");
            return key?.GetValue("Shell") as string;
        }
        catch { return null; }
    }

    // WTSINFOW: eight 4-byte counters, WinStationName[32], Domain[17], UserName[21] (all WCHAR), then the
    // 8-aligned FILETIMEs ConnectTime, DisconnectTime, LastInputTime, LogonTime, CurrentTime.
    private const int WtsSessionInfo = 24;
    private const int LogonTimeOffset = 200;
    private const int CurrentTimeOffset = 208;
    private const int WtsInfoMinBytes = 216;

    private static (long Logon, long Current)? ReadLogon(int sessionId)
    {
        var buf = IntPtr.Zero;
        try
        {
            if (!WTSQuerySessionInformation(IntPtr.Zero, (uint)sessionId, WtsSessionInfo, out buf, out var bytes)
                || buf == IntPtr.Zero || bytes < WtsInfoMinBytes)
            {
                return null;
            }
            return (Marshal.ReadInt64(buf, LogonTimeOffset), Marshal.ReadInt64(buf, CurrentTimeOffset));
        }
        catch { return null; }
        finally { if (buf != IntPtr.Zero) WTSFreeMemory(buf); }
    }

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformation(
        IntPtr hServer, uint sessionId, int infoClass, out IntPtr ppBuffer, out uint pBytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);
}
#endif
