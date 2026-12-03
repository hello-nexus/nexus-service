using System;
using Nexus.Service.Persistence;

namespace Nexus.Service.PerfOverlay;

/// <summary>Allowed values of the performance overlay settings, and the clamp every read and write goes through.</summary>
public static class PerfOverlayRules
{
    public const string ShowGames = "games";
    public const string ShowAlways = "always";
    public const int MinScalePercent = 50;
    public const int MaxScalePercent = 200;
    public const int DefaultIntervalMs = 500;
    public const int MaxDisplayIdLength = 256;

    public static readonly string[] Corners = { "top-left", "top-right", "bottom-left", "bottom-right" };
    public static readonly int[] IntervalsMs = { 250, 500, 1000 };

    /// <summary>A copy with every choice pulled back into its allowed set.</summary>
    public static PerfOverlaySettings Normalized(PerfOverlaySettings? source)
    {
        var s = source ?? new PerfOverlaySettings();
        return new PerfOverlaySettings
        {
            Enabled = s.Enabled,
            Show = s.Show == ShowAlways ? ShowAlways : ShowGames,
            Corner = Array.IndexOf(Corners, s.Corner) >= 0 ? s.Corner : Corners[0],
            DisplayId = (s.DisplayId ?? "").Length <= MaxDisplayIdLength ? s.DisplayId ?? "" : "",
            ScalePercent = Math.Clamp(s.ScalePercent, MinScalePercent, MaxScalePercent),
            ShowGpu = s.ShowGpu,
            ShowCpu = s.ShowCpu,
            ShowRam = s.ShowRam,
            ShowFps = s.ShowFps,
            ShowFrametime = s.ShowFrametime,
            ShowClock = s.ShowClock,
            ShowPower = s.ShowPower,
            Plate = s.Plate,
            HideFromCapture = s.HideFromCapture,
            IntervalMs = Array.IndexOf(IntervalsMs, s.IntervalMs) >= 0 ? s.IntervalMs : DefaultIntervalMs,
            Hidden = s.Hidden,
        };
    }

    /// <summary>Whether the overlay needs fps capture: the "games" rule reads it, and so do the fps row and the graph.</summary>
    public static bool WantsFps(PerfOverlaySettings s) => s.Show == ShowGames || s.ShowFps || s.ShowFrametime;

    /// <summary>Exclusion from screen capture needs Windows 10 2004 (build 19041).</summary>
    public static bool CaptureExclusionSupported(OperatingSystem os) =>
        os.Platform == PlatformID.Win32NT && os.Version.Major >= 10 && os.Version.Build >= 19041;
}
