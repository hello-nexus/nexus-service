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

    /// <summary>Remaining over full charge capacity as a whole percent, or null when either is missing or the full capacity is not positive. No placeholder zero.</summary>
    public static int? Percent(int? remainingMilliwattHours, int? fullChargeMilliwattHours)
    {
        if (remainingMilliwattHours is not { } remaining || fullChargeMilliwattHours is not { } full || full <= 0 || remaining < 0)
        {
            return null;
        }
        return (int)Math.Clamp(Math.Round(remaining * 100.0 / full), 0, 100);
    }

    /// <summary>True only for the Charging status; Discharging and Idle are false. NotPresent never reaches this (the controller has no battery to report).</summary>
    public static bool IsCharging(string status) => string.Equals(status, "Charging", StringComparison.OrdinalIgnoreCase);

    public static string StoreKey(string id) => "xbox-" + id;
}
