using System;
using System.Linq;

namespace Nexus.Service.Scan;

/// <summary>Vendors of antivirus, EDR, firewall, VPN and backup software, and of drivers: their startup items are never changed at machine level.</summary>
public static class ScanSecurityVendors
{
    private static readonly string[] Security =
    {
        "avira", "cybereason", "huntress", "zonealarm", "check point", "vipre", "elastic", "rapid7", "tanium",
        "sophos", "eset", "kaspersky", "bitdefender", "malwarebytes", "trend micro", "mcafee", "trellix",
        "norton", "nortonlifelock", "gen digital", "avast", "avg", "webroot", "f secure", "withsecure",
        "sentinelone", "crowdstrike", "carbon black", "vmware carbon", "defender", "windows security", "sense",
        "palo alto", "cortex", "fortinet", "forticlient", "cisco secure", "cisco amp", "anyconnect", "comodo", "xcitium",
        "g data", "emsisoft", "panda", "watchguard", "bullguard", "symantec", "cylance", "blackberry", "zscaler", "crashplan", "druva",
        "acronis", "veeam", "backblaze", "carbonite", "macrium", "idrive",
        "nordvpn", "nord security", "protonvpn", "proton ag", "expressvpn", "openvpn", "wireguard", "surfshark", "cyberghost", "mullvad",
        "tailscale", "private internet access", "windscribe", "ipvanish", "hotspot shield", "tunnelbear",
    };

    // Service names run the vendor name together ("WireGuardTunnel$x"), so they are matched as substrings.
    private static readonly string[] ServiceNeedles =
    {
        "avira", "cybereason", "huntress", "zonealarm", "vipre", "rapid7", "tanium", "sophos", "ekrn", "kaspersky", "bdservice", "bitdefender",
        "malwarebytes", "mbamservice", "mcafee", "trellix", "norton", "avast", "avgsvc", "webroot", "fsecure", "withsecure", "sentinel",
        "csfalcon", "crowdstrike", "carbonblack", "cbdefense", "forticlient", "fortinet", "cortex", "comodo", "xcitium", "emsisoft", "psanhost",
        "bullguard", "acronis", "veeam", "backblaze", "nordvpn", "expressvpn", "openvpn", "wireguard", "surfshark", "cyberghost", "mullvad",
        "tailscale", "windscribe", "ipvanish", "protonvpn", "pia-service", "anyconnect", "vpnagent",
    };

    private static readonly string[] DriverVendors =
    {
        "nvidia", "advanced micro devices", "amd", "intel", "realtek", "qualcomm", "mediatek", "broadcom", "marvell", "creative technology",
        "synaptics", "elan", "goodix", "logitech", "tobii", "asmedia", "via technologies", "conexant", "waves",
    };

    /// <summary>The signer decides when the file is signed; the publisher the entry names also counts, and the item's name and service names are the fallback when there is no signer.</summary>
    public static bool IsSecurityVendor(string? publisher, string? signer, string? name, params string[] serviceNames)
    {
        if (Contains(Security, publisher, signer))
        {
            return true;
        }
        if (!string.IsNullOrWhiteSpace(signer))
        {
            return false;
        }
        return Contains(Security, name)
            || serviceNames.Any(n => ServiceNeedles.Any(needle => n.Contains(needle, StringComparison.OrdinalIgnoreCase)));
    }

    public static bool IsDriverVendor(string? publisher, string? signer) => Contains(DriverVendors, publisher, signer);

    private static bool Contains(string[] list, params string?[] values)
    {
        var haystack = " " + string.Join(' ', values.Select(v => ScanKey.NormalizePublisher(v) + " " + ScanKey.NormalizeProduct(v))) + " ";
        return list.Any(v => haystack.Contains(" " + v + " ", StringComparison.Ordinal));
    }
}
