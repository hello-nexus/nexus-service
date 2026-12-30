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

    internal static void LogMergedOnce(string id, string current) =>
        LogOnce("merged:" + id, $"[openrgb] {id} held RAM settings under several /dev/i2c bus numbers; merged, {current} winning");

    internal static void LogSharedOnce(string id) =>
        LogOnce(id, $"[openrgb] {id} names more than one device (same i2c adapter name and address); they keep their /dev/i2c bus-numbered ids");

    internal static void LogOnce(string key, string message, bool warn = false)
    {
        lock (s_logLock)
        {
            if (!s_loggedShared.Add(key))
            {
                return;
            }
        }
        if (warn)
        {
            ServiceLog.Warn(message);
        }
        else
        {
            ServiceLog.Info(message);
        }
    }
}

/// <summary>Moves saved Linux i2c keys: bus-numbered ones to the bus-less id of a forward pair, and the keys of a bus-less id that turned shared to the numbered id of each of its devices.</summary>
public sealed partial class SmbusIdMap
{
    // A sanitized id is letters, digits, '_' and '-'; the bus token is " (/dev/i2c-N)" sanitized.
    [GeneratedRegex(@"(?<![\p{L}\p{Nd}_-])(?<pre>openrgb-l-I2C__[\p{L}\p{Nd}_-]*?)___dev_i2c-[0-9]+_(?<post>[\p{L}\p{Nd}_-]*)")]
    private static partial Regex NumberedId();

    [GeneratedRegex(@"(?<![\p{L}\p{Nd}_-])openrgb-l-I2C__[\p{L}\p{Nd}_-]*")]
    private static partial Regex LocationId();

    private readonly HashSet<string> _forward = new(StringComparer.Ordinal);
    /// <summary>Bus-less id to the numbered ids its keys are copied to.</summary>
    private readonly Dictionary<string, List<string>> _copy = new(StringComparer.Ordinal);
    /// <summary>Forward pair to the numbered id whose keys win: the live device's now, or the recorded one.</summary>
    private readonly Dictionary<string, string> _current = new(StringComparer.Ordinal);
    /// <summary>Forward pairs whose keys under several bus numbers merge, <see cref="_current"/>'s winning.</summary>
    private readonly HashSet<string> _merge = new(StringComparer.Ordinal);
    /// <summary>Forward pairs that move only from the numbered ids they were known under: a file holding another keeps those keys.</summary>
    private readonly Dictionary<string, HashSet<string>> _pinned = new(StringComparer.Ordinal);

    public static readonly SmbusIdMap Empty = new();

    /// <summary>A forward map for <paramref name="ids"/>, keeping each that exactly one of <paramref name="devices"/> has.</summary>
    public static SmbusIdMap For(IReadOnlyList<RgbDevice> devices, IEnumerable<string> ids)
    {
        var wanted = ids.ToHashSet(StringComparer.Ordinal);
        var counts = OpenRgbSmbusIds.CountLocationIds(devices);
        var map = new SmbusIdMap();
        foreach (var d in devices)
        {
            if (OpenRgbSmbusIds.BuslessId(d) is { } id && wanted.Contains(id) && counts[id] == 1)
            {
                map._forward.Add(id);
                map._current[id] = OpenRgbSmbusIds.NumberedId(d);
                if (d.Type == OpenRgbSmbusIds.DramType)
                {
                    map._merge.Add(id);
                }
            }
        }
        return map;
    }

    /// <summary>A map copying the keys of each bus-less id in <paramref name="copies"/> to its numbered ids.</summary>
    public static SmbusIdMap Copy(IEnumerable<KeyValuePair<string, List<string>>> copies)
    {
        var map = new SmbusIdMap();
        foreach (var (id, targets) in copies)
        {
            map._copy[id] = [.. targets];
        }
        return map;
    }

    /// <summary>What every document on this PC should hold, from the persisted state.</summary>
    public static SmbusIdMap Heal(SmbusIdState state)
    {
        var map = new SmbusIdMap();
        foreach (var (id, moved) in state.Busless)
        {
            if (moved.CopiedTo is { Count: > 0 } targets)
            {
                map._copy[id] = [.. targets];
            }
            else if (!state.Shared.Contains(id))
            {
                map._forward.Add(id);
                map._current[id] = moved.Origin;
                if (moved.Ram)
                {
                    map._merge.Add(id);
                }
                else
                {
                    map._pinned[id] = new HashSet<string>([moved.Origin, .. moved.MovedFrom ?? []], StringComparer.Ordinal);
                }
            }
        }
        return map;
    }

    /// <summary>Both maps' moves; <paramref name="other"/> wins where they name the same id.</summary>
    public SmbusIdMap Merge(SmbusIdMap other)
    {
        var next = Clone();
        foreach (var id in other._forward.Concat(other._copy.Keys))
        {
            next.Remove(id);
        }
        next._forward.UnionWith(other._forward);
        next._merge.UnionWith(other._merge);
        foreach (var (id, allowed) in other._pinned)
        {
            next._pinned[id] = new HashSet<string>(allowed, StringComparer.Ordinal);
        }
        foreach (var (id, current) in other._current)
        {
            next._current[id] = current;
        }
        foreach (var (id, targets) in other._copy)
        {
            next._copy[id] = [.. targets];
        }
        return next;
    }

    /// <summary>This map without <paramref name="ids"/> in either direction.</summary>
    public SmbusIdMap Without(IEnumerable<string> ids)
    {
        var next = Clone();
        foreach (var id in ids)
        {
            next.Remove(id);
        }
        return next;
    }

    /// <summary>This map where keys of <paramref name="ids"/> under several bus numbers do not merge.</summary>
    public SmbusIdMap WithoutMerge(IEnumerable<string> ids)
    {
        var next = Clone();
        next._merge.ExceptWith(ids);
        return next;
    }

    private void Remove(string id)
    {
        _forward.Remove(id);
        _copy.Remove(id);
        _current.Remove(id);
        _merge.Remove(id);
        _pinned.Remove(id);
    }

    private SmbusIdMap Clone()
    {
        var next = new SmbusIdMap();
        next._forward.UnionWith(_forward);
        next._merge.UnionWith(_merge);
        foreach (var (id, allowed) in _pinned)
        {
            next._pinned[id] = new HashSet<string>(allowed, StringComparer.Ordinal);
        }
        foreach (var (id, current) in _current)
        {
            next._current[id] = current;
        }
        foreach (var (id, targets) in _copy)
        {
            next._copy[id] = [.. targets];
        }
        return next;
    }

    /// <summary>The bus-less ids this map moves bus-numbered keys to.</summary>
    public IReadOnlyCollection<string> Ids => _forward;

    /// <summary>True when keys of <paramref name="id"/> saved under several bus numbers merge instead of staying numbered.</summary>
    public bool Merges(string id) => _merge.Contains(id);

    /// <summary>The numbered id whose keys win for a forward pair, or null.</summary>
    public string? CurrentOf(string id) => _current.GetValueOrDefault(id);

    /// <summary>True when <paramref name="id"/> is pinned to the numbered ids it was known under and <paramref name="numbered"/> is not one of them.</summary>
    public bool Refuses(string id, string numbered) => _pinned.TryGetValue(id, out var allowed) && !allowed.Contains(numbered);

    /// <summary>True when some bus-less id's keys are copied to several numbered ids.</summary>
    public bool HasCopies => _copy.Count > 0;

    /// <summary>True when no key can move.</summary>
    public bool IsEmpty => _forward.Count == 0 && _copy.Count == 0;

    /// <summary>Cheap pre-check on raw file text before parsing it.</summary>
    public bool MightMatch(string text) =>
        (_forward.Count > 0 && text.Contains("___dev_i2c-", StringComparison.Ordinal))
        || _copy.Keys.Any(id => text.Contains(id, StringComparison.Ordinal));

    /// <summary><paramref name="value"/> with every id this map moves replaced (a copied id by its first numbered id), or the same instance when none is.</summary>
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
        if (_copy.Count > 0 && _copy.Keys.Any(id => result.Contains(id, StringComparison.Ordinal)))
        {
            result = LocationId().Replace(result, m => BaseOf(_copy.Keys, m.Value) is { } id ? _copy[id][0] + m.Value[id.Length..] : m.Value);
        }
        return string.Equals(result, value, StringComparison.Ordinal) ? value : result;
    }

    /// <summary>One map per copy of <paramref name="text"/>'s copied ids, each moving them to a single numbered id; null when it holds none.</summary>
    public List<SmbusIdMap>? Variants(string text)
    {
        if (_copy.Count == 0 || !_copy.Keys.Any(id => text.Contains(id, StringComparison.Ordinal)))
        {
            return null;
        }
        var named = LocationId().Matches(text).Select(m => BaseOf(_copy.Keys, m.Value)).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (named.Count == 0)
        {
            return null;
        }
        var count = named.Max(id => _copy[id].Count);
        var variants = new List<SmbusIdMap>(count);
        for (var i = 0; i < count; i++)
        {
            var variant = Clone();
            foreach (var id in named)
            {
                var targets = _copy[id];
                variant._copy[id] = [targets[Math.Min(i, targets.Count - 1)]];
            }
            variants.Add(variant);
        }
        return variants;
    }

    /// <summary>Where keys meet on one bus-less id, the lowest rank wins: 0 a key under the winning bus number, 1 any other moved key.</summary>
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

/// <summary>The persisted Linux i2c id state: moved pairs and pairs that keep numbered ids.</summary>
public readonly record struct SmbusIdState(IReadOnlyDictionary<string, Nexus.Service.Persistence.SmbusMovedId> Busless, IReadOnlySet<string> Shared)
{
    public static SmbusIdState Of(Nexus.Service.Persistence.DevicesSettings d) =>
        new(d.SmbusBuslessIds.ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.Ordinal), d.SmbusSharedIds.ToHashSet(StringComparer.Ordinal));
}
