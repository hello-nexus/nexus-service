using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Nexus.Service.Lighting.Rgb;

namespace Nexus.Service.Telemetry;

/// <summary>
/// Builds the minimal anonymous OpenRGB controller identity list for fleet
/// specs telemetry. Reads only SDK controller identity (controller name,
/// detector name, device type enum, VID:PID when present in HID location,
/// zone/LED counts); never serials, user-typed names, device paths, or IPs.
/// </summary>
internal static class FleetOpenRgbCollector
{
    // Matches USB HID location fragments like "vid_1b1c&pid_1b4f" or "VID_1532&PID_0099".
    // Only the two 4-hex-digit ids are extracted; raw paths never leave the machine.
    private static readonly Regex HidVidPidRegex = new(
        @"vid_([0-9a-fA-F]{4})&pid_([0-9a-fA-F]{4})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Deduplicates identical controllers (e.g. multiple identical RAM sticks),
    /// sorts deterministically so enumeration order never flips the specs hash,
    /// and caps at <see cref="FleetEventOpenRgbController.MaxControllers"/>.
    /// </summary>
    public static List<FleetEventOpenRgbController> Collect(
        IReadOnlyList<RgbDevice> devices,
        Func<string, string?>? detectorLookup = null)
    {
        if (devices.Count == 0)
            return new List<FleetEventOpenRgbController>();

        var lookup = detectorLookup ?? OpenRgbDetectorMap.DetectorFor;
        var seen = new HashSet<(string Name, string? Detector, int Type, string? VidPid, int Zones, int Leds)>();
        var result = new List<FleetEventOpenRgbController>(devices.Count);

        foreach (var d in devices)
        {
            var name = Trim(d.Name);
            if (name.Length == 0)
                continue;

            var detectorRaw = Trim(lookup(d.Name));
            // Omit detector when it equals name to keep the wire payload minimal;
            // Grafana falls back to coalesce(detector, name).
            var detector = detectorRaw.Length > 0 && !string.Equals(detectorRaw, name, StringComparison.Ordinal)
                ? detectorRaw
                : null;
            var type = d.Type <= int.MaxValue ? (int)d.Type : 0;
            var vidPid = TryExtractVidPid(d.Location);
            var zones = Math.Max(0, d.Zones?.Count ?? 0);
            var leds = Math.Max(0, d.LedCount);

            var key = (name, detector, type, vidPid, zones, leds);
            if (!seen.Add(key))
                continue;

            result.Add(new FleetEventOpenRgbController
            {
                Name = name,
                Detector = detector,
                Type = type,
                VidPid = vidPid,
                Zones = zones,
                Leds = leds,
            });
        }

        return result
            .OrderBy(c => c.Name, StringComparer.Ordinal)
            .ThenBy(c => c.Detector ?? "", StringComparer.Ordinal)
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
            c.Name,
            c.Detector ?? "",
            c.Type.ToString(CultureInfo.InvariantCulture),
            c.VidPid ?? "",
            c.Zones.ToString(CultureInfo.InvariantCulture),
            c.Leds.ToString(CultureInfo.InvariantCulture))));

    private static string Trim(string? value)
    {
        var v = (value ?? "").Trim();
        return v.Length <= FleetEventOpenRgbController.MaxNameLength
            ? v
            : v.Substring(0, FleetEventOpenRgbController.MaxNameLength);
    }
}
