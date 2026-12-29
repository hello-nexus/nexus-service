using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Nexus.Service.Platform;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>
/// Ids for OpenRGB devices on Linux i2c buses. The daemon's location there is
/// "I2C: &lt;adapter&gt; (/dev/i2c-N), ..." and N follows driver load order, so the id
/// leaves the bus token out. Every other location keeps its id as it was.
/// </summary>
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

    /// <summary>Marks every device whose bus-less id another live device would also take, so both keep the bus-numbered id. Runs before anything reads <see cref="RgbDevice.StableId"/>.</summary>
    public static void Assign(IReadOnlyList<RgbDevice> devices)
    {
        var counts = CountLocationIds(devices);
        foreach (var d in devices)
        {
            if (BuslessId(d) is not { } id)
            {
                continue;
            }
            d.KeepsBusNumber = counts[id] > 1;
            if (d.KeepsBusNumber)
            {
                LogSharedOnce(id, counts[id]);
            }
        }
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

    private static void LogSharedOnce(string id, int count)
    {
        lock (s_logLock)
        {
            if (!s_loggedShared.Add(id))
            {
                return;
            }
        }
        ServiceLog.Info($"[openrgb] {count} devices share the i2c adapter name and address of {id}; they keep their /dev/i2c bus-numbered ids");
    }
}

/// <summary>
/// Maps saved keys from bus-numbered Linux i2c ids to the bus-less ids live devices now carry. An old key maps only
/// when exactly one live device has its adapter and address.
/// </summary>
public sealed partial class SmbusIdMap
{
    // A sanitized id is letters, digits, '_' and '-'; the bus token is " (/dev/i2c-N)" sanitized.
    [GeneratedRegex(@"(?<![\p{L}\p{Nd}_-])(?<pre>openrgb-l-I2C__[\p{L}\p{Nd}_-]*?)___dev_i2c-[0-9]+_(?<post>[\p{L}\p{Nd}_-]*)")]
    private static partial Regex NumberedId();

    /// <summary>Bus-less id to the bus-numbered id its one live device would have had.</summary>
    private readonly Dictionary<string, string> _unique = new(StringComparer.Ordinal);

    public static readonly SmbusIdMap Empty = new(Array.Empty<RgbDevice>());

    private SmbusIdMap(IReadOnlyList<RgbDevice> devices)
    {
        var counts = OpenRgbSmbusIds.CountLocationIds(devices);
        foreach (var d in devices)
        {
            if (OpenRgbSmbusIds.BuslessId(d) is { } id && counts[id] == 1)
            {
                _unique[id] = "openrgb-l-" + RgbDevice.Sanitize(d.Location);
            }
        }
        Signature = string.Join('\n', _unique.Keys.Order(StringComparer.Ordinal));
    }

    public static SmbusIdMap From(IReadOnlyList<RgbDevice> devices) => new(devices);

    /// <summary>True when no old key can map.</summary>
    public bool IsEmpty => _unique.Count == 0;

    /// <summary>The mappable ids, for telling one device set from another.</summary>
    public string Signature { get; }

    /// <summary>Cheap pre-check on raw file text before parsing it.</summary>
    public bool MightMatch(string text) => !IsEmpty && text.Contains("___dev_i2c-", StringComparison.Ordinal);

    /// <summary>
    /// <paramref name="value"/> with every mappable bus-numbered id in it replaced, or the same instance when none is.
    /// <paramref name="fromLive"/> is true when every replaced id is the one its live device has on this boot.
    /// </summary>
    public string Rewrite(string value, out bool fromLive)
    {
        var live = true;
        if (IsEmpty || !value.Contains("___dev_i2c-", StringComparison.Ordinal))
        {
            fromLive = false;
            return value;
        }
        var any = false;
        var result = NumberedId().Replace(value, m =>
        {
            var candidate = m.Groups["pre"].Value + m.Groups["post"].Value;
            if (BaseOf(candidate) is not { } baseId)
            {
                return m.Value;
            }
            any = true;
            var numberedBase = m.Value[..(m.Value.Length - (candidate.Length - baseId.Length))];
            live &= string.Equals(numberedBase, _unique[baseId], StringComparison.Ordinal);
            return candidate;
        });
        fromLive = any && live;
        return any ? result : value;
    }

    public string Rewrite(string value) => Rewrite(value, out _);

    /// <summary>The longest mappable id <paramref name="candidate"/> is or extends with a "-" suffix (a zone index).</summary>
    private string? BaseOf(string candidate)
    {
        string? best = null;
        foreach (var id in _unique.Keys)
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
