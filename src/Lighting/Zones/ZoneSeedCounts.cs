using System.Collections.Concurrent;

namespace Nexus.Service.Lighting.Zones;

/// <summary>
/// The LED count each detection seeding path writes for a zone it found unconfigured, noted for every zone it
/// evaluates whether or not it wrote one, so a count still at its seed reads as one no user chose.
/// </summary>
public static class ZoneSeedCounts
{
    private static readonly ConcurrentDictionary<string, int> s_seeds = new(System.StringComparer.Ordinal);

    public static void Note(string zoneId, int seed) => s_seeds[zoneId] = seed;

    /// <summary>True when <paramref name="count"/> is the seed detection noted for <paramref name="zoneId"/>.</summary>
    public static bool IsSeed(string zoneId, int count) => s_seeds.TryGetValue(zoneId, out var seed) && seed == count;
}
