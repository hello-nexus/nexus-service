using System;
using System.Collections.Generic;
using System.Globalization;
using Nexus.Service.Lighting.Rgb;
using Nexus.Service.Persistence;

namespace Nexus.Service.Lighting;

public sealed record MsiMysticLightEffectInfo(
    string Id,
    string OpenRgbModeName,
    byte WireMode,
    int Colors,
    bool HasSpeed,
    bool HasBrightness,
    bool HasRainbow,
    bool HasDirection);

/// <summary>
/// Catalog of verified built-in hardware effects for MSI 761-byte Mystic Light boards
/// (0DB0:0076, HID usage 0xFF00:0x01, OpenRGB detector "MSI Mystic Light X870").
/// </summary>
public static class MsiMysticLightLightingModes
{
    public const uint ColorModeNone = 0;
    public const uint ColorModePerLed = 1;
    public const uint ColorModeSpecific = 2;
    public const uint ColorModeRandom = 3;

    public const int SpeedMin = 0;
    public const int SpeedMax = 2;
    public const int BrightnessMin = 1;
    public const int BrightnessMax = 5;
    public const int DirectionMin = 0;
    public const int DirectionMax = 1;

    /// <summary>Default built-in effect applied when leaving Direct mode with no user selection.</summary>
    public const string DefaultFallbackEffect = "wave";

    private static readonly string[] DefaultColors = { "#FF0000", "#FF6400" };

    public static readonly MsiMysticLightEffectInfo[] Catalog =
    {
        new("off",       "Off",       0x00, Colors: 0, HasSpeed: false, HasBrightness: false, HasRainbow: false, HasDirection: false),
        new("wave",      "Wave",      0x01, Colors: 0, HasSpeed: true,  HasBrightness: true,  HasRainbow: false, HasDirection: false),
        new("steady",    "Steady",    0x02, Colors: 1, HasSpeed: false, HasBrightness: true,  HasRainbow: false, HasDirection: false),
        new("flame",     "Flame",     0x03, Colors: 2, HasSpeed: true,  HasBrightness: true,  HasRainbow: false, HasDirection: false),
        new("lightning", "Lightning", 0x06, Colors: 1, HasSpeed: true,  HasBrightness: true,  HasRainbow: false, HasDirection: false),
        new("meteor",    "Meteor",    0x08, Colors: 1, HasSpeed: true,  HasBrightness: true,  HasRainbow: true,  HasDirection: true),
    };

    public static MsiMysticLightEffectInfo? Find(string? id)
    {
        if (string.IsNullOrEmpty(id))
            return null;
        foreach (var entry in Catalog)
        {
            if (string.Equals(entry.Id, id, StringComparison.OrdinalIgnoreCase))
                return entry;
        }
        return null;
    }

    public static bool TryParseHexColor(string? hex, out RgbColor color, out string normalized)
    {
        color = default;
        normalized = "";
        if (string.IsNullOrEmpty(hex) || hex.Length != 7 || hex[0] != '#')
            return false;
        if (!byte.TryParse(hex.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r)
            || !byte.TryParse(hex.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g)
            || !byte.TryParse(hex.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            return false;
        }
        color = new RgbColor(r, g, b);
        normalized = $"#{r:X2}{g:X2}{b:X2}";
        return true;
    }

    /// <summary>
    /// True when <paramref name="device"/> is an MSI 761 motherboard produced by
    /// "MSI Mystic Light X870". Never matches 185-byte "MSI Mystic Light Common" boards.
    /// </summary>
    public static bool IsMsi761Device(RgbDevice device, IReadOnlyDictionary<string, string>? detectorMap = null)
    {
        if (device.Type != 0)
            return false;
        var detector = detectorMap is not null
            ? (detectorMap.TryGetValue(device.Name, out var mapped) ? mapped : null)
            : OpenRgbDetectorMap.DetectorFor(device.Name);
        if (detector is not null)
        {
            return string.Equals(detector, OpenRgbGamepadDefaults.Msi761Detector, StringComparison.Ordinal);
        }
        return string.Equals(device.Vendor, "MSI", StringComparison.OrdinalIgnoreCase)
            && FindMode(device, "Direct") is not null
            && FindMode(device, "Wave") is not null
            && FindMode(device, "Flame") is not null
            && FindMode(device, "Lightning") is not null
            && FindMode(device, "Meteor") is not null;
    }

    public static RgbMode? FindMode(RgbDevice device, string modeName)
    {
        foreach (var mode in device.Modes)
        {
            if (string.Equals(mode.Name, modeName, StringComparison.OrdinalIgnoreCase))
                return mode;
        }
        return null;
    }

    /// <summary>
    /// Builds a patched <see cref="RgbMode"/> ready for UpdateModeAsync or SaveModeAsync
    /// from the persisted <paramref name="settings"/>. Returns null if no effect is selected
    /// or the controller does not expose the matching mode name.
    /// </summary>
    public static RgbMode? BuildPatchedMode(
        RgbDevice device,
        MsiMysticLightLightingSettings settings,
        uint protocolVersion = OpenRgbProtocol.CurrentProtocolVersion)
    {
        var info = Find(settings.Effect);
        if (info is null)
            return null;
        var rawMode = FindMode(device, info.OpenRgbModeName);
        if (rawMode is null)
            return null;

        uint colorMode = info.Id switch
        {
            "off" => ColorModeNone,
            "wave" => ColorModeRandom,
            "meteor" => settings.Rainbow ? ColorModeRandom : ColorModeSpecific,
            _ => ColorModeSpecific,
        };

        var colors = new RgbColor[info.Colors];
        for (var i = 0; i < info.Colors; i++)
        {
            var rawHex = i < settings.Colors.Count ? settings.Colors[i] : DefaultColors[Math.Min(i, DefaultColors.Length - 1)];
            if (!TryParseHexColor(rawHex, out var parsed, out _))
            {
                TryParseHexColor(DefaultColors[Math.Min(i, DefaultColors.Length - 1)], out parsed, out _);
            }
            colors[i] = parsed;
        }

        var patchedBytes = OpenRgbProtocol.PatchModeBytes(
            rawMode.Bytes,
            protocolVersion,
            speed: info.HasSpeed ? (uint)Math.Clamp(settings.Speed, SpeedMin, SpeedMax) : null,
            brightness: info.HasBrightness ? (uint)Math.Clamp(settings.Brightness, BrightnessMin, BrightnessMax) : null,
            direction: info.HasDirection ? (uint)Math.Clamp(settings.Direction, DirectionMin, DirectionMax) : null,
            colorMode: colorMode,
            colors: colors,
            replaceColors: true);

        return new RgbMode
        {
            Index = rawMode.Index,
            Name = rawMode.Name,
            ColorMode = colorMode,
            Flags = rawMode.Flags,
            Bytes = patchedBytes,
        };
    }

    /// <summary>
    /// Builds the built-in <see cref="RgbMode"/> to apply when leaving Direct mode (Nexus Control off
    /// or graceful service shutdown): uses the user's persisted effect when set, or falls back to
    /// default rainbow Wave so the board is never left frozen on the last streamed frame.
    /// </summary>
    public static RgbMode? BuildRestoreMode(
        RgbDevice device,
        MsiMysticLightLightingSettings settings,
        uint protocolVersion = OpenRgbProtocol.CurrentProtocolVersion)
    {
        if (Find(settings.Effect) is not null)
        {
            return BuildPatchedMode(device, settings, protocolVersion);
        }
        return BuildPatchedMode(
            device,
            new MsiMysticLightLightingSettings
            {
                Effect = DefaultFallbackEffect,
                Speed = 1,
                Brightness = BrightnessMax,
            },
            protocolVersion);
    }
}
