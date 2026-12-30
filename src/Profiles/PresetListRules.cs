using System;
using System.Collections.Generic;
using System.Linq;

namespace Nexus.Service.Profiles;

/// <summary>
/// Rules every preset list with a "no preset" state shares, so the live setup is never dropped:
/// an action that needs a preset first saves the live setup as one, and deleting the active
/// preset loads a neighbor instead of leaving its settings unowned.
/// </summary>
public static class PresetListRules
{
    /// <summary>Stem of the name the live setup is saved under when the caller sends none.</summary>
    public const string DefaultNameStem = "Preset";

    /// <summary>Fresh (stock defaults) from no preset would discard the only copy of the live setup, so it is honored only with a preset active.</summary>
    public static bool StartsFresh(bool requestedFresh, bool hasActive) => requestedFresh && hasActive;

    /// <summary>Whether <paramref name="adding"/> more presets fit under <paramref name="cap"/>, counting the save of the live setup when none is active.</summary>
    public static bool Fits(int count, bool hasActive, int cap, int adding = 1) =>
        count + adding + (hasActive ? 0 : 1) <= cap;

    /// <summary>The name for the saved live setup: <paramref name="requested"/> made unique, or the first free "Preset N" from the list's next number.</summary>
    public static string LiveName(string? requested, IReadOnlyCollection<string> taken, int maxLength = 20)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            return PresetPackage.DedupeName(requested, taken, DefaultNameStem, maxLength);
        }
        var names = new HashSet<string>(taken.Select(n => (n ?? "").Trim()), StringComparer.OrdinalIgnoreCase);
        for (var n = taken.Count + 1; ; n++)
        {
            var candidate = $"{DefaultNameStem} {n}";
            if (!names.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>
    /// Saves the live setup through <paramref name="saveLive"/> (which adds the preset and makes it active)
    /// when no preset is active. Returns the saved name, or null when a preset was already active.
    /// </summary>
    public static string? SaveLiveIfNone(bool hasActive, string? requestedName, IReadOnlyCollection<string> taken, Action<string> saveLive, int maxLength = 20)
    {
        if (hasActive)
        {
            return null;
        }
        var name = LiveName(requestedName, taken, maxLength);
        saveLive(name);
        return name;
    }

    /// <summary>Index of the preset to load after removing the active one at <paramref name="removedIndex"/>: the next one, else the previous one; -1 when none are left.</summary>
    public static int NextAfterDelete(int removedIndex, int remainingCount) =>
        remainingCount <= 0 ? -1 : Math.Clamp(removedIndex, 0, remainingCount - 1);
}
