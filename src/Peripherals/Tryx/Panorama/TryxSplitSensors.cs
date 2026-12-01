namespace Nexus.Service.Peripherals.Tryx.Panorama;

/// <summary>The 11 System Info items Kanali offers per split area, in its menu order. The array
/// index is the wire identity: widget id = 100 * area + index, element ids = 100 * area + 3 * index
/// + 1..3 (label, value, unit).</summary>
public static class TryxSplitSensors
{
    public readonly record struct Item(string Id, string Label, string Unit);

    // Label/unit text is captured for the first five entries (CPU temp/frequency/usage/power, GPU
    // temp); the rest follow the same scheme and are inferred until a second capture shows them.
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
        new("mem-usage", "Memory Utilization", "%"),
        new("datetime", "Date & Time", ""),
    ];

    public const int MaxPerArea = 3;

    // Fonts seen on the wire; Kanali's full dropdown list was never captured.
    public const string DefaultFont = "roboto-regular";
    public static readonly string[] Fonts = [DefaultFont, "BitcountSingle-Regular"];

    public static bool IsValidFont(string? font) => font is not null && System.Array.IndexOf(Fonts, font) >= 0;

    public static int IndexOf(string? id)
    {
        for (var i = 0; i < Catalog.Length; i++)
        {
            if (Catalog[i].Id == id) return i;
        }
        return -1;
    }
}
