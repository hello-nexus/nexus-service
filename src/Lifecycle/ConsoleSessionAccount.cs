using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Nexus.Service.Profiles.Sessions;

namespace Nexus.Service.Lifecycle;

/// <summary>
/// The console session's SID, LSA account name and WTS user name, all read for
/// one session id. The token needs LocalSystem's SeTcbPrivilege; null without it.
/// </summary>
internal static class ConsoleSessionAccount
{
    [SupportedOSPlatform("windows")]
    internal static (string Sid, string? Name, string User)? TryResolve()
    {
        try
        {
            var sessionId = WTSGetActiveConsoleSessionId();
            if (sessionId == 0xFFFFFFFF || !WTSQueryUserToken(sessionId, out var raw) || raw == IntPtr.Zero)
            {
                return null;
            }
            using var token = new SafeAccessTokenHandle(raw);
            using var identity = new WindowsIdentity(token.DangerousGetHandle());
            if (identity.User is not { } sid)
            {
                return null;
            }
            string? name;
            try { name = identity.Name; }
            catch { name = null; }
            return (sid.Value, name, SessionUserName(sessionId));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The console user plus whether the token belongs to the Administrators group (deny-only counts, see <see cref="AdminGroupMembership"/>). Needs LocalSystem; null otherwise.</summary>
    [SupportedOSPlatform("windows")]
    internal static (string Sid, string DisplayName, bool IsAdmin)? TryResolveUser()
        => TryResolveUser(WTSGetActiveConsoleSessionId());

    /// <summary>The same for any session id, so each helper's own user can be told apart from the console user.</summary>
    [SupportedOSPlatform("windows")]
    internal static (string Sid, string DisplayName, bool IsAdmin)? TryResolveUser(uint sessionId)
    {
        try
        {
            if (sessionId == 0xFFFFFFFF || !WTSQueryUserToken(sessionId, out var raw) || raw == IntPtr.Zero)
            {
                return null;
            }
            using var token = new SafeAccessTokenHandle(raw);
            using var identity = new WindowsIdentity(token.DangerousGetHandle());
            if (identity.User is not { } sid)
            {
                return null;
            }
            var user = SessionUserName(sessionId);
            return (sid.Value, string.IsNullOrEmpty(user) ? sid.Value : user, AdminGroupMembership.IsAdmin(ReadGroups(token.DangerousGetHandle())));
        }
        catch
        {
            return null;
        }
    }

    private const int TokenGroupsClass = 2;

    [SupportedOSPlatform("windows")]
    private static List<TokenGroup> ReadGroups(IntPtr token)
    {
        var groups = new List<TokenGroup>();
        GetTokenInformation(token, TokenGroupsClass, IntPtr.Zero, 0, out var needed);
        if (needed <= 0)
        {
            return groups;
        }
        var buf = Marshal.AllocHGlobal(needed);
        try
        {
            if (!GetTokenInformation(token, TokenGroupsClass, buf, needed, out _))
            {
                return groups;
            }
            var count = Marshal.ReadInt32(buf);
            // TOKEN_GROUPS: a 4-byte count, padded to pointer alignment, then SID_AND_ATTRIBUTES entries (pointer + 4-byte attributes, padded).
            var first = IntPtr.Size;
            var stride = IntPtr.Size * 2;
            for (var i = 0; i < count; i++)
            {
                var entry = buf + first + i * stride;
                var sidPtr = Marshal.ReadIntPtr(entry);
                var attributes = (uint)Marshal.ReadInt32(entry + IntPtr.Size);
                groups.Add(new TokenGroup(new SecurityIdentifier(sidPtr).Value, attributes));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
        return groups;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returnLength);

    private const int WtsUserName = 5;
    private const int WtsDomainName = 7;

    /// <summary>The domain (the PC's own name for a local account) of the console session's user; empty when unavailable.</summary>
    [SupportedOSPlatform("windows")]
    internal static string ConsoleDomain()
    {
        var sessionId = WTSGetActiveConsoleSessionId();
        return sessionId == 0xFFFFFFFF ? string.Empty : SessionString(sessionId, WtsDomainName);
    }

    /// <summary>The console session's domain, only while that session's user is still <paramref name="user"/>; empty otherwise. User and domain are read for one session id.</summary>
    [SupportedOSPlatform("windows")]
    internal static string ConsoleDomainFor(string user)
    {
        var sessionId = WTSGetActiveConsoleSessionId();
        if (sessionId == 0xFFFFFFFF
            || !string.Equals(SessionUserName(sessionId), user, StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }
        return SessionString(sessionId, WtsDomainName);
    }

    private static string SessionUserName(uint sessionId) => SessionString(sessionId, WtsUserName);

    private static string SessionString(uint sessionId, int infoClass)
    {
        var buf = IntPtr.Zero;
        try
        {
            if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, infoClass, out buf, out _) || buf == IntPtr.Zero)
            {
                return string.Empty;
            }
            return Marshal.PtrToStringUni(buf) ?? string.Empty;
        }
        finally
        {
            if (buf != IntPtr.Zero) WTSFreeMemory(buf);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformation(
        IntPtr hServer, uint sessionId, int infoClass, out IntPtr ppBuffer, out uint pBytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);
}
