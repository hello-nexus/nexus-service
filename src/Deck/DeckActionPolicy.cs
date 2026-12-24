using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Hotkeys;
using Nexus.Service.Models.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;

namespace Nexus.Service.Deck;

/// <summary>
/// Which deck actions reach outside Nexus, and whether a save introduces one. Used to refuse rep-marked saves during Remote Assist.
/// Routes check their own body first; the settings store checks <see cref="RepGuardedState"/> on every rep-marked write, so a new route is covered without its own check.
/// </summary>
public static class DeckActionPolicy
{
    private const int MaxDepth = 16;

    private const string WebViewWidgetType = "web-view";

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
            if (page.KeptDials is not null)
            {
                foreach (var action in OsTouchingActions(new List<DeckSlot>(), page.KeptDials))
                    yield return action;
            }
        }
    }

    public static IEnumerable<DeckAction> OsTouchingActions(PanelLayoutDto? layout)
    {
        if (layout is null)
            yield break;
        foreach (var widget in layout.AllWidgets())
        {
            foreach (var action in OsTouchingActions(widget))
                yield return action;
        }
        foreach (var (type, config) in layout.SingleWidgetConfigs ?? [])
        {
            foreach (var action in OsTouchingActions(new PanelWidgetDto { Type = type, Config = config }))
                yield return action;
        }
    }

    private static IEnumerable<DeckAction> OsTouchingActions(PanelWidgetDto widget)
    {
        if (DeckLayoutPolicy.ReadDeckConfig(widget) is { } deck)
            return OsTouchingActions(deck);
        // A deck config the service cannot read is refused rather than passed to a client that might.
        return DeckLayoutPolicy.HasUnreadableDeckConfig(widget, out var raw)
            ? [new DeckAction { Type = "launchApp", AppId = raw }]
            : [];
    }

    /// <summary>Every OS-touching action a settings document carries, wherever a deck, a layout or a hotkey is stored.</summary>
    public static IEnumerable<DeckAction> OsTouchingActions(NexusSettings? settings)
    {
        if (settings is null)
            yield break;
        foreach (var action in OsTouchingActions(settings.StreamDeck.Presets))
            yield return action;
        foreach (var deck in settings.StreamDeck.Decks.Values)
        {
            foreach (var action in OsTouchingActions(deck.LegacyDeck).Concat(OsTouchingActions(deck.LegacyPresets)))
                yield return action;
        }
        foreach (var action in StoredLayouts(settings).SelectMany(OsTouchingActions))
            yield return action;
        foreach (var binding in settings.Hotkeys.Bindings)
        {
            foreach (var action in OsTouchingActions(binding))
                yield return action;
        }
    }

    private static IEnumerable<PanelLayoutDto?> StoredLayouts(NexusSettings settings)
    {
        yield return settings.Panel.DashboardLayout;
        foreach (var preset in settings.Panel.DashboardPresets ?? [])
            yield return preset.Layout;
        foreach (var device in settings.PanelDevices.Values)
        {
            yield return device.Layout;
            yield return device.PortraitLayout;
            foreach (var preset in device.Presets ?? [])
            {
                yield return preset.Layout;
                yield return preset.PortraitLayout;
            }
        }
    }

    /// <summary>The address of every Web View widget in a layout, and each address that may use the microphone and camera.</summary>
    private static IEnumerable<string> WebViewGrants(PanelLayoutDto? layout)
    {
        if (layout is null)
            yield break;
        var configs = layout.AllWidgets().Where(w => w.Type == WebViewWidgetType).Select(w => w.Config)
            .Concat((layout.SingleWidgetConfigs ?? []).Where(single => single.Key == WebViewWidgetType).Select(single => single.Value));
        foreach (var config in configs)
        {
            if (config is null)
                continue;
            var url = config.TryGetValue("url", out var value) ? value.ToString() : "";
            if (url.Length > 0)
                yield return $"webview:{url}";
            if (config.TryGetValue("allowMedia", out var media) && media.ValueKind == JsonValueKind.True)
                yield return $"webview-media:{url}";
        }
    }

    private static IEnumerable<DeckAction> OsTouchingActions(IEnumerable<DeckPreset>? presets)
        => (presets ?? []).SelectMany(preset => OsTouchingActions(preset.Deck));

    /// <summary>Everything in a settings document a rep may not add: OS-touching actions, Web View addresses and media permission, keyboard macros and remaps, and ending conflicting programs.</summary>
    public static HashSet<string> RepGuardedState(NexusSettings settings)
    {
        var state = new HashSet<string>(OsTouchingActions(settings).Select(Serialize), StringComparer.Ordinal);
        state.UnionWith(StoredLayouts(settings).SelectMany(WebViewGrants));
        foreach (var (slot, macro) in settings.Keeb.Macros)
            state.Add($"macro:{slot}:{string.Join(',', macro.Keys.Select(k => $"{k.Type} {k.Key} {k.Duration}"))}");
        foreach (var key in settings.Keeb.KeyOverrides)
            state.Add($"key:{key.Profile}:{key.Layer}:{key.X}:{key.Y}:{key.Mode}:{key.Function}:{key.Input}");
        if (settings.Ui.AutoKillConflictsAtStartup)
            state.Add("autoKillConflictsAtStartup");
        if (settings.Ui.EndConflictsOnLaunch)
            state.Add("endConflictsOnLaunch");
        return state;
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

    public static bool IntroducesOsTouching(IEnumerable<DashboardPreset>? incoming, NexusSettings? stored)
        => IntroducesOsTouching(OsTouchingActions(incoming), OsTouchingActions(stored));

    public static bool IntroducesOsTouching(HotkeyBinding? incoming, HotkeyBinding? stored)
        => IntroducesOsTouching(OsTouchingActions(incoming), OsTouchingActions(stored));

    private static string Serialize(DeckAction action) => JsonSerializer.Serialize(action, AppJsonContext.Default.DeckAction);
}
