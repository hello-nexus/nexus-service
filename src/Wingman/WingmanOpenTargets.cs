using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nexus.Service.Widgets.AppActions;

namespace Nexus.Service.Wingman;

/// <summary>The places an option (or an SDK app's nexus.open) may open and, per place, the small whitelist of
/// parameters the web page can honor. A parameter outside the whitelist or with a bad value is dropped; the
/// place still opens. The web keeps its own copy of the same table and validates again.</summary>
public static partial class WingmanOpenTargets
{
    public const int MaxParams = 6;
    public const int MaxValueChars = 120;
    private const int MaxWeeks = 142;

    private sealed record Rule(string Name, string Hint, Func<string, string?> Normalize);

    private static readonly Dictionary<string, string> MetricAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cpu"] = "cpu", ["gpu"] = "gpu", ["memory"] = "memory", ["mem"] = "memory", ["ram"] = "memory",
        ["storage"] = "storage", ["disk"] = "storage", ["network"] = "network", ["net"] = "network",
    };

    private static readonly Dictionary<string, string> DiagnosticsSections = new(StringComparer.OrdinalIgnoreCase)
    {
        ["summary"] = "summary", ["thermals"] = "thermals", ["temps"] = "thermals", ["temperatures"] = "thermals",
        ["storage"] = "storage", ["memory"] = "memory", ["system"] = "system",
    };

    private static readonly Dictionary<string, string> ScreenTimeSections = new(StringComparer.OrdinalIgnoreCase)
    {
        ["day"] = "day", ["week"] = "week", ["month"] = "month", ["app"] = "app",
    };

    private static readonly Dictionary<string, string> SettingsSections = new(StringComparer.OrdinalIgnoreCase)
    {
        ["general"] = "general", ["appearance"] = "appearance", ["lighting-cooling"] = "lighting-cooling",
        ["monitoring"] = "monitoring", ["hotkeys"] = "hotkeys", ["privacy"] = "privacy", ["wingman"] = "wingman",
    };

    private static readonly Dictionary<string, string> ScreentimeSections = new(StringComparer.OrdinalIgnoreCase)
    {
        ["day"] = "day", ["week"] = "week", ["month"] = "month", ["app"] = "app",
    };

    private static readonly Rule[] None = Array.Empty<Rule>();

    // Insertion order is the order the system prompt lists the places in.
    private static readonly (string Place, Rule[] Rules)[] Table =
    {
        ("lighting", None),
        ("lighting.studio", None),
        ("cooling", new[] { Text("fan", "id from get_cooling_state") }),
        ("monitoring", new[]
        {
            Enum("metric", MetricAliases, "cpu|gpu|memory|storage|network"),
            new Rule("range", "7d|24h|90m back from now", NormalizeRange),
            new Rule("from", "local ISO time (to optional)", NormalizeInstant),
            new Rule("to", "local ISO time", NormalizeInstant),
            Text("app", "exact name from get_top_apps"),
        }),
        ("diagnostics", new[] { Enum("section", DiagnosticsSections, "summary|thermals|storage|memory|system") }),
        ("frames", new[] { new Rule("game", "gameKey from get_game_sessions", NormalizeGameKey) }),
        ("profiles", None),
        ("screentime", new[] { Enum("section", ScreenTimeSections, "day|week|month|app") }),
        ("devices", None),
        ("settings", new[] { Enum("section", SettingsSections, string.Join("|", SettingsSections.Keys)) }),
        ("settings.wingman", None),
    };

    private static readonly Dictionary<string, Rule[]> RulesByPlace = Table.ToDictionary(e => e.Place, e => e.Rules, StringComparer.Ordinal);

    public static IReadOnlyList<string> Places { get; } = Table.Select(e => e.Place).ToArray();

    /// <summary>The canonical place id for a model's or app's spelling of it, or null when it names no place.</summary>
    public static string? ResolvePlace(string? raw)
    {
        var id = raw?.Trim();
        return string.IsNullOrEmpty(id) ? null : Places.FirstOrDefault(p => string.Equals(p, id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>One line per place that takes parameters, for the system prompt.</summary>
    public static string PromptHints() => string.Join("; ", Table
        .Where(e => e.Rules.Length > 0)
        .Select(e => e.Place + " " + string.Join(", ", e.Rules.Select(r => r.Name + "=" + r.Hint))));

    /// <summary>The parameters of <paramref name="with"/> the place accepts, normalized; null when none survive.</summary>
    public static Dictionary<string, string>? Sanitize(string place, JsonElement with)
    {
        if (with.ValueKind != JsonValueKind.Object || !RulesByPlace.TryGetValue(place, out var rules) || rules.Length == 0)
        {
            return null;
        }
        var kept = new Dictionary<string, string>(StringComparer.Ordinal);
        var seen = 0;
        foreach (var prop in with.EnumerateObject())
        {
            if (++seen > MaxParams * 2)
            {
                break;
            }
            var rule = rules.FirstOrDefault(r => string.Equals(r.Name, prop.Name, StringComparison.OrdinalIgnoreCase));
            if (rule is null || kept.ContainsKey(rule.Name))
            {
                continue;
            }
            var text = prop.Value.ValueKind switch
            {
                JsonValueKind.String => prop.Value.GetString(),
                JsonValueKind.Number => prop.Value.GetRawText(),
                _ => null,
            };
            if (text is null || text.Length > MaxValueChars * 2)
            {
                continue;
            }
            var value = rule.Normalize(text.Trim());
            if (value is not null)
            {
                kept[rule.Name] = value;
            }
        }
        if (place == "monitoring")
        {
            ReconcileRange(kept);
        }
        return kept.Count == 0 ? null : kept;
    }

    // A relative range wins over an absolute one; an absolute one needs a start and, when it has an end, an earlier start.
    private static void ReconcileRange(Dictionary<string, string> p)
    {
        if (p.ContainsKey("range"))
        {
            p.Remove("from");
            p.Remove("to");
            return;
        }
        if (!p.TryGetValue("from", out var from))
        {
            p.Remove("to");
            return;
        }
        if (p.TryGetValue("to", out var to) && string.CompareOrdinal(from, to) >= 0)
        {
            p.Remove("from");
            p.Remove("to");
        }
    }

    private static Rule Enum(string name, Dictionary<string, string> map, string hint) =>
        new(name, hint, v => map.TryGetValue(v, out var canon) ? canon : null);

    private static Rule Text(string name, string hint) => new(name, hint, NormalizeText);

    private static string? NormalizeText(string v)
    {
        var s = v.Trim();
        if (s.Length == 0 || s.Length > MaxValueChars || s.Any(char.IsControl) || AppActionHelpers.HasInvisibleFormat(s))
        {
            return null;
        }
        return s;
    }

    // GameCatalog.BuildGameKey: <store>:<slug>, the slug being the name's letters and digits. The page puts it in the route unencoded.
    [GeneratedRegex(@"^[a-z0-9]{1,24}:[\p{L}\p{N}]{1,100}$", RegexOptions.CultureInvariant)]
    private static partial Regex GameKeyPattern();

    private static string? NormalizeGameKey(string v) => GameKeyPattern().IsMatch(v) ? v : null;

    [GeneratedRegex("^([1-9][0-9]{0,2})([mhdw])$", RegexOptions.CultureInvariant)]
    private static partial Regex RangePattern();

    private static string? NormalizeRange(string v)
    {
        var m = RangePattern().Match(v.ToLowerInvariant());
        if (!m.Success)
        {
            return null;
        }
        var n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        if (m.Groups[2].Value != "w")
        {
            return m.Value;
        }
        // Weeks are sent as days, and the page reads at most three digits of them.
        return n <= MaxWeeks ? (n * 7).ToString(CultureInfo.InvariantCulture) + "d" : null;
    }

    // An offset-less time is the user's local time, as the history tools read it; the result is fixed-width UTC so two values compare as text.
    private static string? NormalizeInstant(string v) =>
        DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out var t)
            ? t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
            : null;
}
