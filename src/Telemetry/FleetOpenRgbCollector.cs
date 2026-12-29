using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Nexus.Service.Lighting.Rgb;

namespace Nexus.Service.Telemetry;

/// <summary>
/// Builds the minimal anonymous OpenRGB controller identity list for fleet
/// specs telemetry. Emits only static identifiers from our code (the compiled-in
/// detector registry name, OpenRGB device type enum, strict VID:PID hex pair
/// when present in HID location, and clamped zone/LED counts). Never emits
/// RgbDevice.Name, serials, user-typed names, device paths, or IP addresses.
/// </summary>
internal static class FleetOpenRgbCollector
{
    // Matches USB HID location fragments like "vid_1b1c&pid_1b4f" or "VID_1532&PID_0099".
    // Only the two 4-hex-digit ids are extracted; raw paths never leave the machine.
    private static readonly Regex HidVidPidRegex = new(
        @"vid_([0-9a-fA-F]{4})&pid_([0-9a-fA-F]{4})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Resolves each device to its static detector registry name (skipping any
    /// device without a registered detector so runtime/user-typed names can
    /// never leak), clamps numeric fields to the server DTO ceilings,
    /// deduplicates identical controllers, sorts deterministically, and caps at
    /// <see cref="FleetEventOpenRgbController.MaxControllers"/>.
    /// </summary>
    public static List<FleetEventOpenRgbController> Collect(
        IReadOnlyList<RgbDevice> devices,
        Func<string, string?>? detectorLookup = null)
    {
        if (devices.Count == 0)
            return new List<FleetEventOpenRgbController>();

        var lookup = detectorLookup ?? OpenRgbDetectorMap.DetectorFor;
        var seen = new HashSet<(string Detector, int Type, string? VidPid, int Zones, int Leds)>();
        var result = new List<FleetEventOpenRgbController>(devices.Count);

        foreach (var d in devices)
        {
            if (string.IsNullOrWhiteSpace(d.Name))
                continue;

            // Only the static detector name from detector-map.json may leave the machine;
            // never fall back to RgbDevice.Name (which can carry user-typed names or LAN IPs).
            var detector = Trim(lookup(d.Name));
            if (detector.Length == 0)
                continue;

            var type = (int)Math.Min(d.Type, (uint)FleetEventOpenRgbController.MaxType);
            var vidPid = TryExtractVidPid(d.Location);
            var zones = Math.Clamp(d.Zones?.Count ?? 0, 0, FleetEventOpenRgbController.MaxZones);
            var leds = Math.Clamp(d.LedCount, 0, FleetEventOpenRgbController.MaxLeds);

            var key = (detector, type, vidPid, zones, leds);
            if (!seen.Add(key))
                continue;

            result.Add(new FleetEventOpenRgbController
            {
                Detector = detector,
                Type = type,
                VidPid = vidPid,
                Zones = zones,
                Leds = leds,
            });
        }

        return result
            .OrderBy(c => c.Detector, StringComparer.Ordinal)
            .ThenBy(c => c.Type)
            .ThenBy(c => c.VidPid ?? "", StringComparer.Ordinal)
            .ThenBy(c => c.Zones)
            .ThenBy(c => c.Leds)
            .Take(FleetEventOpenRgbController.MaxControllers)
            .ToList();
    }

    internal static string? TryExtractVidPid(string? location)
    {
        if (string.IsNullOrWhiteSpace(location))
            return null;
        var match = HidVidPidRegex.Match(location);
        if (!match.Success)
            return null;
        var vid = match.Groups[1].Value.ToLowerInvariant();
        var pid = match.Groups[2].Value.ToLowerInvariant();
        if (vid == "0000" || pid == "0000")
            return null;
        return $"{vid}:{pid}";
    }

    internal static string Signature(IReadOnlyList<FleetEventOpenRgbController> controllers) =>
        string.Join(';', controllers.Select(c => string.Join('|',
            c.Detector,
            c.Type.ToString(CultureInfo.InvariantCulture),
            c.VidPid ?? "",
            c.Zones.ToString(CultureInfo.InvariantCulture),
            c.Leds.ToString(CultureInfo.InvariantCulture))));

    private static string Trim(string? value)
    {
        var v = (value ?? "").Trim();
        return v.Length <= FleetEventOpenRgbController.MaxDetectorLength
            ? v
            : v.Substring(0, FleetEventOpenRgbController.MaxDetectorLength);
    }
}
