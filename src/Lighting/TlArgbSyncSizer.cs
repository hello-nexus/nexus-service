using System;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Devices;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Peripherals.LianLiTl;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Lighting;

/// <summary>
/// Keeps the motherboard header feeding the Uni Fan TL sync cable long enough for
/// the longest fan chain: every port plays the header from its first LED, so a
/// shorter header leaves the tail fans dark. Only ever raises the count.
/// </summary>
public sealed class TlArgbSyncSizer
{
    private readonly TlFanHub _hub;
    private readonly IConfigStore _store;
    private readonly IServiceProvider _services;

    // Last raise sent, so a header that clamps below the need is not re-requested every pass.
    private (string Id, int Count)? _lastRaise;

    public TlArgbSyncSizer(TlFanHub hub, IConfigStore store, IServiceProvider services)
    {
        _hub = hub;
        _store = store;
        _services = services;
    }

    /// <summary>Fans on the longest port, at least one.</summary>
    internal static int LongestPortFans(int[] portFanCounts)
    {
        var longest = 1;
        foreach (var c in portFanCounts)
        {
            longest = Math.Max(longest, c);
        }
        return longest;
    }

    internal static int LedsNeeded(int longestPortFans) => longestPortFans * TlFanProtocol.LedsPerFan;

    /// <summary>The count to ask for: the need capped by the header's maximum, never below what it already carries.</summary>
    internal static int TargetCount(int current, int needed, int max)
    {
        var target = max > 0 ? Math.Min(needed, max) : needed;
        return Math.Max(current, target);
    }

    /// <summary>Raises the chosen header when sync is on; false when nothing was requested.</summary>
    public bool Ensure()
    {
        var snap = _hub.Snapshot;
        if (!_hub.IsConnected || snap.ChannelCount == 0)
        {
            return false;
        }
        var topology = _services.GetService<ZoneTopology>();
        var lighting = _services.GetService<ILightingDeviceProvider>();
        if (topology is null || lighting is null)
        {
            return false;
        }
        return Ensure(_store.Load().Devices.TlLighting, snap.PortFanCounts, topology.FindStructure, lighting.SetZoneLedCount);
    }

    internal bool Ensure(TlLightingSettings ls, int[] portFanCounts, Func<string, DeviceStructure?> findStructure, Action<string, int> resize)
    {
        var id = ls.ArgbSyncSource;
        if (!ls.ArgbSync || string.IsNullOrEmpty(id))
        {
            return false;
        }
        var structure = findStructure(id);
        if (structure is null || structure.Segments.Count != 1 || !structure.Segments[0].Resizable)
        {
            return false;
        }
        var segment = structure.Segments[0];
        var target = TargetCount(segment.LedCount, LedsNeeded(LongestPortFans(portFanCounts)), segment.MaxLedCount);
        if (target <= segment.LedCount || _lastRaise == (id, target))
        {
            return false;
        }
        _lastRaise = (id, target);
        ServiceLog.Info($"[lianli-tl] raising sync header {id} from {segment.LedCount} to {target} LEDs");
        resize(id, target);
        return true;
    }
}
