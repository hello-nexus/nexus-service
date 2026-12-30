using System;
using System.Collections.Generic;
using Nexus.Service.Peripherals.LianLi;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>
/// Which OpenRGB detectors overlap a Nexus native driver, and which native
/// handlers drive them. With Nexus Control off for every handler of a claim
/// the detector is off too, so OpenRGB never takes a device the user kept from Nexus.
/// </summary>
public static class NativeDetectorClaims
{
    public const string Keeb = "keeb";
    public const string Corsair = "corsair";
    public const string LianLi = "lianli";
    public const string Strimer = "strimer";
    public const string Galahad2 = "galahad2";
    public const string Nollie = "nollie";
    public const string Kraken = "kraken";
    public const string StreamDeck = "streamdeck";
    public const string HyteNexus = "hyte-nexus";

    /// <param name="Key">Claim name a lighting provider asks about.</param>
    /// <param name="Detectors">REGISTER_*_DETECTOR names in nexus-rgb/openrgb-headless, verbatim.</param>
    /// <param name="Handlers">Device-control handler ids; the detector is held off unless one is on and no native driver exists on this OS.</param>
    /// <param name="NotOnMac">True where the native stack does not exist on macOS, so the detector is on there while control is on.</param>
    /// <param name="Legacy">Names an older bundle registered. Never held, only released, so a stale false in an old config is cleared.</param>
    public sealed record Claim(string Key, string[] Detectors, string[] Handlers, bool NotOnMac = false, string[]? Legacy = null);

    public static readonly IReadOnlyList<Claim> All = new Claim[]
    {
        new(Keeb, new[] { "HYTE Keeb TKL" }, new[] { "keeb" }),
        new(Corsair, new[] { "Corsair iCUE Link System Hub" }, new[] { "corsair" }),
        // The original "Lian Li Uni Hub" (0x7750) is absent on purpose: the native HID worker cannot send its libusb control transfers, so OpenRGB is its only driver.
        new(LianLi,
            new[]
            {
                "Lian Li Uni Hub - SL", "Lian Li Uni Hub - AL", "Lian Li Uni Hub - SL V2",
                "Lian Li Uni Hub - AL V2", "Lian Li Uni Hub - SL V2 v0.5", "Lian Li Uni Hub - SL Infinity",
            },
            new[] { LianLiHubSet.IdFor(0), LianLiHubSet.IdFor(1), LianLiHubSet.IdFor(2), LianLiHubSet.IdFor(3) }),
        new(Strimer, new[] { "Lian Li Strimer L Connect" }, new[] { "strimer" }),
        new(Galahad2, new[] { "Lian Li GA II Trinity", "Lian Li GA II Trinity Performance" }, new[] { "lianli-aio" }),
        new(Nollie,
            new[]
            {
                "Nollie 32CH", "Nollie 16CH", "Nollie 8CH", "Nollie 1CH", "Nollie 28 12", "Nollie 28 L1",
                "Nollie 28 L2", "Nollie 32_OS2", "Nollie 16_OS2", "Nollie 8_OS2", "Nollie 1_OS2",
                "Nollie 32_OS2_1", "Nollie 16_OS2_1", "Nollie 8_OS2_1", "Prism8 8_OS2_1", "Nollie 1_OS2_1",
                // NollieOS 3 USB serial detectors; the 16/32CH OS3 and the Plus models stay with OpenRGB.
                "Nollie 8CH OS3", "Nollie 1CH OS3",
            },
            new[] { "nollie" }),
        new(Kraken, new[] { "NZXT Kraken 2024 ELITE Series RGB", "NZXT Kraken 2024 Plus", "NZXT Kraken X3 Series", "NZXT Kraken X3 Series RGB" }, new[] { "nzxt-kraken" }),
        new(StreamDeck, new[] { "Elgato Stream Deck MK.2" }, new[] { "streamdeck" }),
        // The older single "HYTE Nexus" detector is Legacy: the current daemon drops it as unregistered, so it is only released. macOS has no native discovery for either device.
        new(HyteNexus, new[] { "HYTE THICC Q60", "HYTE Nexus Portal NP50" }, new[] { "np50", "qseries" }, NotOnMac: true, Legacy: new[] { "HYTE Nexus" }),
    };

    /// <summary>
    /// "HID LampArray Device" is always off: it is a generic detector matching the standard LampArray HID
    /// usage on any vendor, so a board that exposes both a vendor protocol and a LampArray collection is
    /// detected twice, once by its real controller with full zones and once as a near-empty duplicate on
    /// the other HID interface. Upstream registers it unconditionally with no check for an existing
    /// controller, so the dedupe has to happen here.
    /// </summary>
    public static readonly string[] AlwaysOff = { "HID LampArray Device" };

    /// <summary>Every detector a claim could have written as disabled, which the cleanup pass may release.</summary>
    public static IReadOnlyCollection<string> Universe()
    {
        var all = new List<string>();
        foreach (var claim in All)
        {
            all.AddRange(claim.Detectors);
            if (claim.Legacy is not null)
            {
                all.AddRange(claim.Legacy);
            }
        }
        return all;
    }

    /// <summary>
    /// The detectors to hold off. With Nexus Control off for every handler of a claim nothing drives the
    /// device, so OpenRGB must not either. With it on, the native driver drives the device and the
    /// detector is held off, except where the native driver does not exist on this OS (HYTE Nexus on
    /// macOS), where OpenRGB drives it and the detector keeps its default.
    /// </summary>
    /// <param name="controlOn">Whether a handler's native driver is on: the user's choice or default, false while the build locks it.</param>
    public static List<string> ResolveDisabled(Func<string, bool> controlOn, bool macOS)
    {
        var disabled = new List<string>(AlwaysOff);
        foreach (var claim in All)
        {
            var anyOn = false;
            foreach (var handler in claim.Handlers)
            {
                anyOn |= controlOn(handler);
            }
            if (!anyOn || !(macOS && claim.NotOnMac))
            {
                disabled.AddRange(claim.Detectors);
            }
        }
        return disabled;
    }

    /// <summary>True when a toggle of this handler can change which detectors run.</summary>
    public static bool AffectsDetectors(string handlerId)
    {
        foreach (var claim in All)
        {
            foreach (var handler in claim.Handlers)
            {
                if (string.Equals(handler, handlerId, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// True when <paramref name="device"/> was produced by one of the claim's detectors, read from the
    /// daemon's detector map. A row the map does not name is never claimed: its detector is unknown, so
    /// it may be hardware the native driver cannot drive.
    /// </summary>
    public static bool Owns(string claimKey, RgbDevice device, IReadOnlyDictionary<string, string> detectorByDeviceName)
    {
        if (!detectorByDeviceName.TryGetValue(device.Name, out var detector))
        {
            return false;
        }
        foreach (var claim in All)
        {
            if (claim.Key != claimKey)
            {
                continue;
            }
            return Array.IndexOf(claim.Detectors, detector) >= 0;
        }
        return false;
    }

    /// <summary>Claim check against the daemon's map, remembering the last detector a name came from so a rescan hold does not release the row.</summary>
    public static bool Owns(string claimKey, RgbDevice device)
    {
        var detector = OpenRgbDetectorMap.DetectorFor(device.Name);
        if (detector is null)
        {
            return false;
        }
        return Owns(claimKey, device, new Dictionary<string, string>(1) { [device.Name] = detector });
    }
}
