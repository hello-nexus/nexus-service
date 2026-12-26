using System;
using System.Diagnostics;
using System.Linq;
using Nexus.Service.Cooling;
using Nexus.Service.Lighting;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Platform;
using RgbColor = Nexus.Service.Peripherals.Hyte.Np50.RgbColor;

namespace Nexus.Service.Peripherals.LianLiWireless;

/// <summary>
/// Singleton coordinator for the SLV3 wireless link: owns the TX + RX dongle
/// transports, the master identity, the bind/unbind state machine, the
/// device-list poll, RGB pushes, and the PWM sync. The cadence and every
/// frame mirror L-Connect's MasterDevice loop as captured on the Y70 with
/// USBPcap (2026-09-04): <see cref="PollTick"/> is its RefreshList +
/// SyncControlInfo pass, <see cref="DriveTick"/> adds the once-a-second
/// SyncPwm, QuerryMasterMac, SyncMasterClock and SaveConfig work.
/// All hardware I/O and shared state are guarded by one lock: the connection
/// worker's ticks and route-driven bind/unbind/identify calls both touch it.
/// </summary>
public sealed partial class Slv3Hub : IDisposable
{
    // Shared read-only default (all null = motherboard-sync) for a chain that
    // has never had a duty set. Never mutated - safe to share across keys.
    private static readonly int?[] DefaultDutyTargets = new int?[Slv3Protocol.PortsPerRecord];

    private readonly ISlv3Discovery _discovery;
    private readonly Func<Slv3PortInfo, ISlv3Transport> _transportFactory;
    private readonly object _lock = new();
    private readonly Dictionary<string, Slv3PendingCommand> _pendingCommands = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DeferredUnbind> _deferredUnbinds = new(StringComparer.Ordinal);

    internal const string PendingBinding = "binding";
    internal const string PendingUnbinding = "unbinding";
    /// <summary>How long a user bind or unbind is reported as pending before the record speaks for itself; an RX outage can hold one for many seconds.</summary>
    internal const long PendingOpTimeoutMs = 120_000;

    // A bind or unbind the user asked for, by chain MAC hex, until the chain's record echoes it or the timeout passes.
    private readonly Dictionary<string, (string Op, long StartedMs)> _userOps = new(StringComparer.Ordinal);

    // USB-connected units the user asked to bind, until unbound or dropped: a bind that echoes late, after the pending timeout, is still saved.
    private readonly HashSet<string> _userBoundWired = new(StringComparer.Ordinal);

    // Units seen bound to us in this session, so a USB unit that loses its binding to a receiver reset is told apart from one that was never ours.
    private readonly HashSet<string> _boundSeen = new(StringComparer.Ordinal);
    // Units whose last observed master was ours; a release elsewhere (no master or another master with no reset to explain it) drops them.
    private readonly HashSet<string> _lastMasterOurs = new(StringComparer.Ordinal);

    // Per USB unit: whether it was USB-owned at the last poll, and when it last arrived on USB. An arrival (from the
    // USB side, or a record seen going to USB-owned) is the only reset signal a rebind trusts; a unit unbound from L-Connect over USB shows none.
    private readonly Dictionary<string, bool> _wiredLast = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _wiredArrivedMs = new(StringComparer.Ordinal);
    // Rebind starts per unit, newest last, so a unit that keeps losing its binding stops being steered back.
    private readonly Dictionary<string, List<long>> _rebindStarts = new(StringComparer.Ordinal);

    /// <summary>How long after a USB arrival an unbound report still counts as the reset's doing.</summary>
    internal const long RebindResetWindowMs = 60_000;
    internal const int RebindsPerHour = 3;
    private const long RebindCapWindowMs = 3_600_000;

    // USB units whose automatic rebind ran out of time; cleared when the unit is bound, the user binds or unbinds it, or the hub resets.
    private readonly HashSet<string> _rebindGaveUp = new(StringComparer.Ordinal);

    // USB-owned units seen not bound to us, so the switch to USB ownership is noted once.
    private readonly HashSet<string> _wiredNoted = new(StringComparer.Ordinal);

    /// <summary>Raised with a chain's MAC hex when it is unbound, dropped or handed to USB, so an identify flash scheduled for it is cleared. Runs under the hub lock: keep it short and never call back into the hub.</summary>
    public Action<string>? ChainReleased { get; set; }
    // Last cmd_seq issued per chain MAC hex, so back-to-back commands stay
    // monotonic even before the chain's record echoes the previous one
    // (L-Connect's per-device targe_cmd_seq).
    private readonly Dictionary<string, byte> _lastIssuedSeq = new(StringComparer.Ordinal);
    private List<Slv3DeviceRecord> _lastFanRecords = new();

    // Last-known chains keyed by MAC hex. Under RGB traffic the RX misses
    // beacons, so a poll's record set is a SAMPLE of the live chains, not the
    // truth; records merge in and only expire after ChainExpiryMs unseen.
    // Wholesale replacement per poll is what made chains flap in and out of
    // cooling/lighting (Y70 log: "device list: 2 -> 1 -> 2" continuously).
    private readonly Dictionary<string, Slv3KnownChain> _knownChains = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Slv3BindingLog> _bindingLogs = new(StringComparer.Ordinal);
    internal const long BindingLogIntervalMs = 60_000;
    internal const long IdentityLogIntervalMs = 60_000;
    private readonly Dictionary<string, Slv3IdentityLog> _identityLogs = new(StringComparer.Ordinal);

    // A validated record can still carry a corrupted MAC, so a new chain is
    // listed only once enough polls within the confirm window repeat it.
    private readonly Dictionary<string, Slv3Unconfirmed> _unconfirmedChains = new(StringComparer.Ordinal);
    private long _devicePolls;
    internal const int ChainConfirmWindowPolls = 10;
    internal const int ChainConfirmSightings = 3;

    /// <summary>False lists a new chain on first sight.</summary>
    internal bool ConfirmNewChains { get; init; } = true;

    // Per-chain PWM port targets keyed by fan MAC hex; a missing key or a
    // null element is a port with no duty (UnsetPwmLocked says what it is sent).
    // Read by the PWM sync, written by SetPortDuty; both hold _lock.
    private readonly Dictionary<string, int?[]> _dutyTargets = new(StringComparer.Ordinal);
    // Ports handed back on purpose (Auto, not controlled, a release), as against ports nothing has set yet.
    private readonly Dictionary<string, bool[]> _releasedPorts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PwmEcho> _pwmEchoes = new(StringComparer.Ordinal);
    // Longer than a fan coasts, so one that still turns is really driven by the byte it follows.
    private const int FollowProvenPolls = 20;

    /// <summary>What a chain bound to us reports about its fan ports.</summary>
    private sealed class PwmEcho
    {
        public int[] Last = Array.Empty<int>();
        /// <summary>The tuple repeated on two fresh polls: records garble in passing, often around a slot change.</summary>
        public int[] Steady = Array.Empty<int>();
        /// <summary>Follows a lower count only once it repeats: a passing one is a garbled record.</summary>
        public int FanCount;
        public int LastFanCount;
        /// <summary>When the chain last reported any fan, and their type; null until it does.</summary>
        public (long Ms, byte Type)? FansSeen;
        public readonly int[] FollowSpins = new int[Slv3Protocol.PortsPerRecord];
        /// <summary>The byte each port ran before Nexus drove it, 0 when unknown; the follow byte only once the fan was seen turning on it with no header reading.</summary>
        public readonly byte[] Before = new byte[Slv3Protocol.PortsPerRecord];
    }
    private const int HydroShiftFanRetries = 2;
    private const long HydroShiftFanLateRetryMs = 60_000;
    // The last fan tuple sent per HydroShift II with its send count, so a change goes out once plus bounded retries.
    private readonly Dictionary<string, (byte[] Pwm, long SentMs, int Sends)> _hydroShiftFanSends = new(StringComparer.Ordinal);
    // HydroShift IIs whose radiator fans Nexus has written, until the follow-motherboard hand-back is confirmed.
    private readonly HashSet<string> _hydroShiftFansDriven = new(StringComparer.Ordinal);

    // HydroShift IIs under RF control (pump driven or screen saved), keyed by AIO
    // MAC hex. An AIO without an entry is sent no params.
    private readonly Dictionary<string, Slv3AioControl> _aioControl = new(StringComparer.Ordinal);
    private volatile bool _anyAioControlled;
    private volatile bool _anyAioBound;

    /// <summary>Host readings for a HydroShift II's LCD; read once per <see cref="DriveTick"/>, outside the hub lock.</summary>
    public Func<Slv3AioSensors>? AioSensors { get; set; }

    /// <summary>Radio MAC hex of the HydroShift II on the USB link, or null; read once per tick, outside the hub lock.</summary>
    public Func<string?>? UsbAioMac { get; set; }
    private volatile string? _usbAioMac;

    /// <summary>The USB HydroShift II is being written right now; read once per <see cref="DriveTick"/>, outside the hub lock.</summary>
    public Func<bool>? UsbAioWriting { get; set; }
    private volatile bool _usbAioWriting;
    private volatile string? _lastUsbAioMac;

    /// <summary>A HydroShift II is enumerated on USB, opened or not; read once per tick, outside the hub lock.</summary>
    public Func<bool>? UsbAioPresent { get; set; }
    private volatile bool _usbAioPresent;

    /// <summary>True while the USB HydroShift II's streamed panel is lock-sleeping; read once per tick, outside the hub lock.</summary>
    public Func<bool>? UsbAioLockDark { get; set; }
    private volatile bool _usbAioLockDark;

    /// <summary>Whether sleep blackout is enabled; read on suspend outside the hub lock.</summary>
    public Func<bool>? SleepBlackoutEnabled { get; set; }
    private readonly object _suspendStateLock = new();
    private int _suspendGeneration;
    private volatile bool _suspendZeroAioBrightness;
    private long _suspendZeroSinceMs;
    // A real suspend powers off within seconds of its SaveCfg burst; the display still on past this means it never happened.
    internal const long SuspendLatchTimeoutMs = 60_000;
    // HydroShift IIs whose last sent brightness is below the user's level (lock-dark, fade or suspend latch); SaveCfg would persist it.
    private readonly HashSet<string> _aioForcedDark = new(StringComparer.Ordinal);
    // Drive passes a forced-dark HydroShift II could not be sent anything since the dark ended. Passes, not time: a sleep must not run it out.
    private readonly Dictionary<string, int> _aioDarkUnreached = new(StringComparer.Ordinal);
    // About 5 minutes at one drive pass a second.
    internal const int DarkUnreachedMaxPasses = 300;
    private bool _saveHoldLogged;
    // Set once per pass from _aioForcedDark; stays set one pass past release so the restored brightness is re-sent before a save (RF has no ack).
    private bool _saveHeld;
    private bool _forcedDarkLastPass;
    // A direct save (manual, unbind-prep, restore) that came while held; flushed by the schedule once released.
    private string? _pendingHeldSave;
    // A bind of ours landed (it lives in the chains' RAM) and no SaveCfg has gone out since.
    private bool _bindingsUnsaved;

    // With several unbound HydroShift IIs listed, the USB one cannot be told apart by MAC.
    private bool _soleUnboundHydroShift;

    /// <summary>Tells whether a MAC belongs to a fan that is plugged in over USB and driven by its own handler; the radio never binds, steers or writes to it.</summary>
    public Func<string, bool>? WiredOwned { get; set; }

    internal const string WiredOwnedError = "connected by USB";

    /// <summary>A USB-connected unit the user asked to bind: reconcile carries the bind on, like any manual bind.</summary>
    private bool IsManualBindingLocked(string key) =>
        _intents.TryGetValue(key, out var intent) && !intent.Unbinding && intent.Manual;

    // Logs how each pending user bind or unbind ended: echoed by the chain's record, or still unechoed at the timeout.
    private void SettleUserOpsLocked()
    {
        if (_userOps.Count == 0)
        {
            return;
        }
        List<string>? done = null;
        foreach (var (key, op) in _userOps)
        {
            var elapsed = _nowMs() - op.StartedMs;
            var echoed = false;
            if (TryParseMac(key, out var mac) && TryFindRecordLocked(mac, out var record))
            {
                echoed = op.Op == PendingBinding ? IsBoundToUsLocked(record) : !IsBoundToUsLocked(record);
                if (echoed)
                {
                    ServiceLog.Info($"[lianli-wireless] {(op.Op == PendingBinding ? "bind" : "unbind")} of {key} confirmed after {elapsed} ms: {DescribeBinding(record, _masterMac)}");
                }
            }
            if (!echoed && elapsed >= PendingOpTimeoutMs)
            {
                ServiceLog.Warn($"[lianli-wireless] {(op.Op == PendingBinding ? "bind" : "unbind")} of {key} not confirmed after {elapsed} ms");
                echoed = true;
            }
            if (echoed)
            {
                (done ??= new List<string>()).Add(key);
            }
        }
        if (done is not null)
        {
            foreach (var key in done)
            {
                _userOps.Remove(key);
            }
        }
    }

    /// <summary>"binding" or "unbinding" while a user bind or unbind is not yet echoed by the chain's record, else empty.</summary>
    private string PendingOpLocked(Slv3DeviceRecord record)
    {
        if (!_userOps.TryGetValue(Convert.ToHexString(record.Mac), out var op) || _nowMs() - op.StartedMs >= PendingOpTimeoutMs)
        {
            return "";
        }
        var echoed = op.Op == PendingBinding ? IsBoundToUsLocked(record) : !IsBoundToUsLocked(record);
        return echoed ? "" : op.Op;
    }

    // An identify flash left running on a chain that leaves the radio would never be ended: drop the pending
    // select command and let the lighting layer clear its flash, which makes the next frame a plain restore.
    private void ReleaseIdentifyLocked(string key, string why)
    {
        var dropped = _pendingCommands.TryGetValue(key, out var cmd) && cmd.RfCmd == Slv3Protocol.RfSelect && _pendingCommands.Remove(key);
        try
        {
            ChainReleased?.Invoke(key);
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[lianli-wireless] identify clear for {key} failed: {ex.Message}");
        }
        if (dropped)
        {
            ServiceLog.Info($"[lianli-wireless] identify of {key} cleared on {why}");
        }
    }

    /// <summary>The USB side saw a receiver for this unit arrive (removed and plugged back, or reset): the signal a rebind needs. Safe to call from any thread.</summary>
    public void NoteWiredArrival(string macHex)
    {
        lock (_lock)
        {
            _wiredArrivedMs[macHex.ToUpperInvariant()] = _nowMs();
        }
    }

    // A unit that turns USB-owned while not bound to us is released from identify once, as an unbind does.
    private void NoteWiredHandoversLocked()
    {
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in _lastFanRecords)
        {
            var key = Convert.ToHexString(record.Mac);
            present.Add(key);
            var wired = IsWiredOwned(key);
            // A record that left the list during a replug is back with no history: a unit we had bound that returns USB-owned is an arrival.
            var wasWired = _wiredLast.TryGetValue(key, out var last) ? last : !_boundSeen.Contains(key);
            if (!wasWired && wired)
            {
                _wiredArrivedMs[key] = _nowMs();
            }
            _wiredLast[key] = wired;
            if (_userBoundWired.Contains(key) && IsBoundToUsLocked(record) && ValidSlot(record.RxType)
                && (!_owned.TryGetValue(key, out var savedSlot) || savedSlot != record.RxType))
            {
                _owned[key] = record.RxType;
                _ownedDirty = true;
            }
            if (IsBoundToUsLocked(record))
            {
                _boundSeen.Add(key);
                _rebindGaveUp.Remove(key);
            }
            if (wired && !IsBoundToUsLocked(record))
            {
                if (_wiredNoted.Add(key))
                {
                    ReleaseIdentifyLocked(key, "USB ownership");
                }
                RebindWiredLocked(key, record);
            }
            else
            {
                _wiredNoted.Remove(key);
            }
            if (IsBoundToUsLocked(record))
            {
                _lastMasterOurs.Add(key);
            }
            else if (!Slv3Protocol.MacIsZero(record.MasterMac)
                || !_wiredArrivedMs.TryGetValue(key, out var arrivedMs) || _nowMs() - arrivedMs > RebindResetWindowMs)
            {
                _lastMasterOurs.Remove(key);
            }
        }
        // Departed units forget their last state, so a return counts afresh; old arrivals age out.
        _wiredLast.Keys.Where(k => !present.Contains(k)).ToList().ForEach(k => _wiredLast.Remove(k));
        var now = _nowMs();
        _wiredArrivedMs.Where(kv => now - kv.Value > RebindResetWindowMs).Select(kv => kv.Key).ToList().ForEach(k => _wiredArrivedMs.Remove(k));
    }

    /// <summary>
    /// A USB unit seen bound to us in this session, that is in the saved list or was bound by the user, and now reports no master is
    /// bound again like a manual bind (resent at the wired pace, given up at the pending timeout), but only when a reset explains
    /// it: the unit arrived on USB (reported by the USB side, or seen going USB-owned) within <see cref="RebindResetWindowMs"/>. At most <see cref="RebindsPerHour"/>
    /// rebinds per unit per hour. A unit reporting another master, one the user or this hub unbound, one never seen bound to us this
    /// session, and one unbound from L-Connect with no reset (no arrival, no reopen) are left alone. The saved slot is rewritten only when it changed.
    /// </summary>
    private void RebindWiredLocked(string key, Slv3DeviceRecord record)
    {
        if (!_boundSeen.Contains(key) || !_lastMasterOurs.Contains(key) || !(_owned.ContainsKey(key) || _userBoundWired.Contains(key))
            || !Slv3Protocol.MacIsZero(record.MasterMac) || _userUnbound.Contains(key) || _unboundHere.Contains(key)
            || _rebindGaveUp.Contains(key) || _deferredUnbinds.ContainsKey(key)
            || (_intents.TryGetValue(key, out var pending) && (pending.Unbinding || pending.Manual)))
        {
            return;
        }
        var nowMs = _nowMs();
        var resetMs = _wiredArrivedMs.GetValueOrDefault(key);
        if (resetMs == 0 || nowMs - resetMs > RebindResetWindowMs)
        {
            return;
        }
        var starts = _rebindStarts.TryGetValue(key, out var list) ? list : _rebindStarts[key] = new List<long>();
        starts.RemoveAll(t => nowMs - t > RebindCapWindowMs);
        if (starts.Count >= RebindsPerHour)
        {
            _rebindGaveUp.Add(key);
            ServiceLog.Warn($"[lianli-wireless] not rebinding {key}: it lost its binding {starts.Count} times in the last hour");
            return;
        }
        if (BindCapReachedLocked(key, record) is { } capError)
        {
            _rebindGaveUp.Add(key);
            ServiceLog.Warn($"[lianli-wireless] not rebinding {key} after its USB receiver reset: {capError}");
            return;
        }
        var slot = OwnedSlotOrUnusedLocked(key);
        if (!ValidSlot(slot))
        {
            _rebindGaveUp.Add(key);
            ServiceLog.Warn($"[lianli-wireless] not rebinding {key} after its USB receiver reset: no free slot");
            return;
        }
        starts.Add(nowMs);
        _intents[key] = new BindIntent(slot) { Manual = true, StartedMs = nowMs };
        _userOps[key] = (PendingBinding, nowMs);
        _userBoundWired.Add(key);
        ServiceLog.Info($"[lianli-wireless] rebinding {key} to slot {slot}: the USB unit reports no master after a receiver reset ({starts.Count} of {RebindsPerHour} this hour)");
    }

    /// <summary>A wired fan that is being released from the radio: the only thing reconcile does for it.</summary>
    private bool IsReleasingLocked(string key)
    {
        if (!_intents.TryGetValue(key, out var intent) || !intent.Unbinding)
        {
            return false;
        }
        if (intent.Sends >= WiredReleaseMaxSends)
        {
            // A wired fan that never lets go is left alone; a later Unbind starts a fresh attempt.
            _intents.Remove(key);
            return false;
        }
        return true;
    }

    /// <summary>Unbind frames, the first one included, a release of a wired fan sends before it is given up.</summary>
    internal const int WiredReleaseMaxSends = 20;

    private bool IsWiredOwned(string macHex) => !string.IsNullOrEmpty(macHex) && WiredOwned?.Invoke(macHex) == true;

    /// <summary>A USB-connected fan the radio must leave alone: one bound to this PC's radio is driven over the radio, the single owner.</summary>
    private bool IsWiredOnly(string macHex)
    {
        if (!IsWiredOwned(macHex))
        {
            return false;
        }
        if (!TryParseMac(macHex, out var mac))
        {
            return true;
        }
        lock (_lock)
        {
            return !(TryFindRecordLocked(mac, out var record) && IsBoundToUsLocked(record));
        }
    }

    /// <summary>Saved HydroShift II screens by AIO MAC hex; read once per <see cref="DriveTick"/>, outside the hub lock.</summary>
    public Func<IReadOnlyDictionary<string, Slv3AioScreen>>? AioScreens { get; set; }

    /// <summary>Brightness schedule: the level for a screen's MAC key and stored slider. The slider stays the user's; only the byte on the wire is scaled. Called outside the hub lock.</summary>
    public Func<string, int, int>? ScheduleScale { get; set; }

    /// <summary>
    /// Raised under the hub lock with an AIO's MAC hex when it acknowledges RF control.
    /// The firmware then draws its own screen over whatever its USB link last showed.
    /// </summary>
    public event Action<string>? AioSwitched;

    /// <summary>Persisted MAC hex to last slot of the devices Nexus owns; read once, outside the hub lock.</summary>
    public Func<IReadOnlyDictionary<string, int>>? OwnedDevicesLoad { get; set; }

    /// <summary>Persists the owned-device list; invoked outside the hub lock after the list changes.</summary>
    public Action<IReadOnlyDictionary<string, int>>? OwnedDevicesSave { get; set; }

    // Devices Nexus bound to its master, by MAC hex, with the slot each last held.
    private readonly Dictionary<string, int> _owned = new(StringComparer.Ordinal);
    private bool _ownedLoaded;
    private int _ownedLoadFailures;
    private string _ownedLoadError = "";
    private long _nextOwnedLoadLogMs;
    private readonly object _ownedSaveLock = new();
    private bool _ownedDirty;
    // Explicitly unbound through Nexus this session; never re-seeded as owned.
    private readonly HashSet<string> _userUnbound = new(StringComparer.Ordinal);
    // Chains this hub unbound this session (user, slot conflict, adoption cap); one still reporting our master is unbound again.
    private readonly HashSet<string> _unboundHere = new(StringComparer.Ordinal);
    // L-Connect's cap on chains adopted from our master at first sight.
    internal const int AdoptionCap = 12;
    /// <summary>Refusal text for a manual Bind or Unbind while the lock is on.</summary>
    public const string LockedError = "locked";

    // L-Connect Bind caps (RFController.Bind): all devices, Strimers, and HydroShift IIs per dev_type.
    internal const int BindCapDevices = 10;
    internal const int BindCapStrimers = 3;
    internal const int BindCapHydroShiftPerType = 1;

    /// <summary>Reads the persisted lock setting; assigning it loads the value at once, and each tick re-reads it outside the hub lock.</summary>
    public Func<bool>? LockBoundDevices
    {
        get => _lockRead;
        set
        {
            _lockRead = value;
            RefreshLockSetting();
        }
    }

    private Func<bool>? _lockRead;
    private volatile bool _lockBound = true;
    // Set only while a poll or drive pass is sending: a timed-out write then ends that pass's sends. Every other caller always writes.
    private bool _pollSendsActive;
    private int _reconcileCursor;
    private bool _txStalledThisPoll;
    private readonly object _lockSettingGate = new();
    private int _lockVersion;

    /// <summary>Applies a lock change made through the route; a tick that read the setting earlier cannot overwrite it.</summary>
    public void SetLockBoundDevices(bool on)
    {
        lock (_lockSettingGate)
        {
            _lockVersion++;
            _lockBound = on;
            State.LockBoundDevices = on;
        }
    }

    // L-Connect bind_to_master: chains this hub steers to our master and the slot each is aimed at.
    private readonly Dictionary<string, BindIntent> _intents = new(StringComparer.Ordinal);
    // Raw wireless records of the latest answered poll, listed or not.
    private List<Slv3DeviceRecord> _pollRecords = new();
    private List<string> _reportOrder = new();
    // Master records (dev_type 0xFF) by master MAC hex, with the poll that last heard them.
    private readonly Dictionary<string, long> _liveMasters = new(StringComparer.Ordinal);
    internal const int LiveMasterPolls = 30;
    // Per-chain count of polls reporting its slot on another chain of ours (L-Connect ConflictCnt).
    internal const int SlotConflictLimit = 4;
    private const int SendLogInterval = 100;
    private readonly Dictionary<string, int> _conflictCounts = new(StringComparer.Ordinal);
    // The answered poll the conflict counters last saw; a busy reply does not advance it.
    private long _conflictPoll = -1;
    // Consecutive answered polls a bound owned chain has reported a slot other than its saved one, and the last poll counted.
    private readonly Dictionary<string, (int Slot, int Count, long Poll)> _ownedSlotSightings = new(StringComparer.Ordinal);
    internal Action<int> SleepMs { get; init; } = Thread.Sleep;

    private ISlv3Transport? _tx;
    private ISlv3Transport? _rx;
    private byte[] _masterMac = new byte[Slv3Protocol.MacLength];
    private byte _channel = Slv3Protocol.DefaultChannel;
    private bool _disposed;
    private bool _videoModeActive;
    private int _videoModePreppedCount;
    // Round-robin cursor into ChannelScanOrder so one connect attempt probes a
    // bounded slice; a full scan completes across successive attempts instead
    // of holding _lock for ~19 s of read timeouts in one call.
    private int _channelScanCursor;

    // Channel probes since the last answered GetMac. A silent dongle is only
    // reported as unresponsive once this has covered the whole scan order:
    // before that it may simply be parked on a channel no attempt reached yet.
    private int _probesSinceLastMac;

    // A chain unseen this long is treated as gone (powered off / out of range)
    // and dropped; until then it stays listed so downstream devices are stable.
    // Only time the RX was answering counts: a busy, failing or closed RX can
    // not see anyone, while the TX keeps driving the chains.
    private const long ChainExpiryMs = 30_000;
    // Unseen this long = telemetry is last-known, surfaced as Stale.
    private const long ChainStaleMs = 3_500;
    // Records of a running chain can read zero fans, fans_type intact, for seconds. Without this hold the chain leaves
    // lighting and every rolling chain is planned again.
    internal const long ZeroFanCountHoldMs = 10_000;
    private readonly Dictionary<string, (byte Type, int Count, long SeenMs)> _lastFanCounts = new(StringComparer.Ordinal);
    private long? _blindSinceMs;
    private long _blindTotalMs;
    // PWM frames to a chain whose record cannot confirm them (RX blind, or the
    // chain absent from the last list) repeat a target only this often.
    private const long UnconfirmedPwmResendMs = 5_000;
    private readonly Dictionary<string, (byte[] Pwm, long SentMs)> _unconfirmedPwm = new(StringComparer.Ordinal);

    // GetDev failure escalation (L-Connect MasterDevice.ResetRx): consecutive
    // RX failures -> UsbResetAnother written on the TX handle, which resets the
    // RX half (written on the RX it would reset the TX instead). Recoverable
    // faults never tear the link down; consecutive recoveries are spaced by a
    // doubling backoff, and a good reply clears it.
    private const int RxFailStreakForReset = 5;
    private const long RecoveryBackoffMs = 5_000;
    private const long RecoveryBackoffMaxMs = 60_000;
    private int _rxFailStreak;
    private int _rxRecoveries;
    private long _nextRxRecoveryMs;

    // A reply opening with 0 is the RX's "no device list this cycle". It does
    // this on its own every ~17 s for a few seconds and recovers without help.
    // Longer spells grow over a session and a fresh RX handle never ended one,
    // while the TX kept working, so a spell is answered by easing the TX (see
    // TxThrottled) and the handle is reopened only as a last resort once the
    // spell has run both this many polls and this long. A reopen is never
    // UsbResetAnother: the reset re-enumerates the RX, a Windows device sound each time.
    private const int RxBusyPollsBeforeReset = 60;
    internal const long RxBusyResetAfterMs = 600_000;
    // A busy spell this long eases the TX: shorter ones are the RX's own periodic gap.
    internal const long RxBusyThrottleAfterMs = 3_000;
    // Spells shorter than this are not logged, and the busy-poll count line is at most once per this period.
    private const long RxBusyLogAfterMs = 10_000;
    private const long RxBusyCountLogPeriodMs = 60_000;
    private long _rxBusySinceMs;
    private bool _rxBusySpellLogged;
    private int _rxBusyPollsInSpell;
    private int _rxBusyPollsInPeriod;
    private long _rxBusyCountPeriodStartMs;
    private int _rxBusyTx5sAtStart;
    private int _rxBusyTx30sAtStart;
    private int _rxBusyUploadsAtStart;
    private int _rxBusyThrottledUploads;

    /// <summary>Where the busy-spell diagnostics go; tests replace it.</summary>
    internal Action<string> BusyLog { get; set; } = message => ServiceLog.Info(message);
    private readonly TxPayloadHistory _txPayloads = new();
    // A chain that matched its target and then reports a mismatch must keep reporting it this many polls before a bind goes out, so a one-poll misread never steers it.
    internal const int BindMismatchPollsBeforeSend = 3;
    // The polls must also span this long: poll cadence is a few per second, so the poll count alone is under a second and a flip that lasts a few polls after a stall still got bound.
    internal const long BindMismatchWindowMs = 10_000;
    // Bumped when a real stall ends: a busy spell of at least RxBusyThrottleAfterMs, or a GetDev failure run past its first failure. An RX reopen resets windows directly. A mismatch window that spans a bump is not persistence, so it restarts.
    private long _stallEpoch;
    private const long ImplausibleRecordLogIntervalMs = 60_000;
    private long _nextImplausibleRecordLogMs;
    // Bind frames sent at poll cadence before resends back off, so a record the chain never corrects cannot be spammed.
    internal const int BindBurstSends = 5;
    private const long BindResendBackoffMs = 1_000;
    /// <summary>Spacing of the manual bind frames to a USB-connected unit, which is given up on at <see cref="PendingOpTimeoutMs"/>.</summary>
    internal const long WiredBindResendMs = 3_000;
    private const long BindResendBackoffMaxMs = 15_000;
    private int _rxBusyStreak;
    private byte[]? _firstBusyReply;

    /// <summary>True while the RX has reported busy for long enough that the TX should ease off: window uploads drop their late passes and send fewer header repeats, and the writer defers uploads a chain does not yet need.</summary>
    internal bool TxThrottled =>
        Volatile.Read(ref _rxBusyStreak) > 0 && _nowMs() - Volatile.Read(ref _rxBusySinceMs) >= RxBusyThrottleAfterMs;

    // L-Connect MasterDevice.ResetTx: consecutive TX failures (a reopen or a
    // connect attempt that gets no master MAC) -> UsbResetAnother written on the
    // RX handle, then the TX keeps reopening. Only a master MAC from the TX
    // clears the streak and the backoff, so a link that never comes up still
    // escalates across connect attempts.
    private const int TxFailsBeforeReset = 5;
    private int _txFails;
    private int _txRecoveries;
    private long _nextTxRecoveryMs;

    // Last resort for a TX that ignores the RX reset: cycle the one hub port the TX
    // devnode sits on. It needs several RX resets sent and a minimum elapsed time since
    // the first, with the TX enumerated and never answering a probe in between. A TX
    // that recovers on its own does so on the first resets, long before either floor.
    internal const int TxResetsBeforePortCycle = 5;
    internal const long TxHangMinMsBeforePortCycle = 300_000;
    // Spacing between cycles, and a rolling cap that no answer resets: a TX that
    // answers once and hangs again must not be cycled forever. Past the cap only a
    // physical replug is left.
    internal const long PortCycleSpacingMs = 600_000;
    internal const int MaxPortCyclesPerWindow = 3;
    internal const long PortCycleWindowMs = 86_400_000;
    // No cycle until this long after a resume: the TX is re-enumerating on its own.
    internal const long PortCycleResumeQuietMs = 120_000;
    // Display state: Modern Standby always turns the display off first
    // and may raise no suspend event, so cycling is held while it is anything but on, and after it returns.
    internal const int DisplayUnknown = -1;
    internal const int DisplayOff = 0;
    internal const int DisplayOn = 1;
    internal const int DisplayDimmed = 2;
    private int _displayState = DisplayUnknown;
    private long _displayQuietUntilMs;
    private readonly object _portCycleGate = new();
    private readonly Queue<long> _portCycleTimesMs = new();
    private bool _portCycleCapLogged;
    private bool _portCycleQuietLogged;
    private int _portCycleRefusalLogged;
    private int _txHungResets;
    private long _txHungSinceMs;
    private int _portCycles;
    private long _nextPortCycleMs;
    private int _portCycleInFlight;
    private long _powerQuietUntilMs;

    /// <summary>Windows only; null leaves the TX reset to the RX alone.</summary>
    internal ISlv3TxPortCycler? TxPortCycler { get; set; }

    /// <summary>Owned display-state registration, released on dispose.</summary>
    internal IDisposable? DisplayWatch { get; set; }

    internal Action<Action> RunPortCycle { get; init; } = work => _ = Task.Run(work);

    // The transport keeps a TX handle open through write timeouts, so a TX that
    // sends nothing back to the once-a-second GetMac this many times in a row is
    // closed here; the reopen path then counts toward the reset above.
    private const int TxMissedProbesBeforeReopen = 5;
    private int _txMissedProbes;
    private int _txProbeWriteFailures;

    // Neither dongle enumerating this long means it was unplugged: the only
    // fault that ends the connection.
    internal const long LinkAbsentDisconnectMs = 10_000;
    private long _bothAbsentSinceMs;

    // A half that stays unenumerated this long is surfaced as rxMissing / txMissing;
    // the link and the device list are kept.
    internal const long HalfMissingStatusMs = 30_000;
    private long _rxAbsentSinceMs;
    private long _txAbsentSinceMs;
    private long _nextRxOpenMs;
    private int _rxOpenFailures;

    // L-Connect broadcasts SaveCfg on every loop pass for this long after a user Bind.
    internal const long PostBindSaveCfgMs = 5_000;
    private long? _lastBindMs;

    // CheckSaveConfig: the first periodic save once the hub has run this long, then one per interval since the last save.
    internal const long PeriodicFirstSaveMs = 3_600_000;
    internal const long PeriodicSaveMs = 3 * 3_600_000;
    internal const long PeriodicEffectQuietMs = 30_000;
    private long _periodicBaseMs;
    private long _lastSaveMs;
    private bool _firstPeriodicSaveDone;

    // Throttled SaveCfg after any binding or effect change (RFController.SaveConfig):
    // fires SaveCfgDelayMs after the first change, deferred by the same delay
    // while the last change is younger than SaveCfgQuietMs. A live RGB stream
    // never settles, so it saves once when the stream goes quiet.
    private const long SaveCfgDelayMs = 10_000;
    private const long SaveCfgQuietMs = 5_000;
    private long _saveCfgDueMs;
    private long _lastConfigChangeMs;

    // A rebind that converged arms one save, sent once every owned chain has sat at its target for
    // BindSaveStablePolls consecutive polls with no binding change anywhere. Effect uploads do not touch it.
    // A chain that flaps keeps resetting the run, and a sent save is followed by at least BindSaveMinIntervalMs of quiet.
    internal const int BindSaveStablePolls = 10;
    internal const long BindSaveMinIntervalMs = 120_000;
    internal const int BindSaveMaxPerWindow = 3;
    internal const long BindSaveWindowMs = 3_600_000;
    internal const long BindSaveRetryMs = 30_000;
    private long _bindSaveRetryAtMs;
    private int _uploadsInFlight;
    private bool _bindSaveArmed;
    private int _bindSaveStablePolls;
    private long _bindSaveEvalPoll;
    private long _lastBindingChangePoll;
    private long? _lastSaveSentMs;
    private readonly Queue<long> _bindSaveTimesMs = new();
    private bool _bindSaveCapLogged;

    // Sends a sequenced control frame (RF_Select / RF_RebootLcd) gets before it
    // is dropped without an echo (L-Connect selected / reboot_lcd counters).
    internal const int SequencedCommandBudget = 10;

    // Header packet repeats for an RGB upload, the only profile L-Connect uses
    // (no CRC on this link; a lost header sticks until the effect_index echo
    // shows it).
    private const int RgbHeaderRepeats = 4;
    private const int RgbHeaderGapMs = 20;

    // Rolling-window uploads. The chain pauses playback while an upload
    // addressed to it is in flight, so the headers go back to back under one
    // lock. The link drops data packets and never retransmits, so each data
    // part goes out twice in the upload and again in data-only late passes; a
    // late header would re-pause playback.
    private const int WindowHeaderRepeats = 8;
    // While the RX reports busy the header goes out as often as a plain animation upload does.
    private const int WindowHeaderRepeatsThrottled = RgbHeaderRepeats;
    private const int WindowDataPasses = 2;
    private const int WindowLatePasses = 2;
    internal const int WindowLateGapMs = 60;

    /// <summary>False while the upload plan leaves no air for late passes; they are then not sent at all.</summary>
    internal volatile bool WindowLatePassesPlanned = true;

    /// <summary>Budget payloads one window upload of <paramref name="compressedBytes"/> takes, with or without its late passes.</summary>
    internal static int WindowAirCost(double compressedBytes, bool latePasses = true) =>
        WindowHeaderRepeats + (WindowDataPasses + (latePasses ? WindowLatePasses : 0)) * (int)Math.Ceiling(compressedBytes / Slv3RgbFrame.DataPacketChunk);

    // Late passes waiting for the budget give up after this: the first passes have landed the window by then, and it is
    // replaced well after (the plan keeps at least a second of margin past the next upload).
    private const int LatePassDeferMaxMs = 1500;
    /// <summary>Queue wait a window upload gets when its caller names no deadline; past it the upload fails without sending.</summary>
    internal const int AdmitMaxWaitMs = 30_000;

    /// <summary>The receiver's air budget. Only lighting waits for it; control frames never wait, but all except clock sync and saves take room in the booked count.</summary>
    internal Slv3TxBudget TxBudget { get; }

    private readonly Dictionary<string, long> _admitWaitMs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Time the chain's last admitted window upload queued for the budget, so upload timing can leave it out.</summary>
    internal long TakeAdmitWaitMs(string macHex)
    {
        lock (_lock)
        {
            var waited = _admitWaitMs.GetValueOrDefault(macHex);
            _admitWaitMs.Remove(macHex);
            return waited;
        }
    }

    // Books the late passes' cost at decision time so a concurrent upload's check already sees it; the passes themselves are not re-counted.
    private void BookLatePassesLocked(string macHex, int lateCost)
    {
        var late = _latePassCounts.GetValueOrDefault(macHex);
        _latePassCounts[macHex] = (late.Done + 1, late.Skipped);
        TxBudget.Add(lateCost);
    }

    /// <summary>RF payloads handed to the TX per second over the last minute, for the busy-spell diagnostics.</summary>
    internal sealed class TxPayloadHistory
    {
        private const int Buckets = 64;
        private readonly long[] _second = new long[Buckets];
        private readonly int[] _count = new int[Buckets];

        public void Add(long nowMs)
        {
            var s = nowMs / 1000;
            var i = (int)(s % Buckets);
            if (_second[i] != s)
            {
                _second[i] = s;
                _count[i] = 0;
            }
            _count[i]++;
        }

        /// <summary>Payloads in the last <paramref name="seconds"/> whole seconds, this one included.</summary>
        public int Sum(long nowMs, int seconds)
        {
            var now = nowMs / 1000;
            var total = 0;
            for (var k = 0; k < seconds && k < Buckets; k++)
            {
                var s = now - k;
                // Clock is uptime: seconds before boot are negative and would index out of range.
                if (s < 0) break;
                var i = (int)(s % Buckets);
                if (_second[i] == s) total += _count[i];
            }
            return total;
        }
    }

    // Seeded so a restart does not replay the index a chain last reported.
    private byte _effectCounter = (byte)Environment.TickCount64;

    internal Slv3DeviceWatch DeviceWatch { get; } = new();

    // Window uploads that got their late passes or skipped them for the air budget, per chain since the last take.
    private readonly Dictionary<string, (int Done, int Skipped)> _latePassCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _windowCompressedBytes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Compressed size of the last window prepared for the chain, 0 when none.</summary>
    internal int WindowCompressedBytes(string macHex)
    {
        lock (_lock) return _windowCompressedBytes.GetValueOrDefault(macHex);
    }

    internal (int Done, int Skipped) TakeLatePassCounts(string macHex)
    {
        lock (_lock)
        {
            var counts = _latePassCounts.GetValueOrDefault(macHex);
            _latePassCounts.Remove(macHex);
            return counts;
        }
    }

    // Device-list records span more than one page once enough chains are bound
    // (up to MaxSlot, plus non-fan devices), so the poll requests
    // ceil(count/RecordsPerPage) pages. Clamp so a corrupt count can't trigger
    // a runaway read.
    internal const int MaxDeviceListPages = 3;
    private int _lastRecordCount;

    public Slv3Hub(
        ISlv3Discovery discovery,
        Func<Slv3PortInfo, ISlv3Transport> transportFactory,
        Func<long>? nowMs = null,
        Nexus.Service.Lighting.LcdLockState? lockState = null,
        Func<string, string?>? holderLookup = null)
    {
        _discovery = discovery;
        _transportFactory = transportFactory;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        TxBudget = new Slv3TxBudget(_lock, _nowMs);
        DeviceWatch.WedgeContext = DescribeWedgeContext;
        DeviceWatch.LossContext = DescribeLossContext;
        DeviceWatch.LossClock = _txLog.DescribeClock;
        _holderLookup = holderLookup;
        if (lockState is not null)
        {
            _lockSleep = new Nexus.Service.Lighting.LcdLockSleepSet(lockState);
            _lockState = lockState;
            lockState.Changed += OnLockDiag;
        }
    }

    internal Slv3LinkDiag Diag { get; } = new();
    private readonly Func<string, string?>? _holderLookup;
    private string? _loggedHolder;
    private long _holderCheckedMs;
    private const long HolderRecheckMs = 30_000;
    private Slv3ReceptionHealth Reception { get; } = new();

    /// <summary>Reception counters since the previous call, on the hub clock the polls were stamped with.</summary>
    internal Slv3ReceptionHealth.Summary TakeReception() => Reception.Take(_nowMs());

    private readonly Nexus.Service.Lighting.LcdLockState? _lockState;

    private void OnLockDiag(bool locked) => Diag.EventWhileLinked(locked ? "lock" : "unlock");

    private static int ElapsedMs(long startTimestamp) => (int)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;

    // Session lock. The HydroShift II screen's backlight rides in the param block that goes
    // out every drive tick, so the dark value is written into that block and nothing else is
    // sent: no extra frames, no timing or link change. Decided once per lock per AIO.
    private readonly Nexus.Service.Lighting.LcdLockSleepSet? _lockSleep;

    // Monotonic ms clock; injectable so tests drive chain expiry deterministically.
    private readonly Func<long> _nowMs;

    public Slv3State State { get; } = new();

    /// <summary>
    /// The link is up. It stays up while a dongle half is reset or reopened in
    /// place; only a replug (neither half enumerating) or <see cref="Disconnect"/> ends it.
    /// </summary>
    public bool IsConnected => State.IsConnected;

    private volatile bool _ownershipSettled;
    private long _settleBasePoll;
    private volatile bool _linkDisabled;

    /// <summary>
    /// Whether it is known which units the dongle has bound: an AIO bound to us is confirmed, the
    /// new-chain confirm window has run out with nothing pending, no dongle is present, or the
    /// link is switched off. Cleared when the link connects or drops, so the stretch before the
    /// chain list repopulates is unsettled again.
    /// </summary>
    public bool OwnershipSettled => _ownershipSettled;

    /// <summary>Counts device-list polls; a wired unit records it when it attaches.</summary>
    public long PollMark => Volatile.Read(ref _devicePolls);

    /// <summary>
    /// The link is switched off, or ownership is settled and a full confirm window of polls has
    /// run since <paramref name="mark"/>, so a chain already bound when a unit attached has had
    /// time to surface. A link that is merely down does not count: the dongle may not have
    /// enumerated yet, so a unit with no dongle waits out its caller's cap instead.
    /// </summary>
    public bool OwnershipSettledSince(long mark) =>
        _linkDisabled || (_ownershipSettled && PollMark - mark >= ChainConfirmWindowPolls);

    /// <summary>The worker's connect attempt failed; only a missing dongle settles ownership.</summary>
    public void NoteConnectFailed()
    {
        if (State.LinkStatus == Slv3LinkStatus.None)
        {
            _ownershipSettled = true;
        }
    }

    /// <summary>The link is switched off (setting or vendor conflict), so this link drives no unit and cannot own one.</summary>
    public void NoteLinkDisabled()
    {
        _linkDisabled = true;
        _ownershipSettled = true;
    }

    private void ResetOwnershipLocked()
    {
        _ownershipSettled = false;
        _linkDisabled = false;
        _settleBasePoll = _devicePolls;
    }

    /// <summary>Opens the TX + RX dongles and learns our master MAC. Both must open for the link to be usable.</summary>
    public bool EnsureConnected()
    {
        if (_disposed)
        {
            return false;
        }
        if (IsConnected)
        {
            return true;
        }
        RefreshLockSetting();
        lock (_lock)
        {
            if (IsConnected)
            {
                return true;
            }

            Slv3PortInfo? txPort = null;
            Slv3PortInfo? rxPort = null;
            foreach (var port in _discovery.Discover())
            {
                if (port.Role == Slv3DongleRole.Tx)
                {
                    txPort ??= port;
                }
                else if (port.Role == Slv3DongleRole.Rx)
                {
                    rxPort ??= port;
                }
            }
            ConsiderTxPortCycleLocked(txPort, _nowMs());
            Diag.NoteUsb(txPort, rxPort);
            if (txPort is null || rxPort is null)
            {
                // The module presents TX and RX as two WinUSB devices behind its
                // own hub, so one half missing is a real state (a failed
                // enumeration on that port), not "nothing plugged in".
                State.LinkStatus = txPort is null && rxPort is null ? Slv3LinkStatus.None
                    : txPort is null ? Slv3LinkStatus.TxMissing
                    : Slv3LinkStatus.RxMissing;
                // A reset via the RX re-enumerates only the TX, so only a module
                // with neither half listed for LinkAbsentDisconnectMs was
                // unplugged and starts a fresh streak.
                var nowMs = _nowMs();
                if (txPort is not null || rxPort is not null)
                {
                    _bothAbsentSinceMs = 0;
                }
                else if (_bothAbsentSinceMs == 0)
                {
                    _bothAbsentSinceMs = nowMs;
                }
                else if (nowMs - _bothAbsentSinceMs >= LinkAbsentDisconnectMs)
                {
                    _txFails = 0;
                    _txRecoveries = 0;
                    _nextTxRecoveryMs = 0;
                    ClearPortCycleEpisodeLocked();
                }
                return false;
            }
            _bothAbsentSinceMs = 0;

            try
            {
                _tx = _transportFactory(txPort);
                _txLog.NoteOpen(_nowMs());
                _rx = _transportFactory(rxPort);
            }
            catch (Exception ex)
            {
                var busy = ex is Slv3OpenException { IsInUseByAnotherApp: true };
                var now = _nowMs();
                // The lookup lists every process under the hub lock, so a busy spell re-checks it only on an interval.
                if (busy && (State.LinkStatus != Slv3LinkStatus.Busy || now - _holderCheckedMs >= HolderRecheckMs))
                {
                    _holderCheckedMs = now;
                    var holderId = _holderLookup?.Invoke("lianli-wireless");
                    State.BusyHolder = holderId is null ? null : Nexus.Service.Conflicts.ConflictWatcher.FindById(holderId)?.DisplayName ?? holderId;
                }
                State.LinkStatus = busy ? Slv3LinkStatus.Busy : Slv3LinkStatus.OpenFailed;
                ServiceLog.Error($"[lianli-wireless] open failed: {ex.GetType().Name}: {ex.Message}");
                if (!string.Equals(_loggedHolder, State.BusyHolder, StringComparison.Ordinal))
                {
                    _loggedHolder = State.BusyHolder;
                    if (_loggedHolder is not null)
                    {
                        ServiceLog.Info($"[lianli-wireless] open denied while {_loggedHolder} is running; it is the likely holder");
                    }
                }
                DisconnectLocked();
                return false;
            }
            _loggedHolder = null;

            if (!MasterInitLocked(out var anyWritten))
            {
                State.LinkStatus = _probesSinceLastMac >= Slv3Protocol.ChannelScanOrder().Length
                    ? Slv3LinkStatus.NoResponse
                    : Slv3LinkStatus.Unknown;
                ServiceLog.Warn($"[lianli-wireless] GetMac failed on connect{(anyWritten ? "" : " (every write failed)")}");
                // A TX parked on another channel still takes writes, and a hard write
                // error closes the handle of a TX that is re-enumerating, so writes
                // that all timed out on a handle still open are a hung TX: the first
                // reset of a streak goes out now instead of after TxFailsBeforeReset
                // attempts.
                if (!anyWritten && _tx is { IsOpen: true } && _txRecoveries == 0)
                {
                    ResetTxViaRxLocked(_nowMs(), "every GetMac write on connect failed");
                }
                else
                {
                    NoteTxFailureLocked(_nowMs());
                }
                DisconnectLocked();
                return false;
            }

            State.LinkStatus = Slv3LinkStatus.Ok;
            State.IsConnected = true;
            Diag.OnLinkUp();
            Diag.Event("connected");
            ResetOwnershipLocked();
            ServiceLog.Info($"[lianli-wireless] connected (tx={txPort.PortName}, rx={rxPort.PortName}, master={State.MasterMac})");
            return true;
        }
    }

    public void Disconnect()
    {
        lock (_lock)
        {
            DisconnectLocked();
        }
    }

    private void DisconnectLocked()
    {
        if (State.IsConnected)
        {
            Diag.Event("disconnected");
        }
        Diag.OnLinkDown(_nowMs());
        try { _tx?.Dispose(); } catch { /* best effort */ }
        try { _rx?.Dispose(); } catch { /* best effort */ }
        _tx = null;
        _rx = null;
        State.IsConnected = false;
        ResetOwnershipLocked();
        // A failure path sets its own reason just before tearing down; only an
        // 'ok' from a link that was live outlives its meaning here.
        if (State.LinkStatus is Slv3LinkStatus.Ok or Slv3LinkStatus.Recovering)
        {
            State.LinkStatus = Slv3LinkStatus.Unknown;
        }
        State.Fans = Array.Empty<Slv3FanInfo>();
        State.MotherboardPwmPercent = null;
        _headerReadingLogged = false;
        _lastFanRecords = new List<Slv3DeviceRecord>();
        _anyAioBound = false;
        _knownChains.Clear();
        _lastFanCounts.Clear();
        DeviceWatch.Clear(_nowMs(), ServiceLog.Info);
        _unconfirmedChains.Clear();
        _bindingLogs.Clear();
        _identityLogs.Clear();
        _intents.Clear();
        _unboundHere.Clear();
        _pollRecords = new List<Slv3DeviceRecord>();
        _liveMasters.Clear();
        _conflictCounts.Clear();
        _conflictPoll = -1;
        _ownedSlotSightings.Clear();
        _pendingCommands.Clear();
        _deferredUnbinds.Clear();
        _userOps.Clear();
        _userBoundWired.Clear();
        _boundSeen.Clear();
        _lastMasterOurs.Clear();
        _wiredLast.Clear();
        _wiredArrivedMs.Clear();
        _rebindStarts.Clear();
        _rebindGaveUp.Clear();
        _wiredNoted.Clear();
        _lastIssuedSeq.Clear();
        _rxAbsentSinceMs = 0;
        _txAbsentSinceMs = 0;
        _nextRxOpenMs = 0;
        _rxOpenFailures = 0;
        _blindSinceMs = null;
        _blindTotalMs = 0;
        _unconfirmedPwm.Clear();
        _pwmEchoes.Clear();
        _hydroShiftFansDriven.Clear();
        _hydroShiftFanSends.Clear();
        foreach (var control in _aioControl.Values)
        {
            control.Switched = false;
            control.SwitchSeq = 0;
        }
        _rxFailStreak = 0;
        EndRxBusySpellLocked();
        _rxRecoveries = 0;
        _nextRxRecoveryMs = 0;
        _txMissedProbes = 0;
        _txProbeWriteFailures = 0;
        _bothAbsentSinceMs = 0;
        _lastBindMs = null;
        _saveCfgDueMs = 0;
        _bindSaveArmed = false;
        _bindSaveStablePolls = 0;
        _videoModeActive = false;
        _videoModePreppedCount = 0;
    }

    // Reopens whichever half lost its handle, keeping the device list, pending
    // ops and owned state. Returns false only once neither dongle has enumerated
    // for LinkAbsentDisconnectMs.
    private bool RecoverHandlesLocked(long nowMs)
    {
        Slv3PortInfo? txPort = null;
        Slv3PortInfo? rxPort = null;
        foreach (var port in _discovery.Discover())
        {
            if (port.Role == Slv3DongleRole.Tx)
            {
                txPort ??= port;
            }
            else if (port.Role == Slv3DongleRole.Rx)
            {
                rxPort ??= port;
            }
        }
        ConsiderTxPortCycleLocked(txPort, nowMs);
        Diag.NoteUsb(txPort, rxPort);
        if (txPort is null && rxPort is null)
        {
            if (_bothAbsentSinceMs == 0)
            {
                _bothAbsentSinceMs = nowMs;
            }
            if (nowMs - _bothAbsentSinceMs >= LinkAbsentDisconnectMs)
            {
                ServiceLog.Warn($"[lianli-wireless] neither dongle enumerated for {LinkAbsentDisconnectMs / 1000}s, link down");
                // A replugged module brings a fresh TX; its failures start over.
                _txFails = 0;
                _txRecoveries = 0;
                _nextTxRecoveryMs = 0;
                ClearPortCycleEpisodeLocked();
                return false;
            }
        }
        else
        {
            _bothAbsentSinceMs = 0;
        }
        if (_tx is not { IsOpen: true })
        {
            ReopenTxLocked(txPort, nowMs);
        }
        if (_rx is not { IsOpen: true })
        {
            ReopenRxLocked(rxPort);
        }
        _txAbsentSinceMs = _tx is { IsOpen: true } || txPort is not null ? 0 : _txAbsentSinceMs == 0 ? nowMs : _txAbsentSinceMs;
        _rxAbsentSinceMs = _rx is { IsOpen: true } || rxPort is not null ? 0 : _rxAbsentSinceMs == 0 ? nowMs : _rxAbsentSinceMs;
        State.LinkStatus = _rxAbsentSinceMs != 0 && nowMs - _rxAbsentSinceMs >= HalfMissingStatusMs ? Slv3LinkStatus.RxMissing
            : _txAbsentSinceMs != 0 && nowMs - _txAbsentSinceMs >= HalfMissingStatusMs ? Slv3LinkStatus.TxMissing
            : Slv3LinkStatus.Recovering;
        return true;
    }

    // The new handle must answer GetMac: a dying instance can still be listed for a moment.
    private void ReopenTxLocked(Slv3PortInfo? txPort, long nowMs)
    {
        try { _tx?.Dispose(); } catch { /* best effort */ }
        _tx = null;
        if (txPort is null)
        {
            NoteTxFailureLocked(nowMs);
            return;
        }
        try
        {
            _tx = _transportFactory(txPort);
            _txLog.NoteOpen(nowMs);
        }
        catch (Exception)
        {
            NoteTxFailureLocked(nowMs);
            return;
        }
        if (!TryGetMacOnChannelLocked(_channel))
        {
            try { _tx.Dispose(); } catch { /* best effort */ }
            _tx = null;
            NoteTxFailureLocked(nowMs);
            return;
        }
        // The restarted TX lost the LCD video arming; the LCD loop re-arms it.
        _videoModeActive = false;
        _videoModePreppedCount = 0;
        ServiceLog.Info("[lianli-wireless] TX reopened");
    }

    // L-Connect ResetTx: UsbResetAnother on the RX handle restarts the TX.
    private void NoteTxFailureLocked(long nowMs)
    {
        if (++_txFails >= TxFailsBeforeReset)
        {
            ResetTxViaRxLocked(nowMs, $"{TxFailsBeforeReset} consecutive TX failures");
        }
    }

    private void ResetTxViaRxLocked(long nowMs, string reason)
    {
        // The port cycle owns the TX while it runs.
        if (nowMs < _nextTxRecoveryMs || Volatile.Read(ref _portCycleInFlight) != 0)
        {
            return;
        }
        _txFails = 0;
        // An unsent reset still waits out the backoff but is not counted, so the
        // first-attempt reset stays available and "answered after" counts only
        // resets that went out.
        if (_rx is not { IsOpen: true } || !_rx.RfSend(Slv3Protocol.BuildResetAnother()))
        {
            _nextTxRecoveryMs = nowMs + RecoveryBackoffFor(_txRecoveries + 1);
            ServiceLog.Warn($"[lianli-wireless] {reason}, but the TX reset could not be written to the RX");
            return;
        }
        _txRecoveries++;
        _txLog.NoteReset(nowMs);
        if (_txHungResets++ == 0)
        {
            _txHungSinceMs = nowMs;
        }
        _nextTxRecoveryMs = nowMs + RecoveryBackoffFor(_txRecoveries);
        ServiceLog.Warn($"[lianli-wireless] {reason}, resetting TX via RX ({_txRecoveries})");
    }

    private static long RecoveryBackoffFor(int recoveries) =>
        Math.Min(RecoveryBackoffMs << Math.Min(recoveries - 1, 4), RecoveryBackoffMaxMs);

    private void ClearPortCycleEpisodeLocked()
    {
        _txHungResets = 0;
        _txHungSinceMs = 0;
        _portCycles = 0;
        Volatile.Write(ref _portCycleRefusalLogged, 0);
    }

    private string? PortCycleHoldReason(long nowMs)
    {
        var quietUntil = Volatile.Read(ref _powerQuietUntilMs);
        if (quietUntil == long.MaxValue)
        {
            return "suspend seen without a resume";
        }
        var display = Volatile.Read(ref _displayState);
        if (display == DisplayUnknown)
        {
            return "display state unknown";
        }
        if (display != DisplayOn)
        {
            return "display off";
        }
        return nowMs < quietUntil || nowMs < Volatile.Read(ref _displayQuietUntilMs) ? "recent power transition" : null;
    }

    private int PortCyclesInWindow(long nowMs)
    {
        lock (_portCycleGate)
        {
            while (_portCycleTimesMs.Count > 0 && nowMs - _portCycleTimesMs.Peek() >= PortCycleWindowMs)
            {
                _portCycleTimesMs.Dequeue();
            }
            return _portCycleTimesMs.Count;
        }
    }

    // Called with the TX this pass found enumerated, or null when it is not. A TX
    // that left the bus was re-enumerated, which is not a hang the RX reset ignored.
    private void ConsiderTxPortCycleLocked(Slv3PortInfo? txPort, long nowMs)
    {
        if (txPort is null)
        {
            _txHungResets = 0;
            _txHungSinceMs = 0;
            return;
        }
        var cycler = TxPortCycler;
        if (cycler is null || _disposed || txPort.Role != Slv3DongleRole.Tx
            || _txHungResets < TxResetsBeforePortCycle
            || nowMs - _txHungSinceMs < TxHangMinMsBeforePortCycle
            || nowMs < _nextPortCycleMs
            || Volatile.Read(ref _portCycleInFlight) != 0)
        {
            return;
        }
        var hold = PortCycleHoldReason(nowMs);
        if (hold is not null)
        {
            if (!_portCycleQuietLogged)
            {
                _portCycleQuietLogged = true;
                ServiceLog.Info($"[lianli-wireless] TX port cycle held back: {hold}");
            }
            return;
        }
        _portCycleQuietLogged = false;
        var issued = PortCyclesInWindow(nowMs);
        if (issued >= MaxPortCyclesPerWindow)
        {
            if (!_portCycleCapLogged)
            {
                _portCycleCapLogged = true;
                ServiceLog.Warn($"[lianli-wireless] TX still hung after {issued} port cycle(s) in the last day, giving up: unplug and replug the module");
            }
            return;
        }
        _portCycleCapLogged = false;
        var resets = _txHungResets;
        var hungMinutes = (nowMs - _txHungSinceMs) / 60_000;
        _nextPortCycleMs = nowMs + PortCycleSpacingMs;
        _txHungResets = 0;
        _txHungSinceMs = 0;
        Volatile.Write(ref _portCycleInFlight, 1);
        RunPortCycle(() => CycleTxPort(cycler, txPort, resets, hungMinutes));
    }

    // Runs without _lock: the hub IOCTL and the re-arrival wait can block for seconds.
    // A cap slot is taken only once the IOCTL is about to be issued.
    private void CycleTxPort(ISlv3TxPortCycler cycler, Slv3PortInfo txPort, int resets, long hungMinutes)
    {
        try
        {
            if (!cycler.TryResolve(txPort, out var instanceId, out var target))
            {
                if (Interlocked.Exchange(ref _portCycleRefusalLogged, 1) == 0)
                {
                    ServiceLog.Warn($"[lianli-wireless] TX port cycle refused: {target}");
                }
                return;
            }
            var nowMs = _nowMs();
            if (_disposed || PortCycleHoldReason(nowMs) is not null)
            {
                return;
            }
            int slot;
            lock (_portCycleGate)
            {
                _portCycleTimesMs.Enqueue(nowMs);
                slot = _portCycleTimesMs.Count;
            }
            Interlocked.Increment(ref _portCycles);
            _txLog.NoteReset(nowMs);
            ServiceLog.Warn($"[lianli-wireless] TX ignored {resets} RX reset(s) over {hungMinutes} min, cycling its USB port {target} ({slot}/{MaxPortCyclesPerWindow} today)");
            var ok = cycler.TryCycle(instanceId, out var detail);
            ServiceLog.Warn($"[lianli-wireless] TX port cycle {(ok ? "done" : "failed")}: {detail}");
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[lianli-wireless] TX port cycle failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _portCycleInFlight, 0);
        }
    }

    /// <summary>Console display state from the OS (the Display constants). Cycling waits out a quiet period after it returns to on.</summary>
    public void OnDisplayState(int state)
    {
        var previous = Interlocked.Exchange(ref _displayState, state);
        if (state == DisplayOn && previous != DisplayOn && previous != DisplayUnknown)
        {
            Volatile.Write(ref _displayQuietUntilMs, _nowMs() + PortCycleResumeQuietMs);
        }
        if (state == DisplayOn && previous != DisplayOn)
        {
            ClearSuspendLatch();
        }
    }

    /// <summary>The system resumed: no TX port cycle until it has had time to re-enumerate on its own.</summary>
    public void OnSystemResumed()
    {
        Diag.Event("resume");
        ClearSuspendLatch();
        Volatile.Write(ref _powerQuietUntilMs, _nowMs() + PortCycleResumeQuietMs);
    }

    // Ends an in-flight suspend sequence and releases the brightness latch.
    private void ClearSuspendLatch()
    {
        lock (_suspendStateLock)
        {
            _suspendGeneration++;
            _suspendZeroAioBrightness = false;
        }
    }

    private void ExpireSuspendLatch()
    {
        if (!_suspendZeroAioBrightness)
        {
            return;
        }
        var display = Volatile.Read(ref _displayState);
        if (display is DisplayOff or DisplayDimmed || _nowMs() - Volatile.Read(ref _suspendZeroSinceMs) < SuspendLatchTimeoutMs)
        {
            return;
        }
        ServiceLog.Warn("[lianli-wireless] suspend brightness latch expired without a resume, restoring HydroShift II brightness");
        ClearSuspendLatch();
    }

    private bool MasterInitLocked(out bool anyWritten)
    {
        anyWritten = false;
        if (_tx is null)
        {
            return false;
        }
        // Probe the configured channel first, then a bounded slice of the scan
        // order: a dongle left on another channel by L-Connect only answers
        // GetMac there, and a zero MAC in the reply means "no master on this
        // channel", not success. Each dead probe costs a full 500 ms read
        // timeout under _lock, so one attempt probes at most ScanProbesPerAttempt
        // channels; the cursor resumes there on the worker's next 5 s retry,
        // covering all 39 channels across a few attempts without starving the
        // routes and writer that share the lock.
        _probesSinceLastMac++;
        if (TryGetMacOnChannelLocked(_channel, out var probe))
        {
            _probesSinceLastMac = 0;
            return true;
        }
        anyWritten = probe != TxProbe.WriteFailed;
        const int ScanProbesPerAttempt = 8;
        var order = Slv3Protocol.ChannelScanOrder();
        for (var probes = 0; probes < ScanProbesPerAttempt && probes < order.Length; _channelScanCursor++)
        {
            var channel = order[_channelScanCursor % order.Length];
            if (channel == _channel)
            {
                continue;
            }
            probes++;
            _probesSinceLastMac++;
            if (TryGetMacOnChannelLocked(channel, out probe))
            {
                ServiceLog.Info($"[lianli-wireless] master found on channel {channel} (scanned from {_channel})");
                _channel = channel;
                State.Channel = channel;
                _probesSinceLastMac = 0;
                return true;
            }
            anyWritten |= probe != TxProbe.WriteFailed;
        }
        return false;
    }

    private enum TxProbe
    {
        WriteFailed,
        NoReply,
        // A GetMac reply came back, with or without a master MAC.
        Answered,
    }

    private bool TryGetMacOnChannelLocked(byte channel) => TryGetMacOnChannelLocked(channel, out _);

    private bool TryGetMacOnChannelLocked(byte channel, out TxProbe probe)
    {
        if (_tx is null || !_tx.RfSend(Slv3Protocol.BuildGetMac(channel)))
        {
            probe = TxProbe.WriteFailed;
            return false;
        }
        var reply = _tx.RfRead(Slv3Protocol.UsbPacketSize);
        _txLog.NoteReply(_nowMs(), reply);
        if (!Slv3Protocol.TryParseGetMac(reply, out var mac, out _, out var fw))
        {
            probe = TxProbe.NoReply;
            return false;
        }
        probe = TxProbe.Answered;
        // A reply of any kind means the TX is not hung, whatever it says about the master.
        _txHungResets = 0;
        _txHungSinceMs = 0;
        if (Slv3Protocol.MacIsZero(mac))
        {
            return false;
        }
        if (_portCycles > 0)
        {
            ServiceLog.Info($"[lianli-wireless] TX answered after port cycle ({_portCycles}), {_txRecoveries} reset(s) via RX");
        }
        else if (_txRecoveries > 0)
        {
            ServiceLog.Info($"[lianli-wireless] TX answered after {_txRecoveries} reset(s) via RX");
        }
        _txFails = 0;
        _txRecoveries = 0;
        _nextTxRecoveryMs = 0;
        ClearPortCycleEpisodeLocked();
        _txMissedProbes = 0;
        _txProbeWriteFailures = 0;
        if (!Slv3Protocol.MacIsZero(_masterMac) && !Slv3Protocol.MacEquals(_masterMac, mac))
        {
            ServiceLog.Warn($"[lianli-wireless] dongle master MAC {Convert.ToHexString(_masterMac)} -> {Convert.ToHexString(mac)} on channel {channel}");
        }
        _masterMac = mac;
        State.MasterMac = Convert.ToHexString(mac);
        State.TxFirmwareVersion = fw;
        State.Channel = channel;
        return true;
    }

    /// <summary>
    /// The per-poll pass (L-Connect RefreshList + SyncControlInfo): refresh the
    /// device list, reconcile every kept-bound chain against the fresh
    /// report, and re-send pending select/reboot commands. Returns false only when
    /// the link is down; a faulty dongle half is recovered in place.
    /// </summary>
    public bool PollTick()
    {
        _usbAioMac = ReadUsbAioMac();
        _usbAioPresent = ReadUsbAioPresent();
        RefreshLockSetting();
        EnsureOwnedLoaded();
        try
        {
            lock (_lock)
            {
                return RunPassLocked(PollLocked);
            }
        }
        finally
        {
            FlushOwned();
        }
    }

    /// <summary>
    /// The once-a-second pass: everything <see cref="PollTick"/> does, then
    /// L-Connect's SyncPwm (a bind/PWM frame only for a chain whose reported
    /// duty drifted from its target), QuerryMasterMac, SyncMasterClock, and
    /// the SaveCfg burst/throttle.
    /// </summary>
    public bool DriveTick()
    {
        var usbAioMac = ReadUsbAioMac();
        _usbAioMac = usbAioMac;
        _usbAioPresent = ReadUsbAioPresent();
        _usbAioWriting = ReadUsbAioWriting();
        ExpireSuspendLatch();
        // A held save still needs the lock state after its AIO dropped off the list.
        var usbAioLockDark = (_anyAioControlled || _anyAioBound || Volatile.Read(ref _saveHeld)) && ReadUsbAioLockDark();
        _usbAioLockDark = usbAioLockDark;
        if (usbAioMac is not null)
        {
            _lastUsbAioMac = usbAioMac;
        }
        else if (!usbAioLockDark)
        {
            _lastUsbAioMac = null;
        }
        RefreshLockSetting();
        var aio = _anyAioControlled || _anyAioBound;
        var aioSensors = aio ? ReadAioSensors() : default;
        var aioScreens = aio ? ReadAioScreens() : null;
        // The schedule cap reads settings, so it is resolved here for every bound AIO, never under the hub lock.
        var aioScaled = aio ? ScaleAios(BoundAioKeys(aioScreens), aioScreens) : null;
        var flexLcd = ReadFlexLcd();
        EnsureOwnedLoaded();
        try
        {
            return DriveLocked(aioSensors, aioScreens, aioScaled, flexLcd);
        }
        finally
        {
            FlushOwned();
        }
    }

    // BoundAioKeys, but gives up after wait when the hub lock is busy (null).
    private List<string>? BoundAioKeysWithin(IReadOnlyDictionary<string, Slv3AioScreen>? screens, TimeSpan wait)
    {
        if (!Monitor.TryEnter(_lock, wait))
        {
            return null;
        }
        try
        {
            return BoundAioKeys(screens);
        }
        finally
        {
            Monitor.Exit(_lock);
        }
    }

    // The AIOs SyncAioLocked drives: bound to us, with pump control or a saved screen.
    private List<string> BoundAioKeys(IReadOnlyDictionary<string, Slv3AioScreen>? screens)
    {
        lock (_lock)
        {
            return _lastFanRecords
                .Where(r => r.IsHydroShift && IsBoundToUsLocked(r))
                .Select(r => Convert.ToHexString(r.Mac))
                .Where(k => _aioControl.ContainsKey(k) || screens?.ContainsKey(k) == true)
                .ToList();
        }
    }

    /// <summary>The schedule-scaled screen brightness per bound AIO; one with no saved screen scales the default.</summary>
    internal Dictionary<string, int>? ScaleAios(IReadOnlyList<string> boundKeys, IReadOnlyDictionary<string, Slv3AioScreen>? screens)
    {
        if (ScheduleScale is not { } scale || boundKeys.Count == 0)
        {
            return null;
        }
        var scaled = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var key in boundKeys)
        {
            var slider = screens is not null && screens.TryGetValue(key, out var screen) ? screen.Brightness : Slv3AioScreen.Default.Brightness;
            scaled[key] = scale(key, slider);
        }
        return scaled;
    }

    private bool DriveLocked(Slv3AioSensors aioSensors, IReadOnlyDictionary<string, Slv3AioScreen>? aioScreens, IReadOnlyDictionary<string, int>? aioScaled, Slv3FlexLcdFrame? flexLcd)
    {
        lock (_lock)
        {
            return RunPassLocked(() =>
            {
                if (!PollLocked())
                {
                    return false;
                }
                if (_tx is not { IsOpen: true })
                {
                    return true;
                }
                SyncPwmLocked();
                SyncAioLocked(aioSensors, aioScreens, aioScaled);
                RefreshMasterMacLocked();
                SendClockHeartbeatLocked(SyncFlexLcdLocked(flexLcd, _nowMs()));
                RunSaveCfgScheduleLocked();
                return true;
            });
        }
    }

    // Caller holds _lock.
    private bool RunPassLocked(Func<bool> pass)
    {
        _pollSendsActive = true;
        _txStalledThisPoll = false;
        try
        {
            return pass();
        }
        finally
        {
            _pollSendsActive = false;
            _txStalledThisPoll = false;
        }
    }

    private bool PollLocked()
    {
        if (!IsConnected)
        {
            return false;
        }
        var nowMs = _nowMs();
        if ((_tx is not { IsOpen: true } || _rx is not { IsOpen: true }) && !RecoverHandlesLocked(nowMs))
        {
            Diag.OnReply(nowMs, default, 0, Slv3ReplyKind.NoHandle, 0);
            Diag.EndPoll(nowMs, gotList: false);
            // No RX answer is coming, so this time is blind, not unseen.
            _blindSinceMs ??= nowMs;
            return false;
        }
        if (_rx is not { IsOpen: true })
        {
            Diag.OnReply(nowMs, default, 0, Slv3ReplyKind.NoHandle, 0);
            AgeChainsLocked(nowMs);
            return true;
        }
        if (!RefreshDeviceListLocked())
        {
            return false;
        }

        // Pending commands keep their budgets while the TX is away instead of
        // spending them on sends that cannot go out.
        if (_tx is not { IsOpen: true })
        {
            return true;
        }
        ProcessDeferredUnbindsLocked(nowMs);
        ReconcileLocked();
        TrackOwnedLocked();
        ResolveSlotConflictsLocked();
        SyncControlLocked();
        return true;
    }

    private void EnsureOwnedLoaded()
    {
        if (_ownedLoaded)
        {
            return;
        }
        IReadOnlyDictionary<string, int>? saved = null;
        if (OwnedDevicesLoad is { } load)
        {
            try
            {
                saved = load();
            }
            catch (Exception ex)
            {
                // Not marked loaded, so the next poll retries and no save overwrites the persisted list.
                var nowMs = _nowMs();
                if (_ownedLoadFailures++ == 0 || ex.Message != _ownedLoadError || nowMs >= _nextOwnedLoadLogMs)
                {
                    ServiceLog.Warn($"[lianli-wireless] owned device list read failed ({_ownedLoadFailures}): {ex.Message}");
                    _ownedLoadError = ex.Message;
                    _nextOwnedLoadLogMs = nowMs + RecoveryBackoffFor(_ownedLoadFailures);
                }
                return;
            }
        }
        lock (_lock)
        {
            if (_ownedLoaded)
            {
                return;
            }
            if (saved is not null)
            {
                foreach (var (mac, slot) in saved)
                {
                    var key = mac.ToUpperInvariant();
                    if (!_userUnbound.Contains(key))
                    {
                        _owned.TryAdd(key, slot);
                    }
                }
            }
            _ownedLoaded = true;
            _ownedLoadFailures = 0;
            _ownedDirty |= saved is not null && _owned.Count != saved.Count;
        }
    }

    // The save lock spans snapshot and save, so a stale snapshot can never overwrite a newer one.
    private void FlushOwned()
    {
        lock (_ownedSaveLock)
        {
            Dictionary<string, int> snapshot;
            lock (_lock)
            {
                if (!_ownedDirty || !_ownedLoaded)
                {
                    return;
                }
                _ownedDirty = false;
                snapshot = new Dictionary<string, int>(_owned, StringComparer.Ordinal);
            }
            try
            {
                OwnedDevicesSave?.Invoke(snapshot);
            }
            catch (Exception ex)
            {
                lock (_lock)
                {
                    _ownedDirty = true;
                }
                ServiceLog.Warn($"[lianli-wireless] owned device list save failed: {ex.Message}");
            }
        }
    }

    // A listed chain seen bound to our master is ours, which also seeds the list on upgrade.
    private void TrackOwnedLocked()
    {
        foreach (var record in _lastFanRecords)
        {
            if (!IsBoundToUsLocked(record))
            {
                continue;
            }
            var key = Convert.ToHexString(record.Mac);
            if (_userUnbound.Contains(key) || (_intents.TryGetValue(key, out var intent) && intent.Unbinding))
            {
                continue;
            }
            if (_owned.TryGetValue(key, out var slot))
            {
                if (slot == record.RxType || SlotSharedLocked(record))
                {
                    _ownedSlotSightings.Remove(key);
                    continue;
                }
                if (!_knownChains.TryGetValue(key, out var chain) || chain.Poll != _devicePolls)
                {
                    _ownedSlotSightings.Remove(key);
                    continue;
                }
                var sameSlot = _ownedSlotSightings.TryGetValue(key, out var prior) && prior.Slot == record.RxType;
                if (sameSlot && chain.Poll <= prior.Poll)
                {
                    continue;
                }
                var seen = sameSlot ? prior.Count + 1 : 1;
                if (seen < ChainConfirmSightings)
                {
                    _ownedSlotSightings[key] = (record.RxType, seen, chain.Poll);
                    continue;
                }
                _ownedSlotSightings.Remove(key);
            }
            _owned[key] = record.RxType;
            _ownedDirty = true;
        }
    }

    // Two chains bound to us reporting one slot: the owned slot is kept until the conflict resolves.
    private bool SlotSharedLocked(Slv3DeviceRecord record)
    {
        foreach (var other in _lastFanRecords)
        {
            if (IsBoundToUsLocked(other) && other.RxType == record.RxType && !Slv3Protocol.MacEquals(other.Mac, record.Mac))
            {
                return true;
            }
        }
        return false;
    }

    // A live master is one heard in the last LiveMasterPolls answered polls; ours never counts. Manual Bind and Unbind consult it, and a pending unbind is dropped once one holds the fan.
    private bool IsLiveMasterLocked(byte[] master)
    {
        return !Slv3Protocol.MacIsZero(master) && !Slv3Protocol.MacEquals(master, _masterMac)
            && _liveMasters.TryGetValue(Convert.ToHexString(master, 0, Slv3Protocol.MacLength), out var poll)
            && _devicePolls - poll < LiveMasterPolls;
    }

    // L-Connect SyncControlInfo: with the lock on, every poll each chain this hub keeps bound (bind_to_master) whose
    // reported slot, channel or master differs from its target gets one bind frame at the pipe it reports.
    // With the lock off no chain is steered back; only an operation started here (manual Bind, Unbind, slot-conflict unbind, or a channel-only move of a chain already ours) is carried on.
    private void ReconcileLocked()
    {
        SettleUserOpsLocked();
        NoteWiredHandoversLocked();
        if (Slv3Protocol.MacIsZero(_masterMac))
        {
            return;
        }
        var merged = new Dictionary<string, Slv3DeviceRecord>(StringComparer.Ordinal);
        foreach (var record in _lastFanRecords)
        {
            if (!IsWiredOwned(Convert.ToHexString(record.Mac)) || (IsBoundToUsLocked(record) && !_userUnbound.Contains(Convert.ToHexString(record.Mac))) || IsReleasingLocked(Convert.ToHexString(record.Mac)) || IsManualBindingLocked(Convert.ToHexString(record.Mac)))
            {
                merged[Convert.ToHexString(record.Mac)] = record;
            }
        }
        foreach (var record in _pollRecords)
        {
            var key = Convert.ToHexString(record.Mac);
            if ((!IsWiredOwned(key) || (IsBoundToUsLocked(record) && !_userUnbound.Contains(key)) || IsReleasingLocked(key) || IsManualBindingLocked(key)) && (merged.ContainsKey(key) || _intents.ContainsKey(key) || _owned.ContainsKey(key)))
            {
                merged[key] = record;
            }
        }
        // Adoption is deterministic: owned chains first, then newcomers in the order the RX reported them.
        var adoptionOrder = new List<string>(merged.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sorted = new List<string>(merged.Keys);
        sorted.Sort(StringComparer.Ordinal);
        foreach (var key in sorted)
        {
            if (_owned.ContainsKey(key) && seen.Add(key))
            {
                adoptionOrder.Add(key);
            }
        }
        foreach (var record in _pollRecords)
        {
            var key = Convert.ToHexString(record.Mac);
            if (merged.ContainsKey(key) && seen.Add(key))
            {
                adoptionOrder.Add(key);
            }
        }
        foreach (var key in sorted)
        {
            if (seen.Add(key))
            {
                adoptionOrder.Add(key);
            }
        }
        foreach (var key in adoptionOrder)
        {
            if (!_intents.TryGetValue(key, out var existing))
            {
                AdoptLocked(key, merged[key], merged);
            }
            else if (_lockBound && existing.Unbinding && _owned.ContainsKey(key) && !_userUnbound.Contains(key))
            {
                // Locking back on turns this hub's own unbinds (slot conflict, adoption cap) on owned chains back into binds.
                _unboundHere.Remove(key);
                _intents[key] = new BindIntent(OwnedSlotOrUnusedLocked(key));
            }
        }

        // The send pass starts one chain further along each poll, so a slow TX cannot starve the later chains.
        var count = sorted.Count;
        var first = count == 0 ? 0 : _reconcileCursor++ % count;
        for (var i = 0; i < count; i++)
        {
            var key = sorted[(first + i) % count];
            if (!_intents.TryGetValue(key, out var intent))
            {
                continue;
            }
            var record = merged[key];
            if (intent.Unbinding)
            {
                ReconcileUnbindLocked(key, intent, record);
            }
            else
            {
                ReconcileBindLocked(key, intent, record);
            }
        }
    }

    // L-Connect adoption: with the lock on, a chain reporting our master is steered from its first sight and an
    // owned chain is steered whatever it reports. A chain this hub unbound that still reports our master is cleared again.
    private void AdoptLocked(string key, Slv3DeviceRecord record, Dictionary<string, Slv3DeviceRecord> merged)
    {
        var ours = Slv3Protocol.MacEquals(record.MasterMac, _masterMac);
        BindIntent intent;
        if (_userUnbound.Contains(key))
        {
            if (!ours)
            {
                return;
            }
            intent = new BindIntent(0) { Unbinding = true };
        }
        else if (_lockBound && _owned.ContainsKey(key))
        {
            _unboundHere.Remove(key);
            var reported = ours && ValidSlot(record.RxType) ? record.RxType : (byte)0;
            intent = new BindIntent(reported != 0 && (!SlotHeldByOtherLocked(reported, key, merged) || (_owned[key] == reported && !IntentAimedAtLocked(reported, key)))
                ? reported
                : OwnedSlotOrUnusedLocked(key));
        }
        else if (ours && _unboundHere.Contains(key))
        {
            intent = new BindIntent(0) { Unbinding = true };
        }
        else if (ours && _knownChains.ContainsKey(key))
        {
            if (!_lockBound)
            {
                if (!ValidSlot(record.RxType) || record.Channel == _channel)
                {
                    return;
                }
                intent = new BindIntent(record.RxType);
            }
            else if (AdoptionCapReachedLocked())
            {
                intent = new BindIntent(0) { Unbinding = true };
                _unboundHere.Add(key);
            }
            else
            {
                intent = new BindIntent(ValidSlot(record.RxType) && !SlotHeldByOtherLocked(record.RxType, key, merged)
                    ? record.RxType
                    : GetRxUnusedLocked());
            }
        }
        else
        {
            return;
        }
        _intents[key] = intent;
    }

    // A slot another chain is aimed at or reports on our master; merged also holds owned chains not yet listed.
    private bool SlotHeldByOtherLocked(byte slot, string key, Dictionary<string, Slv3DeviceRecord> merged)
    {
        if (RxClaimedLocked(slot, key))
        {
            return true;
        }
        foreach (var (otherKey, other) in merged)
        {
            if (otherKey != key && other.RxType == slot && IsBoundToUsLocked(other))
            {
                return true;
            }
        }
        return false;
    }

    private bool AdoptionCapReachedLocked()
    {
        var kept = 0;
        foreach (var intent in _intents.Values)
        {
            kept += intent.Unbinding ? 0 : 1;
        }
        return kept >= AdoptionCap;
    }

    private static bool ValidSlot(int slot) => Slv3Protocol.IsBoundSlot(slot);

    private static string ReportedRecord(Slv3DeviceRecord record) => $"{Convert.ToHexString(record.MasterMac)}/{record.RxType}/{record.Channel}";

    private void NoteHeardLocked(BindIntent intent) => intent.LastHeardEpoch = _stallEpoch;

    private static void ResetMismatchLocked(BindIntent intent)
    {
        intent.MismatchPolls = 0;
        intent.MismatchSinceMs = 0;
        intent.MismatchRecord = null;
        intent.DifferingStreak = 0;
        intent.MatchStreak = 0;
    }

    // The slot a chain last held when it is free, else L-Connect's GetRxUnused.
    private byte OwnedSlotOrUnusedLocked(string key)
    {
        if (_owned.TryGetValue(key, out var slot) && ValidSlot(slot) && !RxClaimedLocked((byte)slot, key))
        {
            return (byte)slot;
        }
        return GetRxUnusedLocked();
    }

    private void ReconcileUnbindLocked(string key, BindIntent intent, Slv3DeviceRecord record)
    {
        if (Slv3Protocol.MacIsZero(record.MasterMac) || IsLiveMasterLocked(record.MasterMac))
        {
            _intents.Remove(key);
            return;
        }
        SendBindFrameLocked(record, 0, unbind: true);
        NoteSendLocked(key, intent, "unbind", record);
    }

    private void ReconcileBindLocked(string key, BindIntent intent, Slv3DeviceRecord record)
    {
        if (!NeedsBind(intent, record))
        {
            // One matching poll does not end an in-progress window; a run of them does.
            if (_knownChains.TryGetValue(key, out var matched) && matched.Poll == _devicePolls && intent.MatchCountedPoll != _devicePolls)
            {
                intent.MatchCountedPoll = _devicePolls;
                NoteHeardLocked(intent);
                if (++intent.MatchStreak >= BindMismatchPollsBeforeSend)
                {
                    intent.MismatchPolls = 0;
                    intent.MismatchSinceMs = 0;
                    intent.MismatchRecord = null;
                    intent.DifferingStreak = 0;
                }
            }
            if (intent.Sends > 0 && !intent.Manual)
            {
                _bindSaveArmed = true;
            }
            if (intent.Sends > 0 || intent.Manual)
            {
                _bindingsUnsaved = true;
            }
            intent.Sends = 0;
            intent.NextSendMs = 0;
            intent.Confirmed = true;
            intent.GatedReported = null;
            intent.Manual = false;
            if (!_lockBound)
            {
                _intents.Remove(key);
            }
            return;
        }
        if (!intent.Manual)
        {
            if (!intent.Confirmed && intent.GatedReported is not null)
            {
                // A resend goes out only from a poll that heard the chain still reporting the record that passed the gate. A differing poll pauses it; a run of them as long as the gate's own sends the chain back through the gate.
                if (!_knownChains.TryGetValue(key, out var resendHeard) || resendHeard.Poll != _devicePolls || intent.CountedPoll == _devicePolls)
                {
                    return;
                }
                intent.CountedPoll = _devicePolls;
                if (ReportedRecord(record) != intent.GatedReported)
                {
                    if (++intent.DifferingStreak >= BindMismatchPollsBeforeSend)
                    {
                        intent.Confirmed = true;
                        intent.GatedReported = null;
                        ResetMismatchLocked(intent);
                    }
                    return;
                }
                intent.DifferingStreak = 0;
            }
            if (intent.Confirmed)
            {
                // A busy or missed poll leaves the last record in place and the poll counter unmoved, so a poll counts once and only when the chain was heard in it.
                if (!_knownChains.TryGetValue(key, out var heard) || heard.Poll != _devicePolls || intent.CountedPoll == _devicePolls)
                {
                    return;
                }
                if (!RecordPlausibleLocked(record))
                {
                    NoteImplausibleRecordLocked(key, record);
                }
                intent.CountedPoll = _devicePolls;
                intent.MatchStreak = 0;
                if (intent.MismatchRecord is not null && intent.LastHeardEpoch != _stallEpoch)
                {
                    ResetMismatchLocked(intent);
                }
                NoteHeardLocked(intent);
                // A chain stuck on a garbled pipe repeats one record, a misread differs each poll. The earliest sighting of the repeated record keeps its start time, a lone odd poll does not restart it, and a different record only replaces it after it has differed for a run of polls.
                var reported = ReportedRecord(record);
                if (intent.MismatchRecord is null)
                {
                    intent.MismatchRecord = reported;
                    intent.MismatchPolls = 1;
                    intent.MismatchSinceMs = _nowMs();
                }
                else if (reported == intent.MismatchRecord)
                {
                    intent.MismatchPolls++;
                    intent.DifferingStreak = 0;
                }
                else if (++intent.DifferingStreak >= BindMismatchPollsBeforeSend)
                {
                    intent.MismatchRecord = reported;
                    intent.MismatchPolls = 1;
                    intent.MismatchSinceMs = _nowMs();
                    intent.DifferingStreak = 0;
                }
                // The send uses this poll's record, so only a poll that reported the repeated record may send.
                if (reported != intent.MismatchRecord)
                {
                    return;
                }
                // A factory-reset record (no master, no slot or a bind slot, our channel) is unambiguous and skips the window.
                var cleanReset = Slv3Protocol.MacIsZero(record.MasterMac) && (record.RxType == 0 || ValidSlot(record.RxType)) && record.Channel == _channel;
                if (intent.MismatchPolls < BindMismatchPollsBeforeSend || (!cleanReset && _nowMs() - intent.MismatchSinceMs < BindMismatchWindowMs))
                {
                    return;
                }
            }
            if (_nowMs() < intent.NextSendMs)
            {
                return;
            }
        }
        if (intent.Manual && IsWiredOwned(key))
        {
            if (_nowMs() - intent.StartedMs >= PendingOpTimeoutMs)
            {
                _intents.Remove(key);
                _rebindGaveUp.Add(key);
                ServiceLog.Warn($"[lianli-wireless] bind of {key} not confirmed, giving up (the USB-connected unit never took our master)");
                return;
            }
            if (_nowMs() < intent.NextSendMs)
            {
                return;
            }
            intent.NextSendMs = _nowMs() + WiredBindResendMs;
        }
        // Unlocked, only a manual Bind or a channel-only move of a chain already ours is carried on, never against a live foreign master.
        if (!_lockBound && (IsLiveMasterLocked(record.MasterMac)
            || !(intent.Manual || (IsBoundToUsLocked(record) && record.RxType == intent.TargetRx))))
        {
            _intents.Remove(key);
            return;
        }
        if (!ValidSlot(intent.TargetRx))
        {
            intent.TargetRx = OwnedSlotOrUnusedLocked(key);
        }
        if (!ValidSlot(intent.TargetRx))
        {
            if (!intent.NoSlotLogged)
            {
                intent.NoSlotLogged = true;
                ServiceLog.Warn($"[lianli-wireless] no free slot to bind {key}");
            }
            return;
        }
        intent.NoSlotLogged = false;
        SendBindFrameLocked(record, intent.TargetRx, unbind: false);
        NoteSendLocked(key, intent, "bind", record);
        if (!intent.Manual)
        {
            intent.GatedReported ??= ReportedRecord(record);
        }
        intent.Confirmed = false;
        intent.MismatchPolls = 0;
        intent.MismatchRecord = null;
        intent.DifferingStreak = 0;
        if (!intent.Manual && intent.Sends >= BindBurstSends)
        {
            intent.NextSendMs = _nowMs() + Math.Min(BindResendBackoffMs << Math.Min(intent.Sends - BindBurstSends, 4), BindResendBackoffMaxMs);
        }
    }

    // A record field outside what the protocol can hold marks a likely misread, not a move: slot 0 or a bind slot, a channel the dongle can be set to, and our master, no master, or one heard live.
    private bool RecordPlausibleLocked(Slv3DeviceRecord record) =>
        (record.RxType == 0 || ValidSlot(record.RxType))
        && record.Channel >= 1 && record.Channel <= Slv3Protocol.MaxChannel
        && (Slv3Protocol.MacIsZero(record.MasterMac) || Slv3Protocol.MacEquals(record.MasterMac, _masterMac) || IsLiveMasterLocked(record.MasterMac));

    private void NoteImplausibleRecordLocked(string key, Slv3DeviceRecord record)
    {
        var now = _nowMs();
        if (now < _nextImplausibleRecordLogMs)
        {
            return;
        }
        _nextImplausibleRecordLogMs = now + ImplausibleRecordLogIntervalMs;
        ServiceLog.Info($"[lianli-wireless] implausible record for {key}, bound only if it repeats for the whole window: master {Convert.ToHexString(record.MasterMac)} slot {record.RxType} ch {record.Channel}");
    }

    private bool NeedsBind(BindIntent intent, Slv3DeviceRecord record) =>
        intent.TargetRx != record.RxType || _channel != record.Channel
        || !Slv3Protocol.MacEquals(record.MasterMac, _masterMac);

    // Frames repeat every poll until the chain echoes the target, so the first send and then every SendLogInterval-th are logged.
    private static void NoteSendLocked(string key, BindIntent intent, string what, Slv3DeviceRecord record)
    {
        if (intent.Sends++ % SendLogInterval == 0)
        {
            ServiceLog.Info($"[lianli-wireless] {what} {key} to slot {intent.TargetRx} (send {intent.Sends}), reports master {Convert.ToHexString(record.MasterMac)} slot {record.RxType} ch {record.Channel}");
        }
    }

    // L-Connect RX-slot conflict: a chain reporting a slot that another chain of ours reports too, for more than
    // SlotConflictLimit consecutive polls. Unbinds it as L-Connect does; off while the lock is on.
    private void ResolveSlotConflictsLocked()
    {
        if (_lockBound)
        {
            _conflictCounts.Clear();
            return;
        }
        if (_devicePolls == _conflictPoll)
        {
            return;
        }
        _conflictPoll = _devicePolls;
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        (string Key, byte Slot)? loser = null;
        foreach (var record in _pollRecords)
        {
            var key = Convert.ToHexString(record.Mac);
            seenKeys.Add(key);
            if ((_intents.TryGetValue(key, out var intent) && intent.Unbinding) || !ValidSlot(record.RxType)
                || !Slv3Protocol.MacEquals(record.MasterMac, _masterMac)
                || !_knownChains.TryGetValue(key, out var chain) || chain.Poll != _devicePolls
                || !SlotSharedWithLiveChainLocked(record))
            {
                _conflictCounts.Remove(key);
                continue;
            }
            var count = _conflictCounts.GetValueOrDefault(key) + 1;
            _conflictCounts[key] = count;
            if (count > SlotConflictLimit && loser is null)
            {
                loser = (key, record.RxType);
            }
        }
        foreach (var key in new List<string>(_conflictCounts.Keys))
        {
            if (!seenKeys.Contains(key))
            {
                _conflictCounts.Remove(key);
            }
        }
        if (loser is { } lost)
        {
            _conflictCounts.Remove(lost.Key);
            _intents[lost.Key] = new BindIntent(0) { Unbinding = true };
            _unboundHere.Add(lost.Key);
            ServiceLog.Info($"[lianli-wireless] slot {lost.Slot} reported by two chains, unbinding {lost.Key}");
        }
    }

    private bool SlotSharedWithLiveChainLocked(Slv3DeviceRecord record)
    {
        foreach (var other in _lastFanRecords)
        {
            if (Slv3Protocol.MacEquals(other.MasterMac, _masterMac) && other.RxType == record.RxType
                && !Slv3Protocol.MacEquals(other.Mac, record.Mac)
                && !(_intents.TryGetValue(Convert.ToHexString(other.Mac), out var rival) && rival.Unbinding))
            {
                return true;
            }
        }
        return false;
    }

    // L-Connect GetRxUnused: searches upward from the highest slot held, wraps to the lowest, and returns byte.MaxValue when none is free.
    private byte GetRxUnusedLocked()
    {
        byte start = 1;
        foreach (var record in _lastFanRecords)
        {
            if (IsBoundToUsLocked(record) && record.RxType > start)
            {
                start = record.RxType;
            }
        }
        foreach (var key in _intents.Keys)
        {
            if (TryGetRecordByKeyLocked(key, out var record) && Slv3Protocol.MacEquals(record.MasterMac, _masterMac) && record.RxType > start)
            {
                start = record.RxType;
            }
        }
        for (var slot = start; slot <= Slv3Protocol.MaxSlot; slot++)
        {
            if (!RxClaimedLocked((byte)slot, null))
            {
                return (byte)slot;
            }
        }
        for (var slot = Slv3Protocol.MinSlot; slot <= Slv3Protocol.MaxSlot; slot++)
        {
            if (!RxClaimedLocked((byte)slot, null))
            {
                return (byte)slot;
            }
        }
        return byte.MaxValue;
    }

    // A slot another chain is aimed at or a listed chain reports on our master, other than <paramref name="except"/>.
    private bool RxClaimedLocked(byte slot, string? except)
    {
        foreach (var record in _lastFanRecords)
        {
            if (record.RxType == slot && IsBoundToUsLocked(record) && Convert.ToHexString(record.Mac) != except)
            {
                return true;
            }
        }
        return IntentAimedAtLocked(slot, except);
    }

    private bool IntentAimedAtLocked(byte slot, string? except)
    {
        foreach (var (key, intent) in _intents)
        {
            if (key != except && intent.TargetRx == slot)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>One-line receiver record of a chain for diagnostics: slot, channel, master, type, list flags, last reported idx and time since its last echo.</summary>
    internal string DescribeChain(string macHex)
    {
        var (reported, sinceEchoMs) = DeviceWatch.Peek(macHex, _nowMs());
        lock (_lock)
        {
            return TryGetRecordByKeyLocked(macHex, out var r)
                ? $"rx={r.RxType} ch={r.Channel} master={Convert.ToHexString(r.MasterMac)} devType={r.DevType} flags={r.Flags:X} theme={r.WirelessThemeSwitch:X} rfVer={r.RfVersion} idx={reported} sinceEchoMs={sinceEchoMs}"
                : $"not listed idx={reported} sinceEchoMs={sinceEchoMs}";
        }
    }

    private bool TryGetRecordByKeyLocked(string key, out Slv3DeviceRecord record)
    {
        if (_knownChains.TryGetValue(key, out var chain))
        {
            record = chain.Record;
            return true;
        }
        foreach (var r in _pollRecords)
        {
            if (Convert.ToHexString(r.Mac) == key)
            {
                record = r;
                return true;
            }
        }
        record = default;
        return false;
    }

    // Re-send every pending sequenced command, and a SaveCfg for a few seconds after a user Bind.
    // L-Connect does this on every loop pass until the device list echoes the result.
    private void SyncControlLocked()
    {
        List<string>? done = null;
        List<(string Key, Slv3PendingCommand Cmd)>? ticked = null;
        foreach (var (key, cmd) in _pendingCommands)
        {
            var found = TryFindRecordLocked(cmd.Mac, out var record);
            // Theme frames only ever go to a chain that is still ours.
            if ((found && record.CmdSeq == cmd.TargetSeq) || cmd.SendsRemaining <= 0
                || (found && cmd.RfCmd is Slv3Protocol.RfSendColors or Slv3Protocol.RfSwitchWirelessTheme && !IsBoundToUsLocked(record)))
            {
                (done ??= new List<string>()).Add(key);
                continue;
            }
            if (found)
            {
                SendSequencedCommandLocked(record, cmd.RfCmd, cmd.TargetSeq, cmd.Arg, cmd.Data);
            }
            // A chain that dropped out of the list still spends its budget, so a
            // stale command cannot outlive the chain and fire on its return.
            (ticked ??= new List<(string, Slv3PendingCommand)>()).Add((key, cmd with { SendsRemaining = cmd.SendsRemaining - 1 }));
        }
        if (ticked is not null)
        {
            foreach (var (key, cmd) in ticked)
            {
                _pendingCommands[key] = cmd;
            }
        }
        if (done is not null)
        {
            foreach (var key in done)
            {
                _pendingCommands.Remove(key);
            }
        }

        if (_lastBindMs is { } bound && _nowMs() - bound < PostBindSaveCfgMs)
        {
            SaveCfgOrHoldLocked("manual");
        }
    }

    // L-Connect SyncPwm: for every chain bound to us that reports fans, send
    // the bind/PWM frame only when a port's reported duty byte is more than
    // PwmDriftThreshold from its target. The chain echoes the tuple it was
    // last given, so a changed target converges after one frame and a settled
    // chain gets nothing. A chain still being bound or unbound is left to the
    // control pass. L-Connect skips a chain that enumerates no fans; here such
    // a chain is still driven once the user sets a port duty on it (the cooling
    // provider exposes its ports), and left alone otherwise. A chain nothing has set
    // yet is left at the duty it runs (UnsetPwmLocked).
    // A Strimer has no fan ports at all and is never re-bound from here. A HydroShift II
    // is synced only for its radiator fans, and only after Nexus drove one.
    private void SyncPwmLocked()
    {
        foreach (var record in _lastFanRecords)
        {
            var key = Convert.ToHexString(record.Mac);
            if (!IsBoundToUsLocked(record) || record.IsStrimer)
            {
                // Another controller can change its duty, so what it ran under us no longer counts.
                _pwmEchoes.Remove(key);
                continue;
            }
            NotePwmEchoLocked(key, record);
            if (_intents.TryGetValue(key, out var intent) && (intent.Unbinding || NeedsBind(intent, record)))
            {
                continue;
            }
            var targets = DutyTargetsLocked(record.Mac);
            var manual = record.IsHydroShift ? HasRadiatorFanTarget(targets, record.FanCount) : HasManualTarget(targets);
            if (record.IsHydroShift)
            {
                // Only radiator fans Nexus drove (or is handing back) get a tuple; an untouched AIO is left alone.
                if (manual)
                {
                    _hydroShiftFansDriven.Add(key);
                }
                else if (!_hydroShiftFansDriven.Contains(key))
                {
                    continue;
                }
            }
            else if (!manual && !_releasedPorts.ContainsKey(key) && HoldsDuty(SteadyPwmLocked(key, record), record.FanCount))
            {
                // Nothing has set this chain yet and it runs a duty of its own: a follow byte could stop it, so it is left as it runs.
                continue;
            }
            if (record.FanCount <= 0 && !manual)
            {
                continue;
            }
            var pwm = PwmTupleLocked(record);
            if (!Slv3Protocol.NeedSyncPwm(ReportedForSync(record, pwm), pwm))
            {
                _unconfirmedPwm.Remove(key);
                _hydroShiftFanSends.Remove(key);
                if (record.IsHydroShift && !manual && State.MotherboardPwmPercent is > 0)
                {
                    _hydroShiftFansDriven.Remove(key);
                }
                continue;
            }
            var confirmable = _blindSinceMs is null && _knownChains.TryGetValue(key, out var chain) && chain.Poll == _devicePolls;
            if (record.IsHydroShift && !_stopFlush && !HydroShiftFanSendDue(key, pwm, confirmable))
            {
                continue;
            }
            if (confirmable)
            {
                _unconfirmedPwm.Remove(key);
            }
            else
            {
                var nowMs = _nowMs();
                if (!_stopFlush && _unconfirmedPwm.TryGetValue(key, out var sent) && sent.Pwm.AsSpan().SequenceEqual(pwm)
                    && nowMs - sent.SentMs < UnconfirmedPwmResendMs)
                {
                    continue;
                }
                _unconfirmedPwm[key] = (pwm, nowMs);
            }
            SendBindFrameLocked(record, record.RxType, unbind: false);
        }
    }

    // lian-li-linux control_wireless: while Nexus drives an AIO's pump or holds
    // screen settings for it, the switch to RF params is re-sent until the AIO
    // echoes its cmdSeq, and the param block (pump timer plus LCD settings and
    // readings) goes out every DriveTick. The block always carries a pump timer,
    // so a screen-only AIO gets the default pump speed.
    private void SyncAioLocked(Slv3AioSensors sensors, IReadOnlyDictionary<string, Slv3AioScreen>? screens, IReadOnlyDictionary<string, int>? scaled)
    {
        if (_aioControl.Count == 0 && (screens is null || screens.Count == 0) && _aioForcedDark.Count == 0)
        {
            UpdateSaveHoldLocked();
            return;
        }
        HashSet<string>? bound = null;
        foreach (var record in _lastFanRecords)
        {
            if (!record.IsHydroShift)
            {
                continue;
            }
            var key = Convert.ToHexString(record.Mac);
            if (!IsBoundToUsLocked(record))
            {
                // The AIO's mode after an unbind is unknown, so a rebind sends the switch again.
                if (_aioControl.TryGetValue(key, out var unbound))
                {
                    unbound.Switched = false;
                    unbound.SwitchSeq = 0;
                }
                continue;
            }
            (bound ??= new HashSet<string>(StringComparer.Ordinal)).Add(key);
            Slv3AioScreen screen = default;
            var screenSet = screens is not null && screens.TryGetValue(key, out screen);
            // One still dark is driven on until its brightness is back, even with nothing left to hold.
            var owesLevel = _aioForcedDark.Contains(key);
            if (!_aioControl.TryGetValue(key, out var control))
            {
                if (!screenSet && !owesLevel)
                {
                    continue;
                }
                control = new Slv3AioControl();
                _aioControl[key] = control;
                _anyAioControlled = true;
                ServiceLog.Info($"[lianli-wireless] HydroShift II {key} screen held by Nexus");
            }
            else if (control.Percent is null && !screenSet && !owesLevel)
            {
                _aioControl.Remove(key);
                _anyAioControlled = _aioControl.Count > 0;
                continue;
            }
            if (!control.Switched)
            {
                if (control.SwitchSeq != 0 && record.CmdSeq == control.SwitchSeq)
                {
                    control.Switched = true;
                    ServiceLog.Info($"[lianli-wireless] HydroShift II {key} acknowledged RF control (seq {control.SwitchSeq})");
                    RaiseAioSwitched(key);
                }
                else if (!_pendingCommands.ContainsKey(key))
                {
                    control.SwitchSeq = QueueSequencedCommandLocked(record, Slv3Protocol.RfAioSwitchWireless) ?? 0;
                }
            }
            var rpm = control.Percent is int percent
                ? Slv3Protocol.HydroShiftPumpRpm(percent, record.DevType)
                : Slv3Protocol.HydroShiftDefaultPumpRpm;
            var shown = screenSet ? screen : Slv3AioScreen.Default;
            // With the AIO's USB cable connected and Nexus widgets on, the streamed panel owns the
            // glass and the panel record's own setting is the only one that applies; follow the
            // panel's lock-dark state so the RF fallback after USB goes idle stays dark too.
            var panelOwnsGlass = UsbPanelOwnsGlass(key, shown.NexusWidgets);
            var sleeping = panelOwnsGlass
                ? _usbAioLockDark
                : _lockSleep is not null && _lockSleep.IsSleeping(key, () => shown.SleepWhenLocked);
            // One screen can carry two schedule keys (this one and its streamed panel's); the panel's applies while it owns the glass.
            var level = !panelOwnsGlass && scaled is not null && scaled.TryGetValue(key, out var capped) ? (byte)capped : shown.Brightness;
            var seen = _aioLockSlept.ContainsKey(key);
            var brightness = _suspendZeroAioBrightness
                ? (byte)0
                : AioLockBrightness(key, level, sleeping, instantDrop: panelOwnsGlass);
            shown = shown with { Brightness = brightness };
            if (brightness < level)
            {
                // Not held means the last pass sent every screen its real level, so this save cannot store a dark one.
                if (_bindingsUnsaved && seen && !_saveHeld && _aioForcedDark.Count == 0
                    && SendSaveCfgLocked("before-dark"))
                {
                    RetireCarriedBindSaveLocked();
                }
                _aioForcedDark.Add(key);
            }
            var block = Slv3Protocol.BuildAioParamBlock(
                sensors, Slv3Protocol.HydroShiftPumpTimer(rpm, record.DevType),
                shown,
                RadiatorFanRpm(record));
            var payload = Slv3Protocol.BuildAioParams(record.Mac, _masterMac, record.RxType, record.Channel, BindOrdinalLocked(record.Mac), block);
            if (SendRfPayloadLocked(record.Channel, record.RxType, payload) && brightness >= level)
            {
                _aioForcedDark.Remove(key);
            }
        }
        ExpireUnreachedDarkLocked(bound);
        UpdateSaveHoldLocked();
        // A screen that left (unbound, unplugged, expired) forgets its lock state, so the next sight of
        // it counts as a first sight and goes straight to the state, not along a stale ramp.
        if (_aioLockSlept.Count > 0)
        {
            foreach (var gone in _aioLockSlept.Keys.Where(k => bound is null || !bound.Contains(k)).ToList())
            {
                _aioLockSlept.Remove(gone);
                _aioFades.Remove(gone);
            }
        }
        // A released pump on an AIO that is no longer bound here has nothing left to hold.
        List<string>? released = null;
        foreach (var (key, control) in _aioControl)
        {
            if (control.Percent is null && (bound is null || !bound.Contains(key)))
            {
                (released ??= new List<string>()).Add(key);
            }
        }
        if (released is not null)
        {
            foreach (var key in released)
            {
                _aioControl.Remove(key);
            }
            _anyAioControlled = _aioControl.Count > 0;
        }
    }

    // The lock fade for the screen's brightness byte. It rides the param block that already goes out
    // every drive tick, so the ramp has exactly as many steps as ticks land inside it and adds no
    // send. Guarded by _lock, like the rest of SyncAioLocked.
    private readonly Dictionary<string, bool> _aioLockSlept = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LcdFade> _aioFades = new(StringComparer.Ordinal);

    private byte AioLockBrightness(string key, byte user, bool sleeping, bool instantDrop = false)
    {
        var now = _nowMs();
        if (instantDrop && sleeping)
        {
            // USB panel runs its own visual fade on the glass; drop RF fallback brightness to 0 at once
            // and keep sending 0 each tick while locked so a lost packet or fast suspend never leaves it lit.
            _aioLockSlept[key] = true;
            _aioFades.Remove(key);
            return 0;
        }
        if (!_aioLockSlept.TryGetValue(key, out var was))
        {
            // First sight of this screen (it came up mid-lock): go straight to the state, no ramp.
            _aioLockSlept[key] = sleeping;
            return sleeping ? (byte)0 : user;
        }
        if (sleeping != was)
        {
            _aioLockSlept[key] = sleeping;
            // From the level the screen shows now, or the step a ramp in flight is on, to the other
            // end. The level it comes back to is the user's setting, which nothing here changes.
            var from = _aioFades.TryGetValue(key, out var running) ? running.LevelAt(now) : was ? 0 : user;
            var to = sleeping ? 0 : user;
            if (from == to)
            {
                _aioFades.Remove(key);
            }
            else
            {
                _aioFades[key] = new LcdFade(from, to, sleeping ? SleepBlackoutCoordinator.LockFadeDuration : SleepBlackoutCoordinator.UnlockFadeDuration, now);
            }
        }
        if (_aioFades.TryGetValue(key, out var fade))
        {
            var level = fade.LevelAt(now);
            if (fade.IsDoneAt(now))
            {
                _aioFades.Remove(key);
            }
            return (byte)level;
        }
        return sleeping ? (byte)0 : user;
    }

    // A forced-dark AIO that left the list or our binding still has the 0 in RAM and may hear a broadcast save,
    // so it keeps the hold until it is sent its level again, or until DarkUnreachedMaxPasses after the dark ended.
    private void ExpireUnreachedDarkLocked(HashSet<string>? bound)
    {
        if (_aioForcedDark.Count == 0)
        {
            _aioDarkUnreached.Clear();
            return;
        }
        // Reads the lock itself: asking _lockSleep would record this AIO's decision for the whole lock.
        var stillDark = _suspendZeroAioBrightness || _usbAioLockDark || _lockState?.IsLocked == true;
        foreach (var key in _aioForcedDark.ToList())
        {
            if (bound is not null && bound.Contains(key))
            {
                _aioDarkUnreached.Remove(key);
                continue;
            }
            if (stillDark)
            {
                continue;
            }
            var passes = _aioDarkUnreached.GetValueOrDefault(key) + 1;
            if (passes < DarkUnreachedMaxPasses)
            {
                _aioDarkUnreached[key] = passes;
                continue;
            }
            _aioDarkUnreached.Remove(key);
            _aioForcedDark.Remove(key);
            ServiceLog.Warn($"[lianli-wireless] HydroShift II {key} not reachable for {passes} passes after its screen was forced dark, SaveCfg no longer held for it");
        }
    }

    private bool UsbPanelOwnsGlass(string key, bool nexusWidgets)
    {
        if (!nexusWidgets)
        {
            return false;
        }
        var mac = _usbAioMac ?? (_usbAioLockDark ? _lastUsbAioMac : null);
        return string.Equals(mac, key, StringComparison.OrdinalIgnoreCase);
    }

    private void RefreshLockSetting()
    {
        if (_lockRead is not { } read)
        {
            return;
        }
        try
        {
            var version = Volatile.Read(ref _lockVersion);
            var on = read();
            lock (_lockSettingGate)
            {
                if (version == _lockVersion)
                {
                    _lockBound = on;
                    State.LockBoundDevices = on;
                }
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[lianli-wireless] lock setting read failed: {ex.Message}");
        }
    }

    private string? ReadUsbAioMac()
    {
        try
        {
            return UsbAioMac?.Invoke();
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[lianli-wireless] USB AIO lookup failed: {ex.Message}");
            return null;
        }
    }

    private bool ReadUsbAioWriting()
    {
        try
        {
            return UsbAioWriting?.Invoke() ?? false;
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[lianli-wireless] USB AIO busy check failed: {ex.Message}");
            return true;
        }
    }

    private bool ReadUsbAioPresent()
    {
        try
        {
            return UsbAioPresent?.Invoke() == true;
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[lianli-wireless] USB AIO presence check failed: {ex.Message}");
            return false;
        }
    }

    private bool ReadUsbAioLockDark()
    {
        try
        {
            return UsbAioLockDark?.Invoke() == true;
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[lianli-wireless] USB AIO lock state check failed: {ex.Message}");
            return false;
        }
    }

    // The last good read stands in for a failed one, so a failure neither drops a held screen nor sends it the defaults.
    private volatile IReadOnlyDictionary<string, Slv3AioScreen>? _lastAioScreens;

    private IReadOnlyDictionary<string, Slv3AioScreen>? ReadAioScreens()
    {
        try
        {
            var screens = AioScreens?.Invoke();
            _lastAioScreens = screens;
            return screens;
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[lianli-wireless] AIO screen settings read failed: {ex.Message}");
            return _lastAioScreens;
        }
    }

    // Average of the HydroShift II's spinning fan ports; its pump has its own slot.
    private static int RadiatorFanRpm(Slv3DeviceRecord record)
    {
        var sum = 0;
        var spinning = 0;
        for (var port = 0; port < Slv3Protocol.HydroShiftPumpPort && port < record.Rpm.Length; port++)
        {
            if (record.Rpm[port] <= 0) continue;
            sum += record.Rpm[port];
            spinning++;
        }
        return spinning == 0 ? 0 : sum / spinning;
    }

    private Slv3AioSensors ReadAioSensors()
    {
        try
        {
            return AioSensors?.Invoke() ?? default;
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[lianli-wireless] AIO sensor read failed: {ex.Message}");
            return default;
        }
    }

    private static bool HasRadiatorFanTarget(int?[] targets, int fanCount)
    {
        for (var port = 0; port < Math.Min(fanCount, Slv3Protocol.HydroShiftPumpPort); port++)
        {
            if (targets[port] is not null)
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasManualTarget(int?[] targets)
    {
        foreach (var target in targets)
        {
            if (target is not null)
            {
                return true;
            }
        }
        return false;
    }

    // L-Connect QuerryMasterMac once a second: refreshes the master identity,
    // RF timer and TX firmware version. A missed reply keeps the last known
    // values and the link; a run of silent probes closes the TX for the reopen
    // path. Any reply proves the TX alive, even without a master MAC.
    private void RefreshMasterMacLocked()
    {
        if (_tx is not { IsOpen: true })
        {
            return;
        }
        TryGetMacOnChannelLocked(_channel, out var probe);
        if (probe == TxProbe.Answered)
        {
            _txMissedProbes = 0;
            _txProbeWriteFailures = 0;
            return;
        }
        if (probe == TxProbe.WriteFailed)
        {
            _txProbeWriteFailures++;
        }
        if (++_txMissedProbes < TxMissedProbesBeforeReopen)
        {
            return;
        }
        ServiceLog.Warn($"[lianli-wireless] TX missed {_txMissedProbes} GetMac probes in a row ({_txProbeWriteFailures} failed writes), reopening it");
        _txMissedProbes = 0;
        _txProbeWriteFailures = 0;
        try { _tx.Dispose(); } catch { /* best effort */ }
        _tx = null;
    }

    private void NoteConfigChangedLocked()
    {
        var now = _nowMs();
        _lastConfigChangeMs = now;
        if (_saveCfgDueMs == 0)
        {
            _saveCfgDueMs = now + SaveCfgDelayMs;
        }
    }

    // L-Connect CheckSaveConfig plus the debounced save. A closed TX defers a due save until it reopens.
    private void RunSaveCfgScheduleLocked()
    {
        if (_tx is null || SaveCfgHeldLocked())
        {
            return;
        }
        if (_pendingHeldSave is { } held)
        {
            _pendingHeldSave = null;
            _saveCfgDueMs = 0;
            if (!SendSaveCfgLocked(held))
            {
                _pendingHeldSave = held;
            }
            else
            {
                RetireCarriedBindSaveLocked();
            }
            return;
        }
        var now = _nowMs();
        if (_periodicBaseMs == 0)
        {
            _periodicBaseMs = now;
            _lastSaveMs = now;
        }
        var periodic = (!_firstPeriodicSaveDone && now - _periodicBaseMs > PeriodicFirstSaveMs) || now - _lastSaveMs > PeriodicSaveMs;
        if (periodic && now - _lastConfigChangeMs > PeriodicEffectQuietMs)
        {
            _firstPeriodicSaveDone = true;
            _saveCfgDueMs = 0;
            SendSaveCfgLocked("periodic");
            return;
        }
        RunBindSaveLocked(now);
        if (_saveCfgDueMs == 0 || now < _saveCfgDueMs)
        {
            return;
        }
        if (now - _lastConfigChangeMs < SaveCfgQuietMs)
        {
            _saveCfgDueMs = now + SaveCfgDelayMs;
            return;
        }
        _saveCfgDueMs = 0;
        SendSaveCfgLocked("config-change");
    }

    // A save that just went out carried the settled bindings; a bind-save would only repeat it.
    private void RetireCarriedBindSaveLocked()
    {
        if (_bindSaveArmed && AllOwnedStableLocked())
        {
            _bindSaveArmed = false;
            _bindSaveStablePolls = 0;
        }
    }

    private void UpdateSaveHoldLocked()
    {
        var forced = _aioForcedDark.Count > 0;
        _saveHeld = forced || _forcedDarkLastPass;
        _forcedDarkLastPass = forced;
        if (_saveHeld && _bindingsUnsaved)
        {
            _pendingHeldSave ??= "bind";
        }
    }

    // Sends now, or leaves the save pending for the schedule while held.
    private bool SaveCfgOrHoldLocked(string reason)
    {
        if (SaveCfgHeldLocked())
        {
            _pendingHeldSave ??= reason;
            return false;
        }
        return SendSaveCfgLocked(reason);
    }

    // A held save stays due (periodic, config-change, bind-save, or a pending direct save) and goes out on the pass after every screen is back at its level.
    private bool SaveCfgHeldLocked()
    {
        if (!_saveHeld)
        {
            _saveHoldLogged = false;
            return false;
        }
        if (!_saveHoldLogged)
        {
            _saveHoldLogged = true;
            ServiceLog.Info("[lianli-wireless] SaveCfg held while a HydroShift II screen is forced dark");
        }
        return true;
    }

    private void RunBindSaveLocked(long now)
    {
        if (!_bindSaveArmed)
        {
            return;
        }
        if (_bindSaveEvalPoll != _devicePolls)
        {
            _bindSaveEvalPoll = _devicePolls;
            _bindSaveStablePolls = AllOwnedStableLocked() ? _bindSaveStablePolls + 1 : 0;
        }
        // An upload between its header and its last data pass must not be split by a save.
        if (_bindSaveStablePolls < BindSaveStablePolls
            || _uploadsInFlight > 0
            || now < _bindSaveRetryAtMs
            || (_lastSaveSentMs is { } last && now - last < BindSaveMinIntervalMs))
        {
            return;
        }
        while (_bindSaveTimesMs.Count > 0 && now - _bindSaveTimesMs.Peek() >= BindSaveWindowMs)
        {
            _bindSaveTimesMs.Dequeue();
        }
        if (_bindSaveTimesMs.Count >= BindSaveMaxPerWindow)
        {
            if (!_bindSaveCapLogged)
            {
                _bindSaveCapLogged = true;
                ServiceLog.Info("[lianli-wireless] bind-save deferred, hourly cap reached");
            }
            return;
        }
        if (!SendSaveCfgLocked("bind-save"))
        {
            _bindSaveRetryAtMs = now + BindSaveRetryMs;
            return;
        }
        _bindSaveCapLogged = false;
        _bindSaveArmed = false;
        _bindSaveStablePolls = 0;
        _saveCfgDueMs = 0;
        _bindSaveTimesMs.Enqueue(now);
    }

    // Every owned chain in the list was heard this poll bound to our master at its target slot and channel,
    // none has a bind or unbind in flight, and no chain's binding changed (or was misread) this poll.
    private bool AllOwnedStableLocked()
    {
        if (_devicePolls - _lastBindingChangePoll < 1)
        {
            return false;
        }
        foreach (var intent in _intents.Values)
        {
            if (intent.Unbinding || intent.Sends > 0)
            {
                return false;
            }
        }
        foreach (var (key, slot) in _owned)
        {
            if (_userUnbound.Contains(key) || !_knownChains.TryGetValue(key, out var chain))
            {
                continue;
            }
            var record = chain.Record;
            if (chain.Poll != _devicePolls
                || (_intents.TryGetValue(key, out var intent) && NeedsBind(intent, record)))
            {
                return false;
            }
            if (!IsBoundToUsLocked(record) || record.RxType != slot || record.Channel != _channel)
            {
                if (IsWiredOwned(key))
                {
                    continue;
                }
                return false;
            }
        }
        return true;
    }

    private bool SendSaveCfgLocked(string reason)
    {
        if (_tx is null)
        {
            return false;
        }
        _lastSaveMs = _nowMs();
        var sent = WriteRfPayloadLocked(_channel, 0xFF, Slv3Protocol.BuildSaveCfg(_masterMac));
        if (sent)
        {
            _lastSaveSentMs = _lastSaveMs;
            _bindingsUnsaved = false;
            ServiceLog.Info($"[lianli-wireless] SaveCfg sent ({reason})");
        }
        else
        {
            ServiceLog.Warn($"[lianli-wireless] SaveCfg failed ({reason})");
        }
        return sent;
    }

    // Pages needed to hold recordCount records at RecordsPerPage each, >=1 and
    // capped at MaxDeviceListPages so a corrupt count can't request a huge read.
    private static byte DeviceListPagesFor(int recordCount) =>
        (byte)Math.Clamp(
            (recordCount + Slv3Protocol.RecordsPerPage - 1) / Slv3Protocol.RecordsPerPage,
            1, MaxDeviceListPages);

    private bool RefreshDeviceListLocked()
    {
        if (_rx is null)
        {
            return false;
        }
        // <=10 records/page - request ceil(count/10) pages so a device list that
        // spans more than one page (up to MaxSlot chains plus non-fan devices)
        // isn't truncated to the first 10. Dropped records vanish from the list,
        // so those chains can't be seen, paired, or confirm a bind. Seed pageCount
        // from the last poll's reported count (the reference auto-tunes the same
        // way); a chain that just appeared is picked up on the next poll.
        var pageCount = DeviceListPagesFor(_lastRecordCount);
        var startedAt = Stopwatch.GetTimestamp();
        if (!_rx.RfSend(Slv3Protocol.BuildGetDev(pageCount)))
        {
            Diag.OnReply(_nowMs(), default, Math.Max(0, ElapsedMs(startedAt) - (int)_rx.LastSendDrainMs), Slv3ReplyKind.SendFail, 0);
            // A failed write counts toward the same streak as an unreadable reply.
            return HandleGetDevFailureLocked();
        }
        // Draining stale packets before the write is not part of the poll's reply latency.
        var drainMs = (int)_rx.LastSendDrainMs;
        var reply = _rx.RfRead(Slv3Protocol.PageLength * pageCount);
        var replyRecords = Slv3Protocol.RecordCount(reply);
        var replyKind = ClassifyReply(reply, replyRecords);
        Diag.OnReply(_nowMs(), reply, Math.Max(0, ElapsedMs(startedAt) - drainMs), replyKind, replyRecords);
        Reception.OnReply(_nowMs(), replyKind);
        // A missing/invalid GetDev echo with a healthy handle is a wedged RX
        // MCU (streak -> 0x15 reset); a valid reply listing zero devices is an
        // RF sampling gap and takes the normal merge path.
        if (reply.Length > 0 && reply[0] == 0)
        {
            return HandleRxBusyLocked(reply);
        }
        if (reply.Length < Slv3Protocol.RecordHeaderLength || reply[0] != Slv3Protocol.UsbSendRf)
        {
            return HandleGetDevFailureLocked();
        }
        _rxFailStreak = 0;
        EndRxBusySpellLocked(replay: true);
        _rxRecoveries = 0;
        _nextRxRecoveryMs = 0;
        if (State.LinkStatus == Slv3LinkStatus.Recovering && _tx is { IsOpen: true })
        {
            State.LinkStatus = Slv3LinkStatus.Ok;
        }

        State.MotherboardPwmPercent = Slv3Protocol.ParseGetDevMoboDuty(reply);
        if (!_headerReadingLogged)
        {
            _headerReadingLogged = true;
            ServiceLog.Info($"[lianli-wireless] receiver header reading at start: {HeaderReadingText()}");
        }

        var count = Slv3Protocol.RecordCount(reply);
        var nowMs = _nowMs();
        if (_blindSinceMs is { } blindSince)
        {
            _blindTotalMs += nowMs - blindSince;
            _blindSinceMs = null;
        }
        _devicePolls++;
        var pollRecords = new List<Slv3DeviceRecord>(count);
        for (var i = 0; i < count; i++)
        {
            var offset = Slv3Protocol.RecordHeaderLength + i * Slv3Protocol.RecordLength;
            var parsed = Slv3Protocol.TryParseRecord(reply, offset, out var record);
            if (parsed && record.IsMaster)
            {
                _liveMasters[Convert.ToHexString(record.Mac)] = _devicePolls;
            }
            else if (parsed && record.IsWirelessFan)
            {
                pollRecords.Add(record);
                var key = Convert.ToHexString(record.Mac);
                if (!_knownChains.TryGetValue(key, out var known))
                {
                    if (IsZeroedCopyOfKnownChainLocked(record.Mac))
                    {
                        _lastBindingChangePoll = _devicePolls;
                        continue;
                    }
                    if (ConfirmNewChains)
                    {
                        var seen = _unconfirmedChains.TryGetValue(key, out var u)
                            ? (u.LastPoll == _devicePolls ? u : u with { LastPoll = _devicePolls, Sightings = u.Sightings + 1 })
                            : new Slv3Unconfirmed(_devicePolls, _devicePolls, 1);
                        _unconfirmedChains[key] = seen;
                        if (seen.Sightings < ChainConfirmSightings)
                        {
                            continue;
                        }
                    }
                    _unconfirmedChains.Remove(key);
                    var what = record.IsStrimer ? $"Strimer dev_type {record.DevType}"
                        : record.IsHydroShift ? $"HydroShift II dev_type {record.DevType}, {record.FanCount} fan(s)"
                        : record.IsLancool217 ? $"LANCOOL 217 dev_type {record.DevType}, {record.FanCount} fan(s)"
                        : $"{record.FanCount} fan(s), {record.Family}";
                    ServiceLog.Info($"[lianli-wireless] chain {key} appeared ({what}, {DescribeBinding(record, _masterMac)})");
                    Nexus.Service.Diagnostics.DeviceIncidentLog.Shared.Note(Slv3LightingDeviceProvider.DeviceIdFor(key), "lianli-wireless", Nexus.Service.Diagnostics.DeviceEventKind.Connect);
                }
                else
                {
                    if (BindingChanged(known.Record, record))
                    {
                        _lastBindingChangePoll = _devicePolls;
                    }
                    if (TraceBindingLocked(key, known.Record, record, reply, offset, nowMs) is { } line)
                    {
                        ServiceLog.Info(line);
                    }
                }
                _knownChains[key] = new Slv3KnownChain(record, nowMs, _devicePolls, _blindTotalMs);
                if (TraceIdentityLocked(key, record, nowMs) is { } identityLine)
                {
                    ServiceLog.Info(identityLine);
                }
                Diag.OnSeen(key, nowMs, reply.AsSpan(offset, Slv3Protocol.RecordLength), record.RxType, record.Channel);
                Reception.OnChainHeard(key);
                DeviceWatch.NoteReported(key, Convert.ToHexString(record.EffectIndex), nowMs, ServiceLog.Info);
            }
        }
        _pollRecords = pollRecords;
        UpdateReportOrderLocked(pollRecords);

        Diag.EndPoll(nowMs, gotList: true);
        ExpireChainsLocked(nowMs);
        DeviceWatch.Check(nowMs, key => _knownChains.TryGetValue(key, out var k) && IsBoundToUsLocked(k.Record), ServiceLog.Info);
        CheckLossLocked();
        Diag.OnStuck(nowMs, DeviceWatch.StuckChains(nowMs));

        // Page estimate follows the larger of the reply's count and the tracked
        // set, so a partial report can't shrink the next read below the full list.
        _lastRecordCount = Math.Max(count, _knownChains.Count);
        PublishFansLocked(nowMs);
        if (_unconfirmedChains.Count == 0 && (_anyAioBound || _devicePolls - _settleBasePoll >= ChainConfirmWindowPolls))
        {
            _ownershipSettled = true;
        }
        return true;
    }

    private static Slv3ReplyKind ClassifyReply(byte[] reply, int records) =>
        reply.Length == 0 ? Slv3ReplyKind.Timeout
        : reply[0] == 0 ? Slv3ReplyKind.NoData
        : reply.Length < Slv3Protocol.RecordHeaderLength || reply[0] != Slv3Protocol.UsbSendRf ? Slv3ReplyKind.Invalid
        : records == 0 ? Slv3ReplyKind.Empty
        : Slv3ReplyKind.Ok;

    // The confirmed chains of this reply in report order, then chains an incomplete reply left out in their old order, then any known chain still missing.
    private void UpdateReportOrderLocked(List<Slv3DeviceRecord> pollRecords)
    {
        var order = new List<string>(_knownChains.Count);
        foreach (var record in pollRecords)
        {
            var key = Convert.ToHexString(record.Mac);
            if (_knownChains.ContainsKey(key) && !order.Contains(key))
            {
                order.Add(key);
            }
        }
        foreach (var key in _reportOrder)
        {
            if (_knownChains.ContainsKey(key) && !order.Contains(key))
            {
                order.Add(key);
            }
        }
        foreach (var key in _knownChains.Keys)
        {
            if (!order.Contains(key))
            {
                order.Add(key);
            }
        }
        _reportOrder = order;
    }

    private void ExpireChainsLocked(long nowMs)
    {
        var blindMs = _blindTotalMs + (_blindSinceMs is { } since ? nowMs - since : 0);
        List<string>? gone = null;
        foreach (var (master, poll) in new List<KeyValuePair<string, long>>(_liveMasters))
        {
            if (_devicePolls - poll >= LiveMasterPolls)
            {
                _liveMasters.Remove(master);
            }
        }
        foreach (var (key, unconfirmed) in _unconfirmedChains)
        {
            if (_devicePolls - unconfirmed.FirstPoll >= ChainConfirmWindowPolls)
            {
                (gone ??= new List<string>()).Add(key);
            }
        }
        if (gone is not null)
        {
            foreach (var key in gone) _unconfirmedChains.Remove(key);
            gone = null;
        }
        foreach (var (key, chain) in _knownChains)
        {
            if (nowMs - chain.LastSeenMs - (blindMs - chain.BlindMsAtSeen) > ChainExpiryMs)
            {
                (gone ??= new List<string>()).Add(key);
            }
        }
        if (gone is not null)
        {
            foreach (var key in gone)
            {
                ServiceLog.Info($"[lianli-wireless] chain {key} dropped ({ChainExpiryMs / 1000}s unseen)");
                Diag.OnDropped(key, nowMs);
                var dropId = Slv3LightingDeviceProvider.DeviceIdFor(key);
                Nexus.Service.Diagnostics.DeviceIncidentLog.Shared.Disconnect(dropId, "chain dropped");
                ReleaseIdentifyLocked(key, "chain drop");
                _userOps.Remove(key);
                _userBoundWired.Remove(key);
                DeviceWatch.Remove(key, nowMs, ServiceLog.Info);
                _knownChains.Remove(key);
                _lastFanCounts.Remove(key);
                _intents.Remove(key);
                _unboundHere.Remove(key);
                _conflictCounts.Remove(key);
                _ownedSlotSightings.Remove(key);
                _bindingLogs.Remove(key);
                _identityLogs.Remove(key);
                _unconfirmedPwm.Remove(key);
                _pwmEchoes.Remove(key);
                _hydroShiftFansDriven.Remove(key);
                _hydroShiftFanSends.Remove(key);
                if (_aioControl.TryGetValue(key, out var control))
                {
                    control.Switched = false;
                    control.SwitchSeq = 0;
                }
            }
        }
    }

    // A poll that got no device list from the RX.
    private void AgeChainsLocked(long nowMs)
    {
        _blindSinceMs ??= nowMs;
        _pollRecords = new List<Slv3DeviceRecord>();
        Diag.EndPoll(nowMs, gotList: false);
        ExpireChainsLocked(nowMs);
        PublishFansLocked(nowMs);
    }

    // Surfaces the known chains, flagging any unseen for longer than
    // ChainStaleMs, including while the RX reports no list.
    private void PublishFansLocked(long nowMs)
    {
        var records = new List<Slv3DeviceRecord>(_knownChains.Count);
        var fans = new List<Slv3FanInfo>(_knownChains.Count);
        var unboundHydroShifts = 0;
        foreach (var chain in _knownChains.Values)
        {
            unboundHydroShifts += chain.Record.IsHydroShift && !IsBoundToUsLocked(chain.Record) ? 1 : 0;
        }
        _soleUnboundHydroShift = unboundHydroShifts == 1;
        foreach (var key in SortedChainKeysLocked())
        {
            var chain = _knownChains[key];
            records.Add(chain.Record);
            fans.Add(ToFanInfo(chain.Record, HeldFanCountLocked(key, chain.Record, nowMs), stale: nowMs - chain.LastSeenMs > ChainStaleMs));
        }
        _lastFanRecords = records;
        _anyAioBound = records.Exists(r => r.IsHydroShift && IsBoundToUsLocked(r));
        State.Fans = fans.ToArray();
    }

    // The last nonzero count while a fan chain briefly reports none; a changed fans_type or a lasting zero is a real removal.
    private int HeldFanCountLocked(string key, Slv3DeviceRecord record, long nowMs)
    {
        if (record.IsStrimer || record.IsHydroShift || record.IsLancool217)
        {
            return record.FanCount;
        }
        if (record.FanCount > 0)
        {
            _lastFanCounts[key] = (record.EffectiveFanType, record.FanCount, nowMs);
            return record.FanCount;
        }
        return _lastFanCounts.TryGetValue(key, out var last) && last.Type == record.EffectiveFanType && nowMs - last.SeenMs < ZeroFanCountHoldMs
            ? last.Count
            : record.FanCount;
    }

    // A corrupt RX copy of a real chain: same MAC with some bytes zeroed.
    private bool IsZeroedCopyOfKnownChainLocked(byte[] mac)
    {
        foreach (var chain in _knownChains.Values)
        {
            var known = chain.Record.Mac;
            if (known.Length != mac.Length || Slv3Protocol.MacEquals(known, mac))
            {
                continue;
            }
            var copy = true;
            for (var i = 0; i < mac.Length && copy; i++)
            {
                copy = mac[i] == known[i] || mac[i] == 0;
            }
            if (copy)
            {
                return true;
            }
        }
        return false;
    }

    // MAC-ordered keys so the surfaced list is stable across polls regardless
    // of dictionary iteration order.
    private List<string> SortedChainKeysLocked()
    {
        var keys = new List<string>(_knownChains.Keys);
        keys.Sort(StringComparer.Ordinal);
        return keys;
    }

    // The RX answered but has no list: keep the last-known one. A spell eases the TX
    // (TxThrottled) and reopens the RX only after it has run RxBusyResetAfterMs.
    private bool HandleRxBusyLocked(byte[] reply)
    {
        var nowMs = _nowMs();
        AgeChainsLocked(nowMs);
        CheckLossLocked();
        if (_rxBusyStreak == 0)
        {
            BeginRxBusySpellLocked(nowMs, reply);
        }
        _rxBusyStreak++;
        _rxBusyPollsInSpell++;
        _rxBusyPollsInPeriod++;
        LogRxBusyProgressLocked(nowMs);
        if (_rxBusyStreak < RxBusyPollsBeforeReset || nowMs - _rxBusySinceMs < RxBusyResetAfterMs)
        {
            return true;
        }
        var first = _firstBusyReply is { } b ? Convert.ToHexString(b, 0, Math.Min(b.Length, Slv3Protocol.UsbPacketSize)) : "";
        return BeginRxRecoveryLocked($"busy GetDev replies for {nowMs - _rxBusySinceMs} ms (first {first})", resetViaTx: false);
    }

    private void BeginRxBusySpellLocked(long nowMs, byte[] reply)
    {
        _firstBusyReply = reply;
        Volatile.Write(ref _rxBusySinceMs, nowMs);
        _rxBusySpellLogged = false;
        _rxBusyPollsInSpell = 0;
        _rxBusyThrottledUploads = 0;
        _rxBusyTx5sAtStart = _txPayloads.Sum(nowMs, 5);
        _rxBusyTx30sAtStart = _txPayloads.Sum(nowMs, 30);
        _rxBusyUploadsAtStart = _uploadsInFlight;
        if (_rxBusyCountPeriodStartMs == 0)
        {
            _rxBusyCountPeriodStartMs = nowMs;
        }
    }

    // The start line waits until the spell outlasts the RX's own periodic gap, and the poll count goes out at most once per period, so a bundle stays readable.
    private void LogRxBusyProgressLocked(long nowMs)
    {
        if (!_rxBusySpellLogged && nowMs - _rxBusySinceMs >= RxBusyLogAfterMs)
        {
            _rxBusySpellLogged = true;
            BusyLog($"[lianli-wireless] rx busy spell start: began {nowMs - _rxBusySinceMs} ms ago, polls={_rxBusyPollsInSpell}, tx payloads in the 5 s / 30 s before it={_rxBusyTx5sAtStart} / {_rxBusyTx30sAtStart}, uploads in flight at start={_rxBusyUploadsAtStart}, now={_uploadsInFlight}");
        }
        if (nowMs - _rxBusyCountPeriodStartMs >= RxBusyCountLogPeriodMs)
        {
            BusyLog($"[lianli-wireless] rx busy polls={_rxBusyPollsInPeriod} in {nowMs - _rxBusyCountPeriodStartMs} ms, spell ms={nowMs - _rxBusySinceMs}, tx payloads 5 s / 30 s={_txPayloads.Sum(nowMs, 5)} / {_txPayloads.Sum(nowMs, 30)}, uploads in flight={_uploadsInFlight}, throttled uploads={_rxBusyThrottledUploads}");
            _rxBusyPollsInPeriod = 0;
            _rxBusyCountPeriodStartMs = nowMs;
        }
    }

    // A good reply ends the spell; a spell that was logged at its start gets its end line.
    private void EndRxBusySpellLocked(bool replay = false)
    {
        if (_rxBusyStreak == 0)
        {
            return;
        }
        var nowMs = _nowMs();
        // A short spell is the RX's own periodic gap; only one long enough to ease the TX interrupts a mismatch window.
        if (nowMs - _rxBusySinceMs >= RxBusyThrottleAfterMs)
        {
            _stallEpoch++;
        }
        // Reverts during a spell are invisible, so a spell long enough to ease the TX ends with every window re-uploaded.
        if (replay && nowMs - _rxBusySinceMs >= RxBusyThrottleAfterMs)
        {
            DeviceWatch.RequestResendAll(nowMs, ServiceLog.Info);
        }
        if (_rxBusySpellLogged)
        {
            BusyLog($"[lianli-wireless] rx busy spell end: lasted {nowMs - _rxBusySinceMs} ms, polls={_rxBusyPollsInSpell}, tx payloads 5 s / 30 s={_txPayloads.Sum(nowMs, 5)} / {_txPayloads.Sum(nowMs, 30)}, uploads in flight={_uploadsInFlight}, throttled uploads={_rxBusyThrottledUploads}");
        }
        _rxBusyStreak = 0;
        _rxBusySpellLogged = false;
        _rxBusyCountPeriodStartMs = 0;
        _rxBusyPollsInPeriod = 0;
    }

    // Only a good reply clears the busy and failure streaks, so an RX that
    // alternates between the two still escalates.
    private bool HandleGetDevFailureLocked()
    {
        AgeChainsLocked(_nowMs());
        _rxFailStreak++;
        CheckLossLocked();
        // A lone failure is below the reset streak and does not interrupt a window; a run does.
        if (_rxFailStreak >= 2)
        {
            _stallEpoch++;
        }
        if (_rxFailStreak < RxFailStreakForReset)
        {
            // Transient: keep the last-known list and let the next tick retry.
            return true;
        }
        return BeginRxRecoveryLocked($"{RxFailStreakForReset} consecutive GetDev failures", resetViaTx: true);
    }

    // Resets the RX half by writing UsbResetAnother on the TX handle, or just
    // reopens the RX handle when asked to or when the TX is unavailable. The
    // reopen retries each tick until the RX enumerates. Never ends the link.
    private bool BeginRxRecoveryLocked(string reason, bool resetViaTx)
    {
        var nowMs = _nowMs();
        if (nowMs < _nextRxRecoveryMs)
        {
            return true;
        }
        _rxFailStreak = 0;
        EndRxBusySpellLocked();
        // A mismatch seen across a stall is not persistence, so every chain's window restarts after the reopen.
        foreach (var intent in _intents.Values)
        {
            ResetMismatchLocked(intent);
        }
        _rxRecoveries++;
        _nextRxRecoveryMs = nowMs + RecoveryBackoffFor(_rxRecoveries);
        State.LinkStatus = Slv3LinkStatus.Recovering;
        var reset = resetViaTx && _tx is { IsOpen: true } && _tx.RfSend(Slv3Protocol.BuildResetAnother());
        ServiceLog.Warn($"[lianli-wireless] {reason}, {(reset ? "resetting RX via TX" : "reopening RX")} ({_rxRecoveries})");
        try { _rx?.Dispose(); } catch { /* best effort */ }
        _rx = null;
        if (!reset)
        {
            ReopenRxLocked(FindPortLocked(Slv3DongleRole.Rx));
        }
        return true;
    }

    private Slv3PortInfo? FindPortLocked(Slv3DongleRole role)
    {
        foreach (var port in _discovery.Discover())
        {
            if (port.Role == role)
            {
                return port;
            }
        }
        return null;
    }

    // A half that is not enumerated is reset again on the recovery backoff; one that
    // enumerates but fails to open is retried on the same backoff, logging once per step.
    private void ReopenRxLocked(Slv3PortInfo? rxPort)
    {
        var nowMs = _nowMs();
        try { _rx?.Dispose(); } catch { /* best effort */ }
        _rx = null;
        if (rxPort is null)
        {
            if (_tx is { IsOpen: true } && nowMs >= _nextRxRecoveryMs)
            {
                _rxRecoveries++;
                _nextRxRecoveryMs = nowMs + RecoveryBackoffFor(_rxRecoveries);
                if (_tx.RfSend(Slv3Protocol.BuildResetAnother()))
                {
                    ServiceLog.Warn($"[lianli-wireless] RX not enumerated, resetting RX via TX ({_rxRecoveries})");
                }
            }
            return;
        }
        if (nowMs < _nextRxOpenMs)
        {
            return;
        }
        try
        {
            _rx = _transportFactory(rxPort);
        }
        catch (Exception ex)
        {
            _rxOpenFailures++;
            _nextRxOpenMs = nowMs + RecoveryBackoffFor(_rxOpenFailures);
            ServiceLog.Warn($"[lianli-wireless] RX reopen failed ({_rxOpenFailures}): {ex.GetType().Name}: {ex.Message}");
            return;
        }
        _rxOpenFailures = 0;
        _nextRxOpenMs = 0;
        ServiceLog.Info("[lianli-wireless] RX reopened");
    }

    // Bound to us = our master MAC and a valid slot. A release clears both in
    // the chain's record; a stale master with slot 0 is unbound.
    private bool IsBoundToUsLocked(Slv3DeviceRecord record) => IsBoundTo(record, _masterMac);

    private static bool IsBoundTo(Slv3DeviceRecord record, byte[] masterMac) =>
        Slv3Protocol.MacEquals(record.MasterMac, masterMac)
        && Slv3Protocol.IsBoundSlot(record.RxType);

    // A flapping record logs at most once per BindingLogIntervalMs per chain, so
    // it cannot push older lines out of the support bundle's log tail.
    internal string? TraceBindingLocked(string key, Slv3DeviceRecord before, Slv3DeviceRecord after, byte[] reply, int offset, long nowMs)
    {
        var changed = BindingChanged(before, after);
        var found = _bindingLogs.TryGetValue(key, out var log);
        var quiet = found && nowMs - log.LastMs < BindingLogIntervalMs;
        if (changed && quiet)
        {
            _bindingLogs[key] = log with { Unlogged = log.Unlogged + 1 };
            return null;
        }
        var unlogged = log.Unlogged > 0 ? $" after {log.Unlogged} unlogged change(s)" : "";
        string line;
        if (changed)
        {
            line = $"[lianli-wireless] chain {key} binding {DescribeBinding(before, _masterMac)} -> {DescribeBinding(after, _masterMac)}{unlogged}, record {Convert.ToHexString(reply, offset, Slv3Protocol.RecordLength)}";
        }
        else if (log.Unlogged > 0 && !quiet)
        {
            line = $"[lianli-wireless] chain {key} binding now at {DescribeBinding(after, _masterMac)}{unlogged}";
        }
        else
        {
            return null;
        }
        _bindingLogs[key] = new Slv3BindingLog(nowMs, 0);
        return line;
    }

    // Rate limited because a starving beacon flaps these fields.
    internal string? TraceIdentityLocked(string key, Slv3DeviceRecord record, long nowMs)
    {
        if (!_identityLogs.TryGetValue(key, out var log))
        {
            _identityLogs[key] = new Slv3IdentityLog(nowMs, record, record, 0);
            return $"[lianli-wireless] chain {key} identity {DescribeIdentity(record)}";
        }
        var suppressed = log.Suppressed + (IdentityFieldsEqual(log.Seen, record) ? 0 : 1);
        if (IdentityFieldsEqual(log.Logged, record) || nowMs - log.LastMs < IdentityLogIntervalMs)
        {
            _identityLogs[key] = log with { Seen = record, Suppressed = suppressed };
            return null;
        }
        var after = suppressed > 1 ? $" after {suppressed - 1} suppressed change(s)" : "";
        _identityLogs[key] = new Slv3IdentityLog(nowMs, record, record, 0);
        return $"[lianli-wireless] chain {key} identity {DescribeIdentity(record)}{after}";
    }

    // The fields DescribeIdentity prints; everything else it shows derives from these.
    private static bool IdentityFieldsEqual(Slv3DeviceRecord a, Slv3DeviceRecord b) =>
        a.RxType == b.RxType && a.DevType == b.DevType && a.FanCount == b.FanCount
        && a.FansType.AsSpan().SequenceEqual(b.FansType);

    internal static string DescribeIdentity(Slv3DeviceRecord record)
    {
        var leds = record.IsStrimer
            ? Slv3LightingDeviceProvider.StrimerLedCountFor(record.DevType).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : record.IsHydroShift
                ? "n/a"
                : record.IsLancool217
                    ? $"{Slv3Protocol.Lancool217Leds} (fixed case ring)"
                    : $"{record.FanCount * Slv3Protocol.LedsPerFanFor(record.Family)} ({Slv3Protocol.LedsPerFanFor(record.Family)} per fan{(record.Family == Slv3FanFamily.Unknown ? ", default for an unrecognized type" : "")})";
        return $"slot {record.RxType} dev_type {record.DevType} fans_type {Convert.ToHexString(record.FansType)} effective {record.EffectiveFanType} family {record.Family} fans {record.FanCount} leds {leds}";
    }

    internal static bool BindingChanged(Slv3DeviceRecord before, Slv3DeviceRecord after) =>
        !Slv3Protocol.MacEquals(before.MasterMac, after.MasterMac)
        || before.RxType != after.RxType
        || before.Channel != after.Channel;

    internal static string DescribeBinding(Slv3DeviceRecord record, byte[] masterMac) =>
        $"master {Convert.ToHexString(record.MasterMac)} slot {record.RxType} ch {record.Channel} {(IsBoundTo(record, masterMac) ? "bound" : "unbound")}";

    private Slv3FanInfo ToFanInfo(Slv3DeviceRecord record, int fanCount, bool stale) => new()
    {
        Mac = Convert.ToHexString(record.Mac),
        MasterMac = Slv3Protocol.MacIsZero(record.MasterMac) ? "" : Convert.ToHexString(record.MasterMac),
        BoundToUs = IsBoundToUsLocked(record),
        Channel = record.Channel,
        Slot = record.RxType,
        DevType = record.DevType,
        FanType = record.EffectiveFanType,
        FanCount = fanCount,
        Rpm = (int[])record.Rpm.Clone(),
        Pwm = (int[])record.Pwm.Clone(),
        EffectIndex = Convert.ToHexString(record.EffectIndex),
        Stale = stale,
        UsbConnected = (record.IsHydroShift && _usbAioMac is { } usbMac
            && string.Equals(usbMac, Convert.ToHexString(record.Mac), StringComparison.OrdinalIgnoreCase))
            || (IsWiredOwned(Convert.ToHexString(record.Mac)) && !IsBoundToUsLocked(record)),
        UsbPresent = record.IsHydroShift && !IsBoundToUsLocked(record) && _soleUnboundHydroShift && _usbAioMac is null && _usbAioPresent,
        WiredOwned = IsWiredOwned(Convert.ToHexString(record.Mac)) && !IsBoundToUsLocked(record),
        Pending = PendingOpLocked(record),
        RadioDrivesUsb = IsWiredOwned(Convert.ToHexString(record.Mac)) && IsBoundToUsLocked(record),
        CoolantTempC = record.CoolantTempC,
        FirmwareVersion = record.RfVersion,
        ArgbCableConnected = record.ArgbCableConnected,
        PlayingMotherboardArgb = record.PlayingMotherboardArgb,
        PwmCableConnected = record.PwmCableConnected,
    };

    private bool TryFindRecordLocked(byte[] mac, out Slv3DeviceRecord record)
    {
        foreach (var r in _lastFanRecords)
        {
            if (Slv3Protocol.MacEquals(r.Mac, mac))
            {
                record = r;
                return true;
            }
        }
        record = default;
        return false;
    }

    // L-Connect writes the chain's 1-based position among the chains bound to
    // this master (SyncControlInfo's running counter) at bind-frame byte [16],
    // not its rx_type slot. Equal for a single chain; they diverge once a slot
    // is freed in the middle.
    private byte BindOrdinalLocked(byte[] mac)
    {
        var ordinal = 0;
        foreach (var key in SortedChainKeysLocked())
        {
            var record = _knownChains[key].Record;
            var bound = IsBoundToUsLocked(record)
                || (_intents.TryGetValue(key, out var intent) && !intent.Unbinding);
            if (!bound)
            {
                continue;
            }
            ordinal++;
            if (Slv3Protocol.MacEquals(record.Mac, mac))
            {
                return (byte)ordinal;
            }
        }
        return (byte)Math.Max(1, ordinal + 1);
    }

    // Addressed at the chain's CURRENT (channel, rx) exactly as its record reports it, garbled or not,
    // as L-Connect does; the payload's target fields carry what to reconfigure to. Caller holds _lock.
    private bool SendBindFrameLocked(Slv3DeviceRecord record, byte targetSlot, bool unbind)
    {
        if (_tx is null)
        {
            return false;
        }
        // A HydroShift II unbind keeps the all-follow tuple it always carried.
        var pwm = unbind && record.IsHydroShift
            ? Slv3Protocol.BuildHydroShiftPwmTuple(DefaultDutyTargets, 0)
            : PwmTupleLocked(record);
        var payload = unbind
            ? Slv3Protocol.BuildUnbind(record.Mac, _channel, pwm)
            : Slv3Protocol.BuildBind(record.Mac, _masterMac, targetRx: targetSlot, targetChannel: _channel, slot: BindOrdinalLocked(record.Mac), pwm);
        return SendRfPayloadLocked(record.Channel, record.RxType, payload);
    }

    private bool SendSequencedCommandLocked(Slv3DeviceRecord record, byte rfCmd, byte cmdSeq, byte arg = 0, byte[]? data = null)
    {
        if (_tx is null)
        {
            return false;
        }
        // lian-li-linux switch_to_wireless_theme carries the AIO's bind ordinal at [16].
        var slot = rfCmd == Slv3Protocol.RfAioSwitchWireless
            ? BindOrdinalLocked(record.Mac)
            : rfCmd is Slv3Protocol.RfSendColors or Slv3Protocol.RfSwitchWirelessTheme ? FlexLcdOrdinalLocked(record) : (byte)0;
        var payload = Slv3Protocol.BuildSequencedCommand(rfCmd, record.Mac, _masterMac, record.RxType, record.Channel, cmdSeq, slot, arg, data);
        return SendRfPayloadLocked(record.Channel, record.RxType, payload);
    }

    // A HydroShift II tuple drives its radiator fans only; its pump slot is never taken from a port target.
    private byte[] PwmTupleLocked(Slv3DeviceRecord record)
    {
        var targets = DutyTargetsLocked(record.Mac);
        // A lower count not yet repeated may be a garbled record, and the filler for the missing ports would reach real fans.
        var fanCount = Math.Max(record.FanCount, _pwmEchoes.GetValueOrDefault(Convert.ToHexString(record.Mac))?.FanCount ?? 0);
        return record.IsHydroShift
            ? Slv3Protocol.BuildHydroShiftPwmTuple(targets, fanCount, UnsetPwmLocked(record))
            : Slv3Protocol.BuildPwmTuple(targets, fanCount, record.Family, UnsetPwmLocked(record));
    }

    // What a port with no duty is sent. The follow byte can stop a fan, and neither the header reading nor the
    // chain's cable flag predicts it, so a port nothing has set yet keeps the duty it runs. A released port follows
    // the header while that reads a signal; without one it goes back to what it ran before Nexus drove it, but never
    // below the safe duty. A port that already follows stays so. One nothing has set that reports no duty (a
    // chain that has just restarted) gets back the duty it was seen running, never below the safe duty, else the
    // follow byte, or a fan cabled to the board would lose it at every cold boot. A duty below the lowest any app
    // sets is a garbled record. Caller holds _lock.
    private byte[] UnsetPwmLocked(Slv3DeviceRecord record)
    {
        var key = Convert.ToHexString(record.Mac);
        var steady = SteadyPwmLocked(key, record);
        var released = _releasedPorts.GetValueOrDefault(key);
        var before = _pwmEchoes.GetValueOrDefault(key)?.Before;
        var headerLive = State.MotherboardPwmPercent is > 0;
        var safe = Slv3Protocol.EncodeDuty(ShutdownHandBack.SafeFanDuty);
        var unset = new byte[Slv3Protocol.PortsPerRecord];
        for (var port = 0; port < unset.Length; port++)
        {
            var echo = port < steady.Length ? steady[port] : 0;
            var runsOwnDuty = echo > 0 && echo != Slv3Protocol.PwmFollowMotherboard;
            unset[port] = released is not null && released[port]
                ? headerLive || echo == Slv3Protocol.PwmFollowMotherboard || before?[port] == Slv3Protocol.PwmFollowMotherboard
                    ? Slv3Protocol.PwmFollowMotherboard
                    : (byte)Math.Clamp(before is not null && before[port] > 0 ? before[port] : echo, safe, byte.MaxValue)
                : echo == 0 && before?[port] is var ran and > 0 and not Slv3Protocol.PwmFollowMotherboard ? (byte)Math.Max(ran.Value, safe)
                : !runsOwnDuty ? Slv3Protocol.PwmFollowMotherboard
                : echo < Slv3Protocol.EncodeDuty(Slv3Protocol.MinDutyPercentFor(record.Family)) ? safe
                : (byte)echo;
        }
        return unset;
    }

    private static bool HoldsDuty(int[] echo, int fanCount)
    {
        for (var port = 0; port < Math.Min(fanCount, echo.Length); port++)
        {
            if (echo[port] > 0 && echo[port] != Slv3Protocol.PwmFollowMotherboard)
            {
                return true;
            }
        }
        return false;
    }

    // Caller holds _lock.
    private int[] SteadyPwmLocked(string key, Slv3DeviceRecord record) =>
        _pwmEchoes.TryGetValue(key, out var echo) ? echo.Steady : EchoOf(record);

    private static int[] EchoOf(Slv3DeviceRecord record) => record.ReportsNoDuty ? new int[Slv3Protocol.PortsPerRecord] : record.Pwm;

    // Only a record from this poll counts: a kept one would confirm itself. Caller holds _lock.
    private void NotePwmEchoLocked(string key, Slv3DeviceRecord record)
    {
        if (!_knownChains.TryGetValue(key, out var chain) || chain.Poll != _devicePolls)
        {
            return;
        }
        var pwm = EchoOf(record);
        if (!_pwmEchoes.TryGetValue(key, out var echo))
        {
            _pwmEchoes[key] = echo = new PwmEcho { Last = pwm, Steady = pwm, FanCount = record.FanCount };
        }
        else if (echo.Last.AsSpan().SequenceEqual(pwm))
        {
            echo.Steady = pwm;
        }
        echo.Last = pwm;

        var targets = DutyTargetsLocked(record.Mac);
        var nowMs = _nowMs();
        var briefZero = record.FanCount <= 0 && echo.FansSeen is { } seen && seen.Type == record.EffectiveFanType && nowMs - seen.Ms < ZeroFanCountHoldMs;
        if (briefZero)
        {
            // The fans that come back are not added ones, and a lower count from before the zero has to repeat again.
            echo.LastFanCount = echo.FanCount;
        }
        else
        {
            if (record.FanCount > echo.FanCount)
            {
                // Ports past the fan count echo the filler Nexus sent them, not a duty of their own, so a fan added there counts as released.
                for (var port = echo.FanCount; port < Math.Min(record.FanCount, Slv3Protocol.PortsPerRecord); port++)
                {
                    if (targets[port] is null && HasManualTarget(targets))
                    {
                        NotePortReleaseLocked(key, port, released: true);
                    }
                }
                echo.FanCount = record.FanCount;
            }
            else if (record.FanCount == echo.LastFanCount)
            {
                echo.FanCount = record.FanCount;
            }
            echo.LastFanCount = record.FanCount;
        }
        if (record.FanCount > 0)
        {
            echo.FansSeen = (nowMs, record.EffectiveFanType);
        }

        var released = _releasedPorts.GetValueOrDefault(key);
        for (var port = 0; port < Math.Min(record.FanCount, echo.Steady.Length); port++)
        {
            var runs = echo.Steady[port];
            if (runs != Slv3Protocol.PwmFollowMotherboard)
            {
                echo.FollowSpins[port] = 0;
                if (targets[port] is null && released?[port] != true && runs >= Slv3Protocol.EncodeDuty(Slv3Protocol.MinDutyPercentFor(record.Family)))
                {
                    echo.Before[port] = (byte)runs;
                }
            }
            else if (record.Rpm[port] <= 0)
            {
                echo.FollowSpins[port] = 0;
                echo.Before[port] = 0;
            }
            else if (State.MotherboardPwmPercent is > 0)
            {
                echo.FollowSpins[port] = 0;
                if (echo.Before[port] != Slv3Protocol.PwmFollowMotherboard)
                {
                    echo.Before[port] = 0;
                }
            }
            else if (++echo.FollowSpins[port] >= FollowProvenPolls)
            {
                echo.Before[port] = Slv3Protocol.PwmFollowMotherboard;
            }
        }
    }

    // Caller holds _lock.
    private void NotePortReleaseLocked(string key, int port, bool released)
    {
        if (!_releasedPorts.TryGetValue(key, out var ports))
        {
            if (!released)
            {
                return;
            }
            _releasedPorts[key] = ports = new bool[Slv3Protocol.PortsPerRecord];
        }
        if (released && !ports[port])
        {
            ServiceLog.Info($"[lianli-wireless] chain {key} port {port} released, receiver header reading: {HeaderReadingText()}");
        }
        ports[port] = released;
    }

    private string HeaderReadingText() => State.MotherboardPwmPercent is { } percent ? $"{percent}%" : "none";

    // Test build only: shows in a bundle whether a released fan had a header signal to follow.
    private bool _headerReadingLogged;

    // A HydroShift II's fan frame goes out when its tuple changes, then at most HydroShiftFanRetries more
    // times a resend interval apart while the echo still differs: a frame per poll would starve the AIO's USB
    // stream, which stalls whenever the unit is busy on RF. After those, a rare one while the unit itself reports the
    // wrong speed and its USB link is idle, or a speed lost to a bad link would never arrive. Caller holds _lock.
    private bool HydroShiftFanSendDue(string key, byte[] pwm, bool freshReport)
    {
        var nowMs = _nowMs();
        if (_hydroShiftFanSends.TryGetValue(key, out var last) && last.Pwm.AsSpan().SequenceEqual(pwm))
        {
            var due = last.Sends > HydroShiftFanRetries
                ? nowMs - last.SentMs >= HydroShiftFanLateRetryMs && freshReport && !_usbAioWriting
                : nowMs - last.SentMs >= UnconfirmedPwmResendMs;
            if (!due)
            {
                return false;
            }
            _hydroShiftFanSends[key] = (pwm, nowMs, last.Sends + 1);
            return true;
        }
        _hydroShiftFanSends[key] = (pwm, nowMs, 1);
        return true;
    }

    // The pump slot and slots past the fan count report their own values, so a HydroShift II's
    // drift is judged on its radiator fan slots alone and an odd echo elsewhere never forces a resend.
    internal static int[] ReportedForSync(Slv3DeviceRecord record, byte[] pwm)
    {
        var reported = (int[])record.Pwm.Clone();
        if (record.IsHydroShift)
        {
            for (var port = Math.Max(0, Math.Min(record.FanCount, Slv3Protocol.HydroShiftPumpPort)); port < reported.Length && port < pwm.Length; port++)
            {
                reported[port] = pwm[port];
            }
        }
        return reported;
    }

    // Caller holds _lock.
    private int?[] DutyTargetsLocked(byte[] mac)
    {
        var key = Convert.ToHexString(mac);
        return _dutyTargets.TryGetValue(key, out var targets) ? targets : DefaultDutyTargets;
    }

    // L-Connect SyncMasterClock: once a second, broadcast pipe (USB rx 0xFF).
    private void SendClockHeartbeatLocked(byte[]? lcdBlock = null)
    {
        if (_tx is null)
        {
            return;
        }
        WriteRfPayloadLocked(_channel, 0xFF, Slv3Protocol.BuildClockSync(_masterMac, DateTime.Now, lcdBlock));
    }

    /// <summary>
    /// Binds a discovered fan to our master into L-Connect's next unused slot and keeps
    /// reconciling it from the poll ticks. Refused, with nothing changed and the reason in
    /// <paramref name="error"/>, for an unknown MAC, a fan a live neighbor master holds, a
    /// full device cap (devices, Strimers, or HydroShift IIs of one model, per the Bind cap constants) or no free slot.
    /// Also refused with <see cref="LockedError"/> while the lock is on.
    /// A fan already bound to us keeps its slot.
    /// </summary>
    public bool Bind(string macHex, out string error)
    {
        var ok = BindCore(macHex, out error);
        if (!ok)
        {
            ServiceLog.Warn($"[lianli-wireless] bind of {macHex} refused: {error}");
        }
        return ok;
    }

    // A USB-connected unit that no master holds is bound like any other: the receiver takes the RF bind frame
    // while USB-attached, and the wired handler hands it to the radio once it reports our master.
    private bool BindCore(string macHex, out string error)
    {
        error = "";
        if (_lockBound)
        {
            error = LockedError;
            return false;
        }
        if (!TryParseMac(macHex, out var mac))
        {
            error = "invalid mac";
            return false;
        }
        lock (_lock)
        {
            if (_lockBound)
            {
                error = LockedError;
                return false;
            }
            if (!TryFindRecordLocked(mac, out var existing))
            {
                error = "not in the device list";
                return false;
            }
            var key = Convert.ToHexString(mac);
            var alreadyBound = IsBoundToUsLocked(existing);
            if (!alreadyBound)
            {
                if (IsLiveMasterLocked(existing.MasterMac))
                {
                    error = "held by a live master";
                    return false;
                }
                if (BindCapReachedLocked(key, existing) is { } capError)
                {
                    error = capError;
                    return false;
                }
            }
            var slot = alreadyBound ? existing.RxType : GetRxUnusedLocked();
            if (!ValidSlot(slot))
            {
                error = "no free slot";
                return false;
            }
            _userUnbound.Remove(key);
            _unboundHere.Remove(key);
            _deferredUnbinds.Remove(key);
            _rebindGaveUp.Remove(key);
            var wired = IsWiredOwned(key);
            _intents[key] = new BindIntent(slot) { Manual = true, StartedMs = _nowMs(), NextSendMs = wired ? _nowMs() + WiredBindResendMs : 0 };
            if (alreadyBound)
            {
                return true;
            }
            _userOps[key] = (PendingBinding, _nowMs());
            ServiceLog.Info($"[lianli-wireless] bind requested for {key} on slot {slot}{(IsWiredOwned(key) ? " (unit is connected by USB)" : "")}");
            if (wired)
            {
                _userBoundWired.Add(key);
            }
            else
            {
                // A USB-connected unit joins the saved list only once its record echoes the bind.
                _owned[key] = slot;
                _ownedDirty = true;
            }
            _lastBindMs = _nowMs();
            SendBindFrameLocked(existing, slot, unbind: false);
        }
        FlushOwned();
        return true;
    }

    // L-Connect RFController.Bind caps, counted over devices bound to us or being bound.
    private string? BindCapReachedLocked(string key, Slv3DeviceRecord target)
    {
        int devices = 0, strimers = 0, sameHydroShift = 0;
        foreach (var record in _lastFanRecords)
        {
            var recordKey = Convert.ToHexString(record.Mac);
            if (recordKey == key
                || !(IsBoundToUsLocked(record) || (_intents.TryGetValue(recordKey, out var intent) && !intent.Unbinding)))
            {
                continue;
            }
            devices++;
            strimers += record.IsStrimer ? 1 : 0;
            sameHydroShift += record.IsHydroShift && record.DevType == target.DevType ? 1 : 0;
        }
        if (devices >= BindCapDevices)
        {
            return $"limit of {BindCapDevices} bound devices reached";
        }
        if (target.IsStrimer && strimers >= BindCapStrimers)
        {
            return $"limit of {BindCapStrimers} bound Strimers reached";
        }
        return target.IsHydroShift && sameHydroShift >= BindCapHydroShiftPerType
            ? $"limit of {BindCapHydroShiftPerType} bound HydroShift II of this model reached"
            : null;
    }

    /// <summary>
    /// Releases a fan: a zero-master frame goes to the pipe it reports on every poll until its record
    /// shows no master, whoever holds it now. Refused for an unknown MAC or a fan a live neighbor master
    /// holds. Refused with <see cref="LockedError"/> while the lock is on. Otherwise the fan is dropped from the owned list and never retaken.
    /// </summary>
    public bool Unbind(string macHex, out string error)
    {
        var ok = UnbindCore(macHex, out error);
        if (!ok)
        {
            ServiceLog.Warn($"[lianli-wireless] unbind of {macHex} refused: {error}");
        }
        return ok;
    }

    private bool UnbindCore(string macHex, out string error)
    {
        error = "";
        if (_lockBound)
        {
            error = LockedError;
            return false;
        }
        if (!TryParseMac(macHex, out var mac))
        {
            error = "invalid mac";
            return false;
        }
        lock (_lock)
        {
            if (_lockBound)
            {
                error = LockedError;
                return false;
            }
            if (!TryFindRecordLocked(mac, out var existing))
            {
                error = "not in the device list";
                return false;
            }
            var key = Convert.ToHexString(mac);
            // A fan the USB path drives is only ever released here, so the USB path can take it over.
            if (IsWiredOwned(macHex) && !IsBoundToUsLocked(existing))
            {
                error = WiredOwnedError;
                return false;
            }
            if (!IsBoundToUsLocked(existing) && IsLiveMasterLocked(existing.MasterMac))
            {
                error = "held by a live master";
                return false;
            }
            if (_deferredUnbinds.ContainsKey(key))
            {
                return true;
            }
            if (IsBoundToUsLocked(existing) && BeginFlexLcdReleaseForUnbindLocked(existing))
            {
                // The screens go back to USB content first; the release frame follows their acknowledgement or the hold.
                _deferredUnbinds[key] = new DeferredUnbind(_nowMs() + FlexLcdUnbindHoldMs, macHex);
                _userOps[key] = (PendingUnbinding, _nowMs());
                ServiceLog.Info($"[lianli-wireless] unbind of {key} waits for its wireless theme switch to clear");
                return true;
            }
            PerformUnbindLocked(key, macHex, existing);
        }
        FlushOwned();
        return true;
    }

    private void PerformUnbindLocked(string key, string macHex, Slv3DeviceRecord? existing)
    {
        _userBoundWired.Remove(key);
        _boundSeen.Remove(key);
        _lastMasterOurs.Remove(key);
        _rebindGaveUp.Remove(key);
        _userOps[key] = (PendingUnbinding, _userOps.TryGetValue(key, out var begun) && begun.Op == PendingUnbinding ? begun.StartedMs : _nowMs());
        ReleaseIdentifyLocked(key, "unbind");
        _userUnbound.Add(key);
        _unboundHere.Add(key);
        if (_owned.Remove(key))
        {
            _ownedDirty = true;
        }
        if (existing is not { } target || Slv3Protocol.MacIsZero(target.MasterMac))
        {
            _intents.Remove(key);
        }
        else
        {
            ServiceLog.Info($"[lianli-wireless] unbind requested for {key}");
            _intents[key] = new BindIntent(0) { Unbinding = true, Sends = IsWiredOwned(macHex) ? 1 : 0 };
            SendBindFrameLocked(target, 0, unbind: true);
        }
    }

    /// <summary>
    /// Arms the TX for wireless-LCD frame traffic: CMD_VIDEO_START then one
    /// prep frame per known device (lian-li-linux ensure_video_mode). L-Connect
    /// sends this before streaming to the SL-LCD screens; the screens' video RF
    /// shares the 2.4 GHz air with this control link (Y70: fan telemetry
    /// collapsed once 3 screens started streaming without it). Idempotent until
    /// the next disconnect.
    /// </summary>
    public bool EnsureVideoMode()
    {
        lock (_lock)
        {
            // Re-arm when chains appeared after the last arming: the LCD loops
            // call this on USB attach, typically before the first GetDev poll
            // has populated the chain list, and un-prepped chains would keep
            // colliding with the video link.
            var deviceCount = Math.Max(1, _knownChains.Count);
            if (_videoModeActive && deviceCount <= _videoModePreppedCount)
            {
                return true;
            }
            if (_tx is null)
            {
                return false;
            }
            if (!_tx.RfSend(Slv3Protocol.BuildVideoStart()))
            {
                return false;
            }
            // Video-start is wire-identical to GetMac(channel 1); drain the
            // reply so it cannot be consumed by a later channel scan.
            _tx.RfRead(Slv3Protocol.UsbPacketSize);
            // Reference gaps: 2 ms after video-start, 1 ms between prep frames.
            Thread.Sleep(2);
            for (var i = 0; i < deviceCount; i++)
            {
                if (!_tx.RfSend(Slv3Protocol.BuildVideoPrep((byte)i, _channel)))
                {
                    return false;
                }
                Thread.Sleep(1);
            }
            _videoModeActive = true;
            _videoModePreppedCount = deviceCount;
            ServiceLog.Info($"[lianli-wireless] video mode armed ({deviceCount} device(s))");
            return true;
        }
    }

    /// <summary>
    /// Sends RF RebootLcd (0x16) at a chain: the first frame now, then once per
    /// poll until the chain's record echoes the command sequence (L-Connect
    /// RebootLcdGroup, up to <see cref="SequencedCommandBudget"/> sends).
    /// Recovery attempt for a chain that beacons header-only records (0 fans,
    /// no RPM) while staying reachable.
    /// </summary>
    public bool ResetChain(string macHex) => QueueSequencedCommand(macHex, Slv3Protocol.RfRebootChain, "chain reset");

    /// <summary>
    /// Flashes a fan for identification: RF_Select now, then once per poll
    /// until the chain echoes the command sequence (L-Connect SelectedGroup).
    /// </summary>
    public bool Identify(string macHex) => QueueSequencedCommand(macHex, Slv3Protocol.RfSelect, "identify");

    /// <summary>True while a sequenced command other than <paramref name="rfCmd"/> waits for the chain's echo; a chain holds one at a time.</summary>
    public bool HasOtherPendingCommand(string macHex, byte rfCmd)
    {
        lock (_lock)
        {
            return _pendingCommands.TryGetValue(macHex, out var cmd) && cmd.RfCmd != rfCmd;
        }
    }

    /// <summary>Hands a chain to its motherboard ARGB input (on) or back to the host (off), re-sent until the chain echoes the command sequence.</summary>
    public bool SetMotherboardArgb(string macHex, bool on) =>
        QueueSequencedCommand(macHex, Slv3Protocol.RfArgbSyncSwitch, on ? "motherboard ARGB on" : "motherboard ARGB off", on ? (byte)1 : (byte)0);

    private bool QueueSequencedCommand(string macHex, byte rfCmd, string label, byte arg = 0)
    {
        if (IsWiredOnly(macHex))
        {
            return false;
        }
        if (!TryParseMac(macHex, out var mac))
        {
            return false;
        }
        lock (_lock)
        {
            if (_tx is null || !TryFindRecordLocked(mac, out var record))
            {
                return false;
            }
            if (QueueSequencedCommandLocked(record, rfCmd, arg) is not { } seq)
            {
                return false;
            }
            ServiceLog.Info($"[lianli-wireless] {label} sent to {macHex} (seq {seq})");
            return true;
        }
    }

    // Sends the first frame now and leaves the rest to SyncControlLocked; null when the send failed.
    private byte? QueueSequencedCommandLocked(Slv3DeviceRecord record, byte rfCmd, byte arg = 0, byte[]? data = null)
    {
        var key = Convert.ToHexString(record.Mac);
        _lastIssuedSeq.TryGetValue(key, out var lastIssued);
        var seq = Slv3Protocol.NextCmdSeq((byte)Math.Max(lastIssued, record.CmdSeq));
        if (!SendSequencedCommandLocked(record, rfCmd, seq, arg, data))
        {
            return null;
        }
        _lastIssuedSeq[key] = seq;
        _pendingCommands[key] = new Slv3PendingCommand(record.Mac, rfCmd, seq, SequencedCommandBudget - 1, arg, data);
        return seq;
    }

    /// <summary>
    /// Sets the duty a HydroShift II pump is driven at; 0% still runs it at the
    /// head's minimum RPM. Null stops driving it: an AIO with a saved screen keeps
    /// getting params at the default pump speed, any other gets none; nothing
    /// switches the AIO back from RF control. False for a MAC that is not a known
    /// HydroShift II.
    /// </summary>
    public bool SetPumpDuty(string macHex, int? percent)
    {
        if (!TryParseMac(macHex, out var mac))
        {
            return false;
        }
        var key = Convert.ToHexString(mac);
        lock (_lock)
        {
            if (percent is null)
            {
                // A held screen keeps the AIO under RF control; the next DriveTick drops it otherwise.
                if (_aioControl.TryGetValue(key, out var held) && held.Percent is not null)
                {
                    held.Percent = null;
                    ServiceLog.Info($"[lianli-wireless] HydroShift II {key} pump released");
                }
            }
            else
            {
                if (!TryFindRecordLocked(mac, out var record) || !record.IsHydroShift)
                {
                    return false;
                }
                if (!_aioControl.TryGetValue(key, out var control))
                {
                    control = new Slv3AioControl();
                    _aioControl[key] = control;
                    ServiceLog.Info($"[lianli-wireless] HydroShift II {key} pump driven by Nexus");
                }
                control.Percent = Math.Clamp(percent.Value, 0, 100);
            }
            _anyAioControlled = _aioControl.Count > 0;
            return true;
        }
    }

    private void RaiseAioSwitched(string macHex)
    {
        try
        {
            AioSwitched?.Invoke(macHex);
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[lianli-wireless] AIO switch subscriber failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Sends a held HydroShift II the switch to RF control again, which makes it redraw its
    /// own screen. No-op for an AIO Nexus is not holding.
    /// </summary>
    public void ResendAioSwitch(string macHex)
    {
        lock (_lock)
        {
            if (_aioControl.TryGetValue(macHex.ToUpperInvariant(), out var control))
            {
                control.Switched = false;
                control.SwitchSeq = 0;
            }
        }
    }

    /// <summary>The duty Nexus drives a HydroShift II pump at, or null when it is left alone.</summary>
    public int? GetPumpDuty(string macHex)
    {
        if (!TryParseMac(macHex, out var mac))
        {
            return null;
        }
        lock (_lock)
        {
            return _aioControl.TryGetValue(Convert.ToHexString(mac), out var control) ? control.Percent : null;
        }
    }

    /// <summary>
    /// Uploads one animation frame set to a bound fan chain exactly as
    /// L-Connect's SyncRgbData does: the header packet (index 0) four times
    /// ~20 ms apart, then each data packet once, addressed to the fan's
    /// current (channel, rxType) pipe. Returns false (and sends nothing) if
    /// the fan is unknown, not bound to us, or a send fails partway;
    /// <paramref name="effectIndexHex"/> carries the effect_index actually
    /// sent on success, so the caller can compare it against the fan's next
    /// device-list echo to detect a dropped push.
    /// </summary>
    public bool SendRgbFrame(
        string macHex, ReadOnlySpan<RgbColor> leds, int brightnessPercent, int intervalTicks, out string effectIndexHex, bool yieldToUploads = false, bool due = false) =>
        SendRgbData(macHex, Slv3RgbFrame.BuildFrameBuffer(leds, brightnessPercent), leds.Length, 1, intervalTicks, dataPasses: 1, out effectIndexHex, Slv3UploadKind.Frame, yieldToUploads, due);

    /// <summary>
    /// <see cref="SendRgbFrame"/> for a looping animation of
    /// <paramref name="frameCount"/> frames (R,G,B per LED, frame-major) that
    /// the chain plays on its own at <paramref name="intervalTicks"/> firmware ticks per frame;
    /// each data packet goes out twice.
    /// </summary>
    public bool SendRgbAnimation(
        string macHex, ReadOnlySpan<byte> frames, int ledCount, int frameCount, int intervalTicks,
        int brightnessPercent, out string effectIndexHex) =>
        SendRgbData(macHex, Slv3RgbFrame.BuildFrameBuffer(frames, brightnessPercent), ledCount, frameCount, intervalTicks, dataPasses: WindowDataPasses, out effectIndexHex, Slv3UploadKind.Animation);

    /// <summary>
    /// <see cref="SendRgbAnimation"/> for one rolling playback window, re-sent
    /// every fraction of a second while the chain keeps playing: uploaded with
    /// the window profile and a chain-safe effect index.
    /// </summary>
    public async Task<bool> SendRgbWindowAsync(
        string macHex, byte[] frames, int ledCount, int frameCount, int intervalTicks, int brightnessPercent, long windowId = -1) =>
        await SendRgbWindowResultAsync(macHex, frames, ledCount, frameCount, intervalTicks, brightnessPercent, windowId).ConfigureAwait(false) == WindowUploadResult.Sent;

    /// <summary>Why a window upload did or did not go out; <see cref="TooLarge"/> and <see cref="NotAdmitted"/> send nothing.</summary>
    public enum WindowUploadResult
    {
        Sent,
        Failed,
        TooLarge,
        // The TX budget did not admit it before its deadline; the chain keeps playing what it had.
        NotAdmitted,
    }

    /// <summary>The hub clock, which <see cref="DeviceWatch"/> stamps sends and echoes with.</summary>
    internal long NowMs => _nowMs();

    public async Task<WindowUploadResult> SendRgbWindowResultAsync(
        string macHex, byte[] frames, int ledCount, int frameCount, int intervalTicks, int brightnessPercent, long windowId = -1,
        Slv3UploadPriority priority = Slv3UploadPriority.Regular, int maxQueueMs = AdmitMaxWaitMs, bool rescue = false, int lateWithinMs = int.MaxValue)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var outcome = new UploadOutcome();
        var result = WindowUploadResult.Failed;
        try
        {
            result = await SendRgbWindowCoreAsync(macHex, frames, ledCount, frameCount, intervalTicks, brightnessPercent, outcome, priority, maxQueueMs, rescue, lateWithinMs).ConfigureAwait(false);
            return result;
        }
        finally
        {
            var ok = result == WindowUploadResult.Sent;
            // A size refusal happens before any radio traffic and is the ladder working, not an upload failure.
            if (result != WindowUploadResult.TooLarge)
            {
                Diag.OnUpload(macHex, _nowMs(), Slv3UploadKind.Window, ok, ElapsedMs(startedAt), windowId, ok ? Slv3UploadReason.Ok : outcome.Reason);
            }
        }
    }

    // Set under _lock at the failing send, so a parallel upload's timeout cannot be misattributed.
    private sealed class UploadOutcome
    {
        public Slv3UploadReason Reason = Slv3UploadReason.NotPrepared;
    }

    private Slv3UploadReason SendFailReasonLocked() =>
        _tx is { LastWriteTimedOut: true } ? Slv3UploadReason.TxTimeout : Slv3UploadReason.TxFail;

    private async Task<WindowUploadResult> SendRgbWindowCoreAsync(
        string macHex, byte[] frames, int ledCount, int frameCount, int intervalTicks, int brightnessPercent, UploadOutcome outcome, Slv3UploadPriority priority, int maxQueueMs, bool rescue, int lateWithinMs)
    {
        var raw = Slv3RgbFrame.BuildFrameBuffer(frames, brightnessPercent);
        if (!TryPrepareUpload(macHex, raw, ledCount, frameCount, intervalTicks, window: true, out var channel, out var rxType, out var packets, out var windowIndex, out var tooLarge))
        {
            return tooLarge ? WindowUploadResult.TooLarge : WindowUploadResult.Failed;
        }
        var firstPassesWritten = false;
        var uploadCounted = false;
        var throttled = false;
        var ticket = TxBudget.Enqueue(macHex, priority, latePasses: false);
        Slv3TxBudget.Ticket? lateTicket = null;
        Slv3TxBudget.Reservation? lateReservation = null;
        try
        {
            // Not an upload in flight while it queues, so a bind save is not starved by the wait. Bound by both the hub
            // clock and real time, so a stopped clock cannot hold the upload.
            var queuedAt = Stopwatch.GetTimestamp();
            var startMs = _nowMs();
            while (true)
            {
                lock (_lock)
                {
                    if (_tx is null)
                    {
                        outcome.Reason = SendFailReasonLocked();
                        return WindowUploadResult.Failed;
                    }
                    // Read at admission, so one upload is eased or not as a whole.
                    throttled = TxThrottled;
                    var headerRepeats = throttled ? WindowHeaderRepeatsThrottled : WindowHeaderRepeats;
                    if (TxBudget.TryAdmit(ticket, headerRepeats + WindowDataPasses * (packets.Length - 1)))
                    {
                        _uploadsInFlight++;
                        uploadCounted = true;
                        var burstMs = _nowMs();
                        for (var i = 0; i < headerRepeats; i++)
                        {
                            if (!SendRfPayloadLocked(channel, rxType, packets[0]))
                            {
                                outcome.Reason = SendFailReasonLocked();
                                return WindowUploadResult.Failed;
                            }
                        }
                        for (var pass = 0; pass < WindowDataPasses; pass++)
                        {
                            for (var p = 1; p < packets.Length; p++)
                            {
                                if (!SendRfPayloadLocked(channel, rxType, packets[p]))
                                {
                                    outcome.Reason = SendFailReasonLocked();
                                    return WindowUploadResult.Failed;
                                }
                            }
                        }
                        TxBudget.NoteBurst(headerRepeats + WindowDataPasses * (packets.Length - 1), _nowMs() - burstMs);
                        NoteConfigChangedLocked();
                        firstPassesWritten = true;
                        _admitWaitMs[macHex] = _nowMs() - startMs;
                        DeviceWatch.NoteSent(macHex, Convert.ToHexString(windowIndex), _nowMs(), ServiceLog.Info);
                        if (rescue)
                        {
                            DeviceWatch.NoteRescueUpload(macHex, Convert.ToHexString(windowIndex), _nowMs(), ServiceLog.Info);
                        }
                        break;
                    }
                    if (!TxBudget.Queued(ticket) || ElapsedMs(queuedAt) >= maxQueueMs || _nowMs() - startMs >= maxQueueMs)
                    {
                        TxBudget.Leave(ticket, timedOut: true);
                        outcome.Reason = Slv3UploadReason.AirBudget;
                        return WindowUploadResult.NotAdmitted;
                    }
                }
                await TxBudget.WaitForChangeAsync(maxQueueMs - (int)Math.Min(ElapsedMs(queuedAt), maxQueueMs)).ConfigureAwait(false);
            }

            var lateCost = WindowLatePasses * (packets.Length - 1);
            var latePasses = 0;
            string lateState;
            if (!WindowLatePassesPlanned)
            {
                lock (_lock)
                {
                    var late = _latePassCounts.GetValueOrDefault(macHex);
                    _latePassCounts[macHex] = (late.Done, late.Skipped + 1);
                }
                lateState = "skipped-plan";
            }
            else if (throttled)
            {
                lock (_lock)
                {
                    var late = _latePassCounts.GetValueOrDefault(macHex);
                    _rxBusyThrottledUploads++;
                    _latePassCounts[macHex] = (late.Done, late.Skipped + 1);
                }
                lateState = "skipped-throttled";
            }
            else
            {
                // The first passes are still on the air, so the late ones queue for the budget; only a window about to be
                // replaced anyway gives up. The wait is not an upload in flight, as above.
                var lateQueuedAt = Stopwatch.GetTimestamp();
                var lateStartMs = _nowMs();
                var lateMaxMs = Math.Min(LatePassDeferMaxMs, lateWithinMs - (lateStartMs - startMs));
                long? saveAtStart;
                lock (_lock)
                {
                    saveAtStart = _lastSaveSentMs;
                    lateTicket = TxBudget.Enqueue(macHex, priority, latePasses: true);
                }
                while (true)
                {
                    var finished = true;
                    lock (_lock)
                    {
                        var late = _latePassCounts.GetValueOrDefault(macHex);
                        if (TxThrottled)
                        {
                            _rxBusyThrottledUploads++;
                            _latePassCounts[macHex] = (late.Done, late.Skipped + 1);
                            lateState = "skipped-throttled";
                        }
                        else if (_lastSaveSentMs != saveAtStart)
                        {
                            // A save went out meanwhile; data parts after it would split the upload from its save.
                            _latePassCounts[macHex] = (late.Done, late.Skipped + 1);
                            lateState = "skipped-save";
                        }
                        else if (lateMaxMs > 0 && TxBudget.TryAdmit(lateTicket.Value, lateCost))
                        {
                            var waited = (int)Math.Max(ElapsedMs(lateQueuedAt), _nowMs() - lateStartMs);
                            lateState = waited == 0 ? "done" : $"done-deferred {waited}";
                            BookLatePassesLocked(macHex, lateCost);
                            lateReservation = TxBudget.Reserve(lateCost, resend: priority == Slv3UploadPriority.Recovery);
                            latePasses = WindowLatePasses;
                        }
                        else if (!TxBudget.Queued(lateTicket.Value))
                        {
                            _latePassCounts[macHex] = (late.Done, late.Skipped + 1);
                            lateState = "skipped-stale";
                        }
                        else if (ElapsedMs(lateQueuedAt) >= lateMaxMs || _nowMs() - lateStartMs >= lateMaxMs)
                        {
                            _latePassCounts[macHex] = (late.Done, late.Skipped + 1);
                            lateState = "skipped-budget";
                        }
                        else
                        {
                            finished = false;
                            lateState = "";
                        }
                        if (finished)
                        {
                            TxBudget.Leave(lateTicket.Value);
                        }
                    }
                    if (finished)
                    {
                        break;
                    }
                    if (uploadCounted)
                    {
                        EndUpload();
                        uploadCounted = false;
                    }
                    await TxBudget.WaitForChangeAsync((int)(lateMaxMs - Math.Min(ElapsedMs(lateQueuedAt), lateMaxMs))).ConfigureAwait(false);
                }
                if (!uploadCounted)
                {
                    BeginUpload();
                    uploadCounted = true;
                }
            }
            var windowIdxHex = Convert.ToHexString(windowIndex);
            DeviceWatch.NoteWindowDetail(macHex, windowIdxHex, packets.Length, lateState);
            if (priority == Slv3UploadPriority.Recovery && !rescue)
            {
                DeviceWatch.NoteForcedStart(macHex, windowIdxHex, packets.Length, lateState, _nowMs(), ServiceLog.Info);
            }
            // Late passes release the lock between packets so the device-list poll keeps running.
            for (var pass = 0; pass < latePasses; pass++)
            {
                await TxBudget.Wait(null, WindowLateGapMs).ConfigureAwait(false);
                for (var p = 1; p < packets.Length; p++)
                {
                    lock (_lock)
                    {
                        TxBudget.Take(lateReservation!);
                        if (_tx is null || !WriteRfPayloadLocked(channel, rxType, packets[p]))
                        {
                            outcome.Reason = SendFailReasonLocked();
                            return WindowUploadResult.Failed;
                        }
                    }
                }
            }
            DeviceWatch.NoteUploadDone(macHex, windowIdxHex, _nowMs());
            return WindowUploadResult.Sent;
        }
        finally
        {
            TxBudget.Leave(ticket);
            if (lateTicket is { } lt)
            {
                TxBudget.Leave(lt);
            }
            if (lateReservation is not null)
            {
                TxBudget.Release(lateReservation);
            }
            if (!firstPassesWritten && outcome.Reason != Slv3UploadReason.AirBudget)
            {
                DeviceWatch.NoteSendFailed(macHex);
            }
            if (uploadCounted)
            {
                EndUpload();
            }
        }
    }

    // A chain can misparse effect-index bytes as a bind target and re-bind off
    // our pipe, so the first three bytes are its own rx/channel/ordinal (a
    // misparse re-binds it in place). A chain ignores an upload carrying the
    // index it already reports, so the counter skips that value.
    private byte[] NextSafeEffectIndexLocked(Slv3DeviceRecord record)
    {
        byte[] idx;
        do
        {
            _effectCounter = (byte)(_effectCounter + 1);
            if (_effectCounter == 0)
            {
                _effectCounter = 1;
            }
            idx = new byte[] { record.RxType, record.Channel, BindOrdinalLocked(record.Mac), _effectCounter };
        }
        while (record.EffectIndex is { Length: 4 } && idx.AsSpan().SequenceEqual(record.EffectIndex));
        return idx;
    }

    private bool TryPrepareUpload(
        string macHex, byte[] raw, int ledCount, int frameCount, int intervalTicks, bool window,
        out byte channel, out byte rxType, out byte[][] packets, out byte[] effectIndex, out bool tooLarge)
    {
        tooLarge = false;
        if (IsWiredOnly(macHex))
        {
            channel = 0;
            rxType = 0;
            packets = Array.Empty<byte[]>();
            effectIndex = Array.Empty<byte>();
            return false;
        }
        channel = 0;
        rxType = 0;
        packets = Array.Empty<byte[]>();
        effectIndex = Array.Empty<byte>();
        if (!TryParseMac(macHex, out var mac))
        {
            return false;
        }
        lock (_lock)
        {
            if (_tx is null || !TryFindRecordLocked(mac, out var record) || !IsBoundToUsLocked(record))
            {
                return false;
            }
        }

        // Compression is the long step and raw is a private copy, so it runs outside the send lock.
        byte[] compressed;
        try
        {
            compressed = TinyUz.Compress(raw);
        }
        catch (InvalidOperationException)
        {
            tooLarge = true;
            return false;
        }

        lock (_lock)
        {
            if (_tx is null || !TryFindRecordLocked(mac, out var record) || !IsBoundToUsLocked(record))
            {
                return false;
            }

            if (window)
            {
                _windowCompressedBytes[macHex] = compressed.Length;
            }
            effectIndex = window
                ? NextSafeEffectIndexLocked(record)
                : Slv3RgbFrame.BuildEffectIndex(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            packets = Slv3RgbFrame.BuildPackets(
                record.Mac, _masterMac, effectIndex, compressed, ledCount, frameCount, intervalTicks);
            channel = record.Channel;
            rxType = record.RxType;
        }

        return true;
    }

    // A lost data packet fails the whole upload and multi-frame loops run to dozens of packets, so animations send each part twice.
    private bool SendRgbData(
        string macHex, byte[] raw, int ledCount, int frameCount, int intervalTicks, int dataPasses, out string effectIndexHex, Slv3UploadKind kind, bool yieldToUploads = false, bool due = false)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var outcome = new UploadOutcome();
        var ok = SendRgbDataCore(macHex, raw, ledCount, frameCount, intervalTicks, dataPasses, out effectIndexHex, outcome, yieldToUploads, due);
        // A frame yielding to the budget sent nothing; recording it every tick would push real uploads out of the ring.
        if (outcome.Reason == Slv3UploadReason.AirBudget)
        {
            return false;
        }
        Diag.OnUpload(macHex, _nowMs(), kind, ok, ElapsedMs(startedAt), -1, ok ? Slv3UploadReason.Ok : outcome.Reason);
        return ok;
    }

    private bool SendRgbDataCore(
        string macHex, byte[] raw, int ledCount, int frameCount, int intervalTicks, int dataPasses, out string effectIndexHex, UploadOutcome outcome, bool yieldToUploads, bool due)
    {
        effectIndexHex = "";
        if (!TryPrepareUpload(macHex, raw, ledCount, frameCount, intervalTicks, window: false, out var channel, out var rxType, out var packets, out var effectIndex, out _))
        {
            return false;
        }
        var cost = RgbHeaderRepeats + dataPasses * (packets.Length - 1);
        Slv3TxBudget.Reservation reservation;
        lock (_lock)
        {
            // A caller that sends every tick waits its turn behind queued window uploads; its next tick retries. Only near a
            // resend can that wait grow long, so a frame that is due goes ahead there.
            if (!(yieldToUploads && !(due && TxBudget.ResendRecent) ? TxBudget.YieldFrame(cost) : TxBudget.TryFrame(macHex, cost)))
            {
                outcome.Reason = Slv3UploadReason.AirBudget;
                return false;
            }
            reservation = TxBudget.Reserve(cost);
        }

        BeginUpload();
        try
        {
            var sent = SendRgbDataParts(macHex, channel, rxType, packets, effectIndex, dataPasses, out effectIndexHex, outcome, reservation);
            if (!sent)
            {
                DeviceWatch.NoteSendFailed(macHex);
            }
            return sent;
        }
        finally
        {
            TxBudget.Release(reservation);
            EndUpload();
        }
    }

    internal int UploadsInFlight
    {
        get
        {
            lock (_lock) return _uploadsInFlight;
        }
    }

    private void BeginUpload()
    {
        lock (_lock)
        {
            _uploadsInFlight++;
        }
    }

    private void EndUpload()
    {
        lock (_lock)
        {
            _uploadsInFlight--;
        }
    }

    /// <summary>Waits between header repeats; tests replace it with a virtual clock.</summary>
    internal Action<int> HeaderGap { get; set; } = Thread.Sleep;

    private bool SendRgbDataParts(string macHex, byte channel, byte rxType, byte[][] packets, byte[] effectIndex, int dataPasses, out string effectIndexHex, UploadOutcome outcome, Slv3TxBudget.Reservation reservation)
    {
        effectIndexHex = "";
        // The header gaps run with _lock RELEASED so the device-list poll keeps
        // running even with several chains streaming. The repeats are
        // identical, so a keepalive/poll frame slipping into a gap is harmless.
        for (var i = 0; i < RgbHeaderRepeats; i++)
        {
            if (i > 0)
            {
                HeaderGap(RgbHeaderGapMs);
            }
            if (!SendRfPayload(channel, rxType, packets[0], outcome, reservation))
            {
                return false;
            }
        }

        // Data parts carry the reassembly sequence - send them contiguously under
        // one lock so a concurrent frame can't split them.
        lock (_lock)
        {
            if (_tx is null)
            {
                outcome.Reason = Slv3UploadReason.TxFail;
                return false;
            }
            for (var pass = 0; pass < dataPasses; pass++)
            {
                for (var p = 1; p < packets.Length; p++)
                {
                    TxBudget.Take(reservation);
                    if (!SendRfPayloadLocked(channel, rxType, packets[p]))
                    {
                        outcome.Reason = SendFailReasonLocked();
                        return false;
                    }
                }
            }
            NoteConfigChangedLocked();
            DeviceWatch.NoteSent(macHex, Convert.ToHexString(effectIndex), _nowMs(), ServiceLog.Info, live: true);
        }

        effectIndexHex = Convert.ToHexString(effectIndex);
        return true;
    }

    // Same as SendRfPayloadLocked but takes _lock itself, for callers that pace
    // sends across released-lock gaps (SendRgbFrame's header repeats).
    private bool SendRfPayload(byte channel, byte rxType, byte[] payload, UploadOutcome outcome, Slv3TxBudget.Reservation reservation)
    {
        lock (_lock)
        {
            if (_tx is null)
            {
                outcome.Reason = Slv3UploadReason.TxFail;
                return false;
            }
            TxBudget.Take(reservation);
            if (SendRfPayloadLocked(channel, rxType, payload))
            {
                return true;
            }
            outcome.Reason = SendFailReasonLocked();
            return false;
        }
    }

    // Caller holds _lock.
    private bool SendRfPayloadLocked(byte channel, byte rxType, byte[] payload)
    {
        TxBudget.Add(1);
        var sent = WriteRfPayloadLocked(channel, rxType, payload);
        if (_stopFlush && !sent)
        {
            _stopFailed++;
        }
        return sent;
    }

    // L-Connect SendRfData attempts every chunk whatever an earlier one returned. A write that
    // times out ends the frame and the rest of the poll's sends, so a stalled TX costs one timeout under the lock.
    private bool WriteRfPayloadLocked(byte channel, byte rxType, byte[] payload)
    {
        if (_pollSendsActive && _txStalledThisPoll)
        {
            return false;
        }
        TxBudget.NoteWrite(control: payload[1] != Slv3Protocol.RfRgbSync);
        _txPayloads.Add(_nowMs());
        var sent = true;
        foreach (var frame in Slv3Protocol.BuildUsbSendRf(channel, rxType, payload))
        {
            var written = _tx!.RfSend(frame);
            _txLog.NoteWrite(_nowMs(), written, written ? 0 : _tx.LastWriteError);
            if (written)
            {
                continue;
            }
            sent = false;
            if (_tx.LastWriteTimedOut)
            {
                _txStalledThisPoll = _pollSendsActive;
                break;
            }
        }
        return sent;
    }

    /// <summary>RF payloads handed to the TX over the last second.</summary>
    internal int RecentAirSends() => TxBudget.Count();

    /// <summary>Wall clock for <see cref="TryReadRfClock"/>; tests replace it.</summary>
    internal Func<long> UtcTicks { get; set; } = () => DateTime.UtcNow.Ticks;

    /// <summary>
    /// Reads the RX master clock (0.625 ms ticks, GetMac [7..10]) with the
    /// wall-clock ms at the midpoint of the round trip. A chain plays frame
    /// floor(clock / interval) mod frameCount of its uploaded loop.
    /// </summary>
    public bool TryReadRfClock(out uint rfTimer, out double utcMs)
    {
        rfTimer = 0;
        utcMs = 0;
        lock (_lock)
        {
            if (_tx is null)
            {
                return false;
            }
            var before = UtcTicks();
            if (!_tx.RfSend(Slv3Protocol.BuildGetMac(_channel)))
            {
                return false;
            }
            var reply = _tx.RfRead(Slv3Protocol.UsbPacketSize);
            _txLog.NoteReply(_nowMs(), reply);
            var after = UtcTicks();
            if (!Slv3Protocol.TryParseGetMac(reply, out _, out rfTimer, out _))
            {
                return false;
            }
            utcMs = ((before + after) / 2.0 - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMillisecond;
            return true;
        }
    }

    /// <summary>
    /// Sets a fan chain's port duty target for the next PWM sync: null
    /// releases the port (UnsetPwmLocked says what it is
    /// sent), otherwise a manual percent (0..100). Takes
    /// effect on the connection worker's next DriveTick, where the reported
    /// duty's drift from the new target sends the bind/PWM frame. Returns
    /// false for a malformed MAC or a port outside
    /// [0, <see cref="Slv3Protocol.PortsPerRecord"/>).
    /// </summary>
    public bool SetPortDuty(string macHex, int port, int? percent)
    {
        if (IsWiredOnly(macHex))
        {
            return false;
        }
        if (!TryParseMac(macHex, out var mac))
        {
            return false;
        }
        if (port < 0 || port >= Slv3Protocol.PortsPerRecord)
        {
            return false;
        }
        lock (_lock)
        {
            var key = Convert.ToHexString(mac);
            if (!_dutyTargets.TryGetValue(key, out var targets))
            {
                targets = new int?[Slv3Protocol.PortsPerRecord];
                _dutyTargets[key] = targets;
            }
            targets[port] = percent is null ? null : Math.Clamp(percent.Value, 0, 100);
            NotePortReleaseLocked(key, port, percent is null);
        }
        return true;
    }

    /// <summary>True while Nexus holds a duty on this HydroShift II's pump.</summary>
    public bool IsPumpDriven(string macHex)
    {
        if (!TryParseMac(macHex, out var mac))
        {
            return false;
        }
        lock (_lock)
        {
            return _aioControl.TryGetValue(Convert.ToHexString(mac), out var held) && held.Percent is not null;
        }
    }

    // The stop write: set under _lock for the length of one duty-only pass.
    private bool _stopFlush;
    private int _stopFailed;

    /// <summary>
    /// Service stop, where no tick follows: sends the pending port and pump duties once, on the caller's thread,
    /// without the rest of a tick (LCD, heartbeat, save-config, poll) and without the send throttles that would
    /// silently skip an unchanged tuple (the HydroShift II fan retry window, the unconfirmed-resend window).
    /// Takes the hub lock for the pass, waiting at most <c>wait</c>, so it runs between two ticks, never inside one.
    /// <paramref name="setTargets"/> runs inside that one hold, so the target updates it makes (each also takes the lock) are
    /// bounded by the same wait; it returns whether anything was driven, and false skips the pass. False when the lock stayed
    /// busy (the targets are then still stored, late, for the next tick), the transmitter is closed or any frame failed to go out; a chain whose duty already matches what it reports sends nothing and counts as done.
    /// </summary>
    public bool FlushDutiesNow(TimeSpan wait, Func<bool>? setTargets = null)
    {
        var started = Environment.TickCount64;
        var aio = _anyAioControlled || _anyAioBound;
        var aioSensors = aio ? ReadAioSensors() : default;
        var aioScreens = aio ? ReadAioScreens() : null;
        // The bound AIO list is read under the hub lock, so it waits no longer than the pass itself does.
        var boundKeys = aio ? BoundAioKeysWithin(aioScreens, wait) : null;
        var aioScaled = boundKeys is null ? null : ScaleAios(boundKeys, aioScreens);
        // Bounded: a tick that is stuck in a transmit timeout holds the lock, and the stop must not wait on it for good.
        var left = wait - TimeSpan.FromMilliseconds(Environment.TickCount64 - started);
        if (!Monitor.TryEnter(_lock, left > TimeSpan.Zero ? left : TimeSpan.Zero))
        {
            // The pass is lost, but the targets are not: stored late (this thread may wait on the lock, the caller's deadline does not)
            // so the next tick before the process exits still sends them.
            ServiceLog.Warn("[lianli-wireless] hub busy at stop; storing the safe duties for the next tick");
            setTargets?.Invoke();
            return false;
        }
        try
        {
            // The target setters take this lock again on this thread (it is reentrant), so they are bounded by the same wait.
            if (setTargets is not null && !setTargets())
            {
                return true;
            }
            if (_tx is not { IsOpen: true })
            {
                return false;
            }
            _stopFlush = true;
            _stopFailed = 0;
            try
            {
                return RunPassLocked(() =>
                {
                    SyncPwmLocked();
                    SyncAioLocked(aioSensors, aioScreens, aioScaled);
                    return _stopFailed == 0;
                });
            }
            finally
            {
                _stopFlush = false;
            }
        }
        finally
        {
            Monitor.Exit(_lock);
        }
    }

    /// <summary>
    /// Sets one duty for every radiator fan slot of a HydroShift II under a single lock, so a
    /// poll never sees a partial tuple. Null releases them. False for a malformed MAC.
    /// </summary>
    public bool SetRadiatorFanDuty(string macHex, int? percent)
    {
        if (IsWiredOnly(macHex) || !TryParseMac(macHex, out var mac))
        {
            return false;
        }
        lock (_lock)
        {
            var key = Convert.ToHexString(mac);
            if (!_dutyTargets.TryGetValue(key, out var targets))
            {
                targets = new int?[Slv3Protocol.PortsPerRecord];
                _dutyTargets[key] = targets;
            }
            var value = percent is null ? (int?)null : Math.Clamp(percent.Value, 0, 100);
            for (var port = 0; port < Slv3Protocol.HydroShiftPumpPort; port++)
            {
                targets[port] = value;
                NotePortReleaseLocked(key, port, value is null);
            }
        }
        return true;
    }

    /// <summary>Current duty target for a chain's port (null = none).</summary>
    public int? GetPortDuty(string macHex, int port)
    {
        if (!TryParseMac(macHex, out var mac) || port < 0 || port >= Slv3Protocol.PortsPerRecord)
        {
            return null;
        }
        lock (_lock)
        {
            var key = Convert.ToHexString(mac);
            return _dutyTargets.TryGetValue(key, out var targets) ? targets[port] : null;
        }
    }

    /// <summary>Sets our operating channel; must be the default or an odd value (firmware rejects even). Every device bound to us is retargeted at once.</summary>
    public bool SetChannel(int channel)
    {
        if (channel != Slv3Protocol.DefaultChannel && (channel < 1 || channel > Slv3Protocol.MaxChannel || channel % 2 == 0))
        {
            return false;
        }
        lock (_lock)
        {
            _channel = (byte)channel;
            State.Channel = channel;
            // A channel move is intended, not a misread, so it skips the mismatch persistence gate.
            foreach (var intent in _intents.Values)
            {
                intent.Confirmed = false;
            }
            // L-Connect SwitchChannel: every chain kept bound reports the old channel and is walked over by the reconcile.
            RunPassLocked(() =>
            {
                ReconcileLocked();
                return true;
            });
        }
        return true;
    }

    /// <summary>
    /// System suspend: SaveCfg repeated at MasterDevice.SaveConfig's cadence so the
    /// bindings reach device flash before power drops. The whole sequence runs on the
    /// returned background task; the call waits only for the first attempt, and at
    /// most <see cref="SuspendFirstSendCapMs"/>, so a stuck write cannot hold the
    /// caller. The lock is never held across a wait, a send that finds it busy is
    /// skipped, and a down link or disposed hub ends the sequence at once. While a
    /// HydroShift II is forced dark no send goes out; if none did, one is owed after release.
    /// </summary>
    public Task OnSystemSuspending()
    {
        Diag.Event("suspend");
        Volatile.Write(ref _powerQuietUntilMs, long.MaxValue);
        int suspendGen;
        lock (_suspendStateLock)
        {
            // Clears a latch left by a suspend that never resumed, so ticks during this sequence send the user's brightness again.
            _suspendZeroAioBrightness = false;
            suspendGen = ++_suspendGeneration;
        }
        if (_disposed || !IsConnected)
        {
            return Task.CompletedTask;
        }
        var firstAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sequence = Task.Run(() =>
        {
            var sent = 0;
            try
            {
                for (var i = 1; i <= SuspendSaveCfgSends; i++)
                {
                    if (i > 1)
                    {
                        // Gap between tries per MasterDevice.SaveConfig, outside the lock.
                        SleepMs(SuspendSaveCfgGapMs);
                        if (!IsCurrentSuspendGeneration(suspendGen))
                        {
                            break;
                        }
                    }
                    var result = TrySuspendSaveCfg(i, sent > 0);
                    firstAttempted.TrySetResult();
                    if (result == SuspendSend.Down)
                    {
                        break;
                    }
                    sent += result == SuspendSend.Sent ? 1 : 0;
                }
                // Zero AIO RF brightness only after the last SaveCfg so SaveCfg never captures 0 into flash.
                TrySuspendZeroAioBrightness(suspendGen);
                ServiceLog.Info($"[lianli-wireless] suspend SaveCfg sent {sent}/{SuspendSaveCfgSends}");
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[lianli-wireless] suspend SaveCfg failed: {ex.Message}");
            }
            finally
            {
                firstAttempted.TrySetResult();
            }
        });
        firstAttempted.Task.Wait(SuspendFirstSendCapMs);
        return sequence;
    }

    private enum SuspendSend { Sent, Skipped, Held, Failed, Down }

    private bool IsCurrentSuspendGeneration(int suspendGen)
    {
        lock (_suspendStateLock)
        {
            return _suspendGeneration == suspendGen;
        }
    }

    private void TrySuspendZeroAioBrightness(int suspendGen)
    {
        if (!IsCurrentSuspendGeneration(suspendGen))
        {
            return;
        }
        bool blackoutOn;
        try
        {
            blackoutOn = SleepBlackoutEnabled?.Invoke() == true;
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[lianli-wireless] suspend sleep blackout check failed: {ex.Message}");
            return;
        }
        if (!blackoutOn || !(_anyAioControlled || _anyAioBound))
        {
            return;
        }
        var aioSensors = ReadAioSensors();
        var aioScreens = ReadAioScreens();
        if (!Monitor.TryEnter(_lock, SuspendLockWaitMs))
        {
            ServiceLog.Warn("[lianli-wireless] suspend AIO brightness zero skipped, hub busy");
            return;
        }
        try
        {
            if (_disposed || !IsConnected || _tx is not { IsOpen: true })
            {
                return;
            }
            lock (_suspendStateLock)
            {
                if (_suspendGeneration != suspendGen)
                {
                    return;
                }
                Volatile.Write(ref _suspendZeroSinceMs, _nowMs());
                _suspendZeroAioBrightness = true;
            }
            foreach (var record in _lastFanRecords)
            {
                if (!record.IsHydroShift || !IsBoundToUsLocked(record))
                {
                    continue;
                }
                var key = Convert.ToHexString(record.Mac);
                Slv3AioScreen screen = default;
                var screenSet = aioScreens is not null && aioScreens.TryGetValue(key, out screen);
                if (!_aioControl.TryGetValue(key, out var control) && !screenSet)
                {
                    continue;
                }
                var rpm = control?.Percent is int percent
                    ? Slv3Protocol.HydroShiftPumpRpm(percent, record.DevType)
                    : Slv3Protocol.HydroShiftDefaultPumpRpm;
                var shown = (screenSet ? screen : Slv3AioScreen.Default) with { Brightness = 0 };
                _aioForcedDark.Add(key);
                _saveHeld = true;
                _forcedDarkLastPass = true;
                var block = Slv3Protocol.BuildAioParamBlock(
                    aioSensors, Slv3Protocol.HydroShiftPumpTimer(rpm, record.DevType),
                    shown,
                    RadiatorFanRpm(record));
                var payload = Slv3Protocol.BuildAioParams(record.Mac, _masterMac, record.RxType, record.Channel, BindOrdinalLocked(record.Mac), block);
                SendRfPayloadLocked(record.Channel, record.RxType, payload);
            }
        }
        finally
        {
            Monitor.Exit(_lock);
        }
    }

    private SuspendSend TrySuspendSaveCfg(int number, bool alreadySent)
    {
        if (!Monitor.TryEnter(_lock, SuspendLockWaitMs))
        {
            ServiceLog.Warn($"[lianli-wireless] suspend SaveCfg {number} skipped, hub busy");
            return SuspendSend.Skipped;
        }
        try
        {
            if (_disposed || !IsConnected || _tx is not { IsOpen: true })
            {
                return SuspendSend.Down;
            }
            // Checked under the lock that every dark brightness is sent under, so none can land between the check and the save.
            if (SaveCfgHeldLocked())
            {
                if (!alreadySent)
                {
                    _pendingHeldSave ??= "suspend";
                }
                return SuspendSend.Held;
            }
            return SendSaveCfgLocked("suspend") ? SuspendSend.Sent : SuspendSend.Failed;
        }
        finally
        {
            Monitor.Exit(_lock);
        }
    }

    // One lock wait, one TX write timeout (the transport's pipe timeout) and a margin.
    private const int SuspendLockWaitDefaultMs = 300;
    private const int SuspendWriteTimeoutMs = 500;
    private const int SuspendCapMarginMs = 100;
    internal int SuspendLockWaitMs { get; init; } = SuspendLockWaitDefaultMs;
    internal int SuspendFirstSendCapMs { get; init; } = SuspendLockWaitDefaultMs + SuspendWriteTimeoutMs + SuspendCapMarginMs;
    private const int SuspendSaveCfgSends = 3;
    private const int SuspendSaveCfgGapMs = 200;

    private static bool TryParseMac(string macHex, out byte[] mac)
    {
        mac = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(macHex))
        {
            return false;
        }
        var clean = macHex.Replace(":", "").Replace("-", "").Trim();
        if (clean.Length != Slv3Protocol.MacLength * 2)
        {
            return false;
        }
        try
        {
            mac = Convert.FromHexString(clean);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            try { DisplayWatch?.Dispose(); } catch { /* best effort */ }
            _lockState?.Changed -= OnLockDiag;
            DisconnectLocked();
        }
        Diag.Dispose();
    }

    // L-Connect bind_to_master with its target_rx_type; Unbinding aims the chain at a zero master.
    private sealed class BindIntent
    {
        public BindIntent(byte targetRx) => TargetRx = targetRx;

        public byte TargetRx;
        public bool Unbinding;
        // Started by a manual Bind; with the lock off it is sent until the chain confirms.
        public bool Manual;
        public bool NoSlotLogged;
        public int Sends;
        public int MismatchPolls;
        public bool Confirmed;
        public long CountedPoll = -1;
        public long MismatchSinceMs;
        public string? MismatchRecord;
        public int DifferingStreak;
        public int MatchStreak;
        public long MatchCountedPoll = -1;
        public long LastHeardEpoch;
        // The reported record that passed the gate for a bind in flight; resends go out only from a poll that still reports it.
        public string? GatedReported;
        public long NextSendMs;
        public long StartedMs;
    }

    // An unbind waiting for the chain's wireless theme switch to clear; ClearedAtMs is when the bits were seen cleared and the config save went out.
    private sealed class DeferredUnbind(long deadlineMs, string macHex)
    {
        public long DeadlineMs { get; set; } = deadlineMs;
        public bool Extended { get; set; }
        public bool HeldByScreen { get; set; }
        public string MacHex { get; } = macHex;
        public long ClearedAtMs { get; set; } = -1;
        public bool SavedAgain { get; set; }
    }

    private readonly record struct Slv3PendingCommand(byte[] Mac, byte RfCmd, byte TargetSeq, int SendsRemaining, byte Arg = 0, byte[]? Data = null);

    // BlindMsAtSeen = the hub's blind total at that sighting, so expiry can leave out later blind time.
    private readonly record struct Slv3KnownChain(Slv3DeviceRecord Record, long LastSeenMs, long Poll, long BlindMsAtSeen);

    private readonly record struct Slv3Unconfirmed(long FirstPoll, long LastPoll, int Sightings);

    private readonly record struct Slv3BindingLog(long LastMs, int Unlogged);

    private readonly record struct Slv3IdentityLog(long LastMs, Slv3DeviceRecord Logged, Slv3DeviceRecord Seen, int Suppressed);

    // SwitchSeq is the cmdSeq of the last RF_AioSwitchWireless sent; 0 = none in flight.
    private sealed class Slv3AioControl
    {
        /// <summary>The pump duty Nexus drives; null while only the screen is held.</summary>
        public int? Percent;
        public byte SwitchSeq;
        public bool Switched;
    }
}
