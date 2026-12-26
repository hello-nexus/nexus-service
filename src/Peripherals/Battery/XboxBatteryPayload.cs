using System;
using System.Collections.Generic;

namespace Nexus.Service.Peripherals.Battery;

/// <summary>
/// Payload for <c>battery.xbox</c>. Helper-to-service, one-way: every Xbox controller that reported a battery, as seen by
/// Windows.Gaming.Input in the user's session (session 0 cannot see it). Sent on a timer and when a controller is added or removed.
/// </summary>
public sealed class XboxBatterySnapshotPayload
{
    public List<XboxBatteryEntry> Controllers { get; set; } = new();
}

/// <summary>Payload for <c>battery.xboxWatch</c>. Service-to-helper, one-way: arms or disarms the helper's controller polling.</summary>
public sealed class XboxBatteryWatchPayload
{
    public bool Enabled { get; set; }
}

public sealed class XboxBatteryEntry
{
    /// <summary>Short hash of the controller's device container (Bluetooth) or non-roamable id; neither leaves the helper.</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>The percent to publish. For a coarse reading (<see cref="Level"/> 0 to 3) it is the level's nominal percent, not a measurement.</summary>
    public int Percent { get; set; }

    /// <summary>Coarse level 0 (critical) to 3 (full) when the source only has four steps, or -1 for an exact percent.</summary>
    public int Level { get; set; } = -1;
    public bool Charging { get; set; }

    /// <summary>Raw report values for the support log only; null when Windows left them out.</summary>
    public int? RemainingMilliwattHours { get; set; }
    public int? FullChargeMilliwattHours { get; set; }
    public string Status { get; set; } = "";

    /// <summary>The controller's own wireless flag, null when it could not be read.</summary>
    public bool? Wireless { get; set; }
    public int VendorId { get; set; }
    public int ProductId { get; set; }

    /// <summary>Where the percent came from: <c>bluetooth-container</c> or <c>bluetooth-container-pid</c> (device property, exact, matched through the device container), or <c>wgi</c> (Windows.Gaming.Input, four steps); empty from an older helper.</summary>
    public string Source { get; set; } = "";

    /// <summary>The raw Bluetooth battery percent for the support log, null when not matched.</summary>
    public int? BluetoothPercent { get; set; }

    /// <summary>Instance id of the matched Bluetooth node with the address masked, for the support log; empty when not matched.</summary>
    public string BluetoothNode { get; set; } = "";
}

/// <summary>Maps a Windows.Gaming.Input battery report onto a percent and a charging flag.</summary>
public static class XboxBatteryMapping
{
    public const string EnvelopeType = "battery.xbox";
    public const int MicrosoftVendorId = 0x045E;
    public const string DefaultName = "Xbox Wireless Controller";

    public const string WatchType = "battery.xboxWatch";

    /// <summary>Remaining over full charge capacity as a whole percent, or null when either is missing, the full capacity is not positive or the result is zero. A zero is how a controller that has not measured yet looks, so it is never published.</summary>
    public static int? Percent(int? remainingMilliwattHours, int? fullChargeMilliwattHours)
    {
        if (remainingMilliwattHours is not { } remaining || fullChargeMilliwattHours is not { } full || full <= 0 || remaining < 0)
        {
            return null;
        }
        var percent = (int)Math.Clamp(Math.Round(remaining * 100.0 / full), 0, 100);
        return percent == 0 ? null : percent;
    }

    // The top of each band: a step never claims a lower charge than it may have, so an alert rule on a threshold fires only
    // when the band lies wholly below it. Level(NominalPercent(step)) is the step itself.
    private static readonly int[] LevelPercents = { 20, 55, 85, 100 };
    private static readonly string[] LevelLabels = { "Critical", "Low", "Medium", "Full" };

    /// <summary>
    /// Xbox controllers report four battery steps over GIP, and Windows scales them onto fixed capacities of a 1000 mWh pack
    /// (a critical report is 100 of 1000 and reads 10 percent however fresh the batteries are). Buckets the scaled percent
    /// back into its step so it is never shown as a measurement.
    /// </summary>
    public static int Level(int percent) => percent <= 20 ? 0 : percent <= 55 ? 1 : percent <= 85 ? 2 : 3;

    /// <summary>The percent a step stands for, for bars and low-battery alerts.</summary>
    public static int NominalPercent(int level) => LevelPercents[Math.Clamp(level, 0, 3)];

    /// <summary>The word for a step, or null for an exact reading (level outside 0 to 3).</summary>
    public static string? LevelLabel(int level) => level is >= 0 and <= 3 ? LevelLabels[level] : null;

    /// <summary>
    /// Display name for a Microsoft controller (the pusher skips every other vendor). Windows localizes the generic "HID-compliant
    /// game controller" for any pad that has no device-specific name, so the name comes from the product id: Elite and Adaptive over
    /// USB, Bluetooth and BLE (ids as in SDL src/joystick/usb_ids.h), and any other Microsoft pad is the plain Xbox name. The store
    /// key comes from the controller id, never the name, so a rename does not move the sensor.
    /// </summary>
    public static string DisplayName(int productId) => productId switch
    {
        0x02E3 or 0x0B00 or 0x0B05 or 0x0B22 => "Xbox Elite Wireless Controller",
        0x0B0A or 0x0B0C or 0x0B21 => "Xbox Adaptive Controller",
        _ => DefaultName,
    };

    public static string StoreKey(string id) => "xbox-" + id;
}
