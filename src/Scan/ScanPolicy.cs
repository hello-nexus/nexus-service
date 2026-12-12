using System;
using System.Collections.Generic;
using System.Linq;

namespace Nexus.Service.Scan;

public sealed record ScanHardwareVendor(string Name, bool Present, bool NexusControls, long? LastSeenUtcMs = null);

public readonly record struct ScanUseStat(long LastMs, int Days30);

/// <summary>The outside facts an item is judged against: devices Nexus knows, games played and how recently apps were used.</summary>
public sealed class ScanFacts
{
    public static readonly ScanFacts Empty = new();

    public IReadOnlyList<ScanHardwareVendor> Vendors { get; init; } = Array.Empty<ScanHardwareVendor>();
    public IReadOnlySet<string> GameStores { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public int GameCount { get; init; }
    public IReadOnlyDictionary<string, ScanUseStat> Foreground { get; init; } = new Dictionary<string, ScanUseStat>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, ScanUseStat> Seen { get; init; } = new Dictionary<string, ScanUseStat>(StringComparer.OrdinalIgnoreCase);
}

public interface IScanFactsSource
{
    ScanFacts Read(long nowUtcMs);
}

/// <summary>Capabilities and the recommendation, derived from an item at read time so marks and the AI answer take effect at once.</summary>
public static class ScanPolicy
{
    public const int UnusedDays = 60;

    private static readonly (string Kind, string[] Needles)[] GameSoftware =
    {
        ("steam", new[] { "steam" }),
        ("epic", new[] { "epic games", "epic online services", "epicgameslauncher" }),
        ("ea", new[] { "ea app", "ea desktop", "electronic arts", "origin" }),
        ("ubisoft", new[] { "ubisoft", "uplay" }),
        ("battlenet", new[] { "battle net", "blizzard" }),
        ("gog", new[] { "gog galaxy" }),
        ("riot", new[] { "riot vanguard", "riot client", "riot games" }),
        ("anticheat", new[] { "easyanticheat", "easy anti cheat", "battleye", "vanguard", "xigncode", "faceit", "nprotect" }),
        ("xbox", new[] { "xbox", "gaming services", "gamingservices" }),
        ("runtime", new[] { "directx", "visual c", "vcredist", "net runtime", "net desktop runtime", "gameinput", "physx", "openal" }),
    };

    public static void ApplyCapabilities(ScanItem item, bool marked)
    {
        var category = item.Ai?.Category;
        var blocked = item.Status != "present" || item.LocalClass == ScanLocalClass.Nexus || item.NeededByGames
            || marked || category == "essential" || item.IsDriver;
        var microsoftOk = !item.IsMicrosoft;
        item.CanUninstall = !blocked && microsoftOk && item.HasUninstaller;
        item.CanRemoveStoreApp = !blocked && microsoftOk && item.HasStoreApp;
        item.CanStop = !blocked && microsoftOk && item.HasRunning;
        item.CanDisableStartup = !blocked && item.HasStartupEntries && (microsoftOk || category == "bloat");
    }

    public static void ApplyFacts(ScanItem item, IEnumerable<string> names, ScanFacts facts)
    {
        var all = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase) { item.Name };
        var foreground = Best(all, facts.Foreground);
        var seen = Best(all, facts.Seen);
        var use = foreground ?? seen;
        item.LastUsedUtcMs = use?.LastMs;
        item.UsedDays30 = use?.Days30 ?? 0;

        var haystack = " " + string.Join(' ', ScanKey.NormalizePublisher(item.Publisher), ScanKey.NormalizePublisher(item.Signer), ScanKey.NormalizeProduct(item.Name)) + " ";
        ScanHardwareVendor? link = null;
        foreach (var vendor in facts.Vendors)
        {
            var name = ScanKey.NormalizePublisher(vendor.Name);
            if (name.Length < 3 || !haystack.Contains(" " + name + " ", StringComparison.Ordinal))
            {
                continue;
            }
            if (link is null || (vendor.Present && !link.Present))
            {
                link = vendor;
            }
        }
        item.HardwareLink = link is null ? null : new ScanHardwareLink { Vendor = link.Name, Present = link.Present, LastSeenUtcMs = link.LastSeenUtcMs };
        item.NexusReplaces = link is { Present: true, NexusControls: true };
        item.NeededByGames = IsNeededByGames(item, facts);
    }

    public static bool IsNeededByGames(ScanItem item, ScanFacts facts)
    {
        if (facts.GameCount == 0)
        {
            return false;
        }
        var text = " " + string.Join(' ', ScanKey.NormalizePublisher(item.Publisher), ScanKey.NormalizePublisher(item.Signer), ScanKey.NormalizeProduct(item.Name), ScanKey.NormalizeProduct(item.ExeName)) + " ";
        foreach (var (kind, needles) in GameSoftware)
        {
            if (!needles.Any(n => text.Contains(" " + n, StringComparison.Ordinal)))
            {
                continue;
            }
            return kind is "anticheat" or "xbox" or "runtime" || facts.GameStores.Contains(kind);
        }
        return false;
    }

    /// <summary>A recommendation only for what the AI calls bloat or suspicious, or an optional app unused for 60 days with no matching hardware and no game depending on it.</summary>
    public static ScanRecommendation? Recommend(ScanItem item, bool marked, long nowMs)
    {
        if (marked || item.Status != "present" || item.LocalClass is not null || item.NeededByGames || item.Ai is null)
        {
            return null;
        }
        var reasons = new List<string>();
        var category = item.Ai.Category;
        var unused = item.LastUsedUtcMs is not { } last || nowMs - last > (long)TimeSpan.FromDays(UnusedDays).TotalMilliseconds;
        switch (category)
        {
            case "bloat":
                reasons.Add("category-bloat");
                break;
            case "suspicious":
                reasons.Add("category-suspicious");
                break;
            case "optional" when unused && item.HardwareLink?.Present != true:
                reasons.Add("category-optional");
                reasons.Add("unused-60d");
                reasons.Add("hardware-absent");
                break;
            default:
                return null;
        }
        if (category is "bloat" or "suspicious")
        {
            if (unused)
            {
                reasons.Add("unused-60d");
            }
            if (item.HardwareLink?.Present != true)
            {
                reasons.Add("hardware-absent");
            }
        }
        if (item.NexusReplaces)
        {
            reasons.Add("nexus-replaces");
        }
        string? action;
        if (item.IsMicrosoft)
        {
            action = category == "bloat" && item.CanDisableStartup ? ScanActions.DisableStartup : null;
        }
        else
        {
            action = item.CanUninstall ? ScanActions.Uninstall
                : item.CanRemoveStoreApp ? ScanActions.RemoveStoreApp
                : item.CanDisableStartup ? ScanActions.DisableStartup
                : item.CanStop ? ScanActions.Stop
                : null;
        }
        return action is null ? null : new ScanRecommendation { Action = action, Reasons = reasons };
    }

    private static ScanUseStat? Best(HashSet<string> names, IReadOnlyDictionary<string, ScanUseStat> stats)
    {
        ScanUseStat? best = null;
        foreach (var name in names)
        {
            if (stats.TryGetValue(name, out var s))
            {
                best = best is null ? s : new ScanUseStat(Math.Max(best.Value.LastMs, s.LastMs), Math.Max(best.Value.Days30, s.Days30));
            }
        }
        return best;
    }
}
