namespace Nexus.Service.Persistence;

/// <summary>
/// The in-game performance overlay drawn by nexus-overlay (Windows only). NOT profile-scoped: workstation-level.
/// Choice fields are strings, normalized on every read by <see cref="Nexus.Service.PerfOverlay.PerfOverlayRules"/>, so a value
/// written by a newer build can never fail the all-or-nothing settings load.
/// </summary>
public sealed class PerfOverlaySettings
{
    public bool Enabled { get; set; }
    /// <summary>"games" (only while a game presents frames) or "always".</summary>
    public string Show { get; set; } = "games";
    /// <summary>"top-left" | "top-right" | "bottom-left" | "bottom-right".</summary>
    public string Corner { get; set; } = "top-left";
    /// <summary>Stable display id; empty follows the game's display, else the primary.</summary>
    public string DisplayId { get; set; } = "";
    public int ScalePercent { get; set; } = 100;
    public bool ShowGpu { get; set; } = true;
    public bool ShowCpu { get; set; } = true;
    public bool ShowRam { get; set; } = true;
    public bool ShowFps { get; set; } = true;
    public bool ShowFrametime { get; set; } = true;
    public bool ShowClock { get; set; } = true;
    public bool ShowPower { get; set; } = true;
    public bool Plate { get; set; }
    public bool HideFromCapture { get; set; }
    public int IntervalMs { get; set; } = 500;
    /// <summary>Hidden with the show/hide shortcut while the feature stays on.</summary>
    public bool Hidden { get; set; }
}
