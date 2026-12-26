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

/// <summary>A connected Xbox controller: its short id (hash of the non-roamable id), product id, its own device container when its id converts to an instance id (otherwise Guid.Empty), and whether it reports a cable.</summary>
public readonly record struct XboxPad(string Key, int ProductId, Guid OwnContainer, bool Wired = false);

/// <summary>What Assign learns across snapshots: which container each pad sat in, and the row id each pad and container was first published under, so an id never changes while the helper runs.</summary>
public sealed class XboxAssignState
{
    public Dictionary<string, Guid> Containers { get; } = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _padIds = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, string> _containerIds = new();

    internal string IdFor(string? padKey, Guid container)
    {
        string? id = null;
        if (padKey is not null)
        {
            _padIds.TryGetValue(padKey, out id);
        }
        if (id is null && container != Guid.Empty)
        {
            _containerIds.TryGetValue(container, out id);
        }
        id ??= container != Guid.Empty ? XboxBluetoothBattery.ShortId("container:" + container.ToString("D")) : padKey!;
        if (padKey is not null)
        {
            _padIds[padKey] = id;
        }
        if (container != Guid.Empty)
        {
            _containerIds[container] = id;
        }
        return id;
    }
}

/// <summary>A battery row: PadKey is null when two pads of one model cannot be told apart, Match is null when the pad's own report is the reading.</summary>
public readonly record struct XboxBatteryRow(string Id, int ProductId, string? PadKey, BluetoothBatteryMatch? Match);

/// <summary>Ties an Xbox controller to the Bluetooth node holding its battery percent through the shared device container, never by name; pure, the Win32 reads are in WindowsDevnodes.</summary>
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

    /// <summary>The container match, only while a Microsoft HID node of that container is present (the link is live), so a stale Bluetooth battery never shows for a cabled pad.</summary>
    public static BluetoothBatteryMatch? MatchLiveContainer(Guid containerId, IReadOnlyList<XboxHidNode> hidNodes, IReadOnlyList<BluetoothBatteryNode> nodes)
    {
        foreach (var hid in hidNodes)
        {
            if (hid.ContainerId == containerId)
            {
                return MatchContainer(containerId, nodes);
            }
        }
        return null;
    }

    /// <summary>
    /// Rows to publish, one per connected pad. A Bluetooth row's id comes from its device container so it survives a second pad of the
    /// model connecting; <paramref name="state"/> (updated in place) remembers pad-to-container ties and published ids across snapshots.
    /// A Bluetooth pad left without a container gets no row: its Windows.Gaming.Input report is the same wrong step for every pad of the model.
    /// </summary>
    public static List<XboxBatteryRow> Assign(IReadOnlyList<XboxPad> pads, IReadOnlyList<XboxHidNode> hidNodes, IReadOnlyList<BluetoothBatteryNode> nodes, XboxAssignState state)
    {
        var known = state.Containers;
        var rows = new List<XboxBatteryRow>();
        void Add(int productId, string? padKey, Guid container, BluetoothBatteryMatch? match)
            => rows.Add(new XboxBatteryRow(state.IdFor(padKey, container), productId, padKey, match));
        Guid KnownContainer(XboxPad pad) => known.TryGetValue(pad.Key, out var c) ? c : Guid.Empty;

        foreach (var group in pads.GroupBy(p => p.ProductId))
        {
            var model = new List<XboxPad>();
            foreach (var pad in group)
            {
                if (pad.Wired)
                {
                    Add(group.Key, pad.Key, KnownContainer(pad), null);
                }
                else
                {
                    model.Add(pad);
                }
            }
            var claimed = new HashSet<Guid>();
            var rest = new List<XboxPad>();
            foreach (var pad in model)
            {
                if (pad.OwnContainer == Guid.Empty)
                {
                    rest.Add(pad);
                    continue;
                }
                known[pad.Key] = pad.OwnContainer;
                claimed.Add(pad.OwnContainer);
                Add(group.Key, pad.Key, pad.OwnContainer, MatchLiveContainer(pad.OwnContainer, hidNodes, nodes));
            }
            if (rest.Count == 0)
            {
                continue;
            }
            var live = LiveContainers(group.Key, hidNodes, nodes);
            var hasBluetooth = live.Count > 0;
            live.RemoveAll(claimed.Contains);
            if (model.Count == 1)
            {
                var pad = rest[0];
                var match = live.Count == 1 ? MatchContainer(live[0], nodes, SourceContainerByProduct) : null;
                if (match is { } hit)
                {
                    known[pad.Key] = hit.Node.ContainerId;
                }
                Add(group.Key, pad.Key, KnownContainer(pad), match);
                continue;
            }
            var open = new List<XboxPad>();
            foreach (var pad in rest)
            {
                if (known.TryGetValue(pad.Key, out var container) && live.Remove(container))
                {
                    Add(group.Key, pad.Key, container, MatchContainer(container, nodes, SourceContainerByProduct));
                }
                else
                {
                    open.Add(pad);
                }
            }
            if (open.Count == 1 && live.Count == 1)
            {
                known[open[0].Key] = live[0];
                Add(group.Key, open[0].Key, live[0], MatchContainer(live[0], nodes, SourceContainerByProduct));
                continue;
            }
            foreach (var container in live)
            {
                Add(group.Key, null, container, MatchContainer(container, nodes, SourceContainerByProduct));
            }
            if (!hasBluetooth)
            {
                foreach (var pad in open)
                {
                    Add(group.Key, pad.Key, KnownContainer(pad), null);
                }
            }
        }
        return rows;
    }

    /// <summary>Short hash used as a row id; the hashed text never leaves the helper.</summary>
    public static string ShortId(string text)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)), 0, 4).ToLowerInvariant();

    // Containers of present HID nodes with this Microsoft product id that hold a Bluetooth battery node, in a stable order.
    private static List<Guid> LiveContainers(int productId, IReadOnlyList<XboxHidNode> hidNodes, IReadOnlyList<BluetoothBatteryNode> nodes)
        => hidNodes
            .Where(h => TryParseMicrosoftProductId(h.InstanceId, out var pid) && pid == productId && h.ContainerId != Guid.Empty)
            .Select(h => h.ContainerId)
            .Distinct()
            .Where(c => MatchContainer(c, nodes) is not null)
            .OrderBy(c => c)
            .ToList();

    /// <summary>The instance id with every Bluetooth address run (12 hex digits, as in DEV_ and BLUETOOTHDEVICE_ segments and the repeated last segment; the last group of a service GUID is left alone) cut to its last four digits, so a support log never carries a full address.</summary>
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
            if (run == 12 && (i - run == 0 || chars[i - run - 1] != '-'))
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
