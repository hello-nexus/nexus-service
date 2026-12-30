using System;
using System.Collections.Generic;
using System.Linq;

namespace Nexus.Service.Profiles;

/// <summary>Rules every preset list with a "no preset" state shares, so the live setup is never dropped or left unowned.</summary>
public static class PresetListRules
{
    /// <summary>Stem of the name the live setup is saved under when the caller sends none.</summary>
    public const string DefaultNameStem = "Preset";

    /// <summary>Fresh (stock defaults) from no preset would discard the only copy of the live setup, so it is honored only with a preset active.</summary>
    public static bool StartsFresh(bool requestedFresh, bool hasActive) => requestedFresh && hasActive;

    /// <summary>Whether <paramref name="adding"/> more presets fit under <paramref name="cap"/>, counting the save of the live setup when none is active.</summary>
    public static bool Fits(int count, bool hasActive, int cap, int adding = 1) =>
        count + adding + (hasActive ? 0 : 1) <= cap;

    /// <summary>The name for the saved live setup: <paramref name="requested"/> made unique, or the first free "Preset N" from <paramref name="firstNumber"/> (default: the list's next number).</summary>
    public static string LiveName(string? requested, IReadOnlyCollection<string> taken, int maxLength = 20, int? firstNumber = null)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            return PresetPackage.DedupeName(requested, taken, DefaultNameStem, maxLength);
        }
        var names = new HashSet<string>(taken.Select(n => (n ?? "").Trim()), StringComparer.OrdinalIgnoreCase);
        for (var n = firstNumber ?? taken.Count + 1; ; n++)
        {
            var candidate = $"{DefaultNameStem} {n}";
            if (!names.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>With no preset active, saves the live setup through <paramref name="saveLive"/> (which adds it and makes it active) and returns its name; null otherwise.</summary>
    public static string? SaveLiveIfNone(bool hasActive, string? requestedName, IReadOnlyCollection<string> taken, Action<string> saveLive, int maxLength = 20, int? firstNumber = null)
    {
        if (hasActive)
        {
            return null;
        }
        var name = LiveName(requestedName, taken, maxLength, firstNumber);
        saveLive(name);
        return name;
    }

    /// <summary>Index of the preset to load after removing the active one at <paramref name="removedIndex"/>: the next one, else the previous one; -1 when none are left.</summary>
    public static int NextAfterDelete(int removedIndex, int remainingCount) =>
        remainingCount <= 0 ? -1 : Math.Clamp(removedIndex, 0, remainingCount - 1);
}
