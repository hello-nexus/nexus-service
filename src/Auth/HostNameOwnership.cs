using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Nexus.Service.Auth;

/// <summary>
/// Decides whether a DNS Host name (router domain, Tailscale MagicDNS, FQDN) names this machine.
/// The name must be one the public internet cannot publish (a private or special-use suffix, or the
/// reverse-DNS name of the address the request arrived on, served by the router or MagicDNS), so a
/// rebinding attacker's own domain fails. It must also resolve only to this machine's own non-loopback
/// addresses, including the one the request arrived on.
/// </summary>
internal static class HostNameOwnership
{
    internal static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(2);
    private const int MaxCachedNames = 64;
    private const int MaxConcurrentLookups = 4;
    private static int _lookupsInFlight;

    private static readonly string[] PrivateSuffixes =
        ["lan", "home", "home.arpa", "internal", "localdomain", "intranet", "ts.net", "fritz.box"];

    private static readonly ConcurrentDictionary<string, (DateTime Expires, Task<IPAddress[]> Lookup)> Names =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (DateTime Expires, Task<string> Lookup)> ReverseNames =
        new(StringComparer.Ordinal);
    private sealed record OwnSnapshot(DateTime Expires, HashSet<IPAddress> Addresses);
    private static volatile OwnSnapshot _own = new(DateTime.MinValue, new HashSet<IPAddress>());

    internal static Func<string, CancellationToken, Task<IPAddress[]>> Resolve { get; set; } = Dns.GetHostAddressesAsync;
    internal static Func<IPAddress, CancellationToken, Task<string>> ResolveReverse { get; set; } =
        async (address, ct) => (await Dns.GetHostEntryAsync(address.ToString(), ct).ConfigureAwait(false)).HostName;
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

        if (!HasPrivateSuffix(hostName))
        {
            var reverse = Lookup(ReverseNames, localAddress.ToString(), ct => ResolveReverse(localAddress, ct), "");
            if (reverse is null || !string.Equals((await reverse.ConfigureAwait(false)).TrimEnd('.'), hostName, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        var lookup = Lookup(Names, hostName, ct => Resolve(hostName, ct), Array.Empty<IPAddress>());
        if (lookup is null)
            return false;
        var resolved = await lookup.ConfigureAwait(false);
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
        ReverseNames.Clear();
        _own = new OwnSnapshot(DateTime.MinValue, new HashSet<IPAddress>());
    }

    private static bool HasPrivateSuffix(string hostName)
    {
        foreach (var suffix in PrivateSuffixes)
        {
            if (hostName.Length > suffix.Length + 1
                && hostName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                && hostName[hostName.Length - suffix.Length - 1] == '.')
                return true;
        }
        return false;
    }

    // Null when the key is uncached and the cache or the lookup slots are full: new keys fail closed, cached ones keep working.
    private static Task<T>? Lookup<T>(ConcurrentDictionary<string, (DateTime Expires, Task<T> Lookup)> cache, string key,
        Func<CancellationToken, Task<T>> resolve, T failed)
    {
        var now = UtcNow();
        if (cache.TryGetValue(key, out var cached) && cached.Expires > now)
            return cached.Lookup;

        if (cache.Count >= MaxCachedNames)
        {
            foreach (var stale in cache.Where(n => n.Value.Expires <= now).Select(n => n.Key).ToList())
                cache.TryRemove(stale, out _);
            if (cache.Count >= MaxCachedNames)
                return null;
        }
        if (Interlocked.Increment(ref _lookupsInFlight) > MaxConcurrentLookups)
        {
            Interlocked.Decrement(ref _lookupsInFlight);
            return null;
        }

        // Failures are cached too, so each unknown key costs one lookup per TTL.
        var lookup = ResolveWithTimeoutAsync(resolve, failed);
        cache[key] = (now + Ttl, lookup);
        return lookup;
    }

    private static async Task<T> ResolveWithTimeoutAsync<T>(Func<CancellationToken, Task<T>> resolve, T failed)
    {
        using var cts = new CancellationTokenSource(LookupTimeout);
        try
        {
            return await resolve(cts.Token).ConfigureAwait(false);
        }
        catch
        {
            return failed;
        }
        finally
        {
            Interlocked.Decrement(ref _lookupsInFlight);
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
        catch
        {
            // Interface enumeration failed: no DNS name is accepted until the next refresh.
        }
        _own = new OwnSnapshot(now + Ttl, fresh);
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
