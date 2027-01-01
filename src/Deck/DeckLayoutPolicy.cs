using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Models.Panel;
using Nexus.Service.Serialization;

namespace Nexus.Service.Deck;

/// <summary>
/// What a panel session may do with the deck keys in its own layout. A paired
/// panel presses keys; it does not get to author the ones that name a file, a
/// key chord, text, or an audio file, because the service executes those in
/// the console user's session and that is code execution as the user. Such
/// keys are authored from the desktop app and only triggered from a panel,
/// through <c>POST /panel/deck/dispatch</c> (PanelDeckRoutes).
/// </summary>
public static class DeckLayoutPolicy
{
    public const string DeckWidgetType = "deck";
    private const string DeckConfigKey = "deck";

    private static readonly HashSet<string> PrivilegedTypes = new(StringComparer.Ordinal)
    {
        "openFile", "openFolder", "hotkey", "hotkeySwitch", "text", "playAudio",
    };

    // A nexus action is privileged by its op, not its type: writing a device's own settings has no panel-safe route.
    private static bool IsPrivilegedNexusOp(DeckAction action) =>
        action.Type == "nexus" && action.NexusAction?.Op == "deviceSetting";

    private static bool IsPrivilegedLaunchApp(DeckAction action, Func<string, bool>? isListed) =>
        action.Type == "launchApp" &&
        Nexus.Service.Activity.ShortcutTargets.IsDirectTarget(action.AppId) &&
        !(isListed?.Invoke(action.AppId!.Trim()) ?? false);

    /// <summary>The deck config a deck widget carries under <c>config.deck</c>, or null for any other widget.</summary>
    public static DeckConfig? ReadDeckConfig(PanelWidgetDto widget)
    {
        if (!string.Equals(widget.Type, DeckWidgetType, StringComparison.Ordinal))
        {
            return null;
        }
        if (widget.Config is null || !widget.Config.TryGetValue(DeckConfigKey, out var raw) || raw.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize(raw, AppJsonContext.Default.DeckConfig);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>True for a deck widget whose stored config is present but does not read as a deck.</summary>
    public static bool HasUnreadableDeckConfig(PanelWidgetDto widget, out string raw)
    {
        raw = "";
        if (!string.Equals(widget.Type, DeckWidgetType, StringComparison.Ordinal)
            || widget.Config is null || !widget.Config.TryGetValue(DeckConfigKey, out var config)
            || config.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            || ReadDeckConfig(widget) is not null)
        {
            return false;
        }
        raw = config.GetRawText();
        return true;
    }

    /// <summary>
    /// True when <paramref name="incoming"/> carries a privileged action that
    /// <paramref name="stored"/> does not already hold verbatim. Rearranging,
    /// copying, relabelling or deleting existing keys stays allowed; authoring a
    /// new file / hotkey / text / audio key, or changing what one does, does not.
    /// </summary>
    public static bool IntroducesPrivilegedActions(PanelLayoutDto? incoming, PanelLayoutDto? stored, Func<string, bool>? isListed = null)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var action in PrivilegedActions(stored, isListed))
        {
            known.Add(Serialize(action));
        }
        foreach (var action in PrivilegedActions(incoming, isListed))
        {
            if (!known.Contains(Serialize(action)))
            {
                return true;
            }
        }
        return false;
    }

    public static IEnumerable<DeckAction> PrivilegedActions(PanelLayoutDto? layout, Func<string, bool>? isListed = null)
    {
        if (layout is null)
        {
            yield break;
        }
        foreach (var widget in layout.AllWidgets())
        {
            foreach (var action in PrivilegedActions(ReadDeckConfig(widget), isListed))
            {
                yield return action;
            }
        }
    }

    public static IEnumerable<DeckAction> PrivilegedActions(DeckConfig? config, Func<string, bool>? isListed = null)
    {
        if (config is null)
        {
            yield break;
        }
        foreach (var deckPage in config.Pages)
        {
            foreach (var action in PrivilegedActions(deckPage.Slots, isListed))
            {
                yield return action;
            }
            foreach (var action in PrivilegedDialActions(deckPage.Dials, isListed))
            {
                yield return action;
            }
            foreach (var action in PrivilegedDialActions(deckPage.KeptDials, isListed))
            {
                yield return action;
            }
        }
    }

    private static IEnumerable<DeckAction> PrivilegedDialActions(List<DeckDial>? dials, Func<string, bool>? isListed)
    {
        foreach (var dialAction in DeckDials.AllActions(dials))
        {
            foreach (var action in PrivilegedActions(dialAction, isListed))
            {
                yield return action;
            }
        }
    }

    /// <summary>Same privileged-action-introduction check as the panel-layout overload, for a host-wide preset's own config (POST/PUT /deck/presets).</summary>
    public static bool IntroducesPrivilegedActions(DeckConfig? incoming, DeckConfig? stored, Func<string, bool>? isListed = null)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var action in PrivilegedActions(stored, isListed))
        {
            known.Add(Serialize(action));
        }
        foreach (var action in PrivilegedActions(incoming, isListed))
        {
            if (!known.Contains(Serialize(action)))
            {
                return true;
            }
        }
        return false;
    }

    private static IEnumerable<DeckAction> PrivilegedActions(List<DeckSlot> slots, Func<string, bool>? isListed)
    {
        foreach (var slot in slots)
        {
            foreach (var action in PrivilegedActions(slot.Action, isListed))
            {
                yield return action;
            }
            if (slot.Folder is not null)
            {
                foreach (var action in PrivilegedActions(slot.Folder.Slots, isListed))
                {
                    yield return action;
                }
                foreach (var action in PrivilegedDialActions(slot.Folder.Dials, isListed))
                {
                    yield return action;
                }
            }
        }
    }

    private static IEnumerable<DeckAction> PrivilegedActions(DeckAction? action, Func<string, bool>? isListed)
    {
        if (action is null)
        {
            yield break;
        }
        if (PrivilegedTypes.Contains(action.Type) || IsPrivilegedNexusOp(action) || IsPrivilegedLaunchApp(action, isListed))
        {
            yield return action;
            yield break;
        }
        if (action.Steps is not null)
        {
            foreach (var step in action.Steps)
            {
                foreach (var nested in PrivilegedActions(step.Action, isListed))
                {
                    yield return nested;
                }
            }
        }
        foreach (var nested in PrivilegedActions(action.On, isListed))
        {
            yield return nested;
        }
        foreach (var nested in PrivilegedActions(action.Off, isListed))
        {
            yield return nested;
        }
    }

    /// <summary>The stable wire id of a privileged action's kind, as an import confirmation lists it.</summary>
    public static string PrivilegedKind(DeckAction action) => action.Type switch
    {
        "launchApp" => "unlistedApp",
        "nexus" => "deviceSetting",
        _ => action.Type,
    };

    /// <summary>Clears every key and dial action in <paramref name="deck"/> that holds a privileged one; labels and icons stay.</summary>
    public static void StripPrivileged(DeckConfig deck, Func<string, bool>? isListed)
    {
        foreach (var page in deck.Pages)
        {
            StripSlots(page.Slots, isListed);
            StripDials(page.Dials, isListed);
        }
    }

    /// <summary><see cref="StripPrivileged(DeckConfig, Func{string, bool}?)"/> over the decks deck widgets carry inline.</summary>
    public static void StripPrivileged(PanelLayoutDto? layout, Func<string, bool>? isListed)
    {
        if (layout is null)
        {
            return;
        }
        foreach (var widget in layout.AllWidgets())
        {
            if (ReadDeckConfig(widget) is { } deck && PrivilegedActions(deck, isListed).Any())
            {
                StripPrivileged(deck, isListed);
                widget.Config![DeckConfigKey] = JsonSerializer.SerializeToElement(deck, AppJsonContext.Default.DeckConfig);
            }
        }
    }

    private static void StripSlots(List<DeckSlot> slots, Func<string, bool>? isListed)
    {
        foreach (var slot in slots)
        {
            if (PrivilegedActions(slot.Action, isListed).Any())
            {
                slot.Action = null;
            }
            if (slot.Folder is not null)
            {
                StripSlots(slot.Folder.Slots, isListed);
                StripDials(slot.Folder.Dials, isListed);
            }
        }
    }

    private static void StripDials(List<DeckDial>? dials, Func<string, bool>? isListed)
    {
        foreach (var dial in DeckDials.Flatten(dials))
        {
            if (PrivilegedDialActions([dial], isListed).Any())
            {
                dial.Action = null;
            }
        }
    }

    private static string Serialize(DeckAction action)
        => JsonSerializer.Serialize(action, AppJsonContext.Default.DeckAction);
}
