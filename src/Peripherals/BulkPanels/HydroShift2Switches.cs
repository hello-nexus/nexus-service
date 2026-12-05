using System;

namespace Nexus.Service.Peripherals.BulkPanels;

/// <summary>
/// Opt-in behaviors of the HydroShift II upload path, each off by default. They are read once at startup from the
/// <c>NEXUS_HS2_EXPERIMENTS</c> environment variable, a comma separated list of the letters below.
/// </summary>
/// <param name="TuzLConnect">A: TinyUZ streams declare the largest distance used and never use the length-borrow distance range.</param>
/// <param name="BrightnessSettle">B: a brightness change is uploaded once the value has held still for a second.</param>
/// <param name="StillSpacing">C: distinct still uploads are at least a second apart.</param>
public readonly record struct HydroShift2Switches(bool TuzLConnect, bool BrightnessSettle, bool StillSpacing)
{
    public const string EnvironmentVariable = "NEXUS_HS2_EXPERIMENTS";

    /// <summary>The switches this process runs with; tests replace it.</summary>
    public static HydroShift2Switches Current { get; internal set; } = Parse(Environment.GetEnvironmentVariable(EnvironmentVariable));

    public static HydroShift2Switches Parse(string? value)
    {
        bool a = false, b = false, c = false;
        foreach (var token in (value ?? string.Empty).Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            switch (token.Trim().ToUpperInvariant())
            {
                case "A": a = true; break;
                case "B": b = true; break;
                case "C": c = true; break;
            }
        }
        return new HydroShift2Switches(a, b, c);
    }

    public override string ToString() => $"A={(TuzLConnect ? "on" : "off")} B={(BrightnessSettle ? "on" : "off")} C={(StillSpacing ? "on" : "off")}";
}
