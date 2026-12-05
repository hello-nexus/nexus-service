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
public sealed class WindowsAccountDirectory : IAccountDirectory, IDisposable
{
    private const string ProfileListPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";
    private const int FilterNormalAccount = 2;
    private const int AccountDisabled = 0x2;
    private const int LgIncludeIndirect = 0x1;
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(15);

    // Requests never run LSA or NetAPI calls: a single background thread builds the snapshot, so a hung domain
    // controller stalls only that thread. A cold start waits briefly; only the picker listing also waits for a
    // stale rebuild. After the waits whatever exists is served, an empty list when nothing does.
    private static readonly TimeSpan ColdWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan NestedCacheFor = TimeSpan.FromMinutes(5);

    private readonly NestedAdminResolver _nested = new(NestedAdmin, NestedCacheFor);
    private readonly BackgroundSnapshot<IReadOnlyList<AccountInfo>> _snapshot;

    public WindowsAccountDirectory()
    {
        _snapshot = new BackgroundSnapshot<IReadOnlyList<AccountInfo>>(Build, CacheFor);
    }

    public void Dispose() => _snapshot.Dispose();

    public IReadOnlyList<AccountInfo> List() => _snapshot.Get(ColdWait, ColdWait) ?? Array.Empty<AccountInfo>();

    public IReadOnlyList<AccountInfo> ListCached() => _snapshot.Get(ColdWait) ?? Array.Empty<AccountInfo>();

    public AccountInfo? Find(string userId) =>
        ListCached().FirstOrDefault(a => ProfileAssignmentRules.SameUser(a.UserId, userId));

    // Admin flag is display-only: authorization reads the session token, so a missing nested answer only costs a label.
    // The direct-only list is published first so a cold start does not wait on the nested lookups.
    private IReadOnlyList<AccountInfo> Build(Action<IReadOnlyList<AccountInfo>> publishInterim)
    {
        var direct = AdministratorSids();
        var accounts = Enumerate(direct, _snapshot?.Current ?? Array.Empty<AccountInfo>());
        var candidates = accounts.Where(a => !a.IsAdmin && AdminGroupMembership.CanResolveIndirect(a.UserId)).ToList();
        publishInterim(WithNested(accounts, direct, _nested.Known(candidates.Select(a => a.UserId))));
        return WithNested(accounts, direct, _nested.Resolve(candidates.Select(a => (a.UserId, a.Name))));
    }

    private static IReadOnlyList<AccountInfo> WithNested(IReadOnlyList<AccountInfo> accounts, HashSet<string> direct, Dictionary<string, bool> nested) =>
        accounts.Select(a => a with { IsAdmin = AdminGroupMembership.IsAdmin(a.UserId, direct, nested) }).ToList();

    private static IReadOnlyList<AccountInfo> Enumerate(HashSet<string> admins, IReadOnlyList<AccountInfo> previous)
    {
        var bySid = new Dictionary<string, AccountInfo>(StringComparer.OrdinalIgnoreCase);
        string? localDomain = null;

        var disabledSids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, disabled) in LocalUsers())
        {
            var sid = TrySid(name);
            if (sid is null)
            {
                continue;
            }
            localDomain ??= sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) ? AccountFilter.AccountDomainOf(sid) : null;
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
                var name = AccountFilter.NameOrPrevious(TryName(sid), sid, previous, localDomain);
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
    private static bool? NestedAdmin(string accountSid, string name)
    {
        try
        {
            var adminGroup = AdministratorsGroupName();
            if (adminGroup is null)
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
