using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.Hyte.Np50;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.Ibp;

/// <summary>One open iBUYPOWER keyboard or mouse, as the lighting stack sees it.</summary>
public sealed class IbpAttachedPeripheral
{
    public IbpAttachedPeripheral(IbpPeripheralModel model, string serial, string path,
        IbpReportTransport transport = IbpReportTransport.Feature, bool serialFromPath = false)
    {
        Model = model;
        Serial = serial;
        Path = path;
        Transport = transport;
        SerialFromPath = serialFromPath;
        DeviceId = $"{IbpPeripheralProtocol.DeviceIdPrefix}{model.Id}:{serial}";
    }

    public IbpPeripheralModel Model { get; }
    public string Serial { get; }
    public string Path { get; }
    public IbpReportTransport Transport { get; }
    /// <summary>True when the unit reports no USB serial and <see cref="Serial"/> is derived from the collection path.</summary>
    public bool SerialFromPath { get; }
    /// <summary>"ibp:&lt;model&gt;:&lt;serial&gt;" - the parent id of every card / frame for this unit.</summary>
    public string DeviceId { get; }
}

/// <summary>
/// Owns the vendor HID collection of every attached iBUYPOWER keyboard and
/// mouse and pushes frames to them. Mirrors <see cref="Hyte.Keeb.KeebHub"/>
/// but holds a list: a KM7 kit is a keyboard AND a mouse, each its own USB
/// device. Handle IO is serialised on <c>_io</c> so the frame writer and the
/// connection worker never interleave on a handle or dispose one mid-frame;
/// HID enumeration runs off the lock so a unit that will not open cannot
/// stall the units that stream. The bundled OpenRGB has no detector for these
/// PIDs, so nothing else drives them.
/// </summary>
public sealed class IbpPeripheralHub : IDisposable
{
    private sealed class Slot
    {
        public Slot(IbpAttachedPeripheral info, IHidDevice device, IbpReportTransport transport)
        {
            Info = info;
            Device = device;
            Transport = transport;
            Frame = new byte[info.Model.FrameBytes];
        }

        public IbpAttachedPeripheral Info { get; }
        public IHidDevice Device { get; }
        public IbpReportTransport Transport { get; }
        /// <summary>Reused encode buffer (no per-frame allocation).</summary>
        public byte[] Frame { get; }
        /// <summary>True once the host has taken the LEDs; reset when handed back to firmware.</summary>
        public bool SoftwareMode { get; set; }
        /// <summary>Last frame the unit accepted, on models that skip unchanged frames; null forces the next one out.</summary>
        public byte[]? LastSent { get; set; }
        public int Failures { get; set; }
        /// <summary>Stopwatch timestamp of the last frame sent on a capped model; 0 until the first.</summary>
        public long LastSentStamp { get; set; }
        /// <summary>Stopwatch timestamp of the last frame or keepalive written; drives <see cref="IbpPeripheralModel.KeepaliveMs"/>.</summary>
        public long LastWriteStamp { get; set; }
        public bool SlowWarned { get; set; }
        public long WindowStartStamp { get; set; }
        public int WindowFrames { get; set; }
        public int WindowSkipped { get; set; }
        public int WindowSlow { get; set; }
        public long WindowTotalStamps { get; set; }
        public long WindowMaxStamps { get; set; }
    }

    private const int ConsecutiveWriteFailureThreshold = 5;
    private const double SlowWriteMs = 20;
    private const double StatsWindowSec = 60;

    private readonly IHidEnumerator _hid;
    private readonly Func<long> _clock;
    private readonly object _io = new();
    private readonly List<Slot> _slots = new();
    // Paths whose open already failed and was logged; cleared when the path
    // opens. Touched off _io, so it carries its own lock.
    private readonly HashSet<string> _openFailed = new(StringComparer.OrdinalIgnoreCase);
    private IbpAttachedPeripheral[] _snapshot = Array.Empty<IbpAttachedPeripheral>();
    private int _version;
    private bool _disposed;

    private readonly bool _matchOnLinux;

    /// <param name="matchOnLinux">Lets the feature-length match run on Linux. Off in production; tests turn it on so the matching logic is exercised on every OS.</param>
    public IbpPeripheralHub(IHidEnumerator hid, Func<long>? clock = null, bool matchOnLinux = false)
    {
        _hid = hid;
        _matchOnLinux = matchOnLinux;
        _clock = clock ?? Stopwatch.GetTimestamp;
    }

    /// <summary>Currently open units. Immutable snapshot, safe to iterate off-lock.</summary>
    public IReadOnlyList<IbpAttachedPeripheral> Attached => Volatile.Read(ref _snapshot);

    public bool IsConnected => Attached.Count > 0;

    /// <summary>Bumps whenever <see cref="Attached"/> changes, so a poller can detect churn without diffing.</summary>
    public int Version => Volatile.Read(ref _version);

    /// <summary>
    /// Close every open unit whose model is not in <paramref name="allowed"/>
    /// (LEDs returned to firmware first) and open every enumerated unit of an
    /// allowed model that is not open yet. One HID lookup per allowed model,
    /// taken off the IO lock. Returns true when the attached set changed.
    /// </summary>
    public bool Reconcile(IReadOnlySet<IbpPeripheralModel> allowed)
    {
        bool changed;
        lock (_io)
        {
            if (_disposed) return false;
            changed = CloseDisallowedLocked(allowed);
        }

        // Enumeration opens each matching interface for caps and serial: off _io.
        var infos = new List<HidDeviceInfo>();
        try
        {
            foreach (var model in allowed) infos.AddRange(_hid.Find(IbpPeripheralProtocol.VendorId, model.ProductId));
        }
        catch (Exception ex)
        {
            ServiceLog.Error($"[ibp] HID enumeration failed: {ex.GetType().Name}: {ex.Message}");
            return changed;
        }

        var candidates = new List<(HidDeviceInfo Info, IbpPeripheralModel Model, IbpReportTransport Transport)>();
        foreach (var info in infos)
        {
            if (info.VendorId != IbpPeripheralProtocol.VendorId) continue;
            var model = IbpPeripheralProtocol.ForProductId(info.ProductId);
            if (model is null || !allowed.Contains(model)) continue;
            // Linux units stay unmatched until the report-length match is validated there.
            if (OperatingSystem.IsLinux() && !_matchOnLinux) continue;
            var transport = SelectTransport(model, info);
            if (transport is not null) candidates.Add((info, model, transport.Value));
        }
        // A unit's feature collection wins over its output collection: the claim below keeps the first per serial.
        candidates = candidates.OrderBy(c => c.Transport).ToList();

        var opened = new List<Slot>();
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        var attached = Attached;
        // Path-derived ids differ per collection, so serial-less units of a model all keep the transport the first one attached with.
        var serialLessTransport = new Dictionary<IbpPeripheralModel, IbpReportTransport>();
        foreach (var a in attached)
        {
            if (a.SerialFromPath) serialLessTransport.TryAdd(a.Model, a.Transport);
        }
        foreach (var (info, model, transport) in candidates)
        {
            var serialLess = string.IsNullOrWhiteSpace(info.Serial);
            var serial = !serialLess ? info.Serial! : StableIdFromPath(info.Path);
            // One slot per physical unit: a second matching collection on the
            // same serial would otherwise mint a duplicate device id. A model
            // that checks report ids claims only after the check passes.
            var unitKey = model.Id + "|" + serial;
            if (claimed.Contains(unitKey)) continue;
            if (serialLess && serialLessTransport.TryGetValue(model, out var kept) && kept != transport) continue;
            var checkReportId = model.AcceptsOutputReport;
            if (!checkReportId) claimed.Add(unitKey);
            if (IsAttached(attached, model, serial, info.Path))
            {
                claimed.Add(unitKey);
                if (serialLess) serialLessTransport.TryAdd(model, transport);
                continue;
            }

            IHidDevice? dev = null;
            try { dev = _hid.Open(info.Path); }
            catch (Exception ex)
            {
                ServiceLog.Error($"[ibp] open threw for {model.Id}: {ex.GetType().Name}: {ex.Message}");
            }
            if (dev is null)
            {
                bool first;
                lock (_openFailed) first = _openFailed.Add(info.Path);
                if (first) ServiceLog.Error($"[ibp] open failed for {model.Id} at {info.Path}");
                continue;
            }
            if (checkReportId)
            {
                var rejected = ReportIdMismatch(dev, transport, IbpPeripheralProtocol.ReportIdMk11);
                if (rejected is not null)
                {
                    try { dev.Dispose(); } catch { /* best effort */ }
                    bool first;
                    lock (_openFailed) first = _openFailed.Add(info.Path);
                    if (first) ServiceLog.Warn($"[ibp] {model.Id} at {info.Path}: {model.ReportLength}-byte {transport.ToString().ToLowerInvariant()} report skipped, {rejected}");
                    continue;
                }
                claimed.Add(unitKey);
            }
            if (serialLess) serialLessTransport.TryAdd(model, transport);
            lock (_openFailed) _openFailed.Remove(info.Path);
            opened.Add(new Slot(new IbpAttachedPeripheral(model, serial, info.Path, transport, serialLess), dev, transport));
        }
        if (opened.Count == 0) return changed;

        lock (_io)
        {
            foreach (var slot in opened)
            {
                // A Dispose, or a slot for the same unit adopted by a concurrent
                // failure-recovery, can land between phases: drop the extra handle.
                if (_disposed || IsAttached(_slots, slot.Info.Model, slot.Info.Serial, slot.Info.Path))
                {
                    try { slot.Device.Dispose(); } catch { /* best effort */ }
                    continue;
                }
                _slots.Add(slot);
                changed = true;
                var m = slot.Info.Model;
                ServiceLog.Info($"[ibp] connected {m.Id} (serial={slot.Info.Serial}, path={slot.Info.Path}, "
                    + $"collection={slot.Device.UsagePage:X4}:{slot.Device.Usage:X4}, report={slot.Transport.ToString().ToLowerInvariant()} "
                    + $"{m.ReportLength} B x {m.ReportCount}, rate={(m.MaxFrameRateHz > 0 ? $"{m.MaxFrameRateHz} Hz cap" : "uncapped")}{(m.StaticOnly ? ", static only" : string.Empty)}{(m.KeepaliveMs > 0 ? $", keepalive {m.KeepaliveMs} ms" : string.Empty)})");
            }
            if (changed) RebuildSnapshotLocked();
        }
        return changed;
    }

    /// <summary>Hand every unit back to firmware and close it.</summary>
    public void Disconnect()
    {
        lock (_io) CloseAllLocked();
    }

    /// <summary>
    /// Stream one frame (<paramref name="leds"/> in the model's frame order).
    /// Takes the LEDs from firmware on the first frame after a connect or a
    /// release. False when the unit is not open or the write failed.
    /// </summary>
    /// <param name="capHz">Frames per second ceiling for this unit; null uses the model's <see cref="IbpPeripheralModel.MaxFrameRateHz"/>, 0 is uncapped.</param>
    public bool WriteFrame(string deviceId, ReadOnlySpan<RgbColor> leds, int? capHz = null)
    {
        lock (_io)
        {
            var slot = FindLocked(deviceId);
            if (slot is null) return false;
            var model = slot.Info.Model;
            var cap = capHz ?? model.MaxFrameRateHz;
            IbpPeripheralProtocol.EncodeFrame(model, leds, slot.Frame);
            var now = _clock();
            var toSend = slot.Frame;
            var keepalive = false;
            var unchanged = model.SendsOnlyOnChange && slot.SoftwareMode && slot.LastSent is not null
                && slot.Frame.AsSpan().SequenceEqual(slot.LastSent);
            if (unchanged || (cap > 0 && slot.LastSentStamp != 0 && now - slot.LastSentStamp < MinGapStamps(cap)))
            {
                if (!unchanged) slot.WindowSkipped++;
                if (!KeepaliveDueLocked(slot, now)) return true;
                // Resends what the unit shows, so the cap still paces content and its gap is not restarted.
                toSend = slot.LastSent!;
                keepalive = true;
            }
            try
            {
                if (!slot.SoftwareMode)
                {
                    var take = IbpPeripheralProtocol.SoftwareModeReport(model);
                    if (take is not null && !Send(slot, take))
                        return RecordFailureLocked(slot, "software-mode");
                    slot.SoftwareMode = true;
                }
                var writeStart = _clock();
                for (var r = 0; r < model.ReportCount; r++)
                {
                    if (!Send(slot, toSend.AsSpan(r * model.ReportLength, model.ReportLength)))
                        return RecordFailureLocked(slot, keepalive ? "keepalive" : "frame");
                }
                var writeEnd = _clock();
                if (model.SendsOnlyOnChange && !keepalive)
                {
                    slot.LastSent ??= new byte[slot.Frame.Length];
                    slot.Frame.CopyTo(slot.LastSent, 0);
                }
                slot.Failures = 0;
                Nexus.Service.Lighting.LightingWriteHealth.Shared.NoteSuccess(slot.Info.DeviceId, slot.Info.Model.HandlerId);
                if (cap > 0 && !keepalive) slot.LastSentStamp = now;
                slot.LastWriteStamp = now;
                RecordWriteTimingLocked(slot, cap, writeEnd - writeStart, writeEnd);
                return true;
            }
            catch (ObjectDisposedException) { return false; }
            catch (Exception ex)
            {
                ServiceLog.Error($"[ibp] {(keepalive ? "keepalive" : "frame")} write failed on {model.Id}: {ex.GetType().Name}: {ex.Message}");
                return RecordFailureLocked(slot, ex.GetType().Name);
            }
        }
    }

    // Caller must hold _io.
    private static bool KeepaliveDueLocked(Slot slot, long now)
    {
        var ms = slot.Info.Model.KeepaliveMs;
        return ms > 0 && slot.SoftwareMode && slot.LastSent is not null
            && now - slot.LastWriteStamp >= ms * Stopwatch.Frequency / 1000;
    }

    private static bool Send(Slot slot, ReadOnlySpan<byte> report) =>
        slot.Transport == IbpReportTransport.Feature ? slot.Device.SetFeature(report) : slot.Device.Write(report);

    /// <summary>
    /// Picks the transport from the collection's descriptor, never a trial
    /// write: a feature report of the model's length, else (MK11 only) an
    /// output report of that length.
    /// </summary>
    internal static IbpReportTransport? SelectTransport(IbpPeripheralModel model, HidDeviceInfo info)
    {
        if (info.FeatureReportByteLength == model.ReportLength) return IbpReportTransport.Feature;
        if (model.AcceptsOutputReport && info.OutputReportByteLength == model.ReportLength) return IbpReportTransport.Output;
        return null;
    }

    /// <summary>
    /// Null when the collection's value caps for <paramref name="transport"/>
    /// carry <paramref name="reportId"/>; otherwise why not. Unreadable feature
    /// caps pass (the length match alone, as for every model, and the only
    /// signal off Windows); unreadable output caps fail.
    /// </summary>
    private static string? ReportIdMismatch(IHidDevice dev, IbpReportTransport transport, byte reportId)
    {
        var caps = dev as IHidFeatureCaps;
        var output = transport == IbpReportTransport.Output;
        var list = output ? caps?.ReadOutputValueCaps() : caps?.ReadFeatureValueCaps();
        if (list is null) return output ? "output caps unreadable" : null;
        foreach (var c in list)
        {
            if (c.ReportId == reportId) return null;
        }
        return $"no report id 0x{reportId:X2} in its {(output ? "output" : "feature")} caps";
    }

    // A period between write starts less 1 ms, so timer ticks that land a hair early on a 100 ms boundary still pass.
    private static long MinGapStamps(int hz) => Stopwatch.Frequency / hz - Stopwatch.Frequency / 1000;

    private static double StampsToMs(long stamps) => stamps * 1000.0 / Stopwatch.Frequency;

    // Caller must hold _io. Per-unit SetFeature timing: one summary line per
    // stats window while frames flow, and one warning per window on a slow
    // write. Capped models only.
    private void RecordWriteTimingLocked(Slot slot, int capHz, long writeStamps, long now)
    {
        if (capHz <= 0) return;
        if (slot.WindowStartStamp == 0) slot.WindowStartStamp = now;
        slot.WindowFrames++;
        slot.WindowTotalStamps += writeStamps;
        if (writeStamps > slot.WindowMaxStamps) slot.WindowMaxStamps = writeStamps;

        var ms = StampsToMs(writeStamps);
        if (ms > SlowWriteMs)
        {
            slot.WindowSlow++;
            if (!slot.SlowWarned)
            {
                slot.SlowWarned = true;
                ServiceLog.Warn($"[ibp] slow SetFeature on {slot.Info.Model.Id}: {ms:F1} ms for one frame");
            }
        }

        var windowMs = StampsToMs(now - slot.WindowStartStamp);
        if (windowMs < StatsWindowSec * 1000) return;
        var avg = StampsToMs(slot.WindowTotalStamps) / slot.WindowFrames;
        ServiceLog.Info($"[ibp] write stats {slot.Info.Model.Id} ({slot.Info.Serial}): cap={capHz}Hz frames={slot.WindowFrames} skipped={slot.WindowSkipped} "
            + $"avg={avg:F2} ms max={StampsToMs(slot.WindowMaxStamps):F2} ms over{(int)SlowWriteMs}ms={slot.WindowSlow} window={windowMs / 1000:F0}s");
        ResetStatsWindow(slot);
    }

    private static void ResetStatsWindow(Slot slot)
    {
        slot.WindowStartStamp = 0;
        slot.WindowFrames = 0;
        slot.WindowSkipped = 0;
        slot.WindowSlow = 0;
        slot.WindowTotalStamps = 0;
        slot.WindowMaxStamps = 0;
        slot.SlowWarned = false;
    }

    /// <summary>Resends the current frame to every unit on its next write: the keyboards may lose their colors across sleep without re-enumerating.</summary>
    public void OnSystemResumed()
    {
        lock (_io)
        {
            foreach (var slot in _slots) slot.LastSent = null;
        }
    }

    /// <summary>Return one unit's LEDs to its onboard animation. No-op unless the host holds them.</summary>
    public void ReleaseToFirmware(string deviceId)
    {
        lock (_io)
        {
            var slot = FindLocked(deviceId);
            if (slot is not null) ReleaseLocked(slot);
        }
    }

    /// <summary>Return every unit's LEDs to firmware. No-op for units the host does not hold.</summary>
    public void ReleaseAllToFirmware()
    {
        lock (_io)
        {
            foreach (var slot in _slots) ReleaseLocked(slot);
        }
    }

    // Caller must hold _io.
    private bool CloseDisallowedLocked(IReadOnlySet<IbpPeripheralModel> allowed)
    {
        var changed = false;
        for (var i = _slots.Count - 1; i >= 0; i--)
        {
            var slot = _slots[i];
            if (allowed.Contains(slot.Info.Model)) continue;
            ReleaseLocked(slot);
            try { slot.Device.Dispose(); } catch { /* best effort */ }
            _slots.RemoveAt(i);
            changed = true;
            ServiceLog.Info($"[ibp] released {slot.Info.Model.Id} ({slot.Info.Serial})");
        }
        if (changed) RebuildSnapshotLocked();
        return changed;
    }

    // Caller must hold _io.
    private void CloseAllLocked()
    {
        if (_slots.Count == 0) return;
        foreach (var slot in _slots)
        {
            ReleaseLocked(slot);
            try { slot.Device.Dispose(); } catch { /* best effort */ }
        }
        _slots.Clear();
        RebuildSnapshotLocked();
    }

    // Caller must hold _io.
    private void ReleaseLocked(Slot slot)
    {
        if (!slot.SoftwareMode) return;
        slot.SoftwareMode = false;
        slot.LastSent = null;
        ResetStatsWindow(slot);
        var give = IbpPeripheralProtocol.FirmwareModeReport(slot.Info.Model);
        if (give is null) return;
        try
        {
            if (!Send(slot, give))
                ServiceLog.Warn($"[ibp] firmware handback refused on {slot.Info.Model.Id}");
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[ibp] firmware handback threw on {slot.Info.Model.Id}: {ex.GetType().Name}");
        }
    }

    // Caller must hold _io.
    private bool RecordFailureLocked(Slot slot, string where)
    {
        var n = ++slot.Failures;
        Nexus.Service.Lighting.LightingWriteHealth.Shared.NoteFailure(slot.Info.DeviceId, slot.Info.Model.HandlerId);
        if (n >= ConsecutiveWriteFailureThreshold)
        {
            ServiceLog.Error($"[ibp] {n} consecutive IO failures ({where}) on {slot.Info.Model.Id} - dropping interface");
            try { slot.Device.Dispose(); } catch { /* best effort */ }
            _slots.Remove(slot);
            RebuildSnapshotLocked();
        }
        return false;
    }

    private Slot? FindLocked(string deviceId)
    {
        foreach (var slot in _slots)
        {
            if (slot.Info.DeviceId == deviceId) return slot;
        }
        return null;
    }

    private static bool IsAttached(IReadOnlyList<IbpAttachedPeripheral> attached, IbpPeripheralModel model, string serial, string path)
    {
        foreach (var a in attached)
        {
            if (string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase)) return true;
            if (ReferenceEquals(a.Model, model) && a.Serial == serial) return true;
        }
        return false;
    }

    private static bool IsAttached(List<Slot> slots, IbpPeripheralModel model, string serial, string path)
    {
        foreach (var s in slots)
        {
            if (string.Equals(s.Info.Path, path, StringComparison.OrdinalIgnoreCase)) return true;
            if (ReferenceEquals(s.Info.Model, model) && s.Info.Serial == serial) return true;
        }
        return false;
    }

    private void RebuildSnapshotLocked()
    {
        var next = new IbpAttachedPeripheral[_slots.Count];
        for (var i = 0; i < _slots.Count; i++) next[i] = _slots[i].Info;
        Volatile.Write(ref _snapshot, next);
        Interlocked.Increment(ref _version);
    }

    // No serial reported - derive a stable short id from the device path so
    // the device id survives reconnects of the same physical port.
    private static string StableIdFromPath(string path)
    {
        unchecked
        {
            uint h = 2166136261;
            foreach (var c in path) { h ^= c; h *= 16777619; }
            return $"p-{h:x8}";
        }
    }

    public void Dispose()
    {
        lock (_io)
        {
            if (_disposed) return;
            _disposed = true;
            CloseAllLocked();
        }
    }
}
