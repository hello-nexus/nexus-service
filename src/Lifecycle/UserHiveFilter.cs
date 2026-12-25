using System;
using System.Collections.Generic;
using System.Linq;

namespace Nexus.Service.Lifecycle;

/// <summary>Pure selection of real user hives for the uninstall's per-user cleanup.</summary>
internal static class UserHiveFilter
{
    /// <summary>
    /// True for a local, domain or Entra account SID. Excludes the built-in service SIDs,
    /// .DEFAULT and the "_Classes" hive that sits beside each loaded user hive.
    /// </summary>
    public static bool IsUserSid(string? name)
        => !string.IsNullOrEmpty(name)
            && (name.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("S-1-12-1-", StringComparison.OrdinalIgnoreCase))
            && !name.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase);

    /// <summary>User SIDs of the loaded hives under HKEY_USERS.</summary>
    public static List<string> LoadedUserSids(IEnumerable<string> usersSubKeyNames)
        => usersSubKeyNames.Where(IsUserSid).ToList();

    /// <summary>ProfileList user SIDs whose hive is not loaded, so they need a temporary load.</summary>
    public static List<string> UnloadedUserSids(IEnumerable<string> profileListSids, IEnumerable<string> usersSubKeyNames)
    {
        var loaded = new HashSet<string>(LoadedUserSids(usersSubKeyNames), StringComparer.OrdinalIgnoreCase);
        return profileListSids.Where(IsUserSid).Where(s => !loaded.Contains(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>ERROR_ACCESS_DENIED or ERROR_SHARING_VIOLATION from RegUnLoadKey: a handle on the hive is still open, so a short retry can succeed.</summary>
    public static bool IsHiveBusy(int win32Error) => win32Error is 5 or 32;
}
