#if WINDOWS
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32;

namespace Nexus.Service.Profiles.Sessions;

/// <summary>
/// Logins an admin can assign a profile to: enabled local accounts, plus every account that has signed in
/// (Microsoft, domain and Entra accounts appear under ProfileList only after first sign-in).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsAccountDirectory : IAccountDirectory
{
    private const string ProfileListPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";
    private const int FilterNormalAccount = 2;
    private const int AccountDisabled = 0x2;
    private const int LgIncludeIndirect = 0x1;
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(15);

    // Display-only flag: authorization reads the session token, so a late or failed lookup only costs a label.
    private static readonly TimeSpan NestedBudget = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan NestedCacheFor = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private readonly NestedAdminLookup _nested = new(NestedAdmin, NestedCacheFor);
    private IReadOnlyList<AccountInfo>? _cache;
    private HashSet<string> _directAdmins = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _cachedAt;

    public IReadOnlyList<AccountInfo> List()
    {
        var accounts = Base(out var direct);
        var candidates = accounts.Where(a => !a.IsAdmin && AdminGroupMembership.CanResolveIndirect(a.UserId)).Select(a => a.UserId).ToList();
        if (candidates.Count == 0)
        {
            return accounts;
        }
        var nested = _nested.Resolve(candidates, NestedBudget);
        return accounts.Select(a => a with { IsAdmin = AdminGroupMembership.IsAdmin(a.UserId, direct, nested) }).ToList();
    }

    // Find needs only the identity, so it never waits on a nested lookup.
    public AccountInfo? Find(string userId) =>
        Base(out _).FirstOrDefault(a => ProfileAssignmentRules.SameUser(a.UserId, userId));

    private IReadOnlyList<AccountInfo> Base(out HashSet<string> direct)
    {
        lock (_gate)
        {
            if (_cache is null || DateTime.UtcNow - _cachedAt >= CacheFor)
            {
                _directAdmins = AdministratorSids();
                _cache = Enumerate(_directAdmins);
                _cachedAt = DateTime.UtcNow;
            }
            direct = _directAdmins;
            return _cache;
        }
    }

    private static IReadOnlyList<AccountInfo> Enumerate(HashSet<string> admins)
    {
        var bySid = new Dictionary<string, AccountInfo>(StringComparer.OrdinalIgnoreCase);

        var disabledSids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, disabled) in LocalUsers())
        {
            var sid = TrySid(name);
            if (sid is null)
            {
                continue;
            }
            if (disabled)
            {
                disabledSids.Add(sid);
            }
            if (AccountFilter.IsListable(sid, name, disabled))
            {
                bySid[sid] = Make(sid, name, admins);
            }
        }

        try
        {
            using var list = Registry.LocalMachine.OpenSubKey(ProfileListPath);
            foreach (var sid in list?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                // A disabled local account keeps its profile folder, so ProfileList must not bring it back.
                if (bySid.ContainsKey(sid) || disabledSids.Contains(sid))
                {
                    continue;
                }
                var name = TryName(sid);
                if (name is not null && AccountFilter.IsListable(sid, name, disabled: false))
                {
                    bySid[sid] = Make(sid, name, admins);
                }
            }
        }
        catch { /* the registry listing is best effort */ }

        return bySid.Values.OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static AccountInfo Make(string sid, string name, HashSet<string> admins)
    {
        var slash = name.LastIndexOf('\\');
        return new AccountInfo(sid, name, slash >= 0 ? name[(slash + 1)..] : name, admins.Contains(sid));
    }

    private static string? TrySid(string name)
    {
        try { return ((SecurityIdentifier)new NTAccount(name).Translate(typeof(SecurityIdentifier))).Value; }
        catch { return null; }
    }

    private static string? TryName(string sid)
    {
        try { return ((NTAccount)new SecurityIdentifier(sid).Translate(typeof(NTAccount))).Value; }
        catch { return null; }
    }

    private static HashSet<string> AdministratorSids()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var group = ((NTAccount)new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Translate(typeof(NTAccount))).Value;
            var groupName = group[(group.LastIndexOf('\\') + 1)..];
            var resume = IntPtr.Zero;
            if (NetLocalGroupGetMembers(null, groupName, 0, out var buf, -1, out var read, out _, ref resume) != 0)
            {
                return result;
            }
            try
            {
                for (var i = 0; i < read; i++)
                {
                    var sidPtr = Marshal.ReadIntPtr(buf + i * IntPtr.Size);
                    result.Add(new SecurityIdentifier(sidPtr).Value);
                }
            }
            finally { NetApiBufferFree(buf); }
        }
        catch { /* admin flags stay false when the group cannot be read */ }
        return result;
    }

    // Whether the account is in Administrators through nested groups; null when the account or its domain
    // controller cannot be queried.
    private static bool? NestedAdmin(string accountSid)
    {
        try
        {
            var name = TryName(accountSid);
            var adminGroup = AdministratorsGroupName();
            if (name is null || adminGroup is null)
            {
                return null;
            }
            if (NetUserGetLocalGroups(null, name, 0, LgIncludeIndirect, out var buf, -1, out var read, out _) != 0)
            {
                return null;
            }
            try
            {
                for (var i = 0; i < read; i++)
                {
                    var group = Marshal.PtrToStringUni(Marshal.ReadIntPtr(buf + i * IntPtr.Size));
                    if (string.Equals(group, adminGroup, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                return false;
            }
            finally { NetApiBufferFree(buf); }
        }
        catch { return null; }
    }

    private static string? AdministratorsGroupName()
    {
        var group = TryName(AdminGroupMembership.AdministratorsSid);
        return group is null ? null : group[(group.LastIndexOf('\\') + 1)..];
    }

    private static List<(string Name, bool Disabled)> LocalUsers()
    {
        var users = new List<(string, bool)>();
        var resume = 0;
        if (NetUserEnum(null, 1, FilterNormalAccount, out var buf, -1, out var read, out _, ref resume) != 0)
        {
            return users;
        }
        try
        {
            // USER_INFO_1: name, password, password_age + priv (one pointer slot), home_dir, comment, flags (one pointer slot), script_path.
            var size = IntPtr.Size * 7;
            for (var i = 0; i < read; i++)
            {
                var entry = buf + i * size;
                var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(entry));
                var flags = Marshal.ReadInt32(entry + IntPtr.Size * 5);
                if (!string.IsNullOrEmpty(name))
                {
                    users.Add((name, (flags & AccountDisabled) != 0));
                }
            }
        }
        finally { NetApiBufferFree(buf); }
        return users;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserEnum(string? serverName, int level, int filter, out IntPtr buffer, int prefMaxLength, out int entriesRead, out int totalEntries, ref int resumeHandle);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupGetMembers(string? serverName, string groupName, int level, out IntPtr buffer, int prefMaxLength, out int entriesRead, out int totalEntries, ref IntPtr resumeHandle);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserGetLocalGroups(string? serverName, string userName, int level, int flags, out IntPtr buffer, int prefMaxLength, out int entriesRead, out int totalEntries);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);
}
#endif
