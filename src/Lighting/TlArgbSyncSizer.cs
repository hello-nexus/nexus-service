using System;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Devices;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Peripherals.LianLiTl;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Routes;

namespace Nexus.Service.Lighting;

/// <summary>
/// Keeps the motherboard header feeding the Uni Fan TL sync cable long enough for
/// the longest fan chain: every port plays the header from its first LED, so a
/// shorter header leaves the tail fans dark. Only ever raises the count, and
/// leaves a header alone that carries a user-built chain: the resize path drops
/// a chain together with its partition and zone state, which a background pass
/// must never do.
/// </summary>
public class TlArgbSyncSizer
{
    // A raise that never takes is retried a few times, spaced out, then left to the
    // next toggle or header change.
    internal const int MaxRaiseAttempts = 3;
    internal const long RetryAfterMs = 15_000;

    private readonly TlFanHub _hub;
    private readonly IConfigStore _store;
    private readonly IServiceProvider _services;
    private readonly Func<long> _nowMs;

    // Raise memo, shared by the request and frame-writer threads.
    private readonly object _gate = new();
    private string? _raiseId;
    private int _raiseTarget;
    private int _raiseAttempts;
    private long _raiseAtMs;
    private string? _chainSkipId;
    private string? _reachedId;
    private int _reachedTarget;

    public TlArgbSyncSizer(TlFanHub hub, IConfigStore store, IServiceProvider services, Func<long>? nowMs = null)
    {
        _hub = hub;
        _store = store;
        _services = services;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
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

    /// <summary>Raises the chosen header when sync is on; false when nothing was requested.</summary>
    public virtual bool Ensure()
    {
        var settings = _store.Load();
        var snap = _hub.Snapshot;
        if (!settings.Devices.TlLighting.ArgbSync)
        {
            Reset();
            return false;
        }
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
        return Ensure(settings, snap.PortFanCounts, topology.FindStructure, lighting.SetZoneLedCount);
    }

    internal bool Ensure(NexusSettings settings, int[] portFanCounts, Func<string, DeviceStructure?> findStructure, Action<string, int> resize)
    {
        var ls = settings.Devices.TlLighting;
        var id = ls.ArgbSyncSource;
        if (!ls.ArgbSync || string.IsNullOrEmpty(id))
        {
            Reset();
            return false;
        }
        var longest = LongestPortFans(portFanCounts);
        var structure = findStructure(id);
        if (structure is null || !DevicesRoutes.IsArgbHeaderSource(structure, "", TlFanProtocol.LedsPerFan, longest))
        {
            return false;
        }
        var segment = structure.Segments[0];
        var target = LedsNeeded(longest);
        var chained = settings.Devices.PortChains.ContainsKey(ZoneResolution.ChainKey(id, 0));
        lock (_gate)
        {
            if (segment.LedCount >= target)
            {
                ClearRaise();
                _reachedId = id;
                _reachedTarget = target;
                return false;
            }
            // Reached once for this header and need: a later lowering is the user's choice.
            if (_reachedId == id && _reachedTarget == target)
            {
                return false;
            }
            if (chained)
            {
                if (_chainSkipId != id)
                {
                    _chainSkipId = id;
                    ServiceLog.Warn($"[lianli-tl] sync header {id} has {segment.LedCount} LEDs but its fans need {target}; not resizing because the header carries a chain");
                }
                return false;
            }
            var now = _nowMs();
            if (_raiseId == id && _raiseTarget == target)
            {
                if (_raiseAttempts >= MaxRaiseAttempts || now - _raiseAtMs < RetryAfterMs)
                {
                    return false;
                }
            }
            else
            {
                _raiseAttempts = 0;
            }
            _raiseId = id;
            _raiseTarget = target;
            _raiseAttempts++;
            _raiseAtMs = now;
        }
        ServiceLog.Info($"[lianli-tl] raising sync header {id} from {segment.LedCount} to {target} LEDs");
        resize(id, target);
        return true;
    }

    private void Reset()
    {
        lock (_gate)
        {
            ClearRaise();
            _chainSkipId = null;
            _reachedId = null;
            _reachedTarget = 0;
        }
    }

    private void ClearRaise()
    {
        _raiseId = null;
        _raiseTarget = 0;
        _raiseAttempts = 0;
    }
}
