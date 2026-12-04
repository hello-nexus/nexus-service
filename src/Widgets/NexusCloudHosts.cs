using System;
using System.Collections.Concurrent;
using Nexus.Service.Cloud;
using Nexus.Service.Store;

namespace Nexus.Service.Widgets;

/// <summary>
/// Hosts that belong to Nexus cloud services. Side-loaded apps never reach them: the
/// service answers for the user there, and an unreviewed app must not borrow that.
/// </summary>
public static class NexusCloudHosts
{
    private const string Domain = "hellonexus.com";

    // Relay hosts the directory handed out at runtime.
    private static readonly ConcurrentDictionary<string, byte> Learned = new(StringComparer.OrdinalIgnoreCase);

    public static void Learn(string? host)
    {
        if (!string.IsNullOrWhiteSpace(host)) Learned[host.Trim().TrimEnd('.')] = 0;
    }

    public static bool IsCloudHost(string? host) => IsCloudHost(host, ConfiguredHosts());

    internal static bool IsCloudHost(string? host, string?[] configured)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var h = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (h == Domain || h.EndsWith("." + Domain, StringComparison.Ordinal)) return true;
        if (Learned.ContainsKey(h)) return true;
        foreach (var c in configured)
        {
            if (!string.IsNullOrEmpty(c) && string.Equals(c, h, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>True when an app of this origin may not touch <paramref name="host"/>.</summary>
    public static bool Blocks(AppEntry entry, string? host) => !entry.FirstParty && IsCloudHost(host);

    // Hosts the service's own config can point at (environment overrides of the API, catalog and asset hosts).
    private static string?[] ConfiguredHosts() => new[]
    {
        CloudApiEndpoint.Host,
        HostOf(StoreCatalogProxy.CloudApiBase()),
        HostOf(StoreCatalogProxy.AssetsBase()),
    };

    private static string? HostOf(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : null;
}
