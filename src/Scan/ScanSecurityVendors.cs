using System;
using System.Linq;

namespace Nexus.Service.Scan;

/// <summary>Vendors of antivirus, EDR, firewall, VPN and backup software, and of drivers: their startup items are never changed at machine level.</summary>
public static class ScanSecurityVendors
{
    private static readonly string[] Security =
    {
        "kaspersky", "bitdefender", "norton", "nortonlifelock", "gen digital", "avast", "avg", "mcafee", "trellix", "eset", "sophos",
        "malwarebytes", "crowdstrike", "sentinelone", "carbon black", "symantec", "trend micro", "secure", "withsecure", "webroot", "comodo",
        "cylance", "blackberry", "palo alto", "cisco", "fortinet", "check point", "zscaler", "defender", "panda", "emsisoft", "g data",
        "nordvpn", "nord security", "proton", "expressvpn", "openvpn", "wireguard", "surfshark", "cyberghost", "mullvad", "tailscale", "private internet access",
        "acronis", "veeam", "backblaze", "carbonite", "macrium", "idrive", "crashplan", "druva",
    };

    private static readonly string[] DriverVendors =
    {
        "nvidia", "advanced micro devices", "amd", "intel", "realtek", "qualcomm", "mediatek", "broadcom", "marvell", "creative technology",
        "synaptics", "elan", "goodix", "logitech", "tobii", "asmedia", "via technologies", "conexant", "waves",
    };

    public static bool IsSecurityVendor(string? publisher, string? signer, string? name) => Contains(Security, publisher, signer, name);

    public static bool IsDriverVendor(string? publisher, string? signer) => Contains(DriverVendors, publisher, signer, null);

    private static bool Contains(string[] list, params string?[] values)
    {
        var haystack = " " + string.Join(' ', values.Select(v => ScanKey.NormalizePublisher(v) + " " + ScanKey.NormalizeProduct(v))) + " ";
        return list.Any(v => haystack.Contains(" " + v + " ", StringComparison.Ordinal));
    }
}
