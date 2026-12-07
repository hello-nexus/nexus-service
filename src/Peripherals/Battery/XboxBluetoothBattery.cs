using System;
using System.Collections.Generic;

namespace Nexus.Service.Peripherals.Battery;

/// <summary>One devnode on the path from a controller's HID node up to its Bluetooth radio, with the battery byte when the node carries one.</summary>
public readonly record struct BluetoothBatteryNode(string InstanceId, int? Battery);

/// <summary>A present Bluetooth device node that carries a battery level, for the name based fallback.</summary>
public readonly record struct BluetoothBatteryCandidate(string InstanceId, string Name, bool Connected, int Battery);

/// <summary>
/// Selection logic for the exact battery level Windows keeps on a Bluetooth controller's device node (the value Settings shows
/// under Bluetooth and devices), which Windows.Gaming.Input does not report faithfully over Bluetooth. The property is
/// DEVPKEY {104EA319-6EE2-4701-BD47-8DDBF425BBE5}, pid 2, a single byte holding the percent, on the BTHLE or BTHENUM device node
/// (frudrel/XboxBatteryTray, XboxBatteryTray.cs lines 518 to 603). The Win32 reads live in WindowsDevnodes; this part is pure.
/// </summary>
public static class XboxBluetoothBattery
{
    public const string SourceBluetooth = "bluetooth";
    public const string SourceWgi = "wgi";

    /// <summary>
    /// Device instance id from a device interface path such as <c>\\?\HID#{service}_VID&amp;0002045e_PID&amp;0b13#a&amp;1b2c&amp;0&amp;0000#{class guid}</c>
    /// (strip the prefix, drop the trailing interface class guid, turn the separators into backslashes). Null for anything else.
    /// </summary>
    public static string? InstanceIdFromInterfacePath(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }
        var text = path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ? path[4..] : path;
        var guid = text.LastIndexOf("#{", StringComparison.Ordinal);
        if (guid > 0)
        {
            text = text[..guid];
        }
        if (text.IndexOf('#') < 0)
        {
            return null;
        }
        return text.Replace('#', '\\');
    }

    /// <summary>True for the device nodes Windows builds for a Bluetooth device (classic BTHENUM, low energy BTHLE and its BTHLEDEVICE children).</summary>
    public static bool IsBluetoothInstanceId(string instanceId)
        => instanceId.StartsWith(@"BTHENUM\", StringComparison.OrdinalIgnoreCase)
            || instanceId.StartsWith(@"BTHLE\", StringComparison.OrdinalIgnoreCase)
            || instanceId.StartsWith(@"BTHLEDEVICE\", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The chain runs from the controller's own node upward. The controller is on Bluetooth when any node of the chain is a Bluetooth
    /// node; its percent is the first node in the chain carrying a 0 to 100 battery byte, or null (link is Bluetooth, property absent).
    /// </summary>
    public static (bool OnBluetooth, int? Percent, string? SourceNode) Pick(IReadOnlyList<BluetoothBatteryNode> chain)
    {
        var onBluetooth = false;
        foreach (var node in chain)
        {
            onBluetooth |= IsBluetoothInstanceId(node.InstanceId);
        }
        if (!onBluetooth)
        {
            return (false, null, null);
        }
        foreach (var node in chain)
        {
            if (node.Battery is >= 0 and <= 100)
            {
                return (true, node.Battery, node.InstanceId);
            }
        }
        return (true, null, null);
    }

    /// <summary>
    /// Fallback when the controller's own chain could not be read: the single connected Xbox named Bluetooth node with a battery,
    /// and only when exactly one wireless Microsoft controller is present, so two pads can never swap values. Otherwise null.
    /// </summary>
    public static BluetoothBatteryCandidate? PickSole(IReadOnlyList<BluetoothBatteryCandidate> candidates, int wirelessControllers)
    {
        if (wirelessControllers != 1)
        {
            return null;
        }
        BluetoothBatteryCandidate? found = null;
        foreach (var candidate in candidates)
        {
            if (!candidate.Connected || candidate.Battery is < 0 or > 100 || candidate.Name.IndexOf("Xbox", StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }
            if (found is not null)
            {
                return null;
            }
            found = candidate;
        }
        return found;
    }
}
