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
    /// <summary>Short hash of the controller's non-roamable id; the id itself never leaves the helper.</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int Percent { get; set; }
    public bool Charging { get; set; }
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

    public const string NeutralName = "Game controller";

    /// <summary>
    /// Display name for a controller. Windows localizes the generic "HID-compliant game controller" for any pad that has no
    /// device-specific name, so a Microsoft pad gets a model name by product id (Elite and Adaptive; any other Microsoft pad is
    /// the plain Xbox name), and another vendor keeps its own name unless that is the generic HID one. The store key comes from
    /// the controller id, never the name, so a rename does not move the sensor.
    /// </summary>
    public static string DisplayName(int vendorId, int productId, string? windowsName)
    {
        if (vendorId == MicrosoftVendorId)
        {
            return productId switch
            {
                0x02E3 or 0x0B00 or 0x0B05 or 0x0B22 => "Xbox Elite Wireless Controller",
                0x0B0A => "Xbox Adaptive Controller",
                _ => DefaultName,
            };
        }
        var name = windowsName?.Trim() ?? "";
        return name.Length == 0 || name.Contains("HID", StringComparison.OrdinalIgnoreCase) ? NeutralName : name;
    }

    public static string StoreKey(string id) => "xbox-" + id;
}
