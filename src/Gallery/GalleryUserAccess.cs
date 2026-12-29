using System;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Nexus.Service.Gallery;

/// <summary>
/// Executes gallery filesystem checks and opens under the requesting user's OS
/// security context rather than LocalSystem (Windows) or root (Linux) (audit H4).
///
/// - Windows LocalSystem service: obtains the user's WTS session token via
///   <c>WTSQueryUserToken</c>, verifies its SID matches <c>ownerUserId</c> when
///   specified, and runs the delegate inside <c>WindowsIdentity.RunImpersonated</c>.
///   Fails closed with <see cref="UnauthorizedAccessException"/> if no matching
///   user session token is available.
/// - Linux root daemon: drops euid/egid to the adopted graphical session user via
///   <c>LinuxSession.RunAsSessionUser</c> (fails closed if no session is adopted).
/// - macOS / non-privileged user service / dev runs: already execute as the user.
/// </summary>
public static class GalleryUserAccess
{
    /// <summary>Test seam to simulate user-context execution or denial in unit tests.</summary>
    internal static Func<string?, int?, Func<object?>, object?>? TestRunner { get; set; }

    public static T RunAsUser<T>(string? ownerUserId, int? sessionId, Func<T> action)
    {
        if (TestRunner is { } runner)
        {
            return (T)runner(ownerUserId, sessionId, () => action())!;
        }

#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            return RunAsWindowsUser(ownerUserId, sessionId, action);
        }
#elif LINUX
        if (OperatingSystem.IsLinux())
        {
            return Nexus.Service.Platform.Linux.LinuxSession.RunAsSessionUser(action);
        }
#endif
        return action();
    }

    /// <summary>Test seam replacing <see cref="UserPicturesFolder"/>.</summary>
    internal static Func<string?>? TestPicturesFolder { get; set; }

    /// <summary>Pictures folder of the thread's user (call inside <see cref="RunAsUser"/>); null when unknown.</summary>
    public static string? UserPicturesFolder()
    {
        if (TestPicturesFolder is { } seam)
        {
            return seam();
        }
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            // Explicit token: a null one may resolve LocalSystem's profile instead of the impersonated user's.
            using var identity = WindowsIdentity.GetCurrent();
            var folderId = FolderIdPictures;
            if (SHGetKnownFolderPath(ref folderId, KfFlagDontVerify, identity.AccessToken.DangerousGetHandle(), out var pathPtr) != 0)
            {
                Marshal.FreeCoTaskMem(pathPtr);
                return null;
            }
            try
            {
                var path = Marshal.PtrToStringUni(pathPtr);
                return string.IsNullOrEmpty(path) ? null : path;
            }
            finally
            {
                Marshal.FreeCoTaskMem(pathPtr);
            }
        }
#endif
        var fallback = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures, Environment.SpecialFolderOption.DoNotVerify);
        return string.IsNullOrEmpty(fallback) ? null : fallback;
    }

#if WINDOWS
    private const int TokenUserClass = 1;
    private const uint KfFlagDontVerify = 0x00004000;
    private static readonly Guid FolderIdPictures = new("33E28130-4E1E-4676-835A-98395C3BC3BB");

    private static T RunAsWindowsUser<T>(string? ownerUserId, int? sessionId, Func<T> action)
    {
        using var current = WindowsIdentity.GetCurrent();
        if (!current.IsSystem)
        {
            // Interactive dev/test run: already running with the user's own token.
            return action();
        }

        // LocalSystem service: NEVER read gallery files as SYSTEM. Impersonate
        // the requesting/owning interactive user's token.
        var targetSession = ResolveWindowsSessionId(ownerUserId, sessionId);
        if (targetSession <= 0)
        {
            throw new UnauthorizedAccessException("No interactive user session available to read gallery files.");
        }

        if (!WTSQueryUserToken((uint)targetSession, out var rawToken) || rawToken == IntPtr.Zero)
        {
            throw new UnauthorizedAccessException($"Could not obtain user token for session {targetSession}.");
        }

        using var safeToken = new SafeAccessTokenHandle(rawToken);
        if (!string.IsNullOrWhiteSpace(ownerUserId))
        {
            if (!TryGetTokenSid(rawToken, out var tokenSid)
                || !string.Equals(tokenSid, ownerUserId, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException("Session user SID does not match gallery source owner.");
            }
        }

        return WindowsIdentity.RunImpersonated(safeToken, action);
    }

    private static int ResolveWindowsSessionId(string? ownerUserId, int? requestedSessionId)
    {
        if (requestedSessionId is int req && req > 0)
        {
            return req;
        }

        var console = (int)WTSGetActiveConsoleSessionId();
        if (console > 0 && console != -1)
        {
            if (string.IsNullOrWhiteSpace(ownerUserId))
                return console;

            if (WTSQueryUserToken((uint)console, out var probe) && probe != IntPtr.Zero)
            {
                try
                {
                    if (TryGetTokenSid(probe, out var sid)
                        && string.Equals(sid, ownerUserId, StringComparison.OrdinalIgnoreCase))
                    {
                        return console;
                    }
                }
                finally
                {
                    CloseHandle(probe);
                }
            }
        }

        // Fallback: enumerate active WTS sessions for one matching ownerUserId.
        if (!string.IsNullOrWhiteSpace(ownerUserId)
            && WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out var pSessions, out var count))
        {
            try
            {
                var entrySize = Marshal.SizeOf<WTS_SESSION_INFO>();
                for (int i = 0; i < count; i++)
                {
                    var info = Marshal.PtrToStructure<WTS_SESSION_INFO>(pSessions + i * entrySize);
                    if (info.SessionId == 0) continue;
                    if (WTSQueryUserToken(info.SessionId, out var tok) && tok != IntPtr.Zero)
                    {
                        try
                        {
                            if (TryGetTokenSid(tok, out var sid)
                                && string.Equals(sid, ownerUserId, StringComparison.OrdinalIgnoreCase))
                            {
                                return (int)info.SessionId;
                            }
                        }
                        finally
                        {
                            CloseHandle(tok);
                        }
                    }
                }
            }
            finally
            {
                WTSFreeMemory(pSessions);
            }
        }

        return -1;
    }

    private static bool TryGetTokenSid(IntPtr hToken, out string sid)
    {
        sid = "";
        GetTokenInformation(hToken, TokenUserClass, IntPtr.Zero, 0, out var needed);
        if (needed <= 0) return false;
        var buf = Marshal.AllocHGlobal(needed);
        try
        {
            if (!GetTokenInformation(hToken, TokenUserClass, buf, needed, out _))
                return false;
            var sidPtr = Marshal.ReadIntPtr(buf, 0);
            if (!ConvertSidToStringSidW(sidPtr, out var strPtr) || strPtr == IntPtr.Zero)
                return false;
            try
            {
                sid = Marshal.PtrToStringUni(strPtr) ?? "";
                return sid.Length > 0;
            }
            finally
            {
                LocalFree(strPtr);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WTS_SESSION_INFO
    {
        public uint SessionId;
        public IntPtr pWinStationName;
        public int State;
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr phToken);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSEnumerateSessionsW(
        IntPtr hServer, int reserved, int version, out IntPtr ppSessionInfo, out int pCount);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr stringSid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
#endif
}
