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

    /// <summary>OpenRGB's DEVICE_TYPE_DRAM.</summary>
    internal const uint DramType = 1;

    /// <summary>The bus-numbered location id a device has without a bus-less id.</summary>
    internal static string NumberedId(RgbDevice d) => "openrgb-l-" + RgbDevice.Sanitize(d.Location);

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

    internal static void LogMergedOnce(string id, string current)
    {
        lock (s_logLock)
        {
            if (!s_loggedShared.Add("merged:" + id))
            {
                return;
            }
        }
        ServiceLog.Info($"[openrgb] {id} held RAM settings under several /dev/i2c bus numbers; merged, {current} winning");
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

/// <summary>Moves saved Linux i2c keys: bus-numbered ones to the bus-less id of a forward pair, and a bus-less id back to the numbered id its keys came from.</summary>
public sealed partial class SmbusIdMap
{
    // A sanitized id is letters, digits, '_' and '-'; the bus token is " (/dev/i2c-N)" sanitized.
    [GeneratedRegex(@"(?<![\p{L}\p{Nd}_-])(?<pre>openrgb-l-I2C__[\p{L}\p{Nd}_-]*?)___dev_i2c-[0-9]+_(?<post>[\p{L}\p{Nd}_-]*)")]
    private static partial Regex NumberedId();

    [GeneratedRegex(@"(?<![\p{L}\p{Nd}_-])openrgb-l-I2C__[\p{L}\p{Nd}_-]*")]
    private static partial Regex LocationId();

    private readonly HashSet<string> _forward;
    private readonly Dictionary<string, string> _back;
    /// <summary>Forward pair to the numbered id its one live device has on this boot.</summary>
    private readonly Dictionary<string, string> _current;
    /// <summary>Forward pairs whose keys under several bus numbers merge, the current bus number's winning.</summary>
    private readonly HashSet<string> _merge;

    public static readonly SmbusIdMap Empty = new(new HashSet<string>(StringComparer.Ordinal), new Dictionary<string, string>(StringComparer.Ordinal));

    private SmbusIdMap(HashSet<string> forward, Dictionary<string, string> back, Dictionary<string, string>? current = null, HashSet<string>? merge = null)
    {
        _forward = forward;
        _back = back;
        _current = current ?? new Dictionary<string, string>(StringComparer.Ordinal);
        _merge = merge ?? new HashSet<string>(StringComparer.Ordinal);
    }

    /// <summary>A forward map for <paramref name="ids"/>, keeping each that exactly one of <paramref name="devices"/> has.</summary>
    public static SmbusIdMap For(IReadOnlyList<RgbDevice> devices, IEnumerable<string> ids)
    {
        var wanted = ids.ToHashSet(StringComparer.Ordinal);
        var counts = OpenRgbSmbusIds.CountLocationIds(devices);
        var forward = new HashSet<string>(StringComparer.Ordinal);
        var current = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var d in devices)
        {
            if (OpenRgbSmbusIds.BuslessId(d) is { } id && wanted.Contains(id) && counts[id] == 1)
            {
                forward.Add(id);
                current[id] = OpenRgbSmbusIds.NumberedId(d);
            }
        }
        return new SmbusIdMap(forward, new Dictionary<string, string>(StringComparer.Ordinal), current);
    }

    /// <summary>A map moving each bus-less id in <paramref name="back"/> to its numbered id.</summary>
    public static SmbusIdMap Back(IEnumerable<KeyValuePair<string, string>> back) =>
        new(new HashSet<string>(StringComparer.Ordinal), new Dictionary<string, string>(back, StringComparer.Ordinal));

    /// <summary>What every document on this PC should hold, from the persisted state: moved pairs forward, moved pairs that turned shared back.</summary>
    public static SmbusIdMap Heal(SmbusIdState state)
    {
        var forward = new HashSet<string>(StringComparer.Ordinal);
        var back = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (id, origin) in state.Busless)
        {
            if (state.Shared.Contains(id))
            {
                back[id] = origin;
            }
            else
            {
                forward.Add(id);
            }
        }
        return new SmbusIdMap(forward, back);
    }

    /// <summary>Both maps' moves; <paramref name="other"/> wins where they name the same id.</summary>
    public SmbusIdMap Merge(SmbusIdMap other)
    {
        var next = Copy();
        foreach (var id in other._forward)
        {
            next._back.Remove(id);
            next._forward.Add(id);
            next._current.Remove(id);
            next._merge.Remove(id);
            if (other._current.TryGetValue(id, out var current))
            {
                next._current[id] = current;
            }
            if (other._merge.Contains(id))
            {
                next._merge.Add(id);
            }
        }
        foreach (var (id, origin) in other._back)
        {
            next._forward.Remove(id);
            next._current.Remove(id);
            next._merge.Remove(id);
            next._back[id] = origin;
        }
        return next;
    }

    /// <summary>This map without <paramref name="ids"/> in either direction.</summary>
    public SmbusIdMap Without(IEnumerable<string> ids)
    {
        var next = Copy();
        foreach (var id in ids)
        {
            next._forward.Remove(id);
            next._back.Remove(id);
            next._current.Remove(id);
            next._merge.Remove(id);
        }
        return next;
    }

    /// <summary>This map with <paramref name="ids"/>, forward pairs with a live device, merging keys saved under several bus numbers.</summary>
    public SmbusIdMap WithMerge(IEnumerable<string> ids)
    {
        var next = Copy();
        next._merge.UnionWith(ids.Where(next._current.ContainsKey));
        return next;
    }

    /// <summary>True when keys of <paramref name="id"/> saved under several bus numbers merge instead of staying numbered.</summary>
    public bool Merges(string id) => _merge.Contains(id);

    private SmbusIdMap Copy() => new(
        new HashSet<string>(_forward, StringComparer.Ordinal),
        new Dictionary<string, string>(_back, StringComparer.Ordinal),
        new Dictionary<string, string>(_current, StringComparer.Ordinal),
        new HashSet<string>(_merge, StringComparer.Ordinal));

    /// <summary>Where keys meet on one bus-less id, the lowest rank wins: 0 a key under the device's current bus number, 1 any other moved key.</summary>
    public int Rank(string key)
    {
        foreach (Match m in NumberedId().Matches(key))
        {
            var candidate = m.Groups["pre"].Value + m.Groups["post"].Value;
            if (BaseOf(_forward, candidate) is { } baseId && _current.TryGetValue(baseId, out var current))
            {
                return m.Value.StartsWith(current, StringComparison.Ordinal)
                    && (m.Value.Length == current.Length || m.Value[current.Length] is '-' or ':') ? 0 : 1;
            }
        }
        return 1;
    }

    /// <summary>The bus-less ids this map moves bus-numbered keys to.</summary>
    public IReadOnlyCollection<string> Ids => _forward;

    /// <summary>True when no key can move.</summary>
    public bool IsEmpty => _forward.Count == 0 && _back.Count == 0;

    /// <summary>Cheap pre-check on raw file text before parsing it.</summary>
    public bool MightMatch(string text) =>
        (_forward.Count > 0 && text.Contains("___dev_i2c-", StringComparison.Ordinal))
        || _back.Keys.Any(id => text.Contains(id, StringComparison.Ordinal));

    /// <summary><paramref name="value"/> with every id this map moves replaced, or the same instance when none is.</summary>
    public string Rewrite(string value)
    {
        var result = value;
        if (_forward.Count > 0 && value.Contains("___dev_i2c-", StringComparison.Ordinal))
        {
            result = NumberedId().Replace(result, m =>
            {
                var candidate = m.Groups["pre"].Value + m.Groups["post"].Value;
                return BaseOf(_forward, candidate) is null ? m.Value : candidate;
            });
        }
        if (_back.Count > 0 && _back.Keys.Any(id => result.Contains(id, StringComparison.Ordinal)))
        {
            result = LocationId().Replace(result, m => BaseOf(_back.Keys, m.Value) is { } id ? _back[id] + m.Value[id.Length..] : m.Value);
        }
        return string.Equals(result, value, StringComparison.Ordinal) ? value : result;
    }

    /// <summary>Adds each bus-numbered id in <paramref name="value"/> that moves forward, as bus-less id to numbered id.</summary>
    public void CollectNumbered(string value, Dictionary<string, HashSet<string>> into)
    {
        if (_forward.Count == 0 || !value.Contains("___dev_i2c-", StringComparison.Ordinal))
        {
            return;
        }
        foreach (Match m in NumberedId().Matches(value))
        {
            var candidate = m.Groups["pre"].Value + m.Groups["post"].Value;
            if (BaseOf(_forward, candidate) is not { } baseId)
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

    /// <summary>The longest of <paramref name="ids"/> that <paramref name="candidate"/> is or extends with a "-" suffix (a zone index).</summary>
    private static string? BaseOf(IEnumerable<string> ids, string candidate)
    {
        string? best = null;
        foreach (var id in ids)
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

/// <summary>The persisted Linux i2c id state: moved pairs with the numbered id their keys came from, and pairs that keep numbered ids.</summary>
public readonly record struct SmbusIdState(IReadOnlyDictionary<string, string> Busless, IReadOnlySet<string> Shared)
{
    public static SmbusIdState Of(Nexus.Service.Persistence.DevicesSettings d) =>
        new(new Dictionary<string, string>(d.SmbusBuslessIds, StringComparer.Ordinal), d.SmbusSharedIds.ToHashSet(StringComparer.Ordinal));
}
