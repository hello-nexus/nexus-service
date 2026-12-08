using System.Collections.Generic;
using Nexus.Service.Deck;

namespace Nexus.Service.Hotkeys;

/// <summary>The built-in bindings seeded once and restored by reset-defaults.</summary>
public static class HotkeyDefaults
{
    public const string ToggleWindow = "builtin:toggle-window";
    public const string LightingToggle = "builtin:lighting-toggle";
    public const string BrightnessUp = "builtin:lighting-brightness-up";
    public const string BrightnessDown = "builtin:lighting-brightness-down";
    public const string PerfOverlayToggle = "builtin:perf-overlay-toggle";
    public const string PerfOverlayNextPreset = "builtin:perf-overlay-next-preset";

    /// <summary>Built-ins added after the first seed; an install seeded before gets each of them once.</summary>
    public static readonly string[] AddedLater = { PerfOverlayToggle, PerfOverlayNextPreset };

    /// <summary>Fraction of full scale one brightness hotkey press moves the master level.</summary>
    public const double BrightnessStep = 0.1;

    public static bool IsBuiltin(string id) => id.StartsWith("builtin:", System.StringComparison.Ordinal);

    /// <summary>Cmd+Opt on macOS, Ctrl+Alt elsewhere. The performance overlay keys only on Windows, the overlay's only OS.</summary>
    public static List<HotkeyBinding> Build(bool macos, bool windows)
    {
        var prefix = macos ? "Meta+Alt+" : "Ctrl+Alt+";
        var defaults = new List<HotkeyBinding>
        {
            Make(ToggleWindow, prefix + "n", "toggleWindow", null),
            Make(LightingToggle, prefix + "l", "lightingPowerToggle", null),
            Make(BrightnessUp, prefix + "=", "lightingBrightnessStep", BrightnessStep),
            Make(BrightnessDown, prefix + "-", "lightingBrightnessStep", -BrightnessStep),
        };
        if (windows)
        {
            defaults.Add(Make(PerfOverlayToggle, "Ctrl+Alt+F10", "perfOverlayToggle", null));
            defaults.Add(Make(PerfOverlayNextPreset, "Ctrl+Alt+F11", "perfOverlayNextPreset", null));
        }
        return defaults;
    }

    private static HotkeyBinding Make(string id, string combo, string op, double? value) => new()
    {
        Id = id,
        Combo = HotkeyCombo.Canonicalize(combo),
        Enabled = true,
        Target = new HotkeyTarget
        {
            Kind = HotkeyTarget.KindAction,
            Action = new DeckAction
            {
                Type = "nexus",
                NexusAction = new DeckNexusAction { Op = op, Value = value },
            },
        },
    };
}
