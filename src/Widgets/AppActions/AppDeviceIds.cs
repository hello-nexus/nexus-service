using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Nexus.Service.Persistence;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>
/// The ids apps see for devices. A hardware id (a USB serial, an OpenRGB slot) identifies the machine's parts and can
/// be read off the device itself, so apps get a keyed hash of it instead: stable for this install across restarts,
/// meaningless anywhere else, and not reversible without the install's key. Writes take the opaque id back and find
/// the device it names among the ones present now.
/// </summary>
public sealed class AppDeviceIds
{
    private readonly IConfigStore _store;
    private readonly object _gate = new();
    private byte[]? _key;

    public AppDeviceIds(IConfigStore store)
    {
        _store = store;
    }

    /// <summary>The opaque id for <paramref name="rawId"/> in <paramref name="kind"/>, which keeps a lighting id and a deck serial that happen to match apart.</summary>
    public string ToOpaque(string kind, string rawId)
    {
        var hash = HMACSHA256.HashData(Key(), Encoding.UTF8.GetBytes(kind + "\0" + rawId));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>The raw id among <paramref name="candidates"/> that <paramref name="opaqueId"/> names, or null for an id that names none.</summary>
    public string? Resolve(string kind, string opaqueId, IEnumerable<string> candidates)
    {
        foreach (var raw in candidates)
        {
            if (string.Equals(ToOpaque(kind, raw), opaqueId, StringComparison.Ordinal))
            {
                return raw;
            }
        }
        return null;
    }

    private byte[] Key()
    {
        lock (_gate)
        {
            if (_key is not null)
            {
                return _key;
            }
            // Created once and kept in settings, so every start derives the same ids; a damaged value is replaced.
            var stored = _store.Load().AppDeviceIdKey;
            if (!TryDecode(stored, out var key))
            {
                key = RandomNumberGenerator.GetBytes(32);
                var encoded = Convert.ToBase64String(key);
                string? winner = null;
                _store.Update(s =>
                {
                    // Another writer may have created it between the read and this lock; the first one stands.
                    if (!TryDecode(s.AppDeviceIdKey, out _))
                    {
                        s.AppDeviceIdKey = encoded;
                    }
                    winner = s.AppDeviceIdKey;
                });
                TryDecode(winner ?? encoded, out key);
            }
            _key = key;
            return key;
        }
    }

    private static bool TryDecode(string text, out byte[] key)
    {
        key = Array.Empty<byte>();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }
        try
        {
            key = Convert.FromBase64String(text);
            return key.Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
