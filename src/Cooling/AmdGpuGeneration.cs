using System;
using System.Globalization;

namespace Nexus.Service.Cooling;

/// <summary>Tells RDNA discrete cards, whose fan only ADLX can drive, from older Radeons that Overdrive5 still serves.</summary>
internal static class AmdGpuGeneration
{
    private const int AmdVendor = 0x1002;
    private const int FirstRdnaDevice = 0x7310;

    /// <summary>True for VEN_1002 with DEV at or above Navi 10 (Fiji is 7300); any other or unparsable id is false so the Overdrive5 path stays.</summary>
    internal static bool IsRdna(string? pnp)
    {
        if (string.IsNullOrEmpty(pnp)) return false;
        return TryField(pnp, "VEN_", out var vendor) && vendor == AmdVendor
            && TryField(pnp, "DEV_", out var device) && device >= FirstRdnaDevice;
    }

    private static bool TryField(string pnp, string tag, out int value)
    {
        value = 0;
        var at = pnp.IndexOf(tag, StringComparison.OrdinalIgnoreCase);
        if (at < 0 || at + tag.Length + 4 > pnp.Length) return false;
        return int.TryParse(pnp.AsSpan(at + tag.Length, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
    }
}
