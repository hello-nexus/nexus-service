using System;
using System.Collections.Generic;
using System.Linq;

namespace Nexus.Service.Peripherals.Battery;

/// <summary>A present HID devnode of a Microsoft controller with its device container id.</summary>
public readonly record struct XboxHidNode(string InstanceId, Guid ContainerId);

/// <summary>A present Bluetooth device node (BTHLE or BTHENUM) that carries a battery percent, with its device container id.</summary>
public readonly record struct BluetoothBatteryNode(string InstanceId, Guid ContainerId, int Percent);

/// <summary>A positive match of a controller to its Bluetooth battery node, and which rule made it.</summary>
public readonly record struct BluetoothBatteryMatch(BluetoothBatteryNode Node, string Source);

/// <summary>
/// Selection logic for the exact battery level Windows keeps on a Bluetooth controller's device node (the value Settings shows
/// under Bluetooth and devices), which Windows.Gaming.Input does not report faithfully over Bluetooth. The percent is
/// DEVPKEY {104EA319-6EE2-4701-BD47-8DDBF425BBE5} pid 2 on the BTHLE or BTHENUM device node (frudrel/XboxBatteryTray,
/// XboxBatteryTray.cs lines 519, 565 to 590, 596 to 603). A controller is tied to that node only through the device container:
/// every devnode of one physical device shares DEVPKEY_Device_ContainerId, so the controller's HID node and its Bluetooth node
/// carry the same container id. Nothing is matched by name, and an ambiguous case yields no match (the caller keeps the coarse
/// Windows.Gaming.Input step). The Win32 reads live in WindowsDevnodes; this part is pure.
/// </summary>
public static class XboxBluetoothBattery
{
    public const string SourceContainer = "bluetooth-container";
    public const string SourceContainerByProduct = "bluetooth-container-pid";
    public const string SourceWgi = "wgi";

    private const int MicrosoftVendorId = 0x045E;

    /// <summary>
    /// Device instance id from a device interface path such as <c>\\?\HID#{service}_VID&amp;0002045e_PID&amp;0b13#a&amp;1b2c&amp;0&amp;0000#{class guid}</c>
    /// (strip the prefix, drop the trailing interface class guid, turn the separators into backslashes). Null for anything else,
    /// which includes an opaque token: the caller then matches by product id instead.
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
        return text.IndexOf('#') < 0 ? null : text.Replace('#', '\\');
    }

    /// <summary>True for the device nodes Windows builds for a Bluetooth device itself (classic BTHENUM and low energy BTHLE).</summary>
    public static bool IsBluetoothDeviceNode(string instanceId)
        => instanceId.StartsWith(@"BTHENUM\", StringComparison.OrdinalIgnoreCase)
            || instanceId.StartsWith(@"BTHLE\", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The Microsoft product id in a HID instance id, in either spelling: <c>VID&amp;0002045E_PID&amp;0B13</c> (Bluetooth HID,
    /// vendor id source prefix before the id) or <c>VID_045E&amp;PID_0B12</c> (USB). False for another vendor or no ids.
    /// </summary>
    public static bool TryParseMicrosoftProductId(string instanceId, out int productId)
    {
        productId = 0;
        var vid = HexAfter(instanceId, "VID", 8);
        var pid = HexAfter(instanceId, "PID", 4);
        if (vid is null || pid is null || (vid.Value & 0xFFFF) != MicrosoftVendorId)
        {
            return false;
        }
        productId = pid.Value;
        return true;
    }

    // Hex digits after "<tag>_" or "<tag>&", at most maxDigits; the last four are the id (a leading source prefix is ignored).
    private static int? HexAfter(string text, string tag, int maxDigits)
    {
        var at = text.IndexOf(tag, StringComparison.OrdinalIgnoreCase);
        if (at < 0 || at + tag.Length >= text.Length || text[at + tag.Length] is not ('_' or '&'))
        {
            return null;
        }
        var start = at + tag.Length + 1;
        var end = start;
        while (end < text.Length && end - start < maxDigits && Uri.IsHexDigit(text[end]))
        {
            end++;
        }
        if (end - start < 4)
        {
            return null;
        }
        return int.Parse(text.AsSpan(start, end - start), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// A property value as a percent: a byte (what XboxBatteryTray reads) or a wider unsigned or signed integer, little endian,
    /// and only when it lands in 0 to 100. Any other DEVPROPTYPE reads as absent.
    /// </summary>
    public static int? DecodePercent(uint propertyType, ReadOnlySpan<byte> data)
    {
        long value;
        switch (propertyType)
        {
            case 0x3 when data.Length >= 1:
                value = data[0];
                break;
            case 0x5 when data.Length >= 2:
                value = BitConverter.ToUInt16(data);
                break;
            case 0x6 when data.Length >= 4:
                value = BitConverter.ToInt32(data);
                break;
            case 0x7 when data.Length >= 4:
                value = BitConverter.ToUInt32(data);
                break;
            default:
                return null;
        }
        return value is >= 0 and <= 100 ? (int)value : null;
    }

    /// <summary>The battery node that shares this container, or null: no container, no node, or two nodes of the container that disagree.</summary>
    public static BluetoothBatteryMatch? MatchContainer(Guid containerId, IReadOnlyList<BluetoothBatteryNode> nodes, string source = SourceContainer)
    {
        if (containerId == Guid.Empty)
        {
            return null;
        }
        BluetoothBatteryNode? found = null;
        foreach (var node in nodes)
        {
            if (node.ContainerId != containerId || !IsBluetoothDeviceNode(node.InstanceId) || node.Percent is < 0 or > 100)
            {
                continue;
            }
            if (found is { } first && first.Percent != node.Percent)
            {
                return null;
            }
            found ??= node;
        }
        return found is { } hit ? new BluetoothBatteryMatch(hit, source) : null;
    }

    /// <summary>
    /// Match by product id when the controller's own node is unknown: the HID nodes with this Microsoft product id, kept to the
    /// containers that hold a Bluetooth battery node. Exact only when one controller of this product id is attached and one such
    /// container exists; two pads of one model are never told apart, so the caller keeps the coarse step for both.
    /// </summary>
    public static BluetoothBatteryMatch? MatchProduct(int productId, int controllersWithProduct, IReadOnlyList<XboxHidNode> hidNodes, IReadOnlyList<BluetoothBatteryNode> nodes)
    {
        if (controllersWithProduct != 1)
        {
            return null;
        }
        var containers = hidNodes
            .Where(h => TryParseMicrosoftProductId(h.InstanceId, out var pid) && pid == productId && h.ContainerId != Guid.Empty)
            .Select(h => h.ContainerId)
            .Distinct()
            .Where(c => MatchContainer(c, nodes) is not null)
            .ToList();
        return containers.Count == 1 ? MatchContainer(containers[0], nodes, SourceContainerByProduct) : null;
    }

    /// <summary>The instance id with the Bluetooth address digits after DEV_ cut to their last four, so a support log never carries the full address.</summary>
    public static string MaskAddress(string instanceId)
    {
        var chars = instanceId.ToCharArray();
        var run = 0;
        for (var i = 0; i <= chars.Length; i++)
        {
            if (i < chars.Length && Uri.IsHexDigit(chars[i]))
            {
                run++;
                continue;
            }
            if (run >= 12 && i - run >= 4 && string.Compare(instanceId, i - run - 4, "DEV_", 0, 4, StringComparison.OrdinalIgnoreCase) == 0)
            {
                for (var j = i - run; j < i - 4; j++)
                {
                    chars[j] = '*';
                }
            }
            run = 0;
        }
        return new string(chars);
    }
}
