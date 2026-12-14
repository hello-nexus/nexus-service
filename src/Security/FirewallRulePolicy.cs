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
    /// True when a Windows Firewall registry rule string matches
    /// <see cref="RuleName"/>.
    /// </summary>
    public static bool IsNexusRule(string? ruleData)
        => !string.IsNullOrEmpty(ruleData)
           && ruleData.Contains($"|Name={RuleName}|", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when a Windows Firewall registry rule string still permits the
    /// Public profile - either explicitly (<c>|Profile=Public|</c>) or
    /// implicitly by omitting any <c>|Profile=</c> clause (Windows omits the
    /// field when a rule applies to all three profiles).
    /// </summary>
    public static bool NeedsProfileRepair(string? ruleData)
    {
        if (!IsNexusRule(ruleData))
            return false;
        if (ruleData!.Contains("|Profile=Public|", StringComparison.OrdinalIgnoreCase))
            return true;
        return !ruleData.Contains("|Profile=", StringComparison.OrdinalIgnoreCase);
    }
}
