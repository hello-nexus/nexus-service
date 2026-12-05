using System;
using System.Collections.Generic;

namespace Nexus.Service.Profiles.Sessions;

/// <summary>One entry of a token's group list: the group SID and its attribute flags.</summary>
public readonly record struct TokenGroup(string Sid, uint Attributes);

/// <summary>
/// Administrators membership read from a token's group list. Membership, not elevation: the token a service
/// gets for a UAC admin is the filtered one, where Administrators carries the deny-only attribute, so any
/// attribute value counts.
/// </summary>
public static class AdminGroupMembership
{
    public const string AdministratorsSid = "S-1-5-32-544";

    public static bool IsAdmin(IEnumerable<TokenGroup> groups)
    {
        foreach (var g in groups)
        {
            if (string.Equals(g.Sid, AdministratorsSid, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Entra ID accounts (S-1-12-1) have no resolvable group list from the local machine, so only their direct
    /// Administrators membership can be known.
    /// </summary>
    public static bool CanResolveIndirect(string accountSid) =>
        !accountSid.StartsWith("S-1-12-1-", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Account picker decision: a direct member of Administrators, or a member through a nested group when the
    /// indirect group list could be read. A null list (offline domain, Entra, lookup failure) falls back to the
    /// direct answer alone.
    /// </summary>
    public static bool IsAdmin(string accountSid, ISet<string> directMemberSids, IEnumerable<string>? indirectGroupSids)
    {
        if (directMemberSids.Contains(accountSid))
        {
            return true;
        }
        if (indirectGroupSids is null)
        {
            return false;
        }
        foreach (var sid in indirectGroupSids)
        {
            if (string.Equals(sid, AdministratorsSid, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
