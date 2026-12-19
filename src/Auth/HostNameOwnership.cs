using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Nexus.Service.Auth;

/// <summary>
/// Decides whether a DNS Host name (router domain, Tailscale MagicDNS, FQDN) names this machine:
/// every address it resolves to must be one of this machine's own non-loopback addresses, and the
/// request must have arrived on one of them. A name rebound to 127.0.0.1 or to a foreign host fails.
/// </summary>
internal static class HostNameOwnership
{
    internal static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(2);
    private const int MaxCachedNames = 64;

    private static readonly ConcurrentDictionary<string, (DateTime Expires, Task<IPAddress[]> Lookup)> Names =
        new(StringComparer.OrdinalIgnoreCase);
    private static (DateTime Expires, HashSet<IPAddress> Addresses) _own = (DateTime.MinValue, new HashSet<IPAddress>());

    internal static Func<string, CancellationToken, Task<IPAddress[]>> Resolve { get; set; } = Dns.GetHostAddressesAsync;
    internal static Func<IEnumerable<IPAddress>> OwnAddresses { get; set; } = ReadOwnAddresses;
    internal static Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    public static async ValueTask<bool> NamesThisMachineAsync(string hostName, IPAddress? localAddress)
    {
        if (localAddress is null)
            return false;
        localAddress = Normalize(localAddress);
        if (IPAddress.IsLoopback(localAddress))
            return false;

        var own = OwnAddressSet();
        if (!own.Contains(localAddress))
            return false;

        IPAddress[] resolved;
        try
        {
            resolved = await LookupAsync(hostName).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
        if (resolved.Length == 0)
            return false;

        var arrivedOnResolved = false;
        foreach (var raw in resolved)
        {
            var address = Normalize(raw);
            if (IPAddress.IsLoopback(address) || !own.Contains(address))
                return false;
            if (address.Equals(localAddress))
                arrivedOnResolved = true;
        }
        return arrivedOnResolved;
    }

    internal static void ResetForTests()
    {
        Names.Clear();
        _own = (DateTime.MinValue, new HashSet<IPAddress>());
    }

    private static Task<IPAddress[]> LookupAsync(string hostName)
    {
        var now = UtcNow();
        if (Names.TryGetValue(hostName, out var cached) && cached.Expires > now)
            return cached.Lookup;

        if (Names.Count >= MaxCachedNames)
        {
            foreach (var stale in Names.Where(n => n.Value.Expires <= now).Select(n => n.Key).ToList())
                Names.TryRemove(stale, out _);
            if (Names.Count >= MaxCachedNames)
                Names.Clear();
        }

        // Failures are cached for the same TTL, so a burst of unknown names costs one lookup each per minute.
        var lookup = ResolveWithTimeoutAsync(hostName);
        Names[hostName] = (now + Ttl, lookup);
        return lookup;
    }

    private static async Task<IPAddress[]> ResolveWithTimeoutAsync(string hostName)
    {
        using var cts = new CancellationTokenSource(LookupTimeout);
        try
        {
            return await Resolve(hostName, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            return Array.Empty<IPAddress>();
        }
    }

    private static HashSet<IPAddress> OwnAddressSet()
    {
        var now = UtcNow();
        var current = _own;
        if (current.Expires > now)
            return current.Addresses;
        var fresh = new HashSet<IPAddress>();
        try
        {
            foreach (var address in OwnAddresses())
                fresh.Add(Normalize(address));
        }
        catch (NetworkInformationException)
        {
        }
        _own = (now + Ttl, fresh);
        return fresh;
    }

    private static IEnumerable<IPAddress> ReadOwnAddresses()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
                continue;
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (!IPAddress.IsLoopback(unicast.Address))
                    yield return unicast.Address;
            }
        }
    }

    private static IPAddress Normalize(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            return address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0)
            return new IPAddress(address.GetAddressBytes());
        return address;
    }
}
