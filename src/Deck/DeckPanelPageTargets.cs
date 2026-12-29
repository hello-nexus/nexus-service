using System;
using System.Collections.Generic;
using Nexus.Service.Persistence;

namespace Nexus.Service.Deck;

/// <summary>
/// Within one preset, two keys never go to the same panel page. The first key in page, slot
/// and folder order keeps it; every later one gets an empty page id, which the editor shows as
/// "Choose a page" and a press ignores.
/// </summary>
public static class DeckPanelPageTargets
{
    public static bool ClearDuplicates(DeckConfig? deck)
    {
        if (deck?.Pages is null)
        {
            return false;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var changed = false;
        foreach (var page in deck.Pages)
        {
            if (page is not null && Visit(page.Slots, seen))
            {
                changed = true;
            }
        }
        return changed;
    }

    public static bool ClearDuplicates(NexusSettings settings)
    {
        var changed = false;
        foreach (var preset in settings.StreamDeck?.Presets ?? [])
        {
            if (preset is not null && ClearDuplicates(preset.Deck))
            {
                changed = true;
            }
        }
        return changed;
    }

    // A key is visited before the keys inside its folder; the web editor walks in the same order.
    private static bool Visit(List<DeckSlot>? slots, HashSet<string> seen)
    {
        if (slots is null)
        {
            return false;
        }
        var changed = false;
        foreach (var slot in slots)
        {
            if (slot is null)
            {
                continue;
            }
            var action = slot.Action;
            if (action is { Type: "panelPage", Op: "goto" } && !string.IsNullOrEmpty(action.PageId)
                && !seen.Add((action.DeviceId ?? "") + "\n" + action.PageId))
            {
                action.PageId = "";
                changed = true;
            }
            if (slot.Folder is not null && Visit(slot.Folder.Slots, seen))
            {
                changed = true;
            }
        }
        return changed;
    }
}
