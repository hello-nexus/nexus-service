using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Hotkeys;
using Nexus.Service.Models.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;

namespace Nexus.Service.Deck;

/// <summary>Which deck actions reach outside Nexus, and whether a save introduces one. Used to refuse rep-marked saves during Remote Assist.</summary>
public static class DeckActionPolicy
{
    private const int MaxDepth = 16;

    private static readonly HashSet<string> OsTypes = new(StringComparer.Ordinal)
    {
        "launchApp", "openFile", "openFolder", "openUrl", "hotkey", "hotkeySwitch", "text", "power", "playAudio", "soundpad",
    };

    private static readonly HashSet<string> OsSystemOps = new(StringComparer.Ordinal)
    {
        "openSettings", "screenshot", "screenRecord", "taskManager", "mediaPlayPause", "mediaNext", "mediaPrev",
    };

    /// <summary>True when the action, or any sequence step or toggle branch under it, launches, opens, types, powers or captures outside Nexus.</summary>
    public static bool TouchesOs(DeckAction? action) => TouchesOs(action, 0);

    private static bool TouchesOs(DeckAction? action, int depth)
    {
        if (action is null)
            return false;
        // Past the depth bound the tree is refused rather than walked.
        if (depth > MaxDepth)
            return true;
        if (OsTypes.Contains(action.Type))
            return true;
        if (action.Type == "system" && action.SystemAction?.Op is { } op && OsSystemOps.Contains(op))
            return true;
        if (action.Type == "monitoring" && action.Press == "taskManager")
            return true;
        if (action.Steps is not null && action.Steps.Any(step => TouchesOs(step?.Action, depth + 1)))
            return true;
        return TouchesOs(action.On, depth + 1) || TouchesOs(action.Off, depth + 1);
    }

    /// <summary>Every top-level action in a deck config that touches the OS.</summary>
    public static IEnumerable<DeckAction> OsTouchingActions(DeckConfig? config)
    {
        if (config is null)
            yield break;
        foreach (var page in config.Pages)
        {
            foreach (var action in OsTouchingActions(page.Slots, page.Dials))
                yield return action;
        }
    }

    public static IEnumerable<DeckAction> OsTouchingActions(PanelLayoutDto? layout)
    {
        if (layout is null)
            yield break;
        foreach (var page in layout.Pages)
        {
            foreach (var widget in page.Widgets)
            {
                foreach (var action in OsTouchingActions(DeckLayoutPolicy.ReadDeckConfig(widget)))
                    yield return action;
            }
        }
        if (layout.Docked is not null)
        {
            foreach (var widget in layout.Docked)
            {
                foreach (var action in OsTouchingActions(DeckLayoutPolicy.ReadDeckConfig(widget)))
                    yield return action;
            }
        }
    }

    /// <summary>Every OS-touching action a settings document carries: deck presets, the dashboard layout and its presets.</summary>
    public static IEnumerable<DeckAction> OsTouchingActions(NexusSettings? settings)
    {
        if (settings is null)
            yield break;
        foreach (var preset in settings.StreamDeck.Presets)
        {
            foreach (var action in OsTouchingActions(preset.Deck))
                yield return action;
        }
        foreach (var instance in settings.StreamDeck.Instances.Values)
        {
            foreach (var action in OsTouchingActions(instance.PageSwitcherDeck))
                yield return action;
        }
        foreach (var action in OsTouchingActions(settings.Panel.DashboardLayout))
            yield return action;
        foreach (var action in OsTouchingActions(settings.Panel.DashboardPresets))
            yield return action;
    }

    public static IEnumerable<DeckAction> OsTouchingActions(IEnumerable<DashboardPreset>? presets)
    {
        foreach (var preset in presets ?? [])
        {
            foreach (var action in OsTouchingActions(preset.Layout))
                yield return action;
        }
    }

    public static IEnumerable<DeckAction> OsTouchingActions(HotkeyBinding? binding)
    {
        if (binding?.Target.Action is { } action && TouchesOs(action))
            yield return action;
    }

    private static IEnumerable<DeckAction> OsTouchingActions(List<DeckSlot> slots, List<DeckDial>? dials)
    {
        foreach (var slot in slots)
        {
            if (TouchesOs(slot.Action))
                yield return slot.Action!;
            if (slot.Folder is not null)
            {
                foreach (var action in OsTouchingActions(slot.Folder.Slots, slot.Folder.Dials))
                    yield return action;
            }
        }
        foreach (var action in DeckDials.AllActions(dials))
        {
            if (TouchesOs(action))
                yield return action;
        }
    }

    /// <summary>True when <paramref name="incoming"/> holds an OS-touching action that <paramref name="stored"/> does not already hold verbatim.</summary>
    public static bool IntroducesOsTouching(IEnumerable<DeckAction> incoming, IEnumerable<DeckAction> stored)
    {
        var known = new HashSet<string>(stored.Select(Serialize), StringComparer.Ordinal);
        return incoming.Any(action => !known.Contains(Serialize(action)));
    }

    public static bool IntroducesOsTouching(DeckConfig? incoming, DeckConfig? stored)
        => IntroducesOsTouching(OsTouchingActions(incoming), OsTouchingActions(stored));

    public static bool IntroducesOsTouching(PanelLayoutDto? incoming, PanelLayoutDto? stored)
        => IntroducesOsTouching(OsTouchingActions(incoming), OsTouchingActions(stored));

    public static bool IntroducesOsTouching(NexusSettings? incoming, NexusSettings? stored)
        => IntroducesOsTouching(OsTouchingActions(incoming), OsTouchingActions(stored));

    public static bool IntroducesOsTouching(IEnumerable<DashboardPreset>? incoming, NexusSettings? stored)
        => IntroducesOsTouching(OsTouchingActions(incoming), OsTouchingActions(stored));

    public static bool IntroducesOsTouching(HotkeyBinding? incoming, HotkeyBinding? stored)
        => IntroducesOsTouching(OsTouchingActions(incoming), OsTouchingActions(stored));

    private static string Serialize(DeckAction action) => JsonSerializer.Serialize(action, AppJsonContext.Default.DeckAction);
}
