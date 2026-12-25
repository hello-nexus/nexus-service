using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Peripherals.Hyte.Cnvs;
using Nexus.Service.Peripherals.Hyte.MiniHub;
using Nexus.Service.Peripherals.Hyte.Np50;
using Nexus.Service.Peripherals.Hyte.QSeriesCooler;
using Nexus.Service.Peripherals.Hyte.SmartHub;
using Nexus.Service.Peripherals.Hyte.Y70Display;

namespace Nexus.Service.Devices.Firmware;

/// <summary>A product a stranded bootloader can be identified as.</summary>
/// <param name="FirmwareType">Firmware-catalog key of the image it takes (e.g. "q60").</param>
/// <param name="HandlerId">Device handler id, the UI's icon key (e.g. "qseries").</param>
/// <param name="Name">Product name shown to the user.</param>
/// <param name="Category">The handler's device category.</param>
public sealed record DfuDeviceIdentity(string FirmwareType, string HandlerId, string Name, string Category);

/// <summary>
/// Reads the product key a HYTE app leaves in the boot-flag slot before it drops
/// into the bootloader. The app stores the <c>FF DC 06 hi lo 00 DD</c> key as the
/// word <c>0x&lt;hi&gt;&lt;lo&gt;00DD</c> at <see cref="DfuUtil.BootFlagAddress"/>, so
/// the slot reads <c>DD 00 lo hi</c> little-endian. The bootloader only tests the
/// low byte (0xDD = stay in DFU), which is why an interrupted flash keeps the key
/// readable and identifies the board before anything is written.
/// </summary>
public static class DfuProductKey
{
    public const int SlotLength = 16;
    private const byte DfuFlag = 0xDD;

    /// <summary>The NP50 PID and the Smart Hub's OTA key: the key alone cannot say which board it is.</summary>
    public const int AmbiguousProductId = Np50Protocol.ProductId;

    private const string Np50FirmwareType = "np50";
    private const string SmartHubFirmwareType = SmartHubHub.DeviceType;

    /// <summary>
    /// How many boards of <paramref name="firmwareType"/> (np50 or smarthub) the USB list shows in
    /// app mode. Only the suggestion order uses it: on Windows the list merges same-named boards
    /// into one entry, so it cannot tell whether a second board exists.
    /// </summary>
    public static int AppModeBoards(HardwarePresence presence, string firmwareType)
    {
        var entries = presence.UsbEntriesFor(Np50Protocol.VendorId)
            .Where(e => e.ProductId != DfuRecoveryMonitor.DfuProductId);
        var matching = firmwareType switch
        {
            Np50FirmwareType => entries.Where(e => e.ProductId == Np50Protocol.ProductId
                || e.Name.Contains("NP50", StringComparison.OrdinalIgnoreCase)),
            SmartHubFirmwareType => entries.Where(e => e.ProductId == SmartHubProtocol.ProductId
                || e.Name.Contains("Smart Hub", StringComparison.OrdinalIgnoreCase)
                || e.Name.Contains("SmartHub", StringComparison.OrdinalIgnoreCase)),
            _ => Enumerable.Empty<UsbDeviceEntry>(),
        };
        return matching.Select(e => e.Serial.Length > 0 ? e.Serial : $"{e.Location}|{e.Name}").Distinct().Count();
    }

    /// <summary>
    /// The products a stranded board holding the shared key can be, each with a bundled
    /// image, the likelier one first. A board stranded while an NP50 runs in app mode and
    /// no Smart Hub does cannot be that NP50, so the Smart Hub leads; otherwise the NP50.
    /// </summary>
    public static IReadOnlyList<DfuDeviceIdentity> ChoiceCandidates(HardwarePresence presence, BundledFirmwareCatalog catalog)
    {
        var np50InApp = AppModeBoards(presence, Np50FirmwareType) > 0;
        var smartHubInApp = AppModeBoards(presence, SmartHubFirmwareType) > 0;

        var np50 = new DfuDeviceIdentity(Np50FirmwareType, Np50FirmwareType, Np50Hub.ProductName, "hub");
        var smartHub = new DfuDeviceIdentity(SmartHubFirmwareType, SmartHubFirmwareType, SmartHubHub.ProductName, "hub");
        var ordered = np50InApp && !smartHubInApp ? new[] { smartHub, np50 } : new[] { np50, smartHub };
        return ordered.Where(c => !string.IsNullOrEmpty(catalog.GetLatestVersion(c.FirmwareType))).ToList();
    }

    /// <summary>
    /// The operating USB PID encoded in a boot-flag slot read-back, or null when the
    /// slot holds no key (erased, or not the <c>DD 00 lo hi</c> layout).
    /// </summary>
    public static int? ParseProductId(ReadOnlySpan<byte> slot)
    {
        if (slot.Length < 4) return null;
        if (slot[0] != DfuFlag || slot[1] != 0x00) return null;
        return (slot[3] << 8) | slot[2];
    }

    /// <summary>
    /// The product a key PID belongs to, or null when it is unknown or ambiguous.
    /// <see cref="AmbiguousProductId"/> is both the NP50's PID and the key the Smart Hub writes
    /// (<see cref="Peripherals.Hyte.SmartHub.SmartHubProtocol.OtaProductId"/>), so it
    /// never auto-resolves: <see cref="ChoiceCandidates"/> offers both to the user.
    /// </summary>
    public static DfuDeviceIdentity? IdentityForProductId(int productId)
    {
        switch (productId)
        {
            case QSeriesCoolerProtocol.Q60ProductId:
                return new(QSeriesCoolerProtocol.VariantQ60, "qseries", "HYTE Q60", "display");
            case QSeriesCoolerProtocol.Q80ProductId:
                return new(QSeriesCoolerProtocol.VariantQ80, "qseries", "HYTE Q80", "display");
            case MiniHubProtocol.ProductId:
                return new("fan-hub", "fan-hub", "iBUYPOWER MiniHub", "hub");
        }

        var cnvs = CnvsProtocol.VariantForProductId(productId);
        if (cnvs != "cnvs") return new(cnvs, "cnvs", "HYTE CNVS", "controller");

        var y70 = Y70DisplayProtocol.VariantForProductId(productId);
        if (y70 == Y70DisplayProtocol.VariantGt) return null;
        if (y70 == Y70DisplayProtocol.VariantTouch) return new(y70, "y70", "HYTE Y70 Touch", "display");
        if (y70 != "") return new(y70, "y70", "HYTE Y70 Touch Infinite", "display");

        return null;
    }
}
