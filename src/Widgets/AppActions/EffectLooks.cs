using System;
using System.Collections.Generic;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>
/// One-line descriptions of the effects whose behavior a model cannot infer from the name,
/// shown in the lighting.effects listing. Static patterns say they never move; the rest say how they move.
/// </summary>
internal static class EffectLooks
{
    private static readonly Dictionary<string, string> Looks = new(StringComparer.Ordinal)
    {
        ["clockfill"] = "A clock hand sweeps around and fills with color A then color B in turn; rotates",
        ["radar"] = "Rotating radar beam with expanding rings; one wheel color",
        ["kaleidoscope"] = "Spinning mirrored kaleidoscope; wheel colors",
        ["chromaspiral"] = "Rotating spiral whirlpool of wheel colors",
        ["sweepcomet"] = "Comet streaks sweep across the frame; one streak color",
        ["breathing"] = "Fades in and out, alternating color A and color B (strobe-like pulse at high speed); no rotation",
        ["gradientlinear"] = "Still two-color blend along a line",
        ["gradientradial"] = "Still two-color blend from the center out",
        ["gradienttri"] = "Still three-color blend along a line",
        ["gradientconic"] = "Still two-color blend around the center; never rotates",
        ["mirror"] = "Still two-color blend that turns back on itself",
        ["corners"] = "Still four-corner color blend",
        ["splitsharp"] = "Still hard split between two colors",
        ["stripes"] = "Still alternating two-color stripes",
        ["checker"] = "Still two-color checkerboard",
        ["border"] = "Still two-color frame and fill",
        ["rings"] = "Still two-color concentric rings",
        ["dots"] = "Still two-color dot grid",
        ["wedges"] = "Still two-color wedges around the center; never rotates",
    };

    internal static string? For(string key) => Looks.TryGetValue(key, out var look) ? look : null;
}
