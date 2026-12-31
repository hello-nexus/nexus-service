using System;
using System.Collections.Generic;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>
/// One RGB device discovered by the OpenRGB SDK server. Mirrors the subset of
/// fields we actually need from the OpenRGB controller struct.
/// </summary>
public sealed class RgbDevice
{
    /// <summary>Position in the daemon's list; the index-fallback StableId uses it.</summary>
    public int Index { get; set; }
    /// <summary>What per-controller packets carry: the controller id from protocol 6 (never reused within one daemon run), the index below it.</summary>
    public int Address { get; set; }
    public string Name { get; set; } = "";
    public uint Type { get; set; }
    public int LedCount { get; set; }
    public string Vendor { get; set; } = "";
    public string Serial { get; set; } = "";
    public string Location { get; set; } = "";
    public List<string> LedNames { get; set; } = new();
    public List<RgbZone> Zones { get; set; } = new();
    public List<RgbMode> Modes { get; set; } = new();
    /// <summary>Controller's reported active_mode index, or -1 when unknown.</summary>
    public int ActiveMode { get; set; } = -1;

    /// <summary>
    /// Pick the best "per-LED control" mode using OpenRGB's own priority order:
    /// Direct &gt; Custom &gt; Static, with color_mode = PER_LED (1) or MODE_SPECIFIC (2).
    /// Applied via UPDATE_MODE so the controller's hardware mode register is
    /// flipped (SET_CUSTOM_MODE only updates the server's
    /// in-memory active_mode and never calls DeviceUpdateMode, leaving controllers
    /// with hardware mode registers - ENE DRAM is the canonical example - silently
    /// rejecting subsequent UPDATE_LEDS pushes).
    /// </summary>
    public RgbMode? FindCustomMode()
    {
        foreach (var preferredName in new[] { "Direct", "Custom", "Static" })
        {
            foreach (var m in Modes)
            {
                if (m.Name == preferredName && (m.ColorMode == 1u || m.ColorMode == 2u))
                {
                    return m;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// True when per-LED writes can only reach the device through modes that save to
    /// onboard memory: the mode we drive saves, and no per-LED mode is free of the flag.
    /// Such a write is a flash write, so repeating an unchanged frame buys nothing.
    /// </summary>
    public bool IsSaveOnly
    {
        get
        {
            var driven = FindCustomMode();
            if (driven is null || (driven.Flags & RgbMode.FlagAutomaticSave) == 0)
            {
                return false;
            }
            var anyPerLed = false;
            foreach (var m in Modes)
            {
                var perLed = m.ColorMode == 1u || (m.Flags & RgbMode.FlagHasPerLedColor) != 0;
                if (perLed && (m.Flags & RgbMode.FlagAutomaticSave) == 0)
                {
                    return false;
                }
                anyPerLed |= perLed;
            }
            return anyPerLed;
        }
    }

    /// <summary>Default write cap in Hz for the EVision keyboard family.</summary>
    public const int EVisionDefaultCapHz = 2;

    /// <summary>Write cap in Hz this device runs at until the user picks one, or null.</summary>
    public int? DefaultMaxRateHz =>
        IsSaveOnly && IsEVisionKeyboard ? EVisionDefaultCapHz
        : IsDygma ? DygmaDefaultCapHz
        : IsLogitechG560 ? LogitechG560DefaultCapHz
        : IsCorsairK70CoreSe ? CorsairK70CoreSeDefaultCapHz
        : IsOnI2cBus ? I2cBusDefaultCapHz
        : null;

    /// <summary>Write cap in Hz no choice can exceed, or null: above it the keyboard drops key presses.</summary>
    public int? MaxRateCeilingHz => IsCorsairK70CoreSe ? CorsairK70CoreSeDefaultCapHz : null;

    /// <summary>Each frame to an I2C/SMBus controller is a run of bus transactions that is CPU-heavy in the daemon.</summary>
    public const int I2cBusDefaultCapHz = 30;

    /// <summary>OpenRGB i2c_smbus controllers prefix their location "I2C: ", except a few that only end in ", address 0xNN".</summary>
    public bool IsOnI2cBus => Location.StartsWith("I2C:", StringComparison.Ordinal) || Location.Contains(", address 0x", StringComparison.Ordinal);

    /// <summary>Default write cap in Hz for Dygma keyboards: each write is a full text command the firmware parses on the keyboard, and the engine's frame stream starves its input handling.</summary>
    public const int DygmaDefaultCapHz = 10;

    /// <summary>A Dygma keyboard, by the vendor its OpenRGB controller reports.</summary>
    public bool IsDygma => string.Equals(Vendor, "Dygma", StringComparison.OrdinalIgnoreCase);

    /// <summary>Default write cap in Hz for the Logitech G560: each changed zone is an acknowledged HID++ transaction, and the speaker drops off USB under a per-frame stream.</summary>
    public const int LogitechG560DefaultCapHz = 15;

    /// <summary>The Logitech G560 speaker as its HID++ 2.0 controller reports it (the controller has no VID/PID field on this struct).</summary>
    public bool IsLogitechG560 =>
        string.Equals(Vendor, "Logitech", StringComparison.OrdinalIgnoreCase)
        && Name.Contains("G560", StringComparison.OrdinalIgnoreCase);

    /// <summary>Default write cap in Hz for the Corsair K70 Core SE RGB: a faster frame stream makes the keyboard drop key presses at random.</summary>
    public const int CorsairK70CoreSeDefaultCapHz = 15;

    /// <summary>The Corsair K70 Core SE RGB, by its exact detector name (the controller has no VID/PID field on this struct).</summary>
    public bool IsCorsairK70CoreSe =>
        string.Equals(Vendor, "Corsair", StringComparison.OrdinalIgnoreCase)
        && string.Equals(Name, "Corsair K70 Core SE RGB", StringComparison.Ordinal);

    /// <summary>The mode that turns every zone off ("Off", no colors), or null when the controller lists none.</summary>
    public RgbMode? FindOffMode()
    {
        foreach (var m in Modes)
        {
            if (m.Name == "Off" && m.ColorMode == 0u)
            {
                return m;
            }
        }
        return null;
    }

    /// <summary>
    /// The mode a saved Off is undone with: "Audio Visualizer", the G560 factory default, else the first colors-none effect that is
    /// not Off or Direct. Audio Visualizer self-cycles only while the zone color is black, so the caller pushes black to the device
    /// right before saving it. A mode that always takes its colors from the LED buffer is never chosen. Null when none qualifies.
    /// </summary>
    public RgbMode? FindRestoreMode()
    {
        foreach (var m in Modes)
        {
            if (m.Name == "Audio Visualizer")
            {
                return m;
            }
        }
        foreach (var m in Modes)
        {
            if (m.ColorMode == 0u && m.Name != "Off" && m.Name != "Direct")
            {
                return m;
            }
        }
        return null;
    }

    /// <summary>The EVision keyboard controller family: per-LED writes blank the keys while it reloads from memory.</summary>
    public bool IsEVisionKeyboard =>
        string.Equals(Vendor, "EVision", StringComparison.OrdinalIgnoreCase)
        || Name.StartsWith("EVision Keyboard", StringComparison.OrdinalIgnoreCase);

    private string? _stableId;

    /// <summary>
    /// Stable identifier derived from serial or location, falling back to
    /// index when neither is available. Cached after first access.
    /// </summary>
    public string StableId => _stableId ??= BuildStableId();

    /// <summary>
    /// True when StableId derives from serial or location, so it identifies the
    /// same physical device across a subprocess bounce. False when it falls back
    /// to the index, which OpenRGB reuses across re-enumeration.
    /// </summary>
    public bool HasStableHardwareId => !string.IsNullOrEmpty(Serial) || !string.IsNullOrEmpty(Location);

    /// <summary>Id for a device without serial or location, assigned by <see cref="OpenRgbPinnedIds"/> before <see cref="StableId"/> is first read.</summary>
    public string? PinnedId { get; set; }

    /// <summary>True when this Linux i2c device's saved keys live under its bus-less id.</summary>
    public bool DropsBusNumber { get; set; }

    private string BuildStableId()
    {
        if (!string.IsNullOrEmpty(Serial))
            return $"openrgb-s-{Sanitize(Serial)}";
        if (!string.IsNullOrEmpty(Location))
        {
            // Linux numbers /dev/i2c-N in driver load order, which differs between distros and boots.
            if (DropsBusNumber && OpenRgbSmbusIds.BuslessLocation(Location) is { } busless)
                return $"openrgb-l-{Sanitize(busless)}";
            return $"openrgb-l-{Sanitize(Location)}";
        }
        return PinnedId ?? $"openrgb-{Index}";
    }

    internal static string Sanitize(string s)
    {
        var buf = new char[s.Length];
        for (int i = 0; i < s.Length; i++)
        {
            var c = s[i];
            buf[i] = char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_';
        }
        return new string(buf);
    }
}

public sealed class RgbZone
{
    public string Name { get; set; } = "";
    /// <summary>OpenRGB zone type: 0=Single, 1=Linear, 2=Matrix.</summary>
    public uint ZoneType { get; set; }
    public int LedCount { get; set; }
    /// <summary>Resize bounds the controller advertises; zone type, not these, gates resizing.</summary>
    public uint LedsMin { get; set; }
    /// <inheritdoc cref="LedsMin"/>
    public uint LedsMax { get; set; }
    /// <summary>True when the controller advertises no room to resize this zone.</summary>
    public bool IsFixedSize => LedsMax > 0 && LedsMin == LedsMax;
    /// <summary>ZONE_FLAG_* bits, protocol 5+; 0 below it.</summary>
    public uint Flags { get; set; }
    /// <summary>ZONE_FLAG_MANUALLY_CONFIGURABLE_SIZE.</summary>
    public const uint FlagConfigurableSize = 1u << 1;
    /// <summary>ZONE_FLAG_MANUALLY_CONFIGURED_SIZE: set by a resize.</summary>
    public const uint FlagConfiguredSize = 1u << 12;
    /// <summary>ZONE_FLAG_MANUALLY_CONFIGURABLE_SIZE_EFFECTS_ONLY.</summary>
    public const uint FlagConfigurableSizeEffectsOnly = 1u << 0;
    /// <summary>The daemon only honors a resize when the controller set one of the configurable-size flags.</summary>
    public bool IsConfigurableSize => (Flags & (FlagConfigurableSize | FlagConfigurableSizeEffectsOnly)) != 0;
    /// <summary>A zone the user can resize: the controller allows it and advertises a range.</summary>
    public bool IsResizable => IsConfigurableSize && LedsMin < LedsMax;
    /// <summary>OpenRGB's Zone Initialization rule: configurable size that no resize has set yet.</summary>
    public bool NeedsSize => IsConfigurableSize && (Flags & FlagConfiguredSize) == 0;
    /// <summary>True when the count is the user's to set and is still unset or came from a resize, never from the hardware (NZXT Hue+ reads its own).</summary>
    public bool IsUserSized => (Flags & FlagConfigurableSize) != 0 && (LedCount == 0 || (Flags & FlagConfiguredSize) != 0);
    /// <summary>
    /// LEDs this zone holds in the device's color buffer, which is what every
    /// frame offset has to count. It is <see cref="LedCount"/> except on an
    /// effects-only zone: its size is only for the controller's own effects,
    /// so OpenRGB keeps it at one LED for per-LED writes whatever size it
    /// reports (RGBController::LEDsInZone).
    /// </summary>
    public int BufferLedCount => (Flags & FlagConfigurableSizeEffectsOnly) != 0 && LedCount > 1 ? 1 : LedCount;
    /// <summary>Matrix width in columns, or 0 when the zone is a linear strip.</summary>
    public int MatrixWidth { get; set; }
    /// <summary>Matrix height in rows, or 0 when the zone is a linear strip.</summary>
    public int MatrixHeight { get; set; }
    /// <summary>Row-major grid of zone-local LED indices. -1 means the cell is unpopulated (gap in the key layout). null when no matrix was provided.</summary>
    public int[]? MatrixMap { get; set; }
}

/// <summary>
/// One mode entry from the OpenRGB controller data response. We keep the raw
/// bytes of the mode struct (everything from the name bstring through the
/// trailing colors[]) so we can echo it back verbatim via UPDATE_MODE without
/// having to re-serialize each field per OpenRGB's per-version wire format.
/// </summary>
public sealed class RgbMode
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    /// <summary>color_mode field: 0=NONE, 1=PER_LED, 2=MODE_SPECIFIC, 3=RANDOM.</summary>
    public uint ColorMode { get; set; }
    /// <summary>MODE_FLAG_* bits from the controller data.</summary>
    public uint Flags { get; set; }
    /// <summary>MODE_FLAG_HAS_PER_LED_COLOR (RGBControllerInterface.h).</summary>
    public const uint FlagHasPerLedColor = 1u << 5;
    /// <summary>MODE_FLAG_AUTOMATIC_SAVE: every write lands in the device's onboard memory.</summary>
    public const uint FlagAutomaticSave = 1u << 9;
    /// <summary>Raw mode-entry bytes as they appeared in the controller-data response.</summary>
    public byte[] Bytes { get; set; } = System.Array.Empty<byte>();
    /// <summary>Brightness value reported by the device before ForceModeBrightnessMax ran, if present (v3+).</summary>
    public uint? ReportedBrightness { get; set; }
}
