using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Lighting;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.Nollie;

/// <summary>Rescans when the Nollie devnodes on the bus change (and on a periodic recheck) and attaches/drops controllers individually, since several commonly share a machine.</summary>
public sealed class NollieConnectionWorker : BackgroundService
{
    private const int PollMs = 5000;

    /// <summary>
    /// Windows presence folds identical units into one entry (vid:pid:name), so
    /// a second board of an attached model changes no bus signature; only this
    /// Nollie-only recheck finds it.
    /// </summary>
    internal const int RecheckMs = 60_000;
    private const int MaxConsecutiveFailures = 3;

    /// <summary>Nexus Control gate id; <see cref="Devices.Handlers.NollieHandler"/> lists the device under it.</summary>
    public const string HandlerId = "nollie";

    /// <summary>Seed for a never-configured channel; matches the motherboard ARGB header seed in <c>RgbBridge</c>.</summary>
    private const int DefaultChannelLedCount = 60;

    private readonly IHidEnumerator _hid;
    private readonly INollieSerialPorts _serialPorts;
    private readonly HashSet<string> _warnedOpen = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(int, int)> _warnedSerialFailure = new();
    private readonly HashSet<(int, int)> _warnedNoPort = new();
    private readonly Dictionary<(int, int), int> _noPortPolls = new();

    /// <summary>Reconciles a present OS3 board with no serial port holds open before settling on the periodic recheck.</summary>
    internal const int NoPortSettleReconciles = 3;
    private readonly NollieHub _hub;
    private readonly NollieLightingDeviceProvider _lighting;
    private readonly DeviceControlGate _gate;
    private readonly IConfigStore _store;
    private readonly HardwarePresence _presence;
    private readonly Nexus.Service.Lifecycle.FeatureGates _gates;
    private readonly Func<long> _clock;
    private readonly HashSet<(int, int)> _warnedUnmatched = new();
    private long? _lastReconcileAt;
    private bool _lightingWasOn;
    // Boards Nexus drove with Lighting on at some point this session; only these get a hand-back write on release.
    private readonly HashSet<string> _driven = new(StringComparer.Ordinal);
    private readonly object _drivenLock = new();

    /// <summary>The Nollie devnodes present at the last reconcile that left every board attached; null forces the next poll to reconcile.</summary>
    private string? _settledBus;

    public NollieConnectionWorker(IHidEnumerator hid, NollieHub hub, NollieLightingDeviceProvider lighting, DeviceControlGate gate, IConfigStore store, HardwarePresence presence, Func<long>? clock = null, Nexus.Service.Lifecycle.FeatureGates? gates = null, INollieSerialPorts? serialPorts = null)
    {
        _gates = gates ?? Nexus.Service.Lifecycle.FeatureGates.AllEnabled;
        _hid = hid;
        _serialPorts = serialPorts ?? new NollieSerialPorts();
        _hub = hub;
        _lighting = lighting;
        _gate = gate;
        _store = store;
        _presence = presence;
        _clock = clock ?? (static () => Environment.TickCount64);
    }

    private bool AnyBoardFailing()
    {
        foreach (var controller in _hub.Controllers)
        {
            if (!IsSimulated(controller) && controller.ConsecutiveWriteFailures >= MaxConsecutiveFailures) return true;
        }
        return false;
    }

    private static bool IsSimulated(NollieController controller)
        => controller.Path.StartsWith(SimulatedNollieDevice.PathPrefix, StringComparison.Ordinal);

    /// <summary>The Nollie-table devnodes on the USB bus, from the PnP-invalidated presence cache (no device I/O).</summary>
    private List<UsbDeviceEntry> PresentNollies()
    {
        var present = new List<UsbDeviceEntry>();
        foreach (var vid in NollieProtocol.VendorIds)
        {
            foreach (var entry in _presence.UsbEntriesFor(vid))
            {
                if (NollieProtocol.Lookup(entry.VendorId, entry.ProductId) is not null) present.Add(entry);
            }
        }
        return present;
    }

    private static string BusSignature(List<UsbDeviceEntry> present)
    {
        var keys = new List<string>(present.Count);
        foreach (var e in present) keys.Add($"{e.VendorId:X4}:{e.ProductId:X4}:{e.Serial}:{e.Location}");
        keys.Sort(StringComparer.Ordinal);
        return string.Join('|', keys);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Tick();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                ServiceLog.Error($"[nollie] worker error: {ex.Message}");
            }

            try { await Task.Delay(PollMs, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }

        ReleaseAll();
    }

    /// <summary>One poll: release on Nexus Control off, else reconcile when the Nollie devnodes changed, a board is failing writes, the last reconcile left one unattached, or the recheck is due.</summary>
    internal void Tick()
    {
        if (!_gate.IsEnabled(HandlerId))
        {
            _settledBus = null;
            if (_hub.Controllers.Any(c => !IsSimulated(c)))
            {
                ReleaseAll(keepSimulated: true);
                ServiceLog.Info("[nollie] released (Nexus Control off)");
                _lighting.OnHubStateUpdated();
            }
            return;
        }

        // Boards attached while Lighting was off never got their standalone settings; send them on the switch-on edge.
        var lightingOn = _gates.Lighting;
        if (lightingOn && !_lightingWasOn)
        {
            var settings = _store.Load();
            foreach (var controller in _hub.Controllers)
            {
                NollieStandalone.Apply(controller, settings);
            }
        }
        _lightingWasOn = lightingOn;
        if (lightingOn)
        {
            MarkDriven();
        }

        // An unplug that the presence cache has not seen yet surfaces as write
        // failures, which force the reconcile on their own.
        var present = PresentNollies();
        var bus = BusSignature(present);
        var now = _clock();
        var recheckDue = _lastReconcileAt is not { } last || now - last >= RecheckMs;
        if (bus == _settledBus && !AnyBoardFailing() && !recheckDue) return;

        _lastReconcileAt = now;
        var changed = Reconcile(present, out var settled);
        _settledBus = settled ? bus : null;
        if (changed)
        {
            _lighting.OnHubStateUpdated();
        }
    }

    /// <summary>
    /// The fast-teardown entry: the Windows service exits without running
    /// hosted-service StopAsync, so Program.cs calls this from the shutdown
    /// task set. Safe to run twice; a released board is skipped.
    /// </summary>
    public void ReleaseAllForShutdown() => ReleaseAll();

    /// <summary>
    /// Hands every board to its firmware with its standalone lighting, then
    /// drops the handles. A released controller refuses colour writes and a
    /// detached one has no handle, so a frame-writer tick landing in between
    /// cannot take a board back.
    /// </summary>
    internal void ReleaseAll(bool keepSimulated = false)
    {
        var settings = _store.Load();
        foreach (var controller in _hub.Controllers)
        {
            if (keepSimulated && IsSimulated(controller)) continue;
            bool driven;
            lock (_drivenLock) driven = _driven.Contains(controller.DeviceId);
            if (driven && NollieStandalone.Release(controller, settings))
            {
                ServiceLog.Info($"[nollie] {controller.Spec.Name} id={controller.DeviceId} handed to firmware");
            }
        }
        if (!keepSimulated)
        {
            _hub.DetachAll(deviceLeft: false);
            return;
        }
        foreach (var controller in _hub.Controllers)
        {
            if (!IsSimulated(controller)) _hub.Detach(controller.DeviceId, deviceLeft: false);
        }
    }

    private void MarkDriven()
    {
        lock (_drivenLock)
        {
            foreach (var controller in _hub.Controllers)
            {
                _driven.Add(controller.DeviceId);
            }
        }
    }

    internal bool Reconcile() => Reconcile(PresentNollies(), out _);

    /// <summary>
    /// Attaches newly present controllers and drops gone or wedged ones. Returns
    /// true when the set changed; <paramref name="settled"/> is false while a
    /// present board is unattached, so the next poll retries.
    /// </summary>
    internal bool Reconcile(List<UsbDeviceEntry> present, out bool settled)
    {
        var changed = false;
        settled = true;
        var livePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var serialPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenVidPid = new HashSet<(int, int)>();
        var ids = new HashSet<(int, int)>();
        foreach (var entry in present) ids.Add((entry.VendorId, entry.ProductId));
        // A board that left starts its no-port count and warning over on its
        // return; an empty bus is a failed enumeration, not every board leaving.
        if (_presence.AnyUsbEnumerated())
        {
            foreach (var key in _noPortPolls.Keys)
            {
                if (!ids.Contains(key)) _noPortPolls.Remove(key);
            }
            _warnedNoPort.RemoveWhere(k => !ids.Contains(k));
        }
        // Attached boards stay in the lookup: an enumerator that failed reads as
        // an empty bus, which must not detach them.
        foreach (var controller in _hub.Controllers)
        {
            if (!IsSimulated(controller)) ids.Add((controller.Spec.VendorId, controller.Spec.ProductId));
        }

        foreach (var (vid, pid) in ids)
        {
            var spec = NollieProtocol.Lookup(vid, pid)!;
            if (spec.Transport == NollieTransport.Serial)
            {
                if (!ReconcileSerialGuarded(spec, serialPaths, ref changed)) settled = false;
                continue;
            }
            // The USB devnode can land before its HID interface does.
            var matched = false;
            foreach (var info in _hid.Find(vid, pid))
            {
                seenVidPid.Add((vid, pid));
                if (!IsRgbInterface(info, spec)) continue;
                matched = true;
                livePaths.Add(info.Path);
                if (_hub.HasPath(info.Path)) continue;

                var device = _hid.Open(info.Path);
                if (device is null)
                {
                    settled = false;
                    continue;
                }

                Attach(new NollieController(device, spec));
                changed = true;
            }
            if (!matched) settled = false;
        }

        // A present controller none of whose interfaces matched is invisible to
        // both drivers - the OpenRGB detectors are disabled for this hardware -
        // so say so once rather than leaving the strips silently dark.
        foreach (var (vid, pid) in seenVidPid)
        {
            if (livePaths.Count > 0 && _hub.Controllers.Count > 0) break;
            if (_warnedUnmatched.Add((vid, pid)))
            {
                ServiceLog.Warn($"[nollie] {NollieProtocol.Lookup(vid, pid)!.Name} ({vid:X4}:{pid:X4}) is present but no interface matched the RGB filter; it will not be driven");
            }
        }

        foreach (var controller in _hub.Controllers)
        {
            if (IsSimulated(controller))
            {
                // Never on the bus; it leaves through DetachSimulated.
                continue;
            }
            if (!livePaths.Contains(controller.Path) && !serialPaths.Contains(controller.Path))
            {
                _hub.Detach(controller.DeviceId);
                changed = true;
                ServiceLog.Info($"[nollie] detached {controller.Spec.Name} id={controller.DeviceId} (no longer present)");
            }
            else if (controller.ConsecutiveWriteFailures >= MaxConsecutiveFailures)
            {
                _hub.Detach(controller.DeviceId);
                changed = true;
                settled = false;
                ServiceLog.Warn($"[nollie] detached {controller.Spec.Name} id={controller.DeviceId} after {controller.ConsecutiveWriteFailures} failed writes; will reattach on the next poll");
            }
        }

        return changed;
    }

    /// <summary>
    /// The serial path never throws into the HID reconcile. A failure keeps
    /// this model's attached boards, as a failed lookup is no evidence they left.
    /// </summary>
    private bool ReconcileSerialGuarded(NollieDevice spec, HashSet<string> serialPaths, ref bool changed)
    {
        var key = (spec.VendorId, spec.ProductId);
        try
        {
            var settled = ReconcileSerial(spec, serialPaths, ref changed);
            _warnedSerialFailure.Remove(key);
            return settled;
        }
        catch (Exception ex)
        {
            foreach (var controller in _hub.Controllers)
            {
                if (controller.Spec == spec) serialPaths.Add(controller.Path);
            }
            if (_warnedSerialFailure.Add(key))
            {
                ServiceLog.Warn($"[nollie] {spec.Name} serial port lookup failed ({ex.GetType().Name}: {ex.Message}); keeping attached boards, retrying");
            }
            return false;
        }
    }

    /// <summary>
    /// Attaches the NollieOS 3 boards of one model by their CDC serial ports.
    /// False while one is unattached: a port that would not open, or no port
    /// yet (the devnode can land before its serial function). A port still
    /// missing after <see cref="NoPortSettleReconciles"/> is logged and left to
    /// the periodic recheck.
    /// </summary>
    private bool ReconcileSerial(NollieDevice spec, HashSet<string> serialPaths, ref bool changed)
    {
        var key = (spec.VendorId, spec.ProductId);
        var ports = _serialPorts.Find(spec.VendorId, spec.ProductId);
        if (ports.Count == 0)
        {
            var polls = _noPortPolls.TryGetValue(key, out var n) ? n + 1 : 1;
            _noPortPolls[key] = polls;
            if (polls < NoPortSettleReconciles) return false;
            if (_warnedNoPort.Add(key))
            {
                ServiceLog.Warn($"[nollie] {spec.Name} ({spec.VendorId:X4}:{spec.ProductId:X4}) is present but has no serial port; it will not be driven until one appears");
            }
            return true;
        }
        _noPortPolls.Remove(key);

        var settled = true;
        foreach (var found in ports)
        {
            serialPaths.Add(found.PortName);
            if (_hub.HasPath(found.PortName)) continue;
            if (_hub.IsClosing(found.PortName))
            {
                settled = false;
                continue;
            }

            var serial = SavedSerialCasing(HidSerialCasing(spec, found.Serial));
            INollieLink? link;
            try
            {
                link = _serialPorts.Open(found with { Serial = serial });
            }
            catch (Exception ex)
            {
                link = null;
                if (_warnedOpen.Add(found.PortName))
                {
                    ServiceLog.Warn($"[nollie] {spec.Name} on {found.PortName} could not be opened ({ex.GetType().Name}: {ex.Message}); retrying");
                }
            }
            if (link is null)
            {
                settled = false;
                continue;
            }
            _warnedOpen.Remove(found.PortName);
            Attach(new NollieController(link, spec));
            changed = true;
        }
        return settled;
    }

    /// <summary>
    /// The serial re-cased to a saved card id that differs from its own only
    /// in letter case, so the board keeps its counts, chains and layouts
    /// whichever case the OS reports the serial in.
    /// </summary>
    private string SavedSerialCasing(string serial)
    {
        if (serial.Length == 0) return serial;
        var id = NollieController.BuildDeviceId(serial, "");
        // Copied under the store's read lock: the LED map editor writes these maps concurrently.
        var keys = new List<string>();
        _store.Read(s =>
        {
            keys.AddRange(s.Devices.ZoneLedCounts.Keys);
            keys.AddRange(s.Devices.PortChains.Keys);
            keys.AddRange(s.Devices.ZonePartitions.Keys);
            keys.AddRange(s.Lighting.DeviceLayouts.Keys);
        });
        string? match = null;
        foreach (var key in keys)
        {
            var colon = key.IndexOf(':');
            if (colon != id.Length) continue;
            var saved = key.AsSpan(0, colon);
            if (saved.SequenceEqual(id)) return serial;
            if (match is null && saved.Equals(id, StringComparison.OrdinalIgnoreCase)) match = saved.ToString();
        }
        if (match is null) return serial;
        // The id maps the serial one character to one, so its letters line up.
        var savedSerial = match.AsSpan(id.Length - serial.Length);
        var chars = serial.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (char.IsLetter(chars[i])) chars[i] = savedSerial[i];
        }
        return new string(chars);
    }

    /// <summary>
    /// The serial exactly as the board's HID interface reports it, which is
    /// what earlier firmware's card ids were built from; a PnP instance id
    /// tail can differ from it in case.
    /// </summary>
    private string HidSerialCasing(NollieDevice spec, string serial)
    {
        if (serial.Length == 0) return serial;
        foreach (var info in _hid.Find(spec.VendorId, spec.ProductId))
        {
            if (info.Serial is { Length: > 0 } hidSerial && string.Equals(hidSerial, serial, StringComparison.OrdinalIgnoreCase))
            {
                return hidSerial;
            }
        }
        return serial;
    }

    /// <summary>Everything a newly present board gets: its persisted-state cleanup, port seeds and standalone settings.</summary>
    private void Attach(NollieController controller)
    {
        var spec = controller.Spec;
        _hub.Attach(controller);
        DropBundledChannelState(controller);
        SeedPorts(controller);
        if (_gates.Lighting)
        {
            NollieStandalone.Apply(controller, _store.Load());
            lock (_drivenLock) _driven.Add(controller.DeviceId);
        }
        ServiceLog.Info($"[nollie] attached {spec.Name} ({spec.Channels}ch, max {spec.MaxLedsPerChannel} LEDs/ch) sn={(string.IsNullOrEmpty(controller.Serial) ? "-" : controller.Serial)} id={controller.DeviceId}");
    }

    /// <summary>
    /// Dev tools: attaches a board with nothing behind it, so the cards, the
    /// device page and the standalone settings can be exercised without
    /// hardware. One per model; attaching the same model again is a no-op.
    /// False for an unknown model. Works whatever the Nexus Control gate says.
    /// </summary>
    public bool AttachSimulated(int vendorId, int productId)
    {
        var spec = NollieProtocol.Lookup(vendorId, productId);
        if (spec is null) return false;
        var device = new SimulatedNollieDevice(spec);
        if (_hub.HasPath(device.Path)) return true;
        Attach(new NollieController(device, spec));
        _lighting.OnHubStateUpdated();
        return true;
    }

    /// <summary>
    /// Dev tools: drops every simulated board and everything it wrote to
    /// settings, so the next attach seeds fresh instead of inheriting edits
    /// made against a board that was never there.
    /// </summary>
    public void DetachSimulated()
    {
        var dropped = new List<NollieController>();
        foreach (var controller in _hub.Controllers)
        {
            if (!IsSimulated(controller)) continue;
            _hub.Detach(controller.DeviceId, deviceLeft: false);
            dropped.Add(controller);
            ServiceLog.Info($"[nollie] detached simulated {controller.Spec.Name} id={controller.DeviceId}");
        }
        if (dropped.Count == 0) return;
        _store.Update(s =>
        {
            foreach (var controller in dropped)
            {
                foreach (var port in controller.Spec.Ports)
                    DropPortState(s, NollieLightingDeviceProvider.PortId(controller.DeviceId, port));
                s.Devices.Nollie.Standalone.Remove(controller.DeviceId);
            }
        });
        _lighting.OnHubStateUpdated();
    }

    /// <summary>Everything persisted under one port id: its count, chain, partition and the per-zone state of its cards.</summary>
    private static void DropPortState(NexusSettings s, string id)
    {
        var zoneIds = new List<string> { id };
        if (s.Devices.ZonePartitions.Remove(id, out var partition))
        {
            for (var i = 0; i < partition.Count; i++)
                zoneIds.Add(Nexus.Service.Lighting.Zones.ZoneResolution.CustomZoneId(id, i));
        }
        s.Devices.ZoneLedCounts.Remove(id);
        s.Devices.PortChains.Remove(Nexus.Service.Lighting.Zones.ZoneResolution.ChainKey(id, 0));
        s.Devices.DeviceLedOverrides.Remove(id);
        s.Devices.DeviceAspectRatios.Remove(id);
        Nexus.Service.Lighting.Zones.ZoneStateDrop.Drop(s, zoneIds);
        foreach (var zoneId in zoneIds) s.Lighting.DeviceNames.Remove(zoneId);
    }

    /// <summary>
    /// A build that listed the Strimer channels one card each left per-channel
    /// state under ids the port model no longer resolves. Nothing reads it
    /// again, and a chain wired lane by lane has no port equivalent, so it is
    /// dropped here rather than left behind; the port then seeds fresh.
    /// </summary>
    private void DropBundledChannelState(NollieController controller)
    {
        var ids = new List<string>();
        var counts = _store.Load().Devices.ZoneLedCounts;
        foreach (var port in controller.Spec.Ports)
        {
            if (port.Lanes == 1) continue;
            for (var lane = 0; lane < port.Lanes; lane++)
            {
                var id = $"{controller.DeviceId}:ch{port.FirstChannel + lane}";
                if (counts.ContainsKey(id)) ids.Add(id);
            }
        }
        if (ids.Count == 0) return;

        _store.Update(s =>
        {
            foreach (var id in ids) DropPortState(s, id);
        });
        ServiceLog.Info($"[nollie] dropped per-channel state for {ids.Count} Strimer channel(s) on {controller.DeviceId}; the connector is one port now");
    }

    /// <summary>
    /// Writes only ports with no persisted count, so a port the user
    /// deliberately set to 0 (or whose chain they cleared) stays that way
    /// across replugs. A plain header seeds a bare count; a Strimer
    /// connector seeds its cable as a one-product chain, which is what the
    /// Assign Devices editor then shows and lets the user swap.
    /// </summary>
    private void SeedPorts(NollieController controller)
    {
        var missing = new List<NolliePort>();
        var counts = _store.Load().Devices.ZoneLedCounts;
        var seed = Math.Min(DefaultChannelLedCount, controller.Spec.MaxLedsPerChannel);
        foreach (var port in controller.Spec.Ports)
        {
            var portId = NollieLightingDeviceProvider.PortId(controller.DeviceId, port);
            Nexus.Service.Lighting.Zones.ZoneSeedCounts.Note(portId, Math.Min(seed, port.MaxLedCount));
            if (!counts.ContainsKey(portId)) missing.Add(port);
        }
        if (missing.Count == 0) return;

        var seededCounts = 0;
        var wiredProducts = 0;
        _store.Update(s =>
        {
            foreach (var port in missing)
            {
                var id = NollieLightingDeviceProvider.PortId(controller.DeviceId, port);
                if (s.Devices.ZoneLedCounts.ContainsKey(id)) continue;
                if (port.DefaultProductKey is not null
                    && Nexus.Service.Lighting.Zones.PortChainWriter.WireProduct(s, id, port.DefaultProductKey, port.MaxLedCount))
                {
                    wiredProducts++;
                    continue;
                }
                s.Devices.ZoneLedCounts[id] = Math.Min(seed, port.MaxLedCount);
                seededCounts++;
            }
        });
        var wired = wiredProducts > 0 ? $", pre-wired {wiredProducts} Strimer port(s)" : "";
        ServiceLog.Info($"[nollie] seeded {seededCounts} unconfigured port(s) on {controller.DeviceId} at {seed} LEDs{wired}");
    }

    /// <summary>
    /// Composite parts expose several interfaces, so the vendor usage page/usage
    /// picks the RGB one; the reference driver matches those by interface number
    /// and the rest by VID/PID alone, so a non-composite part is accepted on
    /// report length only. Length also separates the 65-byte chunked parts from
    /// the 1025-byte wide ones.
    /// </summary>
    private static bool IsRgbInterface(HidDeviceInfo info, NollieDevice spec)
    {
        if (spec.InterfaceNumber >= 0
            && (info.UsagePage != NollieProtocol.VendorUsagePage || info.Usage != NollieProtocol.VendorUsage))
        {
            return false;
        }
        if (OperatingSystem.IsLinux())
        {
            return true;
        }
        var expected = spec.Transport == NollieTransport.Wide
            ? NollieProtocol.WideReportSize
            : NollieProtocol.ChunkedReportSize;
        return info.OutputReportByteLength <= 0 || info.OutputReportByteLength == expected;
    }
}
