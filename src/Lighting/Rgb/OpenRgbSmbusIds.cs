using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Nexus.Service.Platform;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>Ids for OpenRGB devices on Linux i2c buses, whose "/dev/i2c-N" follows driver load order; every other location keeps its id.</summary>
public static partial class OpenRgbSmbusIds
{
    private static readonly object s_logLock = new();
    private static readonly HashSet<string> s_loggedShared = new(StringComparer.Ordinal);

    [GeneratedRegex(@" \(/dev/i2c-[0-9]+\)")]
    private static partial Regex LinuxBusToken();

    /// <summary>The location without its " (/dev/i2c-N)" token, or null when it is not a Linux i2c location with exactly one.</summary>
    public static string? BuslessLocation(string location)
    {
        if (!location.StartsWith("I2C: ", StringComparison.Ordinal) || !location.Contains("/dev/i2c-", StringComparison.Ordinal))
        {
            return null;
        }
        var matches = LinuxBusToken().Matches(location);
        if (matches.Count != 1)
        {
            return null;
        }
        var m = matches[0];
        return string.Concat(location.AsSpan(0, m.Index), location.AsSpan(m.Index + m.Length));
    }

    /// <summary>The bus-less id a device would take, or null when its id never drops a bus number.</summary>
    internal static string? BuslessId(RgbDevice d) =>
        string.IsNullOrEmpty(d.Serial) && !string.IsNullOrEmpty(d.Location) && BuslessLocation(d.Location) is { } busless
            ? "openrgb-l-" + RgbDevice.Sanitize(busless)
            : null;

    /// <summary>Sets <see cref="RgbDevice.DropsBusNumber"/> from the persisted pairs; returns the ids this list shows on two devices for the first time.</summary>
    public static List<string> Assign(IReadOnlyList<RgbDevice> devices, IReadOnlyCollection<string> busless, IReadOnlyCollection<string> shared)
    {
        var counts = CountLocationIds(devices);
        var newlyShared = new List<string>();
        foreach (var d in devices)
        {
            if (BuslessId(d) is not { } id)
            {
                continue;
            }
            var sharedNow = counts[id] > 1;
            if (sharedNow)
            {
                LogSharedOnce(id);
                if (!shared.Contains(id) && !newlyShared.Contains(id))
                {
                    newlyShared.Add(id);
                }
            }
            d.DropsBusNumber = !sharedNow && busless.Contains(id) && !shared.Contains(id);
        }
        return newlyShared;
    }

    /// <summary>How many devices would take each location id, bus-less where it can be.</summary>
    internal static Dictionary<string, int> CountLocationIds(IReadOnlyList<RgbDevice> devices)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var d in devices)
        {
            if (!string.IsNullOrEmpty(d.Serial) || string.IsNullOrEmpty(d.Location))
            {
                continue;
            }
            var id = BuslessId(d) ?? "openrgb-l-" + RgbDevice.Sanitize(d.Location);
            counts[id] = counts.GetValueOrDefault(id) + 1;
        }
        return counts;
    }

    internal static void LogSharedOnce(string id)
    {
        lock (s_logLock)
        {
            if (!s_loggedShared.Add(id))
            {
                return;
            }
        }
        ServiceLog.Info($"[openrgb] {id} names more than one device (same i2c adapter name and address); they keep their /dev/i2c bus-numbered ids");
    }
}

/// <summary>Maps saved bus-numbered Linux i2c keys to the bus-less ids of the given pairs, each only while exactly one live device has it.</summary>
public sealed partial class SmbusIdMap
{
    // A sanitized id is letters, digits, '_' and '-'; the bus token is " (/dev/i2c-N)" sanitized.
    [GeneratedRegex(@"(?<![\p{L}\p{Nd}_-])(?<pre>openrgb-l-I2C__[\p{L}\p{Nd}_-]*?)___dev_i2c-[0-9]+_(?<post>[\p{L}\p{Nd}_-]*)")]
    private static partial Regex NumberedId();

    private readonly HashSet<string> _unique;

    public static readonly SmbusIdMap Empty = new(new HashSet<string>(StringComparer.Ordinal));

    private SmbusIdMap(HashSet<string> unique)
    {
        _unique = unique;
    }

    /// <summary>A map for <paramref name="ids"/>, keeping each that exactly one of <paramref name="devices"/> has.</summary>
    public static SmbusIdMap For(IReadOnlyList<RgbDevice> devices, IEnumerable<string> ids)
    {
        var wanted = ids.ToHashSet(StringComparer.Ordinal);
        var counts = OpenRgbSmbusIds.CountLocationIds(devices);
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in devices)
        {
            if (OpenRgbSmbusIds.BuslessId(d) is { } id && wanted.Contains(id) && counts[id] == 1)
            {
                unique.Add(id);
            }
        }
        return new SmbusIdMap(unique);
    }

    /// <summary>This map without <paramref name="ids"/>.</summary>
    public SmbusIdMap Without(IEnumerable<string> ids)
    {
        var next = new HashSet<string>(_unique, StringComparer.Ordinal);
        foreach (var id in ids)
        {
            next.Remove(id);
        }
        return new SmbusIdMap(next);
    }

    /// <summary>The bus-less ids this map moves keys to.</summary>
    public IReadOnlyCollection<string> Ids => _unique;

    /// <summary>True when no old key can map.</summary>
    public bool IsEmpty => _unique.Count == 0;

    /// <summary>Cheap pre-check on raw file text before parsing it.</summary>
    public bool MightMatch(string text) => !IsEmpty && text.Contains("___dev_i2c-", StringComparison.Ordinal);

    /// <summary><paramref name="value"/> with every mappable bus-numbered id in it replaced, or the same instance when none is.</summary>
    public string Rewrite(string value)
    {
        if (IsEmpty || !value.Contains("___dev_i2c-", StringComparison.Ordinal))
        {
            return value;
        }
        var any = false;
        var result = NumberedId().Replace(value, m =>
        {
            var candidate = m.Groups["pre"].Value + m.Groups["post"].Value;
            if (BaseOf(candidate) is null)
            {
                return m.Value;
            }
            any = true;
            return candidate;
        });
        return any ? result : value;
    }

    /// <summary>Adds each bus-numbered id in <paramref name="value"/> that maps, as bus-less id to numbered id.</summary>
    public void CollectNumbered(string value, Dictionary<string, HashSet<string>> into)
    {
        if (IsEmpty || !value.Contains("___dev_i2c-", StringComparison.Ordinal))
        {
            return;
        }
        foreach (Match m in NumberedId().Matches(value))
        {
            var candidate = m.Groups["pre"].Value + m.Groups["post"].Value;
            if (BaseOf(candidate) is not { } baseId)
            {
                continue;
            }
            var numbered = m.Value[..(m.Value.Length - (candidate.Length - baseId.Length))];
            if (!into.TryGetValue(baseId, out var set))
            {
                into[baseId] = set = new HashSet<string>(StringComparer.Ordinal);
            }
            set.Add(numbered);
        }
    }

    /// <summary>The longest mappable id <paramref name="candidate"/> is or extends with a "-" suffix (a zone index).</summary>
    private string? BaseOf(string candidate)
    {
        string? best = null;
        foreach (var id in _unique)
        {
            if (candidate.StartsWith(id, StringComparison.Ordinal)
                && (candidate.Length == id.Length || candidate[id.Length] == '-')
                && (best is null || id.Length > best.Length))
            {
                best = id;
            }
        }
        return best;
    }
}
