using System;
using System.IO;
using Nexus.Service.Persistence;

namespace Nexus.Service.Peripherals.BulkPanels;

/// <summary>
/// Opt-in behaviors of the HydroShift II upload path, each off by default. They are read once at startup from
/// <see cref="FileName"/> in the Nexus data root (%ProgramData%\Nexus on Windows): a comma separated list of the letters below.
/// A missing or unreadable file leaves every switch off.
/// </summary>
/// <param name="TuzLConnect">A: TinyUZ streams declare the largest distance used and never use the length-borrow distance range.</param>
/// <param name="BrightnessSettle">B: a brightness change is uploaded once the value has held still for a second.</param>
/// <param name="StillSpacing">C: distinct still uploads are at least a second apart.</param>
public readonly record struct HydroShift2Switches(bool TuzLConnect, bool BrightnessSettle, bool StillSpacing)
{
    public const string FileName = "hs2-experiments.txt";

    /// <summary>The switches this process runs with; tests replace it.</summary>
    public static HydroShift2Switches Current { get; internal set; } = Load(Path.Combine(NexusDataPaths.NexusRoot(), FileName));

    public static HydroShift2Switches Load(string path)
    {
        try
        {
            return Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return default;
        }
    }

    public static HydroShift2Switches Parse(string? value)
    {
        bool a = false, b = false, c = false;
        foreach (var token in (value ?? string.Empty).Split(new[] { ',', ';', ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries))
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
