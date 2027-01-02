using System.Collections.Generic;

namespace Nexus.Service.Persistence;

/// <summary>
/// The in-game performance overlay drawn by nexus-overlay (Windows only). NOT profile-scoped: workstation-level.
/// Choice fields are strings, normalized on every read by <see cref="Nexus.Service.PerfOverlay.PerfOverlayRules"/>, so a value
/// written by a newer build can never fail the all-or-nothing settings load.
/// </summary>
public sealed class PerfOverlaySettings : System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    private string _mode = Nexus.Service.PerfOverlay.PerfOverlayRules.ModeOff;
    private bool? _storedEnabled;

    /// <summary>"off" | "always" | "games".</summary>
    public string Mode
    {
        get => _mode;
        set => _mode = value;
    }

    /// <summary>Last non-off mode ("always" | "games"), restored by the toggle hotkey, Deck and tray.</summary>
    public string LastOnMode { get; set; } = Nexus.Service.PerfOverlay.PerfOverlayRules.ModeAlways;

    /// <summary>The on/off switch builds before <see cref="Mode"/> read and write; games-only is off there. Only a stored value reaches the setter.</summary>
    public bool Enabled
    {
        get => _mode == Nexus.Service.PerfOverlay.PerfOverlayRules.ModeAlways;
        set => _storedEnabled = value;
    }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized()
    {
        // This build writes the two in agreement, so a difference is a change made in a build that only knows the switch.
        if (_storedEnabled is { } enabled && enabled != Enabled)
        {
            _mode = Nexus.Service.PerfOverlay.PerfOverlayRules.ModeOf(enabled);
        }
        _storedEnabled = null;
    }

    /// <summary>Stable display id; empty follows the game's display, else the primary.</summary>
    public string DisplayId { get; set; } = "";
    public bool HideFromCapture { get; set; }
    /// <summary>"top-left" | "top-center" | "top-right" | "bottom-left" | "bottom-center" | "bottom-right".</summary>
    public string Corner { get; set; } = "top-left";
    /// <summary>Inward offset from the anchored edges in percent of a quarter of the work-area width (X) or height (Y).</summary>
    public int OffsetX { get; set; }
    public int OffsetY { get; set; }
    public int ScalePercent { get; set; } = 100;

    /// <summary>Id of the selected preset: a built-in id or a saved preset id. Look edits are stored into it.</summary>
    public string Preset { get; set; } = "standard";

    // The look: the fields a preset covers (see PerfOverlayLook).
    public string Layout { get; set; } = "stacked";
    public string ValueColor { get; set; } = "#FF8A1F";
    public string LabelColor { get; set; } = "#C9CED8";
    public bool Outline { get; set; } = true;
    /// <summary>Backing plate opacity in percent; zero draws no plate. The plate color is fixed.</summary>
    public int PlateOpacity { get; set; }
    public bool ThresholdColors { get; set; } = true;
    public string GraphSize { get; set; } = "medium";
    /// <summary>The shown items in order; null on a new install, which reads as the standard preset's shipped items.</summary>
    public List<PerfOverlayItem>? Items { get; set; }

    public List<PerfOverlaySavedPreset> SavedPresets { get; set; } = new();

    /// <summary>The user's edits to a built-in preset, keyed by its id; absent means the built-in as shipped.</summary>
    public Dictionary<string, PerfOverlayLook> PresetOverrides { get; set; } = new();

    /// <summary>The user's names for built-in presets, keyed by id; absent means the dashboard's localized default.</summary>
    public Dictionary<string, string> PresetNames { get; set; } = new();
}

/// <summary>One shown line item: a label and exactly one source (a catalog metric or a hardware sensor id). Also the wire shape.</summary>
public sealed class PerfOverlayItem
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>A short stable row id, unique within the list.</summary>
    public string Id { get; set; } = "";
    /// <summary>The line label, short and possibly empty for an unlabeled line; consecutive items with the same label share a line.</summary>
    public string? Label { get; set; }
    /// <summary>A catalog metric id (frame stats, cpu.cores, the auto-resolved hardware metrics): the Auto source, used when <see cref="Sensor"/> is null. At least one of the two is set.</summary>
    public string? Metric { get; set; }
    /// <summary>A HardwareSensor id from any hardware. When set it wins for the reading and <see cref="Metric"/> is only the Auto fallback; clearing it restores the metric.</summary>
    public string? Sensor { get; set; }
    /// <summary>"number" | "bar" | "graph"; the source decides which are allowed.</summary>
    public string Show { get; set; } = "number";
    /// <summary>"#RRGGBB"; null draws with the look's value color.</summary>
    public string? Color { get; set; }
}

/// <summary>The fields a preset covers. Never the enable switch, display, capture exclusion, anchor, offsets or scale.</summary>
public sealed class PerfOverlayLook
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Layout { get; set; } = "stacked";
    public List<PerfOverlayItem> Items { get; set; } = new();
    public string ValueColor { get; set; } = "#FF8A1F";
    public string LabelColor { get; set; } = "#C9CED8";
    public bool Outline { get; set; } = true;
    /// <summary>Backing plate opacity in percent; zero draws no plate. The plate color is fixed.</summary>
    public int PlateOpacity { get; set; }
    public bool ThresholdColors { get; set; } = true;
    public string GraphSize { get; set; } = "medium";
}

public sealed class PerfOverlaySavedPreset
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public PerfOverlayLook Config { get; set; } = new();
}
