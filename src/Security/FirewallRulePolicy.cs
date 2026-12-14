namespace Nexus.Service.Security;

/// <summary>
/// Cross-platform Windows Firewall rule profile policy. Kept outside the
/// <c>#if WINDOWS</c> installer so the rule-matching and repair logic can be
/// unit-tested on every build host.
/// </summary>
public static class FirewallRulePolicy
{
    public const string RuleName = "NexusService";

    /// <summary>
    /// Allowed firewall profiles for LAN traffic. The Public profile is
    /// excluded so untrusted networks (coffee shops, hotels, airports) cannot
    /// reach the local service; off-LAN phone access uses the E2E-encrypted
    /// cloud relay.
    /// </summary>
    public const string AllowedProfiles = "private,domain";

    /// <summary>
    /// True when a Windows Firewall registry rule string names
    /// <see cref="RuleName"/> (parsed as <c>|</c>-delimited <c>Key=Value</c>
    /// tokens so trailing pipes are not required).
    /// </summary>
    public static bool IsNexusRule(string? ruleData)
    {
        if (string.IsNullOrEmpty(ruleData))
            return false;
        foreach (var token in ruleData.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = token.IndexOf('=');
            if (eq <= 0)
                continue;
            var key = token.AsSpan(0, eq);
            var val = token.AsSpan(eq + 1);
            if (key.Equals("Name", StringComparison.OrdinalIgnoreCase)
                && val.Equals(RuleName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// True when an active inbound <c>Action=Allow</c> Windows Firewall rule for
    /// <see cref="RuleName"/> still permits the Public profile - either
    /// explicitly (<c>Profile=Public</c>) or implicitly by omitting any
    /// <c>Profile=</c> clause (Windows omits the field when a rule applies to
    /// all three profiles). Never flags <c>Action=Block</c> or inactive rules so
    /// administrator overrides are preserved.
    /// </summary>
    public static bool NeedsProfileRepair(string? ruleData)
    {
        if (string.IsNullOrEmpty(ruleData))
            return false;

        var isNexus = false;
        var isAllow = false;
        var isActive = false;
        var hasAnyProfile = false;
        var hasPublicProfile = false;

        foreach (var token in ruleData.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = token.IndexOf('=');
            if (eq <= 0)
                continue;
            var key = token.AsSpan(0, eq);
            var val = token.AsSpan(eq + 1);

            if (key.Equals("Name", StringComparison.OrdinalIgnoreCase))
            {
                if (val.Equals(RuleName, StringComparison.OrdinalIgnoreCase))
                    isNexus = true;
            }
            else if (key.Equals("Action", StringComparison.OrdinalIgnoreCase))
            {
                isAllow = val.Equals("Allow", StringComparison.OrdinalIgnoreCase);
            }
            else if (key.Equals("Active", StringComparison.OrdinalIgnoreCase))
            {
                isActive = val.Equals("TRUE", StringComparison.OrdinalIgnoreCase);
            }
            else if (key.Equals("Profile", StringComparison.OrdinalIgnoreCase))
            {
                hasAnyProfile = true;
                if (val.Equals("Public", StringComparison.OrdinalIgnoreCase))
                    hasPublicProfile = true;
            }
        }

        if (!isNexus || !isAllow || !isActive)
            return false;

        return hasPublicProfile || !hasAnyProfile;
    }
}
