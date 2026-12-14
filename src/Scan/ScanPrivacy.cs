using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nexus.Service.Scan;

public sealed record ScanExplainBatch(List<ScanExplainItem> Items, Dictionary<string, string> KeyMap)
{
    /// <summary>Items whose request is the same as an earlier one's (private text removed made them alike): request key to their item keys. They take that request's answer.</summary>
    public Dictionary<string, List<string>> Twins { get; } = new(StringComparer.Ordinal);
}

/// <summary>Builds what may leave the PC: names, publishers, signers and exe file names only, never paths, command lines, user names or user-authored items.</summary>
public static partial class ScanPrivacy
{
    public const int MaxFieldLength = 160;

    [GeneratedRegex(@"S-1-\d+(?:-\d+)+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Sid();

    [GeneratedRegex(@"[A-Za-z]:[\\/][^\s""']*", RegexOptions.CultureInvariant)]
    private static partial Regex FilePath();

    [GeneratedRegex(@"\\\\[^\s""']+", RegexOptions.CultureInvariant)]
    private static partial Regex UncPath();

    [GeneratedRegex(@"[^\s@]+@[^\s@]+\.[^\s@]+", RegexOptions.CultureInvariant)]
    private static partial Regex Email();

    public static string Scrub(string? value, IEnumerable<string> privateTokens)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }
        var text = new string(value.Where(c => !char.IsControl(c)).ToArray());
        text = Sid().Replace(text, "");
        text = UncPath().Replace(FilePath().Replace(text, ""), "");
        text = Email().Replace(text, "");
        foreach (var token in privateTokens.OrderByDescending(t => t.Length))
        {
            if (token.Length >= 2)
            {
                text = text.Replace(token, "", StringComparison.OrdinalIgnoreCase);
            }
        }
        text = Regex.Replace(text, @"\s{2,}", " ").Trim();
        return text.Length <= MaxFieldLength ? text : text[..MaxFieldLength];
    }

    public static ScanExplainBatch Build(IEnumerable<ScanItem> items, IEnumerable<string> privateTokens)
    {
        var tokens = privateTokens.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
        var batch = new ScanExplainBatch(new List<ScanExplainItem>(), new Dictionary<string, string>(StringComparer.Ordinal));
        foreach (var item in items)
        {
            if (item.LocalClass is not null)
            {
                continue;
            }
            var installed = item.PrimaryKind is ScanKinds.App or ScanKinds.StoreApp;
            var request = new ScanExplainItem
            {
                Name = Scrub(item.Name, tokens),
                Publisher = installed ? NullIfEmpty(Scrub(item.Publisher, tokens)) : null,
                Signer = installed ? null : NullIfEmpty(Scrub(item.Signer, tokens)),
                Exe = installed ? null : NullIfEmpty(Scrub(ScanPaths.FileName(item.ExeName), tokens)),
                Kind = item.PrimaryKind,
            };
            if (request.Name.Length == 0)
            {
                continue;
            }
            var key = ScanKey.ForRequest(request.Kind, request.Name, request.Publisher, request.Signer, request.Exe);
            if (batch.KeyMap.TryAdd(key, item.Key))
            {
                batch.Items.Add(request);
            }
            else if (batch.KeyMap[key] != item.Key)
            {
                if (!batch.Twins.TryGetValue(key, out var twins))
                {
                    batch.Twins[key] = twins = new List<string>();
                }
                twins.Add(item.Key);
            }
        }
        return batch;
    }

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;
}
