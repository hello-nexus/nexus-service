using System.Collections.Generic;

namespace Nexus.Service.Security;

/// <summary>
/// Cross-platform Windows Firewall rule profile policy. Kept outside the
/// <c>#if WINDOWS</c> installer so the rule-matching and repair logic can be
/// unit-tested on every build host.
///
/// Private and Domain keep unrestricted inbound reachability on
/// <see cref="RuleName"/> (matching existing installs), while the Public
/// profile is served by a separate <see cref="PublicRuleName"/> rule scoped to
/// <c>LocalSubnet</c> so Nexus remains reachable on home Wi-Fi misclassified as
/// Public without exposing ports to routed/off-subnet peers.
/// </summary>
public static class FirewallRulePolicy
{
    public const string RuleName = "NexusService";
    public const string PublicRuleName = "NexusServicePublic";

    public const string PrivateDomainProfiles = "private,domain";
    public const string PublicProfile = "public";
    public const string PublicRemoteIp = "localsubnet";

    // UDP rules for Govee LAN replies, LocalSubnet-scoped on every profile they cover.
    public const string GoveeRuleName = "NexusGoveeLan";
    public const string GoveePublicRuleName = "NexusGoveeLanPublic";

    // Manual workaround posted on GitHub issue #25 before the Govee rules
    // shipped: all profiles, so Public stayed open whatever the setting says.
    public const string LegacyGoveeWorkaroundRuleName = "Nexus Govee LAN";

    /// <summary>
    /// True when an inbound Windows Firewall registry rule string names either
    /// <see cref="RuleName"/> or <see cref="PublicRuleName"/>.
    /// </summary>
    public static bool IsNexusRule(string? ruleData, string? expectedName = null)
    {
        if (string.IsNullOrEmpty(ruleData))
            return false;
        var parsed = ParseRule(ruleData);
        if (string.IsNullOrEmpty(parsed.Name) || !parsed.IsInbound)
            return false;
        if (expectedName is not null)
            return string.Equals(parsed.Name, expectedName, StringComparison.OrdinalIgnoreCase);
        return string.Equals(parsed.Name, RuleName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(parsed.Name, PublicRuleName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when the primary <see cref="RuleName"/> inbound Allow rule is
    /// missing or does not match <c>private,domain</c> (e.g., legacy rule still
    /// permitting Public or omitting <c>Profile=</c>). Used so toggling the
    /// Public setting never deletes/recreates a healthy Private+Domain rule.
    /// </summary>
    public static bool NeedsMainRuleRepair(IEnumerable<string> ruleValues)
    {
        var hasMainAllow = false;
        foreach (var raw in ruleValues)
        {
            if (string.IsNullOrEmpty(raw))
                continue;
            var rule = ParseRule(raw);
            if (!rule.IsAllow || !rule.IsActive || !rule.IsInbound)
                continue;
            if (!string.Equals(rule.Name, RuleName, StringComparison.OrdinalIgnoreCase))
                continue;
            hasMainAllow = true;
            if (rule.HasPublic || !rule.HasAnyProfile || !rule.HasPrivate || !rule.HasDomain)
                return true;
        }
        return !hasMainAllow;
    }

    /// <summary>
    /// Evaluates the full set of Windows Firewall registry rule strings from
    /// <c>HKLM\...\FirewallPolicy\FirewallRules</c> and returns true when an
    /// existing Nexus install's inbound Allow rules do not match the desired
    /// <paramref name="allowPublicLocalSubnet"/> setting:
    /// - When <c>true</c>: <see cref="RuleName"/> on <c>private,domain</c> AND
    ///   <see cref="PublicRuleName"/> on <c>public</c> scoped to <c>LocalSubnet</c>.
    /// - When <c>false</c>: <see cref="RuleName"/> on <c>private,domain</c> AND
    ///   no active inbound Allow <see cref="PublicRuleName"/> rule.
    /// Never flags <c>Action=Block</c>, outbound (<c>Dir=Out</c>), or inactive
    /// rules, and returns false when no inbound Nexus Allow rules exist at all.
    /// </summary>
    public static bool NeedsRepair(IEnumerable<string> ruleValues, bool allowPublicLocalSubnet = true)
    {
        var hasMainAllow = false;
        var hasPublicAllow = false;

        foreach (var raw in ruleValues)
        {
            if (string.IsNullOrEmpty(raw))
                continue;

            var rule = ParseRule(raw);
            if (!rule.IsAllow || !rule.IsActive || !rule.IsInbound)
                continue;

            if (string.Equals(rule.Name, RuleName, StringComparison.OrdinalIgnoreCase))
            {
                hasMainAllow = true;
                // Legacy rule (no Profile= means all profiles, or explicit Public)
                // or missing Private/Domain -> must be repaired.
                if (rule.HasPublic || !rule.HasAnyProfile || !rule.HasPrivate || !rule.HasDomain)
                    return true;
            }
            else if (string.Equals(rule.Name, PublicRuleName, StringComparison.OrdinalIgnoreCase))
            {
                hasPublicAllow = true;
                if (!allowPublicLocalSubnet)
                    return true;
                // Public rule must cover Public only AND scope both IPv4 and IPv6
                // remote addresses to LocalSubnet.
                if (!rule.HasPublic || rule.HasPrivate || rule.HasDomain || !rule.HasLocalSubnetScope)
                    return true;
            }
        }

        if (!hasMainAllow && !hasPublicAllow)
            return false;

        if (!hasMainAllow)
            return true;

        return allowPublicLocalSubnet ? !hasPublicAllow : hasPublicAllow;
    }

    private static bool IsGoveeMainCompliant(ParsedRule r) =>
        !r.HasPublic && r.HasPrivate && r.HasDomain && r.HasLocalSubnetScope;

    private static bool IsGoveePublicCompliant(ParsedRule r) =>
        r.HasPublic && !r.HasPrivate && !r.HasDomain && r.HasLocalSubnetScope;

    /// <summary>
    /// True when the Govee Private+Domain rule is missing, or any active inbound
    /// Allow rule of that name is not <c>LocalSubnet</c>-scoped on exactly private and domain.
    /// </summary>
    public static bool NeedsGoveeMainRuleRepair(IEnumerable<string> ruleValues)
    {
        var found = false;
        foreach (var raw in ruleValues)
        {
            if (string.IsNullOrEmpty(raw))
                continue;
            var rule = ParseRule(raw);
            if (!rule.IsAllow || !rule.IsActive || !rule.IsInbound
                || !string.Equals(rule.Name, GoveeRuleName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            found = true;
            if (!IsGoveeMainCompliant(rule))
                return true;
        }
        return !found;
    }

    /// <summary>
    /// True when an existing install (the main <see cref="RuleName"/> Allow rule
    /// is present) has Govee rules that do not match
    /// <paramref name="allowPublicLocalSubnet"/>, mirroring <see cref="NeedsRepair"/>
    /// for the TCP pair, or still carries the <see cref="LegacyGoveeWorkaroundRuleName"/>
    /// workaround. Returns false on a host with no Nexus install.
    /// </summary>
    public static bool NeedsGoveeRepair(IEnumerable<string> ruleValues, bool allowPublicLocalSubnet = true)
    {
        var rules = ruleValues as IReadOnlyCollection<string> ?? new List<string>(ruleValues);
        var installed = false;
        var publicPresent = false;
        var legacyPresent = false;
        foreach (var raw in rules)
        {
            if (string.IsNullOrEmpty(raw))
                continue;
            var rule = ParseRule(raw);
            if (!rule.IsAllow || !rule.IsActive || !rule.IsInbound)
                continue;
            if (string.Equals(rule.Name, RuleName, StringComparison.OrdinalIgnoreCase))
            {
                installed = true;
            }
            else if (string.Equals(rule.Name, LegacyGoveeWorkaroundRuleName, StringComparison.OrdinalIgnoreCase))
            {
                legacyPresent = true;
            }
            else if (string.Equals(rule.Name, GoveePublicRuleName, StringComparison.OrdinalIgnoreCase))
            {
                publicPresent = true;
                if (!IsGoveePublicCompliant(rule))
                    return true;
            }
        }
        if (!installed)
            return false;
        if (legacyPresent || NeedsGoveeMainRuleRepair(rules))
            return true;
        return allowPublicLocalSubnet ? !publicPresent : publicPresent;
    }

    private readonly record struct ParsedRule(
        string Name,
        bool IsAllow,
        bool IsActive,
        bool IsInbound,
        bool HasAnyProfile,
        bool HasPrivate,
        bool HasDomain,
        bool HasPublic,
        bool HasLocalSubnetScope);

    private static ParsedRule ParseRule(string ruleData)
    {
        var name = "";
        var isAllow = false;
        var isActive = false;
        var isInbound = false;
        var hasAnyProfile = false;
        var hasPrivate = false;
        var hasDomain = false;
        var hasPublic = false;
        var hasRa4LocalSubnet = false;
        var hasRa6LocalSubnet = false;
        var hasOtherRemoteAddr = false;

        foreach (var token in ruleData.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = token.IndexOf('=');
            if (eq <= 0)
                continue;
            var key = token.AsSpan(0, eq);
            var val = token.AsSpan(eq + 1);

            if (key.Equals("Name", StringComparison.OrdinalIgnoreCase))
            {
                name = val.ToString();
            }
            else if (key.Equals("Action", StringComparison.OrdinalIgnoreCase))
            {
                isAllow = val.Equals("Allow", StringComparison.OrdinalIgnoreCase);
            }
            else if (key.Equals("Active", StringComparison.OrdinalIgnoreCase))
            {
                isActive = val.Equals("TRUE", StringComparison.OrdinalIgnoreCase);
            }
            else if (key.Equals("Dir", StringComparison.OrdinalIgnoreCase))
            {
                isInbound = val.Equals("In", StringComparison.OrdinalIgnoreCase);
            }
            else if (key.Equals("Profile", StringComparison.OrdinalIgnoreCase))
            {
                hasAnyProfile = true;
                if (val.Equals("Private", StringComparison.OrdinalIgnoreCase))
                    hasPrivate = true;
                else if (val.Equals("Domain", StringComparison.OrdinalIgnoreCase))
                    hasDomain = true;
                else if (val.Equals("Public", StringComparison.OrdinalIgnoreCase))
                    hasPublic = true;
            }
            else if (key.Equals("RA4", StringComparison.OrdinalIgnoreCase))
            {
                if (val.Equals("LocalSubnet", StringComparison.OrdinalIgnoreCase))
                    hasRa4LocalSubnet = true;
                else
                    hasOtherRemoteAddr = true;
            }
            else if (key.Equals("RA6", StringComparison.OrdinalIgnoreCase))
            {
                if (val.Equals("LocalSubnet", StringComparison.OrdinalIgnoreCase))
                    hasRa6LocalSubnet = true;
                else
                    hasOtherRemoteAddr = true;
            }
        }

        return new ParsedRule(
            Name: name,
            IsAllow: isAllow,
            IsActive: isActive,
            IsInbound: isInbound,
            HasAnyProfile: hasAnyProfile,
            HasPrivate: hasPrivate,
            HasDomain: hasDomain,
            HasPublic: hasPublic,
            HasLocalSubnetScope: hasRa4LocalSubnet && hasRa6LocalSubnet && !hasOtherRemoteAddr);
    }
}
