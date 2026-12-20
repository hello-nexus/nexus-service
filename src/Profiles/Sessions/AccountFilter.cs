using System;

namespace Nexus.Service.Profiles.Sessions;

/// <summary>Which accounts the assignment picker may list: real people's logins, never built-in or service accounts.</summary>
public static class AccountFilter
{
    private static readonly string[] BuiltInNames = { "Guest", "DefaultAccount", "WDAGUtilityAccount" };

    // Local, domain and Microsoft accounts live under S-1-5-21; Entra ID accounts under S-1-12-1.
    private static bool IsAccountDomainSid(string sid) =>
        sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase)
        || sid.StartsWith("S-1-12-1-", StringComparison.OrdinalIgnoreCase);

    private static bool IsBuiltInRid(string sid)
    {
        var dash = sid.LastIndexOf('-');
        if (dash < 0 || !uint.TryParse(sid.AsSpan(dash + 1), out var rid) || !sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        // Guest, DefaultAccount, WDAGUtilityAccount
        return rid is 501 or 503 or 504;
    }

    public static bool IsListable(string sid, string name, bool disabled)
    {
        if (disabled || string.IsNullOrEmpty(sid) || string.IsNullOrWhiteSpace(name))
        {
            return false;
        }
        if (!IsAccountDomainSid(sid) || IsBuiltInRid(sid))
        {
            return false;
        }
        var bare = name;
        var slash = bare.LastIndexOf('\\');
        if (slash >= 0)
        {
            bare = bare[(slash + 1)..];
        }
        foreach (var b in BuiltInNames)
        {
            if (string.Equals(bare, b, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// A name that failed to resolve now (unreachable domain controller) keeps the name from the previous
    /// listing, so the account does not drop out of the picker. Only domain SIDs carry over: the machine's own
    /// accounts resolve without a domain controller, so a local lookup failure means the account is gone.
    /// </summary>
    public static string? NameOrPrevious(string? fresh, string sid, System.Collections.Generic.IEnumerable<AccountInfo> previous, string? localAccountDomain)
    {
        if (fresh is not null)
        {
            return fresh;
        }
        if (!sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) || localAccountDomain is null || IsInDomain(sid, localAccountDomain))
        {
            return null;
        }
        foreach (var a in previous)
        {
            if (string.Equals(a.UserId, sid, StringComparison.OrdinalIgnoreCase))
            {
                return a.Name;
            }
        }
        return null;
    }

    /// <summary>The SID without its trailing relative id: the account domain every account of one machine or domain shares.</summary>
    public static string? AccountDomainOf(string sid)
    {
        var dash = sid.LastIndexOf('-');
        return dash > 0 ? sid[..dash] : null;
    }

    private static bool IsInDomain(string sid, string domain) =>
        string.Equals(AccountDomainOf(sid), domain, StringComparison.OrdinalIgnoreCase);
}
