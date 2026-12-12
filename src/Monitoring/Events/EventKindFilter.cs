using System;
using System.Collections.Generic;
using System.Linq;

namespace Nexus.Service.Monitoring.Events;

/// <summary>Include and exclude lists over MonitoringEvent.Kind. An entry ending in "." is a prefix
/// ("auto." matches every auto.* kind); any other entry is an exact, case-sensitive match.</summary>
public sealed class EventKindFilter
{
    public const int MaxEntries = 32;
    public const int MaxEntryLength = 64;

    private readonly string[] _include;
    private readonly string[] _exclude;

    public EventKindFilter(IEnumerable<string>? include, IEnumerable<string>? exclude)
    {
        _include = (include ?? Array.Empty<string>()).ToArray();
        _exclude = (exclude ?? Array.Empty<string>()).ToArray();
    }

    public bool IsEmpty => _include.Length == 0 && _exclude.Length == 0;

    public bool Matches(string kind) =>
        (_include.Length == 0 || Any(_include, kind)) && !Any(_exclude, kind);

    private static bool Any(string[] entries, string kind)
    {
        foreach (var entry in entries)
        {
            if (entry.EndsWith('.') ? kind.StartsWith(entry, StringComparison.Ordinal) : string.Equals(kind, entry, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Parses a comma list. Empty entries are ignored; more than <see cref="MaxEntries"/> entries or an
    /// entry longer than <see cref="MaxEntryLength"/> is an error.</summary>
    public static bool TryParseList(string? raw, out List<string> entries, out string? error)
    {
        entries = new List<string>();
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }
        foreach (var part in raw.Split(','))
        {
            var entry = part.Trim();
            if (entry.Length == 0)
            {
                continue;
            }
            if (entry == ".")
            {
                error = "a bare \".\" is not a valid kind prefix";
                return false;
            }
            if (entry.Length > MaxEntryLength)
            {
                error = $"a kind entry is longer than {MaxEntryLength} characters";
                return false;
            }
            if (entries.Count >= MaxEntries)
            {
                error = $"at most {MaxEntries} kind entries are allowed";
                return false;
            }
            entries.Add(entry);
        }
        return true;
    }
}
