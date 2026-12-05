using System;
using System.IO;
using Nexus.Service.Persistence;

namespace Nexus.Service.Peripherals.BulkPanels;

/// <summary>
/// Opt-in behaviors of the HydroShift II upload path, each off by default. They are read once at startup from
/// <see cref="FileName"/> in the Nexus data root (%ProgramData%\Nexus on Windows): a comma separated list of the letters below.
/// A file with a doubled extension (a hidden-extension rename) is read too. A missing or unreadable file leaves every switch off.
/// </summary>
/// <param name="TuzLConnect">A: TinyUZ streams declare the largest distance used and never use the length-borrow distance range.</param>
/// <param name="BrightnessSettle">B: a brightness change is uploaded once the value has held still for the settle time.</param>
/// <param name="StillSpacing">C: distinct still uploads are held apart by the still spacing.</param>
public readonly record struct HydroShift2Switches(bool TuzLConnect, bool BrightnessSettle, bool StillSpacing)
{
    public const string FileName = "hs2-experiments.txt";

    /// <summary>The switches this process runs with; tests replace it.</summary>
    public static HydroShift2Switches Current { get; internal set; } = LoadCurrent();

    /// <summary>The file <see cref="Current"/> was read from, or null when there was none.</summary>
    public static string? CurrentSource { get; private set; }

    private static HydroShift2Switches LoadCurrent()
    {
        var loaded = LoadFromDirectory(NexusDataPaths.NexusRoot(), out var source);
        CurrentSource = source;
        return loaded;
    }

    /// <summary>Reads <see cref="FileName"/> or its doubled-extension form from <paramref name="directory"/>; both present, neither, or any other name (a renamed backup) leaves every switch off.</summary>
    public static HydroShift2Switches LoadFromDirectory(string directory, out string? source)
    {
        source = null;
        try
        {
            var plain = Path.Combine(directory, FileName);
            var doubled = plain + ".txt";
            var hasPlain = File.Exists(plain);
            var hasDoubled = File.Exists(doubled);
            if (hasPlain == hasDoubled)
            {
                return default;
            }
            source = hasPlain ? plain : doubled;
            return Load(source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            source = null;
            return default;
        }
    }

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
