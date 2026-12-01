namespace Nexus.Service.Peripherals.Tryx.Panorama;

/// <summary>The 11 System Info items Kanali offers per split area, in its menu order. The array
/// index is the wire identity: widget id = 100 * area + index, element ids = 100 * area + 3 * index
/// + 1..3 (label, value, unit).</summary>
public static class TryxSplitSensors
{
    public readonly record struct Item(string Id, string Label, string Unit);

    // Labels and units as Kanali sends them. Date & Time has no unit and its label line is the date.
    public static readonly Item[] Catalog =
    [
        new("cpu-temp", "CPU TEMP", "°C"),
        new("cpu-freq", "CPU Frequency", "MHZ"),
        new("cpu-usage", "CPU Usage", "%"),
        new("cpu-power", "CPU Power", "W"),
        new("gpu-temp", "GPU TEMP", "°C"),
        new("gpu-freq", "GPU Frequency", "MHZ"),
        new("gpu-usage", "GPU Usage", "%"),
        new("gpu-power", "GPU Power", "W"),
        new("mem-freq", "Memory Frequency", "MHZ"),
        new("mem-usage", "Memory Usage", "%"),
        new("datetime", "Date & Time", ""),
    ];

    public const int MaxPerArea = 3;

    public const string DefaultFont = "roboto-regular";

    /// <summary>Kanali's font menu: the wire name and the label it shows.</summary>
    public static readonly (string Id, string Label)[] Fonts =
    [
        (DefaultFont, "Roboto"),
        ("BitcountSingle-Regular", "Bitcount Single"),
        ("Orbitron-Regular", "Orbitron"),
        ("RubikGlitch-Regular", "Rubik Glitch"),
    ];

    public static bool IsValidFont(string? font)
    {
        foreach (var f in Fonts)
        {
            if (f.Id == font) return true;
        }
        return false;
    }

    public static int IndexOf(string? id)
    {
        for (var i = 0; i < Catalog.Length; i++)
        {
            if (Catalog[i].Id == id) return i;
        }
        return -1;
    }
}
