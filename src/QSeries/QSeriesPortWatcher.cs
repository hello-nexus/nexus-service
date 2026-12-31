using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AdvancedSharpAdbClient;
using AdvancedSharpAdbClient.DeviceCommands;
using AdvancedSharpAdbClient.Models;
using AdvancedSharpAdbClient.Receivers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Common;
using Nexus.Service.Common.ExternalTools;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Models.Panel;
using Nexus.Service.Models.Peripherals.QSeries;
using Nexus.Service.Panel;
using Nexus.Service.Peripherals.Hyte.QSeriesCooler;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Platform.Windows;
#if WINDOWS
using Microsoft.Win32;
#endif

namespace Nexus.Service.QSeries;

/// <summary>
/// Keeps <c>adb reverse tcp:{servicePort} tcp:{tunnelPort}</c> alive on an
/// attached HYTE Q60 / Q80 panel so its Android shell
/// (<c>com.hellonexus.qshell</c>) can load the Nexus panel SPA from
/// <c>http://localhost:{servicePort}</c>. The host-side target is the dedicated
/// panel tunnel listener (<see cref="Nexus.Service.Panel.PanelTunnelMonitor"/>)
/// when it bound, so inbound activity there attributably proves the physical
/// panel is alive; the device-side port the panel connects to never changes.
/// The reverse is owned by the host adb-server; if that server dies the
/// reverse evaporates and the panel WebSocket goes silent.
///
/// USB-FFS adbd is fragile: cycling the host adb-server mid-stream can wedge the
/// device daemon into <c>offline</c>, which can't be cleared from the host without
/// root. Recovery: per-tick USB reset for a device stuck offline (a hub port
/// cycle, or <c>pnputil /restart-device</c> when the cycle cannot be confirmed; either
/// restarts device-side adbd), plus an optional
/// promote to adb-over-TCP when the panel has a LAN IP (dormant on stock touch-less
/// units that can't enter WiFi creds), persisted to
/// <c>&lt;data-root&gt;/Nexus/devices/transports/qseries-transports.json</c>.
///
/// Every pass is idempotent: an already-applied reverse / already-promoted device
/// is left alone, and adb-server-down / device-detached turn into no-ops that
/// recover on a later tick.
/// </summary>
public sealed class QSeriesPortWatcher : BackgroundService
{
    /// <summary>
    /// Keep-alive cadence. 10 s is shorter than the panel's reconnect backoff cap
    /// (30 s) so a dropped reverse is re-applied before a user-visible stall.
    /// </summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);

    /// <summary>
    /// <c>ro.product.model</c> values that mark a Q-series panel. THICC_Q_Series is
    /// a legacy pre-release model name, kept so a firmware downgrade still matches.
    /// </summary>
    private static readonly HashSet<string> QSeriesModels = new(StringComparer.OrdinalIgnoreCase)
    {
        "HYTE_Q60_Display",
        "HYTE_Q80_Display",
        "THICC_Q_Series",
    };

    /// <summary>
    /// MediaTek USB vendor id - the Q60/Q80 panel's SoC, seen when the Android
    /// panel is in adb mode. Generic to MediaTek, so it's a presence hint used
    /// alongside the Q-series cooler's own VID/PID, never an identity proof.
    /// </summary>
    private const int MediaTekAdbVendorId = 0x0E8D;

    /// <summary>
    /// How long a Q-series serial must stay adb-<c>offline</c> before a USB reset.
    /// Longer than the natural ~5–15 s offline blip while adb-server re-handshakes,
    /// so a recovery already underway isn't churned.
    /// </summary>
    private static readonly TimeSpan OfflineRecoveryThreshold = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Minimum gap between USB resets for one instance - stops a physically-dead
    /// device from being reset every tick. 2 min lets one reset's recovery complete.
    /// </summary>
    private static readonly TimeSpan RecoveryCooldown = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long a panel may sit present-on-USB but absent from the adb device list
    /// before the devnode is reset. Longer than <see cref="OfflineRecoveryThreshold"/>
    /// because a reboot legitimately takes the panel off the list for tens of seconds
    /// (the escalation reboot's own re-enumeration must not trip this).
    /// </summary>
    private static readonly TimeSpan AdbInvisibleRecoveryThreshold = TimeSpan.FromSeconds(90);

    /// <summary>
    /// After a host resume, how long a changed transport id is treated as the USB
    /// stack re-enumerating rather than a reseat. A resume always re-enumerates, so
    /// without this every sleep/wake cycle rebooted the panel, and each reboot is
    /// another chance for the MediaTek driver to bind the composite parent and take
    /// the panel off adb entirely. Covers the observed resume-to-adb gap (~13 s worst
    /// case in the field logs) with margin; a genuinely wedged panel is still
    /// recovered by the liveness-gated escalation reboot.
    /// </summary>
    private static readonly TimeSpan ResumeSettleWindow = TimeSpan.FromSeconds(60);

    private readonly int _servicePort;
    /// <summary>Device-side reverse spec - the port qshell connects to on the
    /// panel's loopback. Never changes: qshell hardcodes it.</summary>
    private readonly string _deviceSpec;
    /// <summary>Host-side reverse target: the tunnel listener when it bound,
    /// else the main service port (legacy mapping).</summary>
    private readonly string _hostSpec;
    private readonly TimedAdbClient _client;
    private readonly QSeriesTransportStore _transportStore;
    private readonly HardwarePresence _presence;
    private readonly DeviceControlGate _gate;
    private readonly IConfigStore _configStore;

    /// <summary>
    /// Tunnel liveness monitor; when active, its inbound-activity timestamp is
    /// the escalation gate's liveness signal. Null in tests / when the tunnel
    /// port failed to bind - the record-based legacy gate applies then.
    /// </summary>
    private readonly Nexus.Service.Panel.PanelTunnelMonitor? _tunnelMonitor;

    /// <summary>
    /// Panel registry, read-only here, to check whether the Q-series panel has
    /// re-contacted the service (its record's <c>LastSeenAt</c>) after a host
    /// restart - the legacy liveness gate for the escalation reboot, used only
    /// when <see cref="_tunnelMonitor"/> is inactive. Any local client's GET of
    /// the device record bumps <c>LastSeenAt</c>, so this signal cannot tell
    /// the physical panel from an open desktop dashboard.
    /// </summary>
    private readonly PanelDeviceRegistry _panelDevices;

    private readonly IAdbDeviceRegistry? _deviceRegistry;

    // Registry is keyed by package name, so one panel per host is tracked; null when unregistered.
    private string? _registeredSerial;

    /// <summary>When each serial's standing reverse was applied; keeps the steady-state path quiet and anchors the tunnel-silence check.</summary>
    private readonly Dictionary<string, TimeSpan> _reverseAppliedAtBySerial = new(StringComparer.Ordinal);

    /// <summary>
    /// Serials whose reverse was force-refreshed (remove + re-add) this run. The
    /// first tick after a (re)start tears the reverse down and re-adds it to clear a
    /// soft wedge - an entry <c>adb reverse --list</c> still shows but that passes no
    /// traffic; later ticks keep the quiet rebind. Cleared on adb-server death and
    /// on detach.
    /// </summary>
    private readonly HashSet<string> _reverseRefreshedThisRun = new(StringComparer.Ordinal);

    /// <summary>Serials we've already logged "no LAN IP" for, so a USB-only unit
    /// doesn't repeat that line every tick. Cleared on adb-server death.</summary>
    private readonly HashSet<string> _lanIpUnavailableLogged = new(StringComparer.Ordinal);

    /// <summary>
    /// In-memory mirror of the on-disk transport store (USB serial -> promoted TCP
    /// transport). Mutated in place, never reassigned, so readonly.
    /// </summary>
    private readonly Dictionary<string, QSeriesTransportRecord> _promoted;

    /// <summary>
    /// Serials seen ONLINE as Q-series this run (model-string match). An <c>offline</c>
    /// entry's model field is unreliable, so re-identify by membership here. Never
    /// removed from - it is the identity proof the USB-reset paths gate on, so an entry
    /// must outlive the detach that recovery is trying to undo.
    /// </summary>
    private readonly HashSet<string> _knownQSeriesSerials = new(StringComparer.Ordinal);

    /// <summary>Guards <see cref="_knownQSeriesSerials"/> across threads. The tick
    /// loop adds to it while the power hooks and Program.FastServiceShutdown read
    /// it, and nothing stops the tick loop first: the SCM path exits the process
    /// without app.StopAsync. Every other read runs on the tick thread itself.</summary>
    private readonly object _knownQSeriesSerialsLock = new();

    /// <summary>
    /// First time a serial was seen <c>offline</c> this run. Cleared when it returns
    /// online or leaves the adb list.
    /// </summary>
    private readonly Dictionary<string, TimeSpan> _offlineSince = new(StringComparer.Ordinal);

    /// <summary>
    /// Offline serials whose USB instance proved non-MediaTek (a phone, not the
    /// panel), excluded from offline recovery so the per-tick pass never USB-resets
    /// someone's phone. Cleared on detach so a replug reclassifies.
    /// </summary>
    private readonly HashSet<string> _offlineNonQSeriesSerials = new(StringComparer.Ordinal);

    /// <summary>Serial -> last USB instance-id lookup time; the lookup runs on the
    /// recovery-threshold cadence, not per tick.
    /// Cleared when the serial returns online or detaches.</summary>
    private readonly Dictionary<string, TimeSpan> _lastInstanceIdLookupBySerial = new(StringComparer.Ordinal);

    /// <summary>
    /// Serial -> last instance-id lookup for the present-but-invisible path. Separate
    /// from <see cref="_lastInstanceIdLookupBySerial"/> because that one is cleared
    /// whenever a serial is absent from the adb device list - always true here.
    /// Cleared when a Q-series becomes visible again.
    /// </summary>
    private readonly Dictionary<string, TimeSpan> _lastInvisibleLookupBySerial = new(StringComparer.Ordinal);


    /// <summary>
    /// Signature last logged while Q-series hardware was present with no online
    /// Q-series visible to adb; null while one is online. Gates the diagnostic to
    /// one line per state change instead of per tick.
    /// </summary>
    private string? _adbVisibilitySignature;

    /// <summary>Automatic USB resets allowed while adb lists the panel unauthorized.</summary>
    internal const int MaxUnauthorizedResets = 2;

    /// <summary>Q-series serial adb lists as unauthorized this tick, else null.</summary>
    private string? _unauthorizedSerial;

    /// <summary>Test seam: the unauthorized serial a tick would latch from adb.</summary>
    internal string? UnauthorizedSerialForTest { set => _unauthorizedSerial = value; }

    /// <summary>Test seam: the devnode lookup the invisible-panel recovery runs; null on a real host.</summary>
    internal Func<string, string?>? FindUsbInstanceIdOverride { get; init; }

    /// <summary>Test seam: the USB reset the invisible-panel recovery issues; null on a real host.</summary>
    internal Func<string, bool>? ResetPanelUsbOverride { get; init; }

    /// <summary>Automatic USB resets issued while unauthorized, for the attached Q-series as a whole (one panel per host).</summary>
    private int _unauthorizedResets;

    private bool _unauthorizedCapLogged;

    private readonly AdbUserKeyGuard _adbKeyGuard = new();

    /// <summary>
    /// Last USB reset time per USB instance id (the granularity a reset acts on).
    /// A different replugged device gets its own cooldown.
    /// </summary>
    private readonly Dictionary<string, TimeSpan> _lastRecoveryByInstanceId = new(StringComparer.Ordinal);
    private readonly QSeriesCycleBackoff _cycleBackoff = new();

    private readonly Dictionary<string, TimeSpan> _cycleAtBySerial = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Records one of our own port cycles with the backoff and the reseat tracker.</summary>
    private int NoteOwnPortCycle(string serial, bool forced)
    {
        var now = MonotonicNow();
        _cycleAtBySerial[serial] = now;
        QSeriesUsbSwitchTracker.Shared.NoteOwnCycle(now);
        return _cycleBackoff.RecordCycle(serial, now, forced);
    }

    /// <summary>Elapsed-time clock; counts suspended time and never follows a wall-clock step.</summary>
    private TimeSpan MonotonicNow() => HostClock.MonotonicNow(_clock);

    private long MonotonicMs() => HostClock.MonotonicMs(_clock);

    private static long Ms(TimeSpan monotonic) => (long)monotonic.TotalMilliseconds;

    public QSeriesPortWatcher(int servicePort, HardwarePresence presence, PanelDeviceRegistry panelDevices, DeviceControlGate gate, IConfigStore configStore, IAdbDeviceRegistry? deviceRegistry = null, Nexus.Service.Panel.PanelTunnelMonitor? tunnelMonitor = null, Nexus.Service.Devices.Firmware.FlashGate? flashGate = null)
        : this(servicePort, presence, panelDevices, gate, configStore, new QSeriesTransportStore(), deviceRegistry, tunnelMonitor, flashGate) { }

    /// <summary>Test seam: inject a store pointing at a tmp path, the clock and the adb client.</summary>
    internal QSeriesPortWatcher(int servicePort, HardwarePresence presence, PanelDeviceRegistry panelDevices, DeviceControlGate gate, IConfigStore configStore, QSeriesTransportStore transportStore, IAdbDeviceRegistry? deviceRegistry = null, Nexus.Service.Panel.PanelTunnelMonitor? tunnelMonitor = null, Nexus.Service.Devices.Firmware.FlashGate? flashGate = null, TimeProvider? clock = null, TimedAdbClient? adbClient = null)
    {
        _clock = clock ?? HostClock.Instance;
        _runStartedAt = MonotonicNow();
        _servicePort = servicePort;
        _presence = presence;
        _panelDevices = panelDevices;
        _gate = gate;
        _configStore = configStore;
        _deviceRegistry = deviceRegistry;
        _tunnelMonitor = tunnelMonitor;
        _flashGate = flashGate;
        _deviceSpec = $"tcp:{servicePort}";
        _hostSpec = tunnelMonitor?.Port is int tunnelPort ? $"tcp:{tunnelPort}" : $"tcp:{servicePort}";
        _client = adbClient ?? new TimedAdbClient();
        _transportStore = transportStore;
        _promoted = _transportStore.Load();
    }

#if WINDOWS
    /// <summary>Guards the Unsubscribe in StopAsync against a failed Subscribe.</summary>
    private bool _powerEventsSubscribed;
    private bool _sessionLockSubscribed;
#endif

    public override Task StartAsync(CancellationToken cancellationToken)
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            try
            {
                SystemEvents.PowerModeChanged += OnPowerModeChanged;
                _powerEventsSubscribed = true;
                // Lock arrives over SCM, not SystemEvents: a service sits in
                // session 0 and never sees the window messages SessionSwitch
                // rides on.
                Lifecycle.WindowsServiceHost.SessionLockChanged += OnSessionLockChanged;
                _sessionLockSubscribed = true;
            }
            catch (Exception ex)
            {
                ServiceLog.Info($"[qseries-port-watcher] failed to subscribe to power events: {ex.GetType().Name}: {ex.Message}");
            }
        }
#endif
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the rest of the stack finish boot before poking the adb-server (the
        // host may be booting the bundled adb.exe alongside us).
        try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); }
        catch (TaskCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                // The clean-host idle case (no Q-series ⇒ no adb-server) is gated out
                // in TickAsync before any adb call, so reaching here means a Q-series
                // is present but its adb path genuinely failed - a real error.
                ServiceLog.Error($"[qseries-port-watcher] tick failed: {ex.GetType().Name}: {ex.Message}");
            }

            // The timeout carries the keep-alive cadence for work that has no
            // signal; a wake returns early so a setting change applies now.
            try { await _wake.WaitAsync(PollInterval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// Panel counted as connected at OS shutdown when the tunnel saw inbound
    /// bytes this recently. Comfortably above the WebSocket keepalive interval,
    /// so a live socket always qualifies.
    /// </summary>
    private static readonly TimeSpan ShutdownRebootSilence = TimeSpan.FromSeconds(90);

    /// <summary>Construction time; anchors the shutdown-reboot silence check
    /// when the tunnel saw no bytes at all this run.</summary>
    private readonly TimeSpan _runStartedAt;

    private readonly TimeProvider _clock;

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
#if WINDOWS
        if (_powerEventsSubscribed)
        {
            try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; }
            catch { }
            _powerEventsSubscribed = false;
        }
        if (_sessionLockSubscribed)
        {
            try { Lifecycle.WindowsServiceHost.SessionLockChanged -= OnSessionLockChanged; }
            catch { }
            _sessionLockSubscribed = false;
        }
#endif
        if (Lifecycle.HostShutdown.IsOsShutdown)
        {
            // Best-effort: runs before base.StopAsync cancels the tick loop
            // (awaiting an in-flight tick could eat the SCM shutdown allowance),
            // so it races the tick's collection mutations on another thread and
            // any failure is swallowed rather than aborting shutdown handling.
            // SystemEvents has no shutdown-specific mode (Suspend/Resume only),
            // so the sleep-with-host coupling needs this separate hook here.
            try { _ = TrySleepPanelsForHostPowerDown(ShutdownKeyeventTimeout); }
            catch { }
            try { TryRebootStrandedPanelsForShutdown(); }
            catch { }
        }
        await base.StopAsync(cancellationToken);
    }

    /// <summary>Silence of the page, not the shell, anchored on run start when no page socket opened, so a shutdown just after service start reboots nothing.</summary>
    internal bool PageSilentForShutdownReboot()
    {
        if (_tunnelMonitor?.IsActive != true) return false;
        if (_tunnelMonitor.AuthenticatedSockets > 0 || _tunnelMonitor.PageLoading(MonotonicMs())) return false;
        var last = _tunnelMonitor.LastPageSocketMs;
        var referenceMs = last != PanelTunnelMonitor.Never ? last : Ms(_runStartedAt);
        return MonotonicMs() - referenceMs >= ShutdownRebootSilence.TotalMilliseconds;
    }

    /// <summary>
    /// A panel already stranded at OS shutdown (splash-latched or adbd-wedged)
    /// stays stranded across the host restart, because the wedge survives host
    /// reboots; rebooting it now makes host and panel cold-boot in parallel and
    /// the per-attach pass (reverse, am start, HOME pin) picks it up when both
    /// return. A panel with recent tunnel activity is left alone: its qshell
    /// keeps the WebView mounted across the restart and reconnects in seconds,
    /// where a reboot would cost the full cold bootstrap on every OS restart.
    /// Without the tunnel signal (legacy mapping) stranded and healthy are
    /// indistinguishable, so nothing is rebooted. The signal is host-global,
    /// not per-serial, so on a multi-panel host one live panel shields a
    /// stranded sibling; single-panel installs are the field norm. Budget: OS
    /// shutdown allows ~5s total (WaitToKillServiceTimeout), so each reboot
    /// call is capped short.
    /// </summary>
    private void TryRebootStrandedPanelsForShutdown()
    {
        if (_knownQSeriesSerials.Count == 0) return;
        if (!PageSilentForShutdownReboot()) return;

        var adbPath = AdbLocator.ResolveAdbPath();
        if (adbPath is null) return;
        foreach (var serial in SnapshotKnownSerials())
        {
            if (QSeriesTransport.IsTcpSerial(serial)) continue;
            var ok = RunAdb(adbPath, $"-s {serial} reboot", out var err, timeoutMs: 1_500);
            ServiceLog.Info(ok
                ? $"[qseries-port-watcher] {serial}: panel silent at OS shutdown; rebooting it so host and panel cold-boot in parallel"
                : $"[qseries-port-watcher] {serial}: shutdown reboot failed: {err}");
        }
    }

    /// <summary>KEYCODE_SLEEP: forces the display asleep, unlike KEYCODE_POWER
    /// (26) which toggles and so can't be issued idempotently on every
    /// attach/resume.</summary>
    private const int KeyeventSleep = 223;

    /// <summary>KEYCODE_WAKEUP: forces the display awake.</summary>
    private const int KeyeventWakeup = 224;

    /// <summary>Per-serial cap on a keyevent from a power hook. Bounds what the
    /// inline suspend handler holds the shared SystemEvents pump thread for.</summary>
    private static readonly TimeSpan KeyeventTimeout = TimeSpan.FromMilliseconds(1_500);

    /// <summary>Per-serial cap on the OS-shutdown keyevent. Above
    /// <see cref="KeyeventTimeout"/> because `input keyevent` execs a JVM and was
    /// measured on a Q60 at 1674 ms, so the shorter cap cancels the read before
    /// the panel has answered. Must stay under
    /// <see cref="Lifecycle.HostShutdown.OsShutdownTeardownBudget"/>.</summary>
    internal static readonly TimeSpan ShutdownKeyeventTimeout = TimeSpan.FromMilliseconds(2_500);

    /// <summary>Total the OS-shutdown sleep may spend across every serial. The
    /// loop is sequential, so without this a second panel would still be mid
    /// keyevent when Program.FastServiceShutdown's cap expires and the process
    /// exits. Stays under <see cref="Lifecycle.HostShutdown.OsShutdownTeardownBudget"/>.</summary>
    internal static readonly TimeSpan ShutdownSleepBudget = TimeSpan.FromMilliseconds(2_800);

    /// <summary>Host is about to suspend. Linux calls this from the logind
    /// PrepareForSleep(true) signal; Windows from SystemEvents. Runs inline,
    /// bounded by SendKeyeventBestEffort's per-serial cap.</summary>
    public void OnHostSuspending() => _ = TrySleepPanelsForHostPowerDown(KeyeventTimeout);

    /// <summary>OS shutdown. Called from Program.FastServiceShutdown, which is the
    /// only path that runs under the SCM: WindowsServiceHost exits the process
    /// without app.StopAsync, so no hosted service's StopAsync fires there.</summary>
    public void SleepPanelsForOsShutdown()
    {
        // The keyevent itself logs only on failure, so without this line a
        // shutdown that never reached the panel reads exactly like one that did.
        var sw = Stopwatch.StartNew();
        var sent = TrySleepPanelsForHostPowerDown(ShutdownKeyeventTimeout, ShutdownSleepBudget);
        ServiceLog.Info(
            $"[qseries-port-watcher] os shutdown: sleep keyevent sent to {sent} panel(s) in {sw.ElapsedMilliseconds}ms");
    }

    /// <summary>Host resumed. Stamps the resume before handing off so the tick
    /// loop's reseat check reads a resume, not a reseat, whichever runs first.</summary>
    public void OnHostResumed()
    {
        MarkHostResumed();
        _ = Task.Run(TryRestorePanelsForHostResume);
    }

#if WINDOWS
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        // Suspend runs inline: the machine stops once every subscriber returns,
        // so handing off to the thread pool races the suspend and usually loses
        // the keyevent. SendKeyeventBestEffort caps each serial at
        // KeyeventTimeout and swallows its own failures, which bounds what this
        // holds the shared SystemEvents pump thread for. Resume has no such
        // deadline, so it hands off (the shape PowerEventListener uses for its
        // resume-only handler).
        if (e.Mode == PowerModes.Suspend)
        {
            _ = TrySleepPanelsForHostPowerDown(KeyeventTimeout);
        }
        else if (e.Mode == PowerModes.Resume)
        {
            // Stamped inline as well as in the handed-off handler: the tick loop can
            // reach the reseat check before a saturated thread pool runs the hand-off,
            // and the stamp has to be visible by then. The second call only pushes the
            // window out by the hand-off delay.
            MarkHostResumed();
            _ = Task.Run(TryRestorePanelsForHostResume);
        }
    }
#endif

    /// <summary>
    /// Stamps the resume so <see cref="TryRebootOnReseatAsync"/> can tell a
    /// resume's re-enumeration from a real reseat. Written from the power-event
    /// thread and from the handed-off resume handler, read by the tick loop.
    /// </summary>
    internal void MarkHostResumed()
    {
        var nowTicks = MonotonicNow().Ticks;
        var previous = Interlocked.Exchange(ref _lastResumeAtTicks, nowTicks);
        // The resume is stamped twice per event (power thread, then the hand-off), so
        // only a stamp past the settle window opens a new escalation budget epoch.
        if (previous == 0 || TimeSpan.FromTicks(nowTicks - previous) >= ResumeSettleWindow)
        {
            Interlocked.Exchange(ref _resumeEpochOpenedAtTicks, nowTicks);
            Interlocked.Increment(ref _resumeBudgetEpoch);
        }
    }

    private long _lastResumeAtTicks;

    /// <summary>
    /// Counts host resumes. Fast Startup makes every PC startup a resume of one
    /// long-lived service run, and qshell's one-shot bootstrap needs the rescue on
    /// each, so the per-run escalation budget restarts per epoch.
    /// </summary>
    private long _resumeBudgetEpoch;
    private long _resumeEpochOpenedAtTicks;

    /// <summary>True once the serial was re-sighted after the current epoch opened, so its grace anchor is post-resume.</summary>
    private bool SightedSinceResume(TimeSpan firstSeenAt) =>
        firstSeenAt.Ticks > Interlocked.Read(ref _resumeEpochOpenedAtTicks);
    private readonly Dictionary<string, long> _escalationBudgetEpochBySerial = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _staleSessionBudgetEpochBySerial = new(StringComparer.Ordinal);
    private readonly HashSet<string> _escalationSuppressLogged = new(StringComparer.Ordinal);

    /// <summary>
    /// Serials whose adb transport id changed inside the cooldown of OUR reboot: the
    /// post-boot re-enumeration. qshell's single pairing attempt may have been spent
    /// while the link bounced, so one escalation reboot may skip
    /// <see cref="EscalationRetryCooldown"/>. Pruned when the serial leaves adb, except
    /// inside <see cref="QshellRebootCooldown"/> of our own reboot: that carry-over is the
    /// point, since the panel is off adb while it reboots.
    /// </summary>
    private readonly HashSet<string> _postRebootReenumSerials = new(StringComparer.Ordinal);

    /// <summary>
    /// Serials whose one waiver of <see cref="EscalationRetryCooldown"/> is spent. Each of
    /// our reboots re-marks the serial as re-enumerated, so without this latch the waiver
    /// would re-arm after every reboot. Cleared with the escalation budget.
    /// </summary>
    private readonly HashSet<string> _retryCooldownWaived = new(StringComparer.Ordinal);

    /// <summary>
    /// Restarts a serial's reboot budget the first time it is evaluated in a new
    /// resume epoch, once the panel has been re-sighted after that resume (a panel
    /// still on its pre-sleep anchor has had no post-resume grace). Returns true
    /// when it reset. Within an epoch the count and cooldown stand, so a panel
    /// that keeps failing stays capped.
    /// </summary>
    internal static bool ResetBudgetForResume(
        string serial,
        long epoch,
        Dictionary<string, long> appliedEpochBySerial,
        Dictionary<string, int> countBySerial,
        Dictionary<string, TimeSpan>? lastEscalationBySerial,
        bool sightedSinceResume = true)
    {
        if (!sightedSinceResume) return false;
        appliedEpochBySerial.TryGetValue(serial, out var applied);
        if (applied == epoch) return false;
        appliedEpochBySerial[serial] = epoch;
        countBySerial.Remove(serial);
        lastEscalationBySerial?.Remove(serial);
        return true;
    }

    /// <summary>The line to log when the budget blocks an escalation reboot, once per serial until the next reset; null when already logged or the block is only the short post-reboot settle.</summary>
    internal static string? EscalationSuppressionMessage(string serial, string reason, HashSet<string> alreadyLogged) =>
        !reason.StartsWith("another reboot", StringComparison.Ordinal) && alreadyLogged.Add(serial)
            ? $"[qseries-port-watcher] {serial}: escalation reboot suppressed: {reason}"
            : null;

    /// <summary>
    /// True while a host resume is recent enough that a changed transport id is
    /// more likely the USB stack re-enumerating than a reseat.
    /// </summary>
    private bool WithinResumeSettleWindow(TimeSpan now) =>
        IsResumeReenumeration(now, Interlocked.Read(ref _lastResumeAtTicks), ResumeSettleWindow);

    /// <summary>
    /// Whether <paramref name="now"/> falls inside <paramref name="window"/> of the
    /// resume stamped at <paramref name="lastResumeAtTicks"/>. A zero stamp means the
    /// host has not resumed this run, which must never suppress a reseat reboot.
    /// </summary>
    internal static bool IsResumeReenumeration(
        TimeSpan now, long lastResumeAtTicks, TimeSpan window)
    {
        if (lastResumeAtTicks == 0) return false;
        return now - TimeSpan.FromTicks(lastResumeAtTicks) < window;
    }

    /// <summary>
    /// Session lock/unlock. Handed off rather than run inline: nothing is
    /// tearing down here, so there is no window to race, and SCM is waiting on
    /// this callback. The keyevent costs ~1.7s per panel (it execs a JVM).
    /// </summary>
    private void OnSessionLockChanged(bool locked)
    {
        _ = Task.Run(() => TrySetPanelsForSessionLock(locked));
    }

    /// <summary>
    /// Sleeps the panels while the session is locked and wakes them on unlock,
    /// when SleepWhenLocked is on. Unlock respects a screen the user turned off
    /// by hand, the same way the resume path does.
    /// </summary>
    private void TrySetPanelsForSessionLock(bool locked)
    {
        try
        {
            // Unlock wakes whenever WE slept the panels, even if the setting
            // was switched off in between: re-reading it there would strand the
            // panel asleep with no control that turns it back on.
            var qseries = _configStore.Load().QSeries;
            if (locked ? !qseries.SleepWhenLocked : !_sleptForSessionLock) return;
            // Unlike the suspend hook, which bypasses the tick thread because
            // the host is going down, this fires several times a day: a
            // keyevent landing mid-flash or mid-APK-install shares the transport
            // with a bulk transfer, which is what wedges USB-FFS.
            if (FlashActive || _deviceRegistry?.TryGet(QshellPackage)?.InstallInProgress == true) return;
            _sleptForSessionLock = locked;
            Interlocked.Increment(ref _sessionLockEpoch);
            ServiceLog.Info($"[qseries-port-watcher] session {(locked ? "locked" : "unlocked")}; panels sleep-for-lock={locked}");
            if (_knownQSeriesSerials.Count == 0) return;
            var keycode = SessionLockKeycode(locked, qseries.ScreenOff);
            // The record no longer matches the panel once this drives the
            // screen, so the tick loop's diff would skip the command that undoes
            // it; same reason the suspend/resume hooks mark it.
            Interlocked.Exchange(ref _displayRecordStale, 1);
            foreach (var serial in SnapshotKnownSerials())
            {
                if (QSeriesTransport.IsTcpSerial(serial)) continue;
                _ = SendKeyeventBestEffort(serial, keycode);
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Info($"[qseries-port-watcher] session-lock screen change failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Set while the desktop session is locked AND this watcher put the panels
    /// to sleep for it. Read by <see cref="ReassertPanelDisplayAsync"/>, which
    /// otherwise re-applies "awake unless the user turned the screen off" and
    /// would wake a panel mid-lock on any re-attach, escalation reboot, or
    /// display POST from the phone.
    /// </summary>
    private volatile bool _sleptForSessionLock;

    /// <summary>The flag survives a lock whose transition was skipped (a flash or
    /// a qshell install returns before the write below), which would hold the
    /// panel dark for the rest of the run; the console session's real state
    /// clears it. Unreadable leaves it alone, and a transition during the probe
    /// wins over the probe's stale answer.</summary>
    private bool SleepingForSessionLock()
    {
        if (!_sleptForSessionLock) return false;
#if WINDOWS
        var epoch = Interlocked.Read(ref _sessionLockEpoch);
        if (Platform.ConsoleSessionLock.IsLocked() == false
            && Interlocked.Read(ref _sessionLockEpoch) == epoch
            && _sleptForSessionLock)
        {
            _sleptForSessionLock = false;
            ServiceLog.Info(
                "[qseries-port-watcher] session is unlocked but the panel was still held asleep for a lock; clearing");
            return false;
        }
#endif
        return true;
    }

    /// <summary>Bumped on every lock transition; a self-heal that spans one must
    /// not act on what it read before it.</summary>
    private long _sessionLockEpoch;

    /// <summary>The screen state actually driven: the setting, or asleep
    /// regardless while a session lock holds it there.</summary>
    internal static bool EffectiveScreenOff(bool settingScreenOff, bool sleepingForSessionLock) =>
        settingScreenOff || sleepingForSessionLock;

    /// <summary>A panel held dark (setting or session lock) stops its activity, so
    /// it never contacts the service and the escalation would read it as wedged.</summary>
    internal static bool EscalationHeldDark(bool settingScreenOff, bool sleepingForSessionLock) =>
        EffectiveScreenOff(settingScreenOff, sleepingForSessionLock);

    /// Which keyevent a lock transition calls for. Unlock does NOT unconditionally
    /// wake: a user who turned the screen off by hand still wants it off when
    /// they come back, the same rule the resume path follows.
    /// </summary>
    internal static int SessionLockKeycode(bool locked, bool screenOff) =>
        locked || screenOff ? KeyeventSleep : KeyeventWakeup;

    /// <summary>
    /// Called inline on Windows suspend, and at OS shutdown from StopAsync
    /// (SystemEvents has no shutdown mode of its own). Sends the sleep keyevent
    /// to every known Q-series serial when SleepWithHost is on; a resume without
    /// a USB reseat is restored by <see cref="TryRestorePanelsForHostResume"/>,
    /// and a reseat is instead picked up by the per-attach reassert once the
    /// device re-enumerates.
    /// </summary>
    private int TrySleepPanelsForHostPowerDown(TimeSpan keyeventTimeout, TimeSpan? totalBudget = null)
    {
        var sent = 0;
        var sw = Stopwatch.StartNew();
        try
        {
            if (_knownQSeriesSerials.Count == 0) return sent;
            if (!_configStore.Load().QSeries.SleepWithHost) return sent;
            Interlocked.Exchange(ref _displayRecordStale, 1);
            foreach (var serial in SnapshotKnownSerials())
            {
                // One panel is known by both its USB serial and, once promoted,
                // <ip>:5555. The TCP leg dials the LAN while the host's network
                // stack is going down, so it burns the full timeout for a
                // duplicate of what the USB leg already sent.
                if (QSeriesTransport.IsTcpSerial(serial)) continue;

                // Nothing removes from _knownQSeriesSerials, so a serial whose
                // panel detached earlier this run still reaches here and burns
                // the full per-serial cap when its adbd is wedged.
                var perSerial = keyeventTimeout;
                if (totalBudget is { } budget)
                {
                    var remaining = budget - sw.Elapsed;
                    if (remaining <= TimeSpan.Zero) break;
                    if (remaining < perSerial) perSerial = remaining;
                }

                if (SendKeyeventBestEffort(serial, KeyeventSleep, perSerial)) sent++;
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Info($"[qseries-port-watcher] sleep-on-suspend failed: {ex.GetType().Name}: {ex.Message}");
        }

        return sent;
    }

    /// <summary>Support-bundle excerpt for each known Q-series panel that is online over USB right now, read through this watcher's
    /// adb client. TCP serials duplicate their USB leg and are skipped. Bounded per call and in total; a failure becomes a note
    /// in that panel's text. Skipped during a flash.</summary>
    public async Task<IReadOnlyList<(string Serial, string Text)>> CollectSupportLogcatAsync(CancellationToken ct)
    {
        var known = SnapshotKnownSerials().Where(s => !QSeriesTransport.IsTcpSerial(s)).ToHashSet(StringComparer.Ordinal);
        if (known.Count == 0 || FlashActive)
        {
            return Array.Empty<(string, string)>();
        }
        return await Nexus.Service.Diagnostics.QSeriesLogcatExcerpt.CollectAsync(
            async token => (IReadOnlyList<string>)(await _client.GetDevicesAsync(token))
                .Where(d => d.State == DeviceState.Online && known.Contains(d.Serial))
                .Select(d => d.Serial).Distinct(StringComparer.Ordinal).ToArray(),
            async (serial, command, token) =>
            {
                var receiver = Nexus.Service.Diagnostics.QSeriesLogcatExcerpt.CreateReceiver();
                await _client.ExecuteShellCommandAsync(new DeviceData { Serial = serial }, command, receiver, token);
                return receiver.ToString();
            },
            Nexus.Service.Diagnostics.QSeriesLogcatExcerpt.CallTimeout,
            Nexus.Service.Diagnostics.QSeriesLogcatExcerpt.TotalBudget,
            FlashActive,
            ct);
    }

    /// <summary>Snapshot for a caller off the tick thread. Copying without the
    /// lock races the tick loop's Add: HashSet.CopyTo captures the entries array
    /// once but re-reads the count per iteration, so a resize mid-copy throws or
    /// yields a null element, and the power hooks swallow that and sleep nothing.</summary>
    private string[] SnapshotKnownSerials()
    {
        lock (_knownQSeriesSerialsLock)
        {
            return _knownQSeriesSerials.ToArray();
        }
    }

    /// <summary>Re-applies the stored screen state on resume: wakes unless the
    /// user had the screen off already.</summary>
    private void TryRestorePanelsForHostResume()
    {
        MarkHostResumed();
        try
        {
            // Resume races the USB stack re-enumerating, so this one-shot can
            // miss. Marking the record stale first, then announcing, hands the
            // state to the tick loop's readback-verified retry, which is what
            // actually guarantees it lands.
            Interlocked.Exchange(ref _displayRecordStale, 1);
            AnnounceDisplayChange();

            if (_knownQSeriesSerials.Count == 0) return;
            var qseries = _configStore.Load().QSeries;
            if (!qseries.SleepWithHost) return;
            // Resume normally lands on a locked session, so the raw setting alone
            // would wake the panel behind the lock screen.
            var keycode = SessionLockKeycode(SleepingForSessionLock(), qseries.ScreenOff);
            foreach (var serial in SnapshotKnownSerials())
            {
                if (QSeriesTransport.IsTcpSerial(serial)) continue;
                _ = SendKeyeventBestEffort(serial, keycode);
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Info($"[qseries-port-watcher] restore-on-resume failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Bypasses the tick thread that owns the transport: the host is suspending
    /// or shutting down, so waiting for the next tick misses the window. The
    /// resulting interleave with an in-flight tick is tolerable for one small
    /// shell command; the USB-FFS wedges on record come from bulk transfers
    /// (screencap, APK installs). At OS shutdown the caller caps each serial at
    /// <see cref="ShutdownKeyeventTimeout"/> and the loop shares
    /// <see cref="ShutdownSleepBudget"/> across all of them. A bare serial routes
    /// by serial through the adb-server rather than a transport id captured on an
    /// earlier tick.
    /// </summary>
    private bool SendKeyeventBestEffort(string serial, int keycode, TimeSpan? timeout = null)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeout ?? KeyeventTimeout);
            var device = new DeviceData { Serial = serial };
            _client.ExecuteShellCommandAsync(device, $"input keyevent {keycode}", cts.Token)
                .GetAwaiter().GetResult();
            return true;
        }
        catch (Exception ex)
        {
            ServiceLog.Info($"[qseries-port-watcher] {serial}: keyevent {keycode} failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>Smallest tick-to-tick change of wall minus monotonic read as a clock step: above slew and jitter, below the zone-sized steps of a dual-boot, and a false positive costs one clock sync.</summary>
    internal static readonly TimeSpan ClockStepThreshold = TimeSpan.FromMinutes(2);

    private long? _lastWallMinusMonotonicTicks;

    /// <summary>Compares wall minus monotonic with the previous tick; a jump is logged once and re-syncs every panel clock on this tick.</summary>
    internal bool ObserveClockStep()
    {
        var offset = _clock.GetUtcNow().UtcTicks - MonotonicNow().Ticks;
        var previous = _lastWallMinusMonotonicTicks;
        _lastWallMinusMonotonicTicks = offset;
        if (previous is not { } before) return false;
        var step = TimeSpan.FromTicks(offset - before);
        if (step.Duration() < ClockStepThreshold) return false;
        _lastClockSyncBySerial.Clear();
        _clockSyncFailuresBySerial.Clear();
        ServiceLog.Info($"[qseries-port-watcher] host wall clock stepped {step.TotalMinutes:F0} min since the previous tick; re-syncing the panel clock now");
        return true;
    }

    internal async Task TickAsync(CancellationToken ct)
    {
        ObserveClockStep();

        // A power hook drove the screen from the SystemEvents thread, so the
        // record no longer matches the panel and the diff below would skip the
        // very command needed to undo it.
        if (Interlocked.Exchange(ref _displayRecordStale, 0) == 1)
        {
            _lastAppliedBySerial.Clear();
        }

        // Cross-thread signal from POST /qseries/rotation or /qseries/display:
        // force every attached serial to re-apply this tick instead of waiting
        // for a re-attach. The retry deadline resets with the latch, or a serial
        // that already exhausted its window would re-latch after one retry.
        if (_displayChange.Take())
        {
            _displayAppliedThisRun.Clear();
            _displayFirstFailureBySerial.Clear();
        }

        // Nexus Control off skips the whole pass: no reverse-tunnel or am-start
        // churn. Existing reverse forwards are left alone rather than torn down,
        // since a proactive adb teardown call risks the USB-FFS wedge documented
        // for this device class.
        if (!_gate.IsEnabled("qseries"))
        {
            ClearAdbInvisibleState();
            ForgetAdbServerRestarts();
            ClearUnauthorizedState();
            PublishLinkStatus([], []);
            return;
        }

        // Don't probe adb unless a Q-series unit is plausibly attached: its cooler
        // (VID_3402&PID_0400/0403) or the panel's MediaTek adb interface (VID_0E8D)
        // on USB, or a TCP-promoted device we still maintain. Otherwise
        // GetDevicesAsync spawns and polls a dead adb-server every tick on every
        // host that has no Q-series at all.
        if (_promoted.Count == 0
            && !_presence.UsbPresent(QSeriesCoolerProtocol.VendorId, QSeriesCoolerProtocol.Q60ProductId, QSeriesCoolerProtocol.Q80ProductId)
            && !_presence.UsbPresent(MediaTekAdbVendorId))
        {
            ClearAdbInvisibleState();
            NoteAdbServerPanelGone();
            // Not ClearUnauthorizedState: a panel whose cooler is not on USB lands here during
            // its own reset's re-enumeration, which would re-arm the cap every reset.
            _unauthorizedSerial = null;
            PublishLinkStatus([], []);
            return;
        }

        IEnumerable<DeviceData> devices;
        try
        {
            devices = await _client.GetDevicesAsync(ct);
        }
        catch (SocketException) when (!ct.IsCancellationRequested)
        {
            // adb-server is dead. AdvancedSharpAdbClient talks to an existing server
            // over TCP and won't spawn one; shell out to `adb start-server` and retry
            // once (a still-failing start is picked up next tick).
            _reverseAppliedAtBySerial.Clear();
            _reverseRefreshedThisRun.Clear();
            _lanIpUnavailableLogged.Clear();
            ClearAdbInvisibleState();
            if (TryStartAdbServer())
            {
                try
                {
                    devices = await _client.GetDevicesAsync(ct);
                }
                catch
                {
                    // start-server returned but the socket still refused - retry next tick.
                    throw;
                }
            }
            else
            {
                throw;
            }
        }
        catch
        {
            _reverseAppliedAtBySerial.Clear();
            _reverseRefreshedThisRun.Clear();
            _lanIpUnavailableLogged.Clear();
            ClearAdbInvisibleState();
            throw;
        }

        var deviceList = devices.ToList();

        // Recovery pass first so a successful USB-reset's re-enumeration is visible
        // to the reverse-port pass below.
        await TryRecoverOfflineQSeriesDevicesAsync(deviceList, LinkRepairPending(), ct);

        // One-shot `adb connect` per persisted promotion not already in the device
        // list. Cheap, and self-heals a transient TCP drop without a USB attach.
        if (_promoted.Count > 0)
        {
            await ReconnectMissingTransportsAsync(deviceList, ct);
            deviceList = (await _client.GetDevicesAsync(ct)).ToList();
        }

        var seenSerials = new HashSet<string>(StringComparer.Ordinal);
        _onlineQSeriesPanelCount = DistinctPanelCount(
            deviceList
                .Where(d => !string.IsNullOrEmpty(d.Serial) && d.State == DeviceState.Online && IsQSeries(d))
                .Select(d => d.Serial),
            _promoted.Select(kv => (kv.Key, $"{kv.Value.IpAddress}:{kv.Value.Port}")));

        // Promote any not-yet-promoted online USB Q-series to TCP before applying the
        // reverse, so it lands on the transport that survives USB hiccups.
        foreach (var device in deviceList)
        {
            if (string.IsNullOrEmpty(device.Serial)) continue;
            if (device.State != DeviceState.Online) continue;
            if (!IsQSeries(device)) continue;
            // Remember the serial so a later offline pass can identify it without the
            // (then-unreliable) model field.
            lock (_knownQSeriesSerialsLock)
            {
                _knownQSeriesSerials.Add(device.Serial);
            }
            if (QSeriesTransport.IsTcpSerial(device.Serial)) continue;
            if (_promoted.ContainsKey(device.Serial)) continue;
            await TryPromoteToTcpAsync(device, ct);
        }

        // A just-promoted device's TCP transport appears on the next tick; no
        // re-fetch here.

        foreach (var device in deviceList)
        {
            if (string.IsNullOrEmpty(device.Serial)) continue;
            if (device.State != DeviceState.Online) continue;
            if (!IsQSeries(device)) continue;

            seenSerials.Add(device.Serial);

            // A flash owns the USB-FFS transport for its whole duration - download,
            // uninstall, install, and the set-home tail. Running the per-tick adb
            // passes (reverse, am start, clock, reboot) alongside it races the
            // stream. The gate covers all of that; InstallInProgress covers only
            // the install, and goes blind entirely once a wipe drops the panel off
            // adb and the device target is unregistered.
            if (FlashActive || _deviceRegistry?.TryGet(QshellPackage)?.InstallInProgress == true)
            {
                _qshellReprobeAfterInstall.Add(device.Serial);
                continue;
            }

            // Consumed after the flash guard above, so a reboot requested mid-flash
            // waits for the transport instead of aborting the flash.
            if (TakeRebootRequest(device.Serial, out var rebootReason) && await RebootOnRequestAsync(device, rebootReason, ct))
            {
                continue; // rebooting; the reverse/qshell passes would race the shutdown
            }

            // A reseat re-enumerates with the same serial but a new transport id. The
            // 10 s poll often misses the brief offline window, so a transport-id change
            // is the reliable reseat signal: on change, reboot to reset the degraded
            // USB-FFS link (re-launching qshell alone doesn't clear it).
            var transportId = device.TransportId;
            if (!string.IsNullOrEmpty(transportId))
            {
                var reseated = _transportIdBySerial.TryGetValue(device.Serial, out var lastTransportId)
                    && lastTransportId != transportId;
                _transportIdBySerial[device.Serial] = transportId;
                if (reseated)
                {
                    // The panel re-enumerated, so it may have rebooted back to
                    // user_rotation 0 without a tick ever seeing it offline. The
                    // confirmed-state record cannot be trusted across that.
                    _lastAppliedBySerial.Remove(device.Serial);
                    _displayAppliedThisRun.Remove(device.Serial);
                }
                if (reseated && await TryRebootOnReseatAsync(device, lastTransportId!, transportId, ct))
                    continue; // device is rebooting; skip the reverse/qshell passes this tick
            }

            await EnsureReverseAsync(device, ct);
            await EnsureQshellForegroundAsync(device, ct);
            await ReassertPanelDisplayAsync(device, ct);
            RegisterDeviceTarget(device.Serial);
            await SyncDeviceClockAsync(device, ct);
            await TryEscalateRebootAsync(device, ct);
            await TryRebootStaleSessionAsync(device, ct);
        }

        NoteUnauthorizedState(deviceList, seenSerials);
        LogAdbVisibility(deviceList, seenSerials);
        PublishLinkStatus(deviceList, seenSerials);
        // Re-read: a reset in the offline pass consumed any repair, which must not force a second one.
        TryRecoverInvisibleQSeries(seenSerials, LinkRepairPending());
        await TryRestartBlindAdbServerAsync(deviceList, seenSerials, LinkRepairPending(), ct);

        // Per-serial state for serials that left the adb list. A re-attach re-logs
        // the applied reverse and force-refreshes it again.
        var pruneNow = MonotonicNow();
        _postRebootReenumSerials.RemoveWhere(k => !seenSerials.Contains(k)
            && !(_lastQshellRebootBySerial.TryGetValue(k, out var rebootedAt) && pruneNow - rebootedAt < QshellRebootCooldown));
        foreach (var key in _reverseAppliedAtBySerial.Keys.Where(k => !seenSerials.Contains(k)).ToList())
        {
            _reverseAppliedAtBySerial.Remove(key);
        }
        foreach (var key in _reverseRefreshedThisRun.Where(k => !seenSerials.Contains(k)).ToList())
        {
            _reverseRefreshedThisRun.Remove(key);
        }
        // A re-attach is a fresh first sighting (it may return on the OEM launcher or
        // a stale splash, needing an am start).
        foreach (var key in _qshellFirstSeenThisRun.Where(k => !seenSerials.Contains(k)).ToList())
        {
            _qshellFirstSeenThisRun.Remove(key);
        }
        // The re-attach re-probes, so no stale "missing" verdict outlives the detach.
        foreach (var key in _qshellMissingBySerial.Where(k => !seenSerials.Contains(k)).ToList())
        {
            _qshellMissingBySerial.Remove(key);
        }
        foreach (var key in _qshellVersionCodeBySerial.Keys.Where(k => !seenSerials.Contains(k)).ToList())
        {
            _qshellVersionCodeBySerial.Remove(key);
        }
        _pageRecoveryDeferredLogged.RemoveWhere(k => !seenSerials.Contains(k));
        _episodes.Prune(seenSerials);
        _episodeLoopLogged.RemoveWhere(k => !seenSerials.Contains(k));
        _qshellReprobeAfterInstall.RemoveWhere(k => !seenSerials.Contains(k));
        foreach (var key in _lastQshellProbeBySerial.Keys.Where(k => !seenSerials.Contains(k)).ToList())
        {
            _lastQshellProbeBySerial.Remove(key);
        }
        _qshellPresenceUnknownLogged.RemoveWhere(k => !seenSerials.Contains(k));
        _activityMissingBySerial.RemoveWhere(k => !seenSerials.Contains(k));
        _activityMissingSuppressLogged.RemoveWhere(k => !seenSerials.Contains(k));
        // Re-pin the default HOME on a re-attach (a reboot drops the pin on Android 11).
        foreach (var key in _homePinnedThisRun.Where(k => !seenSerials.Contains(k)).ToList())
        {
            _homePinnedThisRun.Remove(key);
        }
        foreach (var key in _homePinFirstFailureBySerial.Keys.Where(k => !seenSerials.Contains(k)).ToList())
        {
            _homePinFirstFailureBySerial.Remove(key);
        }
        _homeChooserSeenBySerial.RemoveWhere(k => !seenSerials.Contains(k));
        _homeTaskEnsuredThisRun.RemoveWhere(k => !seenSerials.Contains(k));
        foreach (var key in _homeTaskAttemptsBySerial.Keys.Where(k => !seenSerials.Contains(k)).ToList())
        {
            _homeTaskAttemptsBySerial.Remove(key);
        }
        // user_rotation does not survive a panel reboot (brightness does), so a
        // re-attach re-applies. Dropping the confirmed-state record with the
        // latch is what forces that apply to push everything rather than diff
        // against a panel that may have rebooted underneath us.
        foreach (var key in _displayAppliedThisRun.Where(k => !seenSerials.Contains(k)).ToList())
        {
            _displayAppliedThisRun.Remove(key);
        }
        foreach (var key in _displayFirstFailureBySerial.Keys.Where(k => !seenSerials.Contains(k)).ToList())
        {
            _displayFirstFailureBySerial.Remove(key);
        }
        foreach (var key in _lastAppliedBySerial.Keys.Where(k => !seenSerials.Contains(k)).ToList())
        {
            _lastAppliedBySerial.Remove(key);
        }
        // Re-arm the grace anchor on detach. _escalationRebootCountBySerial and
        // _lastEscalationRebootBySerial are deliberately NOT cleared here - like
        // _lastQshellRebootBySerial they must survive our reboot's re-enumeration
        // so a still-stranded panel keeps its bounded attempt budget. Only a host
        // resume restarts the budget (ResetBudgetForResume).
        foreach (var key in _firstSeenAtBySerial.Keys.Where(k => !seenSerials.Contains(k)).ToList())
        {
            _firstSeenAtBySerial.Remove(key);
        }
        // Drop transport-id memory on detach so a re-attach is a fresh first sighting,
        // not a transport-id change against a stale value (this also stops our reboot's
        // re-enumeration from looking like a reseat).
        foreach (var key in _transportIdBySerial.Keys.Where(k => !seenSerials.Contains(k)).ToList())
        {
            _transportIdBySerial.Remove(key);
        }
        // Re-sync the clock on a re-attach (a reboot may have reset the device clock).
        ForgetDetachedClockSync(seenSerials);

        if (_registeredSerial is not null && !seenSerials.Contains(_registeredSerial))
        {
            UnregisterDeviceTarget();
        }
    }

    /// <summary>
    /// <c>adb connect</c> each persisted promotion not already present. Failed
    /// records aren't evicted - the device may be briefly offline, and a stale IP is
    /// overwritten when the USB transport re-promotes.
    /// </summary>
    private async Task ReconnectMissingTransportsAsync(IReadOnlyCollection<DeviceData> currentDevices, CancellationToken ct)
    {
        var present = new HashSet<string>(
            currentDevices.Select(d => d.Serial ?? string.Empty).Where(s => s.Length > 0),
            StringComparer.Ordinal);
        foreach (var record in _promoted.Values.ToList())
        {
            var tcpSerial = $"{record.IpAddress}:{record.Port}";
            if (present.Contains(tcpSerial)) continue;
            try
            {
                var result = await _client.ConnectAsync(record.IpAddress, record.Port, ct);
                ServiceLog.Info(
                    $"[qseries-port-watcher] reconnect {tcpSerial} ({record.Model}): {result?.Trim() ?? "ok"}");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                ServiceLog.Info(
                    $"[qseries-port-watcher] reconnect {tcpSerial} failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Recover a panel present on USB but absent from the adb device list entirely.
    /// Every other rescue layer needs an entry the list still carries, so this state
    /// had no recovery and stayed dark until the user replugged. Same remedy as the
    /// offline path (a USB reset, which restarts adbd in firmware), keyed off the
    /// MediaTek PnP entry.
    /// </summary>
    internal void TryRecoverInvisibleQSeries(HashSet<string> onlineQSeries, bool force)
    {
        // Windows-only, matching the offline path.
        if (!OperatingSystem.IsWindows() && ResetPanelUsbOverride is null) return;

        // A flash legitimately takes the panel off adb - the factory-reset wipe window
        // especially - and resetting the devnode under it would corrupt the install.
        if (onlineQSeries.Count > 0
            || FlashActive
            || _deviceRegistry?.TryGet(QshellPackage)?.InstallInProgress == true)
        {
            ClearAdbInvisibleState();
            return;
        }

        if (HostRebootRecoverySuspended(force)) return;

        var panels = _presence.UsbEntriesFor(MediaTekAdbVendorId);
        if (panels.Count == 0)
        {
            ClearAdbInvisibleState();
            return;
        }

        var now = MonotonicNow();
        if (_adbInvisibleSince is not { } since)
        {
            _adbInvisibleSince = now;
            return;
        }
        var invisibleFor = now - since;
        if (!force && invisibleFor < AdbInvisibleRecoveryThreshold) return;

        // Two proofs a serial is a panel: seen ONLINE as Q-series this run, or a
        // devnode reporting a Q-series product name. The VID alone proves nothing
        // (0x0E8D is MediaTek's whole vendor id, so a phone matches). The name proof
        // is what covers a service start that finds the panel already misbound: it
        // was never seen online, so the run-scoped set is empty exactly then.
        var candidates = _knownQSeriesSerials
            .Concat(panels.Where(IsQSeriesUsbEntry).Select(e => e.Serial))
            .Where(serial => LooksLikeDeviceSerial(serial)
                && IsRecoverableQSeriesSerial(
                    serial, provenQSeries: true, classifiedNonQSeries: _offlineNonQSeriesSerials.Contains(serial)))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        foreach (var serial in candidates)
        {
            // Our own reboots re-enumerate USB before adbd registers; resetting the
            // devnode under one is the host-driven churn that wedges adbd.
            if (RebootSettleRemaining(LastQshellReboot(serial), now) is { } settle)
            {
                if (force) NoteLinkRepairDeferred(serial, settle);
                continue;
            }

            // An unauthorized panel refuses this PC's adb key; a USB reset only
            // re-runs the same refused handshake, so stop after a couple.
            var unauthorized = string.Equals(serial, _unauthorizedSerial, StringComparison.OrdinalIgnoreCase);
            if (unauthorized && !force && _unauthorizedResets >= MaxUnauthorizedResets)
            {
                if (!_unauthorizedCapLogged)
                {
                    _unauthorizedCapLogged = true;
                    ServiceLog.Info(
                        $"[qseries-port-watcher] {serial}: adb lists the panel as unauthorized after {_unauthorizedResets} USB reset(s); the panel refuses this PC's adb key, so automatic USB resets stop until it comes online or Repair connection is pressed");
                }
                continue;
            }

            _cycleBackoff.NoteNotOnline(serial);
            if (!force && _cycleBackoff.Remaining(serial, MonotonicNow()) is { Ticks: > 0 } owed)
            {
                if (_cycleBackoff.ShouldLogSuppression(serial))
                {
                    ServiceLog.Info(
                        $"[qseries-port-watcher] {serial}: present on USB but absent from adb for {invisibleFor.TotalSeconds:F0}s; link unstable, {_cycleBackoff.CyclesSinceHealthy(serial)} reset(s) since last healthy period, next USB reset in {owed.TotalSeconds:F0}s");
                }
                continue;
            }

            // Throttle the lookup to the recovery cadence rather than every tick. Deliberately NOT the offline path's dictionary:
            // that one is cleared for every serial absent from the adb list, which is
            // this path's defining state, so sharing it meant no throttle at all.
            if (!force
                && _lastInvisibleLookupBySerial.TryGetValue(serial, out var lastLookup)
                && now - lastLookup < AdbInvisibleRecoveryThreshold)
            {
                continue;
            }
            _lastInvisibleLookupBySerial[serial] = now;

            var instanceId = FindUsbInstanceIdOverride is { } find ? find(serial) : TryFindUsbInstanceId(serial);
            if (instanceId is null || !IsMediaTekInstanceId(instanceId)) continue;
            if (!force
                && _lastRecoveryByInstanceId.TryGetValue(instanceId, out var last)
                && now - last < RecoveryCooldown)
            {
                continue;
            }

            ConsumeLinkRepair();
            NoteOwnPortCycle(serial, force);
            if (unauthorized) _unauthorizedResets++;
            ServiceLog.Info(
                $"[qseries-port-watcher] {serial}: present on USB but {(unauthorized ? "unauthorized on" : "absent from")} adb for {invisibleFor.TotalSeconds:F0}s, resetting USB {instanceId}");
            _lastRecoveryByInstanceId[instanceId] = now;
            var resetOut = "";
            var resetExit = 0;
            if (ResetPanelUsbOverride?.Invoke(instanceId) ?? ResetPanelUsb(instanceId, out resetOut, out resetExit))
            {
                ServiceLog.Info(
                    $"[qseries-port-watcher] {serial}: USB reset succeeded; awaiting re-enumeration ({resetOut})");
                ClearAdbInvisibleState();
            }
            else
            {
                ServiceLog.Info($"[qseries-port-watcher] {serial}: USB reset failed: {resetOut}");
                NoteHostRebootPending(serial, instanceId, resetOut, resetExit);
            }
        }
    }

    internal enum AdbServerRestartVerdict { None, Hold, Restart, Capped }

    /// <summary>adb server restarts allowed until the panel has been online for <see cref="QSeriesCycleBackoff.HealthyReset"/>, a USB detach, a host resume or Repair connection.</summary>
    internal const int MaxAdbServerRestarts = 3;

    /// <summary>
    /// Linux adb-blind decision. A force (Repair connection) skips the wait,
    /// backoff and cap, never the other-device or busy-panel holds.
    /// </summary>
    internal static AdbServerRestartVerdict DecideAdbServerRestart(
        bool blind, bool held, TimeSpan blindFor,
        TimeSpan backoffRemaining, int restartsSinceHealthy, bool force)
    {
        if (!blind) return AdbServerRestartVerdict.None;
        if (held) return AdbServerRestartVerdict.Hold;
        if (force) return AdbServerRestartVerdict.Restart;
        if (blindFor < AdbInvisibleRecoveryThreshold) return AdbServerRestartVerdict.Hold;
        if (restartsSinceHealthy >= MaxAdbServerRestarts) return AdbServerRestartVerdict.Capped;
        return backoffRemaining > TimeSpan.Zero ? AdbServerRestartVerdict.Hold : AdbServerRestartVerdict.Restart;
    }

    /// <summary>A HYTE Q-series devnode is on USB and adb lists no Q-series row in any state (an offline or unauthorized row is a different fault).</summary>
    internal static bool IsAdbBlindQSeries(
        IEnumerable<DeviceData> adbDevices, IReadOnlyCollection<UsbDeviceEntry> mediatekEntries, ISet<string> knownQSeriesSerials) =>
        mediatekEntries.Any(IsQSeriesUsbEntry)
        && !adbDevices.Any(d => !string.IsNullOrEmpty(d.Serial)
            && (knownQSeriesSerials.Contains(d.Serial) || IsQSeries(d)
                || mediatekEntries.Any(e => IsQSeriesUsbEntry(e) && string.Equals(e.Serial, d.Serial, StringComparison.OrdinalIgnoreCase))));

    /// <summary>Why a Linux Repair connection is refused for the last tick's adb-blind state, else null.</summary>
    internal static string? LinuxLinkRepairRejection(int adbBlindState) => adbBlindState switch
    {
        AdbBlindReady => null,
        AdbBlindHeld => "repair held: another adb device is connected, or the panel is flashing or rebooting",
        _ => "no repair applies: the panel is not on USB, or adb already lists it",
    };

    /// <summary>
    /// Linux: restart the adb server while a Q-series panel sits on USB but adb
    /// lists nothing for it. After a resume the panel can enumerate with its ADB
    /// interface and stay unlisted for good; a USB reset does not clear it, a
    /// fresh adb server does. Success is the panel coming online.
    /// </summary>
    internal async Task TryRestartBlindAdbServerAsync(
        IReadOnlyCollection<DeviceData> deviceList, HashSet<string> onlineQSeries, bool force, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux() && RestartAdbServerOverride is null) return;

        var epoch = Interlocked.Read(ref _resumeBudgetEpoch);
        if (epoch != _adbServerRestartEpoch)
        {
            _adbServerRestartEpoch = epoch;
            ForgetAdbServerRestarts();
        }

        var now = MonotonicNow();
        var mediatek = _presence.UsbEntriesFor(MediaTekAdbVendorId);
        if (!mediatek.Any(IsQSeriesUsbEntry))
        {
            NoteAdbServerPanelGone();
            Volatile.Write(ref _adbBlindObserved, AdbBlindNone);
            return;
        }
        _adbRestartBackoff.NoteNotGone(AdbServerKey);
        if (onlineQSeries.Count > 0)
        {
            if (_adbRestartBackoff.CyclesSinceHealthy(AdbServerKey) > 0 && !_adbRestartOnlineLogged)
            {
                _adbRestartOnlineLogged = true;
                ServiceLog.Info($"[qseries-port-watcher] panel online via adb after {_adbRestartBackoff.CyclesSinceHealthy(AdbServerKey)} adb server restart(s)");
            }
            _adbRestartBackoff.NoteOnline(AdbServerKey, now);
        }
        else
        {
            _adbRestartBackoff.NoteNotOnline(AdbServerKey);
        }

        if (onlineQSeries.Count > 0 || !IsAdbBlindQSeries(deviceList, mediatek, _knownQSeriesSerials))
        {
            _adbBlindSince = null;
            Volatile.Write(ref _adbBlindObserved, AdbBlindNone);
            return;
        }

        _adbBlindSince ??= now;
        var blindFor = now - _adbBlindSince.Value;
        var held = AdbServerRestartHeld(deviceList, mediatek, now);
        Volatile.Write(ref _adbBlindObserved, held ? AdbBlindHeld : AdbBlindReady);
        var verdict = DecideAdbServerRestart(
            blind: true,
            held,
            blindFor,
            _adbRestartBackoff.Remaining(AdbServerKey, now),
            _adbRestartBackoff.CyclesSinceHealthy(AdbServerKey),
            force);

        if (verdict == AdbServerRestartVerdict.Capped && !_adbServerRestartCapLogged)
        {
            _adbServerRestartCapLogged = true;
            ServiceLog.Info(
                $"[qseries-port-watcher] adb still lists no panel after {_adbRestartBackoff.CyclesSinceHealthy(AdbServerKey)} adb server restart(s); automatic restarts stop until the panel stays online, is replugged, the host resumes or Repair connection is pressed");
        }
        if (verdict != AdbServerRestartVerdict.Restart) return;

        // The reconnect and promotion passes earlier in this tick can bring a
        // device onto adb after deviceList was read; never kill a server that now has one.
        List<DeviceData> fresh;
        try
        {
            fresh = await _client.GetDevicesAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            ServiceLog.Info($"[qseries-port-watcher] adb server restart skipped: device list re-read failed: {ex.GetType().Name}: {ex.Message}");
            return;
        }
        if (fresh.Any(d => !string.IsNullOrEmpty(d.Serial)))
        {
            ServiceLog.Info("[qseries-port-watcher] adb server restart skipped: adb lists a device again");
            return;
        }

        ConsumeLinkRepair("adb server restart");
        var restartNo = _adbRestartBackoff.RecordCycle(AdbServerKey, now, force);
        _adbRestartOnlineLogged = false;
        ServiceLog.Info(
            $"[qseries-port-watcher] panel on USB but absent from adb for {blindFor.TotalSeconds:F0}s{(force ? " (repair requested)" : "")}; restarting the adb server (restart {restartNo} since last healthy period)");
        // The old server's reverses die with it.
        _reverseAppliedAtBySerial.Clear();
        _reverseRefreshedThisRun.Clear();
        _lanIpUnavailableLogged.Clear();
        var error = "";
        if (RestartAdbServerOverride?.Invoke() ?? RestartAdbServer(out error))
        {
            ServiceLog.Info("[qseries-port-watcher] adb server restarted; awaiting the panel in the device list");
        }
        else
        {
            ServiceLog.Info($"[qseries-port-watcher] adb server restart failed: {error}");
        }
    }

    /// <summary>
    /// The one hold for both the tick and Repair connection: another device is on
    /// adb (killing the shared server would abort its session, sideload or key
    /// prompt), a flash or install owns the panel, or our own reboot of it is settling.
    /// </summary>
    private bool AdbServerRestartHeld(IReadOnlyCollection<DeviceData> deviceList, IReadOnlyCollection<UsbDeviceEntry> mediatek, TimeSpan now) =>
        deviceList.Any(d => !string.IsNullOrEmpty(d.Serial))
        || FlashActive
        || _deviceRegistry?.TryGet(QshellPackage)?.InstallInProgress == true
        || _knownQSeriesSerials.Concat(mediatek.Where(IsQSeriesUsbEntry).Select(e => e.Serial))
            .Any(serial => RebootSettleRemaining(LastQshellReboot(serial), now) is not null);

    /// <summary>The panel is off USB this tick; the budget is forgotten only once that holds for <see cref="QSeriesCycleBackoff.GoneConfirm"/>, so a reboot or USB flap does not re-arm it.</summary>
    private void NoteAdbServerPanelGone()
    {
        _adbBlindSince = null;
        if (_adbRestartBackoff.NoteGone(AdbServerKey, MonotonicNow(), inOwnCycleWindow: false)) ForgetAdbServerRestarts();
    }

    private bool RestartAdbServer(out string error)
    {
        error = "";
        if (AdbLocator.ResolveAdbPath() is not { } adbPath)
        {
            error = "adb not found";
            return false;
        }
        if (!RunAdb(adbPath, "kill-server", out error)) return false;
        if (TryStartAdbServer()) return true;
        error = "start-server failed";
        return false;
    }

    /// <summary>Full re-arm: the panel stayed off USB, Nexus Control went off, or the host resumed.</summary>
    internal void ForgetAdbServerRestarts()
    {
        _adbRestartBackoff.Clear(AdbServerKey);
        _adbServerRestartCapLogged = false;
        _adbRestartOnlineLogged = false;
        _adbBlindSince = null;
    }

    /// <summary>Test seam: the adb server restart the Linux adb-blind recovery issues; null on a real host.</summary>
    internal Func<bool>? RestartAdbServerOverride { get; init; }

    /// <summary>Test seam: stamps a panel reboot as the reboot paths do.</summary>
    internal void NoteQshellRebootForTest(string serial) => _lastQshellRebootBySerial[serial] = MonotonicNow();

    /// <summary>Count and spacing of adb server restarts, one key for the shared server.</summary>
    private readonly QSeriesCycleBackoff _adbRestartBackoff = new();
    private const string AdbServerKey = "adb-server";

    /// <summary>Tick-thread state for <see cref="TryRestartBlindAdbServerAsync"/>.</summary>
    private TimeSpan? _adbBlindSince;
    private bool _adbServerRestartCapLogged;
    private bool _adbRestartOnlineLogged;
    private long _adbServerRestartEpoch;

    internal const int AdbBlindNone = 0;
    internal const int AdbBlindHeld = 1;
    internal const int AdbBlindReady = 2;

    /// <summary>Last tick's adb-blind state; read by <see cref="RequestLinkRepair"/> on a request thread.</summary>
    private int _adbBlindObserved;

    /// <summary>Test seam: the adb-blind state the last tick published.</summary>
    internal int AdbBlindStateForTest => Volatile.Read(ref _adbBlindObserved);

    /// <summary>
    /// For any Q-series serial stuck <c>offline</c> past
    /// <see cref="OfflineRecoveryThreshold"/>, resolve its USB composite parent and
    /// reset it (<see cref="ResetPanelUsb"/>), which restarts adbd in firmware and
    /// clears the handshake wedge. Host-side <c>adb</c> can't: the wedge
    /// is device-side and adbd can't be restarted without root. A serial never seen
    /// online (a panel whose adbd comes up wedged on a fresh boot) qualifies when
    /// its USB instance sits on the MediaTek VID; other offline devices (a phone)
    /// are classified once and skipped.
    /// </summary>
    private async Task TryRecoverOfflineQSeriesDevicesAsync(
        IReadOnlyCollection<DeviceData> deviceList, bool force, CancellationToken ct)
    {
        // Windows-only: both USB-reset mechanisms are Windows APIs. Other hosts would
        // need usbreset(1) etc.
        if (!OperatingSystem.IsWindows()) return;

        foreach (var tracked in _cycleBackoff.TrackedSerials)
        {
            if (QSeriesUsbSwitchTracker.Shared.TakeReseat(
                    tracked, _cycleAtBySerial.GetValueOrDefault(tracked), MonotonicNow()))
            {
                _cycleBackoff.Clear(tracked);
                ServiceLog.Info($"[qseries-port-watcher] {tracked}: physical reseat seen, port-cycle backoff cleared");
            }
        }

        var now = MonotonicNow();
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var device in deviceList)
        {
            if (string.IsNullOrEmpty(device.Serial)) continue;
            present.Add(device.Serial);
            if (!_knownQSeriesSerials.Contains(device.Serial)
                && _offlineNonQSeriesSerials.Contains(device.Serial))
            {
                continue;
            }

            if (device.State == DeviceState.Online)
            {
                _offlineSince.Remove(device.Serial);
                _lastInstanceIdLookupBySerial.Remove(device.Serial);
                if (_cycleBackoff.NoteOnline(device.Serial, MonotonicNow()))
                {
                    ServiceLog.Info(
                        $"[qseries-port-watcher] {device.Serial}: online for over {QSeriesCycleBackoff.HealthyReset.TotalMinutes:F0} min, port-cycle backoff cleared");
                }
                continue;
            }
            _cycleBackoff.NoteNotOnline(device.Serial);
            if (device.State != DeviceState.Offline) continue;

            // An adb-over-TCP serial has no USB instance to reset; recovery
            // acts on the USB transport entry only.
            if (QSeriesTransport.IsTcpSerial(device.Serial)) continue;

            if (!_offlineSince.TryGetValue(device.Serial, out var since))
            {
                _offlineSince[device.Serial] = now;
                continue;
            }
            // A forced repair only bypasses the waits for a serial already proven to
            // be a panel; an unrelated MediaTek phone keeps its own timers.
            var forceThis = force && _knownQSeriesSerials.Contains(device.Serial);
            // Our own reboot passes through offline; a reset under it wedges adbd.
            if (RebootSettleRemaining(LastQshellReboot(device.Serial), now) is { } settle)
            {
                if (forceThis) NoteLinkRepairDeferred(device.Serial, settle);
                continue;
            }
            if (HostRebootRecoverySuspended(forceThis)) continue;
            var offlineFor = now - since;
            if (!forceThis && offlineFor < OfflineRecoveryThreshold) continue;

            if (!forceThis && _cycleBackoff.Remaining(device.Serial, MonotonicNow()) is { Ticks: > 0 } owed)
            {
                if (_cycleBackoff.ShouldLogSuppression(device.Serial))
                {
                    ServiceLog.Info(
                        $"[qseries-port-watcher] {device.Serial}: adb offline for {offlineFor.TotalSeconds:F0}s while the USB device is present; link unstable, {_cycleBackoff.CyclesSinceHealthy(device.Serial)} reset(s) since last healthy period, next USB reset in {owed.TotalSeconds:F0}s");
                }
                continue;
            }

            // A serial the lookup can't resolve (device
            // mid-re-enumeration, or a name mismatch) is retried on the threshold
            // cadence, not every tick - while _offlineSince stays truthful so the
            // logged duration accumulates.
            if (!forceThis
                && _lastInstanceIdLookupBySerial.TryGetValue(device.Serial, out var lastLookup)
                && now - lastLookup < OfflineRecoveryThreshold)
            {
                continue;
            }
            _lastInstanceIdLookupBySerial[device.Serial] = now;

            var instanceId = TryFindUsbInstanceId(device.Serial);
            if (instanceId is null)
            {
                ServiceLog.Info(
                    $"[qseries-port-watcher] {device.Serial}: offline for {offlineFor.TotalSeconds:F0}s but no matching USB instance id found");
                continue;
            }

            if (!_knownQSeriesSerials.Contains(device.Serial) && !IsMediaTekInstanceId(instanceId))
            {
                _offlineNonQSeriesSerials.Add(device.Serial);
                _offlineSince.Remove(device.Serial);
                continue;
            }

            if (!forceThis
                && _lastRecoveryByInstanceId.TryGetValue(instanceId, out var last)
                && now - last < RecoveryCooldown)
            {
                continue;
            }

            ConsumeLinkRepair();
            var cycleNo = NoteOwnPortCycle(device.Serial, forceThis);
            ServiceLog.Info(
                $"[qseries-port-watcher] {device.Serial}: adb offline for {offlineFor.TotalSeconds:F0}s while the USB device is present (adb-protocol offline, not a link loss), resetting USB {instanceId} (reset {cycleNo} since last healthy period)");
            _lastRecoveryByInstanceId[instanceId] = now;
            if (ResetPanelUsb(instanceId, out var resetOut, out var resetExit))
            {
                ServiceLog.Info(
                    $"[qseries-port-watcher] {device.Serial}: USB reset succeeded; awaiting re-enumeration ({resetOut})");
                // Fresh 30 s window if it fails to recover after the restart.
                _offlineSince.Remove(device.Serial);
            }
            else
            {
                ServiceLog.Info(
                    $"[qseries-port-watcher] {device.Serial}: USB reset failed: {resetOut}");
                NoteHostRebootPending(device.Serial, instanceId, resetOut, resetExit);
            }

            // Brief pause so the rest of the tick sees a partially-reconnected world.
            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); }
            catch (TaskCanceledException) { return; }
        }

        // A re-attach gets a fresh offline-since timer and a fresh classification.
        foreach (var key in _offlineSince.Keys.Where(k => !present.Contains(k)).ToList())
        {
            _offlineSince.Remove(key);
        }
        foreach (var key in _lastInstanceIdLookupBySerial.Keys.Where(k => !present.Contains(k)).ToList())
        {
            _lastInstanceIdLookupBySerial.Remove(key);
        }
        _cycleBackoff.PruneOnlineExcept(present);
        var onUsb = _presence.UsbEntriesFor(MediaTekAdbVendorId)
            .Select(e => e.Serial)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in _cycleBackoff.TrackedSerials)
        {
            if (present.Contains(key) || onUsb.Contains(key))
            {
                _cycleBackoff.NoteNotGone(key);
            }
            else if (_cycleBackoff.NoteGone(
                key, MonotonicNow(), QSeriesUsbSwitchTracker.Shared.InOwnCycleWindow(MonotonicNow())))
            {
                _cycleBackoff.Clear(key);
                ServiceLog.Info($"[qseries-port-watcher] {key}: gone from adb and USB, port-cycle backoff cleared");
            }
        }
        _offlineNonQSeriesSerials.RemoveWhere(k => !present.Contains(k));
    }

    /// <summary>
    /// USB composite InstanceId whose tail is the adb serial
    /// (<c>USB\VID_xxxx&amp;PID_yyyy\&lt;serial&gt;</c>).
    /// </summary>
    private static string? TryFindUsbInstanceId(string adbSerial)
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (!LooksLikeDeviceSerial(adbSerial)) return null;
        // Present devnodes only, under the USB enumerator with no class filter: a
        // misbound panel does not enumerate under the USB setup class, and this
        // serial also matches stale preloader devnodes that are not present.
        try
        {
            return WindowsDevnodes.FindPresentUsbInstanceId(adbSerial);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Latches the "only a host restart clears this" state, so the escalation
    /// stops and the UI can say so. Several signals because pnputil's text is
    /// localized: the English wording, and the exit code and the devnode's numeric
    /// problem code, which are not.
    /// </summary>
    private void NoteHostRebootPending(string serial, string instanceId, string pnputilOutput, int pnputilExit)
    {
        if (_hostRebootPending) return;
        if (!PnputilRestartQueued(pnputilExit, pnputilOutput)
            && TryReadDeviceProblemCode(instanceId) != CmProbNeedRestart)
        {
            return;
        }
        _hostRebootPending = true;
        _hostRebootPendingSince = MonotonicNow();
        ServiceLog.Info(
            $"[qseries-port-watcher] {serial}: the devnode is queued for a host restart; "
            + "suspending USB-reset recovery until the host reboots");
    }

    /// <summary>
    /// True while the reset is pointless: Windows has the devnode queued for a
    /// restart. Re-armed on <see cref="HostRebootPendingRetest"/> so a wrong
    /// latch costs one stalled window rather than the rest of the run, and
    /// bypassed outright by a user-requested repair.
    /// </summary>
    private bool HostRebootRecoverySuspended(bool force)
    {
        if (force || !_hostRebootPending) return false;
        if (_hostRebootPendingSince is { } since
            && MonotonicNow() - since >= HostRebootPendingRetest)
        {
            _hostRebootPending = false;
            return false;
        }
        return true;
    }

    /// <summary>
    /// <c>DEVPKEY_Device_ProblemCode</c> for a devnode, or null when it cannot be
    /// read. Numeric, so unlike pnputil's text it reads the same on a non-English
    /// Windows.
    /// </summary>
    private static int? TryReadDeviceProblemCode(string instanceId)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            return WindowsDevnodes.ReadProblemCode(instanceId);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// <c>pnputil /restart-device</c>. True on exit 0, and false for a restart
    /// Windows could only queue. NexusService runs as LocalSystem, so no UAC prompt.
    /// </summary>
    private static bool RunPnputilRestartDevice(string instanceId, out string output, out int exitCode)
    {
        output = string.Empty;
        exitCode = -1;
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "pnputil.exe",
                Arguments = $"/restart-device \"{instanceId}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (p is null) return false;
            if (!p.WaitForExit(15_000))
            {
                try { p.Kill(true); } catch { }
                output = "timed out after 15s";
                return false;
            }
            var stdout = p.StandardOutput.ReadToEnd().Trim();
            var stderr = p.StandardError.ReadToEnd().Trim();
            output = string.IsNullOrEmpty(stderr) ? stdout : $"{stdout} | err: {stderr}";
            exitCode = p.ExitCode;
            // A vetoed restart is queued, not run, and the node refuses every later
            // restart and disable until the host reboots.
            if (PnputilRestartQueued(p.ExitCode, output)) return false;
            return p.ExitCode == 0;
        }
        catch (Exception ex)
        {
            output = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// A hub port cycle first: Windows handles it as a surprise removal, which no
    /// open handle can veto, while the adb server's handle on a listed panel vetoes
    /// pnputil's query-remove until the host reboots (Kernel-PnP event 225).
    /// pnputil stays as the fallback for a hub that refuses the cycle.
    /// </summary>
    private static bool ResetPanelUsb(string instanceId, out string output, out int pnputilExit)
    {
        pnputilExit = -1;
#if WINDOWS
        if (QSeriesUsbPortCycle.TryCycle(instanceId, out var cycle))
        {
            output = $"cycled {cycle}";
            return true;
        }
        ServiceLog.Info($"[qseries-port-watcher] port cycle unavailable ({cycle}); falling back to pnputil");
#endif
        return RunPnputilRestartDevice(instanceId, out output, out pnputilExit);
    }

    /// <summary>
    /// First-contact bootstrap: read the device WiFi IP, <c>adb tcpip 5555</c>, then
    /// <c>adb connect</c> over TCP; persist (serial, ip) so the next start skips the
    /// USB round-trip. <c>tcpip</c> must go through the host adb-server (the shell
    /// user can't trigger it), so it's shelled out like start-server.
    /// </summary>
    private async Task TryPromoteToTcpAsync(DeviceData device, CancellationToken ct)
    {
        var ip = await DiscoverDeviceIpAsync(device, ct);
        if (ip is null)
        {
            // A USB-only Q-series has no LAN IP and never will, so this fires every
            // tick - log it once per serial instead of flooding.
            if (_lanIpUnavailableLogged.Add(device.Serial))
            {
                ServiceLog.Info(
                    $"[qseries-port-watcher] {device.Serial}: no LAN IP; staying on USB (suppressing repeat)");
            }
            return;
        }

        var adbPath = AdbLocator.ResolveAdbPath();
        if (adbPath is null)
        {
            ServiceLog.Info(
                $"[qseries-port-watcher] {device.Serial}: adb.exe not found; cannot run tcpip promote");
            return;
        }

        // Restarts adbd in TCP mode; the USB transport drops from the list briefly.
        if (!RunAdb(adbPath, $"-s {device.Serial} tcpip {QSeriesTransport.DefaultAdbTcpPort}", out var tcpipErr))
        {
            ServiceLog.Info(
                $"[qseries-port-watcher] {device.Serial}: tcpip {QSeriesTransport.DefaultAdbTcpPort} failed: {tcpipErr}");
            return;
        }

        // adbd restart settles in ~2 s (matches adb connect's own retry).
        try { await Task.Delay(TimeSpan.FromSeconds(2), ct); }
        catch (TaskCanceledException) { return; }

        try
        {
            var result = await _client.ConnectAsync(ip.ToString(), QSeriesTransport.DefaultAdbTcpPort, ct);
            ServiceLog.Info(
                $"[qseries-port-watcher] promoted {device.Serial} ({device.Model}) -> tcp:{ip}:{QSeriesTransport.DefaultAdbTcpPort}: {result?.Trim() ?? "ok"}");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            ServiceLog.Info(
                $"[qseries-port-watcher] connect {ip}:{QSeriesTransport.DefaultAdbTcpPort} failed: {ex.GetType().Name}: {ex.Message}");
            return;
        }

        var record = new QSeriesTransportRecord(
            Model: device.Model ?? string.Empty,
            IpAddress: ip.ToString(),
            Port: QSeriesTransport.DefaultAdbTcpPort,
            PromotedAt: _clock.GetUtcNow());
        _promoted[device.Serial] = record;
        _transportStore.Save(_promoted);
    }

    /// <summary>
    /// First routable LAN IPv4 from a series of <c>adb shell</c> probes; null if none
    /// (offline mid-promote, no WiFi, link-local only).
    /// </summary>
    private async Task<System.Net.IPAddress?> DiscoverDeviceIpAsync(DeviceData device, CancellationToken ct)
    {
        // First command yielding a parseable IPv4 wins; `ip route get` picks the
        // outbound interface (wlan0 on the Q60).
        string[] commands =
        {
            "ip route get 1.1.1.1",
            "getprop dhcp.wlan0.ipaddress",
            "ip -4 addr show wlan0",
        };
        foreach (var cmd in commands)
        {
            var receiver = new ConsoleOutputReceiver();
            try
            {
                await _client.ExecuteShellCommandAsync(device, cmd, receiver, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                ServiceLog.Info(
                    $"[qseries-port-watcher] {device.Serial}: shell `{cmd}` failed: {ex.GetType().Name}");
                continue;
            }
            var ip = QSeriesTransport.ParseLanIPv4(receiver.ToString());
            if (ip is not null) return ip;
        }
        return null;
    }

    /// <summary>Synchronous adb.exe shell-out (used for <c>tcpip</c> and the
    /// shutdown reboot). True on exit 0.</summary>
    private static bool RunAdb(string adbPath, string arguments, out string errorOutput, int timeoutMs = 8_000)
    {
        errorOutput = string.Empty;
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = adbPath,
                Arguments = arguments,
                WorkingDirectory = Path.GetDirectoryName(adbPath) ?? string.Empty,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (p is null) return false;
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(true); } catch { }
                errorOutput = $"timed out after {timeoutMs}ms";
                return false;
            }
            if (p.ExitCode != 0)
            {
                errorOutput = $"exit {p.ExitCode}: {p.StandardError.ReadToEnd().Trim()}";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            errorOutput = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// True when a USB devnode's product name marks it a Q-series panel - the only
    /// proof left once the MediaTek driver binds the composite parent and there is no
    /// adb device line for <see cref="IsQSeries"/> to read. Delegates to the handler's
    /// bench-verified matcher rather than <see cref="QSeriesModels"/>, which holds
    /// adb <c>ro.product.model</c> values and misses the "HYTE THICC Q60" descriptor
    /// the panel reports in some USB modes. The extra vendor-name check narrows that
    /// matcher's bare "Q60"/"Q80" substring: it decides a devnode reset here, not a
    /// device-list row, and every bench-verified descriptor carries "HYTE".
    /// </summary>
    internal static bool IsQSeriesUsbEntry(UsbDeviceEntry entry) =>
        Devices.Handlers.QSeriesHandler.MatchesQseries(entry)
        && entry.Name.Contains("HYTE", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A device's own serial, not a synthesised one. Rejects the parent-id token a composite interface node
    /// carries (<c>7&amp;1a2b3c&amp;0&amp;0000</c>), which would address the wrong
    /// devnode, and anything outside the alphanumeric/-/_ set real serials use.
    /// </summary>
    internal static bool LooksLikeDeviceSerial(string serial)
    {
        if (string.IsNullOrEmpty(serial)) return false;
        foreach (var c in serial)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_') return false;
        }
        return true;
    }

    private static bool IsQSeries(DeviceData device)
    {
        // The adb device-line `model:` field is the only reliable Q-series
        // discriminator; state + serial don't disambiguate.
        var model = device.Model ?? string.Empty;
        return QSeriesModels.Contains(model.Replace(" ", "_"));
    }

    /// <summary>USB instance id sits on the MediaTek VID (the Q-series panel's
    /// SoC) - the recovery-suspect test for an offline serial never seen online.</summary>
    internal static bool IsMediaTekInstanceId(string instanceId) =>
        instanceId.Contains($"VID_{MediaTekAdbVendorId:X4}", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// One-line adb + PnP state dump while Q-series hardware is present but no
    /// online Q-series is visible to adb - the state every rescue layer (reverse,
    /// am start, HOME pin, escalation reboot) silently waits on. Logged on state
    /// change only; a closing line marks recovery and re-arms the diagnostic.
    /// </summary>
    private void LogAdbVisibility(IReadOnlyCollection<DeviceData> deviceList, HashSet<string> onlineQSeries)
    {
        if (onlineQSeries.Count > 0)
        {
            if (_adbVisibilitySignature is not null)
            {
                _adbVisibilitySignature = null;
                ServiceLog.Info("[qseries-port-watcher] q-series visible to adb again");
            }
            return;
        }

        var mediatek = _presence.UsbEntriesFor(MediaTekAdbVendorId);
        var signature = BuildAdbVisibilitySignature(deviceList, mediatek);
        if (signature == _adbVisibilitySignature) return;
        _adbVisibilitySignature = signature;
        ServiceLog.Info(
            $"[qseries-port-watcher] q-series hardware present but none online via adb ({ClassifyAdbVisibility(deviceList, mediatek, _knownQSeriesSerials)}); {signature}");
    }

    /// <summary>
    /// The serial adb lists as <c>unauthorized</c> for a Q-series panel, else null.
    /// Model is empty on such a row, so the panel proof is a serial seen online this
    /// run or a Q-series devnode carrying the same serial.
    /// </summary>
    internal static string? FindUnauthorizedQSeries(
        IEnumerable<DeviceData> adbDevices, IReadOnlyCollection<UsbDeviceEntry> mediatekEntries, ISet<string> knownQSeriesSerials) =>
        adbDevices.Where(d => d.State == DeviceState.Unauthorized
            && !string.IsNullOrEmpty(d.Serial)
            && (knownQSeriesSerials.Contains(d.Serial)
                || mediatekEntries.Any(e => IsQSeriesUsbEntry(e) && string.Equals(e.Serial, d.Serial, StringComparison.OrdinalIgnoreCase))))
            .Select(d => d.Serial)
            .FirstOrDefault();

    /// <summary>Re-arms the reset cap: only an online panel or Nexus Control turned off, never a step a
    /// USB reset's own re-enumeration can reach.</summary>
    private void ClearUnauthorizedState()
    {
        _unauthorizedSerial = null;
        _unauthorizedResets = 0;
        _unauthorizedCapLogged = false;
    }

    /// <summary>Latches the unauthorized panel for this tick; an online panel re-arms the reset cap.</summary>
    private void NoteUnauthorizedState(IReadOnlyCollection<DeviceData> deviceList, HashSet<string> onlineQSeries)
    {
        if (onlineQSeries.Count > 0)
        {
            ClearUnauthorizedState();
            return;
        }
        _unauthorizedSerial = FindUnauthorizedQSeries(
            deviceList, _presence.UsbEntriesFor(MediaTekAdbVendorId), _knownQSeriesSerials);
        if (_unauthorizedSerial is null || AdbLocator.ResolveAdbPath() is not { } adbPath) return;
        _adbKeyGuard.NoteUnauthorized(
            _unauthorizedSerial,
            () => AdbUserKey.ResolveKeyDirectory(adbPath),
            // A running server keeps the key it loaded at start; the next tick's start path generates a new one.
            () => ServiceLog.Info(RunAdb(adbPath, "kill-server", out var err)
                ? "[qseries-adb-key] adb server stopped to load a new key"
                : $"[qseries-adb-key] adb kill-server failed: {err}"));
    }

    /// <summary>Names the fault layer: adb lists the serial but not online (protocol), adb lists nothing while the USB device is present (adb blind), or neither sees it (link absent).</summary>
    internal static string ClassifyAdbVisibility(
        IEnumerable<DeviceData> adbDevices, IReadOnlyCollection<UsbDeviceEntry> mediatekEntries, ISet<string> knownQSeriesSerials)
    {
        if (FindUnauthorizedQSeries(adbDevices, mediatekEntries, knownQSeriesSerials) is not null)
            return "adb unauthorized: the panel refuses this PC's adb key";
        var listed = adbDevices.Any(d => !string.IsNullOrEmpty(d.Serial)
            && (knownQSeriesSerials.Contains(d.Serial) || IsQSeries(d)
                || mediatekEntries.Any(e => IsQSeriesUsbEntry(e) && string.Equals(e.Serial, d.Serial, StringComparison.OrdinalIgnoreCase))));
        if (listed) return mediatekEntries.Count > 0 ? "adb-protocol state fault, USB device present" : "adb lists it, no USB entry";
        return mediatekEntries.Count > 0 ? "adb blind, USB device present" : "link absent";
    }

    /// <summary>
    /// <c>adb=[serial(state,model)…] mediatek-pnp=[name pid class mfr inf…]</c>.
    /// The PnP half carries each MediaTek devnode's bound class and driver INF -
    /// enough to spot a vendor-driver misbinding (device node class
    /// AndroidUsbDeviceClass while adb stays empty) and name the
    /// <c>pnputil /delete-driver</c> target. Composite children that share the
    /// parent's product string dedupe into one row (UsbDeviceEntryBuilder), so
    /// row count is not a healthy/misbound signal on its own.
    /// </summary>
    internal static string BuildAdbVisibilitySignature(
        IEnumerable<DeviceData> adbDevices, IEnumerable<UsbDeviceEntry> mediatekEntries)
    {
        var adb = string.Join(", ", adbDevices
            .Where(d => !string.IsNullOrEmpty(d.Serial))
            .Select(d => $"{d.Serial}({d.State}{(string.IsNullOrEmpty(d.Model) ? "" : "," + d.Model)})"));
        var pnp = string.Join(", ", mediatekEntries.Select(e =>
            $"{e.Name} pid={e.ProductId:X4} class={e.Class} mfr={e.Manufacturer} inf={e.Driver}"));
        return $"adb=[{adb}] mediatek-pnp=[{pnp}]";
    }

    /// <summary>
    /// Shell out to <c>adb start-server</c> when the server is down (kill-server,
    /// fresh boot, crash) - AdvancedSharpAdbClient won't spawn it. adb.exe resolved
    /// via <see cref="Nexus.Service.Panel.AdbLocator"/> (bundled copy, then PATH/SDK).
    /// </summary>
    private bool TryStartAdbServer()
    {
        var adbPath = AdbLocator.ResolveAdbPath();
        if (adbPath is null)
        {
            ServiceLog.Info("[qseries-port-watcher] adb.exe not found in PATH or common locations; cannot start adb-server");
            return false;
        }
        // adb generates a key only when none exists; one it cannot parse leaves it keyless and every panel unauthorized.
        // A server another component started meanwhile may be writing a new key, so the check waits for the unauthorized path.
        if (!AdbServerListening()) _adbKeyGuard.EnsureUsable(AdbUserKey.ResolveKeyDirectory(adbPath));
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = adbPath,
                Arguments = "start-server",
                WorkingDirectory = Path.GetDirectoryName(adbPath) ?? string.Empty,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (p is null) return false;
            if (!p.WaitForExit(8_000))
            {
                try { p.Kill(true); } catch { }
                ServiceLog.Info("[qseries-port-watcher] adb start-server timed out after 8s");
                return false;
            }
            if (p.ExitCode != 0)
            {
                ServiceLog.Info($"[qseries-port-watcher] adb start-server exit {p.ExitCode}: {p.StandardError.ReadToEnd().Trim()}");
                return false;
            }
            ServiceLog.Info("[qseries-port-watcher] adb-server (re)started");
            return true;
        }
        catch (Exception ex)
        {
            ServiceLog.Info($"[qseries-port-watcher] adb start-server threw: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool AdbServerListening()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            socket.ConnectAsync(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, AdbServerPort), cts.Token).AsTask().GetAwaiter().GetResult();
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private const int AdbServerPort = 5037;

    private const string QshellPackage = "com.hellonexus.qshell";

    /// <summary>qshell package/activity; matches its AndroidManifest.xml.</summary>
    private const string QshellComponent = QshellPackage + "/.MainActivity";

    /// <summary>Substring of <c>dumpsys window mCurrentFocus</c> when qshell owns focus.</summary>
    private const string QshellFocusMarker = QshellPackage;

    /// <summary>
    /// True when <c>mCurrentFocus</c> holds a disambiguation chooser. The panel
    /// keeps two HOME-eligible apps by design (qshell + the OEM launcher), so a
    /// dropped default HOME resolves to one; a chooser raised for some other
    /// intent only costs a redundant re-pin.
    /// </summary>
    internal static bool IsChooserFocus(string focus) =>
        focus.Contains("ResolverActivity", StringComparison.Ordinal);

    /// <summary>
    /// Last <c>am start</c> time per serial. Throttles re-launch; the foreground
    /// check itself is cheap and runs every tick.
    /// </summary>
    private readonly Dictionary<string, TimeSpan> _lastQshellStartBySerial = new(StringComparer.Ordinal);

    /// <summary>
    /// Serials whose first sighting this run has been handled (escalation grace
    /// anchored, qshell ensured foreground). A qshell left running across a
    /// service restart keeps its WebView mounted; its SPA reconnects the socket
    /// on its own, so this run no longer force-stops it. Cleared on detach.
    /// </summary>
    private readonly HashSet<string> _qshellFirstSeenThisRun = new(StringComparer.Ordinal);

    /// <summary>
    /// Serials whose default HOME has been re-pinned to qshell this run. The
    /// install-time <c>set-home-activity</c> (ApkFlasher) does not survive a panel
    /// cold boot on Android 11, so the panel comes up on the launcher chooser; the
    /// per-tick am-start masks it but never restores the default. Re-asserted
    /// after qshell is confirmed installed - once per attach, plus again whenever
    /// the chooser is seen in the foreground. Cleared on detach.
    /// </summary>
    private readonly HashSet<string> _homePinnedThisRun = new(StringComparer.Ordinal);

    /// <summary>Serial -> when the pin first failed this attach; bounds the
    /// un-latch retry below. Cleared on success and on detach.</summary>
    private readonly Dictionary<string, TimeSpan> _homePinFirstFailureBySerial = new(StringComparer.Ordinal);

    /// <summary>Serials whose current chooser episode has already triggered a
    /// re-pin. Cleared when qshell regains focus, and on detach.</summary>
    private readonly HashSet<string> _homeChooserSeenBySerial = new(StringComparer.Ordinal);

    /// <summary>Serials whose home-task state is settled for this attach. Cleared
    /// on detach and on a chooser sighting; the attempt budget below is per attach
    /// and is not reset by a chooser.</summary>
    private readonly HashSet<string> _homeTaskEnsuredThisRun = new(StringComparer.Ordinal);

    /// <summary>Serial -> re-home attempts this attach; bounds the per-tick retry.</summary>
    private readonly Dictionary<string, int> _homeTaskAttemptsBySerial = new(StringComparer.Ordinal);


    /// <summary>
    /// Serials whose display state (orientation, brightness, screen power)
    /// has been re-asserted this attach. <c>user_rotation</c> is confirmed
    /// not to survive a panel reboot (unlike <c>set-fix-to-user-rotation</c>
    /// and <c>accelerometer_rotation</c>, which persist); brightness
    /// persistence across reboot is unconfirmed either way, and a fresh
    /// Android boot always starts the screen on - so a re-attach re-applies
    /// all three regardless. Cleared on detach and whenever
    /// <see cref="AnnounceDisplayChange"/> flags a live setting change.
    /// </summary>
    private readonly HashSet<string> _displayAppliedThisRun = new(StringComparer.Ordinal);

    /// <summary>Serial -> when the display apply first failed this attach;
    /// bounds the un-latch retry below. Cleared on success and on detach.</summary>
    private readonly Dictionary<string, TimeSpan> _displayFirstFailureBySerial = new(StringComparer.Ordinal);

    /// <summary>Display state last confirmed on the panel.</summary>
    private readonly record struct AppliedDisplayState(string Orientation, int Brightness, bool ScreenOff);

    /// <summary>
    /// Serial -> the state its last readback confirmed, so an apply only sends
    /// what changed. Dropped on detach, on any failed apply, and whenever the
    /// panel reboots, since the next apply must then push everything.
    /// </summary>
    private readonly Dictionary<string, AppliedDisplayState> _lastAppliedBySerial = new(StringComparer.Ordinal);


    /// <summary>
    /// Raised by <see cref="AnnounceDisplayChange"/> from a request thread; a
    /// tick that takes it clears <see cref="_displayAppliedThisRun"/> before
    /// its device loop, so a live setting change takes effect without waiting
    /// for a re-attach. Counting, so a change announced while a tick is already
    /// mid-apply is taken by the next one instead of being swallowed.
    /// </summary>
    private readonly TickChangeSignal _displayChange = new();

    /// <summary>
    /// Snapshot of the panel link for GET /qseries/link, written by the tick
    /// thread and read by request threads. Replaced whole rather than mutated,
    /// so a reader always sees one consistent tick's view.
    /// </summary>
    private volatile QSeriesLinkStatus _link = new();

    /// <summary>
    /// Set when a USB reset failed and pnputil reports the devnode is waiting on a
    /// host restart. Every further pnputil reset is refused by Windows until then,
    /// so the escalation stops rather than retrying every two minutes, and the UI
    /// can say "restart the PC" instead of "connect the cable".
    /// Cleared the moment a panel is online again.
    /// </summary>
    private bool _hostRebootPending;

    /// <summary>When the panel was first seen enumerated on USB with no online
    /// adb link; null while online or absent. Anchors the reported downtime.</summary>
    private TimeSpan? _linkDownSince;

    /// <summary>When <see cref="_hostRebootPending"/> latched.</summary>
    private TimeSpan? _hostRebootPendingSince;

    /// <summary>How long the latch holds before one reset is tried again.</summary>
    private static readonly TimeSpan HostRebootPendingRetest = TimeSpan.FromMinutes(15);

    /// <summary><c>CM_PROB_NEED_RESTART</c>: the devnode cannot work until the
    /// host restarts. A locale-proof latch signal.</summary>
    private const int CmProbNeedRestart = 14;

    /// <summary>pnputil's exit for a queued restart; the problem code alone can miss
    /// one right after it.</summary>
    private const int PnputilRebootRequired = 3010;

    /// <summary>
    /// Called from POST /qseries/link/repair; null when queued, else why not. Windows
    /// runs a USB reset, Linux an adb server restart (only in the adb-blind state).
    /// Throttled because the route is reachable from any panel session.
    /// </summary>
    internal string? RequestLinkRepair() => RequestLinkRepair(OperatingSystem.IsWindows(), OperatingSystem.IsLinux());

    internal string? RequestLinkRepair(bool isWindows, bool isLinux)
    {
        if (!isWindows)
        {
            if (!isLinux) return "link repair is not available on this OS";
            if (LinuxLinkRepairRejection(Volatile.Read(ref _adbBlindObserved)) is { } rejection) return rejection;
        }
        var now = MonotonicNow();
        lock (_linkRepairLock)
        {
            if (_linkRepairRequestedAt is not null) return RepairInFlight;
            if (_lastLinkRepairAt is { } last && now - last < LinkRepairMinInterval) return RepairInFlight;
            _lastLinkRepairAt = now;
            _linkRepairRequestedAt = now;
        }
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
        return null;
    }

    private const string RepairInFlight = "a repair is already in flight";

    /// <summary>Guards the link-repair stamps, written from request threads.</summary>
    private readonly object _linkRepairLock = new();
    private TimeSpan? _lastLinkRepairAt;
    private static readonly TimeSpan LinkRepairMinInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The queued repair; held until a reset runs, the panel is online, or
    /// <see cref="LinkRepairWindow"/> passes, so a safety gate defers it instead
    /// of dropping it.
    /// </summary>
    private TimeSpan? _linkRepairRequestedAt;

    /// <summary>The longest <see cref="QshellRebootCooldown"/> can hold a repair, plus the tick that runs it.</summary>
    private static TimeSpan LinkRepairWindow => QshellRebootCooldown + PollInterval;

    /// <summary>Tick-thread only; one deferral line per queued repair.</summary>
    private bool _linkRepairDeferralLogged;

    /// <summary>Whether a repair is queued; drops one past <see cref="LinkRepairWindow"/>.</summary>
    private bool LinkRepairPending()
    {
        TimeSpan age;
        lock (_linkRepairLock)
        {
            if (_linkRepairRequestedAt is not { } at) return false;
            age = MonotonicNow() - at;
            if (age <= LinkRepairWindow) return true;
        }
        DropLinkRepair();
        ServiceLog.Info($"[qseries-port-watcher] link repair dropped {age.TotalSeconds:F0}s after the request; no {(OperatingSystem.IsLinux() ? "adb server restart" : "USB reset")} could run");
        return false;
    }

    /// <summary>
    /// Called before every reset, forced or not, so a queued repair is answered
    /// once and cannot force a second reset into this one's re-enumeration. The
    /// request also retests the host-restart latch.
    /// </summary>
    private void ConsumeLinkRepair(string action = "USB reset")
    {
        TimeSpan? at;
        lock (_linkRepairLock) at = _linkRepairRequestedAt;
        if (at is not { } requestedAt) return;
        DropLinkRepair();
        _hostRebootPending = false;
        ServiceLog.Info($"[qseries-port-watcher] link repair requested {(MonotonicNow() - requestedAt).TotalSeconds:F0}s ago; running {action} now");
    }

    /// <summary>Time left before a USB reset may follow our reboot at <paramref name="lastReboot"/>, or null once it may.</summary>
    internal static TimeSpan? RebootSettleRemaining(TimeSpan? lastReboot, TimeSpan now) =>
        lastReboot is { } at && now - at < QshellRebootCooldown ? QshellRebootCooldown - (now - at) : null;

    private TimeSpan? LastQshellReboot(string serial) =>
        _lastQshellRebootBySerial.TryGetValue(serial, out var at) ? at : null;

    private void NoteLinkRepairDeferred(string serial, TimeSpan remaining)
    {
        if (_linkRepairDeferralLogged) return;
        _linkRepairDeferralLogged = true;
        ServiceLog.Info($"[qseries-port-watcher] {serial}: link repair waits {remaining.TotalSeconds:F0}s for the panel's reboot to settle");
    }

    private void DropLinkRepair()
    {
        lock (_linkRepairLock) _linkRepairRequestedAt = null;
        _linkRepairDeferralLogged = false;
    }

    /// <summary>Current panel link state for GET /qseries/link.</summary>
    internal QSeriesLinkStatus GetLinkStatus() => _link;

    /// <summary>
    /// pnputil exits 0 for a restart Windows could only queue. The wording is
    /// the sole signal, on both the "succeeded" and the refusal paths.
    /// </summary>
    internal static bool MentionsPendingReboot(string? output) =>
        output is not null
        && output.Contains("reboot", StringComparison.OrdinalIgnoreCase);

    /// <summary>A restart Windows only queued, by exit code or wording.</summary>
    internal static bool PnputilRestartQueued(int exitCode, string? output) =>
        exitCode == PnputilRebootRequired || MentionsPendingReboot(output);

    /// <summary>
    /// Publishes what the UI needs to tell three states apart: no panel on USB
    /// at all, a panel on USB whose adbd is not answering, and one whose
    /// recovery is blocked until the host restarts.
    /// </summary>
    private void PublishLinkStatus(IReadOnlyCollection<DeviceData> deviceList, HashSet<string> onlineQSeries)
    {
        // The VID alone is MediaTek's whole vendor id, so a phone would otherwise
        // read as "panel on USB, adbd not answering" and offer a repair button.
        var usbPresent = _presence.UsbEntriesFor(MediaTekAdbVendorId).Any(IsQSeriesUsbEntry);
        var online = onlineQSeries.Count > 0;
        var now = MonotonicNow();

        if (online)
        {
            _hostRebootPending = false;
            _linkDownSince = null;
            DropLinkRepair();
        }
        else if (usbPresent)
        {
            _linkDownSince ??= now;
        }
        else
        {
            _linkDownSince = null;
        }

        // IsQSeries reads Model, which this file calls unreliable for a row that is
        // not online - precisely the wedged case - so fall back to the run-scoped
        // set of serials already proven to be panels.
        var serial = onlineQSeries.FirstOrDefault()
            ?? deviceList.Select(d => d.Serial)
                .FirstOrDefault(x => !string.IsNullOrEmpty(x) && _knownQSeriesSerials.Contains(x));

        _link = new QSeriesLinkStatus
        {
            UsbPresent = usbPresent,
            AdbOnline = online,
            OfflineSeconds = _linkDownSince is { } since ? (int)(now - since).TotalSeconds : 0,
            HostRebootPending = _hostRebootPending,
            AdbUnauthorized = !online && usbPresent && _unauthorizedSerial is not null,
            SleepingForSessionLock = SleepingForSessionLock(),
            Serial = serial,
        };
    }

    /// <summary>
    /// Set when a power hook drives the panel's screen from the SystemEvents
    /// pump thread. Interlocked because <see cref="_lastAppliedBySerial"/> it
    /// invalidates is tick-thread-only.
    /// </summary>
    private int _displayRecordStale;

    /// <summary>
    /// Wakes the tick loop out of its poll wait; the adb calls stay on the tick
    /// thread, which owns the transport. Counting, so a release while a tick is
    /// already running persists and the following wait returns at once. A
    /// consumer-reset primitive would drop that wake.
    /// </summary>
    private readonly SemaphoreSlim _wake = new(0, 1);

    /// <summary>Called from POST /qseries/rotation or POST /qseries/display to
    /// apply a changed display setting on the next tick instead of the next
    /// physical attach.</summary>
    internal void AnnounceDisplayChange()
    {
        _displayChange.Announce();
        // Full means a wake is already pending; the tick it triggers takes the
        // signal raised above, so dropping this release loses nothing.
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    private readonly RebootRequestQueue _rebootRequests = new();
    private readonly object _recordMissingLock = new();

    /// <summary>
    /// Queues a reboot for the tick thread, which owns the transport and the per-serial reboot dictionaries;
    /// issuing it from the caller's thread would mutate those unsynchronised. Callers are the Restart panel
    /// route (no serial, any panel takes it) and the post-install reboot (the installed panel's serial,
    /// matching a USB serial and its promoted TCP alias); see <see cref="RebootRequestQueue"/>.
    /// </summary>
    internal void RequestReboot(string? serial = null, string reason = "reboot requested by user")
    {
        _rebootRequests.Add(serial, reason, MonotonicNow());
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    /// <summary>
    /// Stale-session detection on the tunnel listener (the only client adb
    /// reverse points there). qshell pairs and allocates at boot and its loaded
    /// page never re-checks, so after a reinstall that purged the store the page
    /// keeps talking to the service without ever opening its authenticated
    /// socket, or, once re-paired over HTTP, fetches a record that is gone. Stale
    /// means: tunnel bytes since first sighting, no page socket opened since the
    /// liveness anchor (first sighting, or the last qshell restart), no bundle
    /// fetch still loading, and the grace elapsed from first sighting. qshell's own calls never
    /// count as the page. The remedy is the same reboot as Restart panel; an
    /// <c>am force-stop</c> + start leaves qshell 0.1.4 on its splash for good. The
    /// grace must exceed the SPA's reconnect cap (nexus-web useMultiplexSocket
    /// RECONNECT_MAX_MS, 60 s), the longest a healthy page waits to retry its socket.
    /// </summary>
    internal static readonly TimeSpan StaleSessionGrace = TimeSpan.FromSeconds(120);

    internal static bool StaleSessionDetected(long tunnelLastInboundMs, long tunnelLastPageSocketOpenedMs, int authenticatedSockets, bool pageLoading, bool recentlyLive, long firstSeenAtMs, long livenessAnchorMs, long nowMs) =>
        authenticatedSockets == 0
        && !pageLoading
        && !recentlyLive
        && tunnelLastInboundMs >= firstSeenAtMs
        && tunnelLastPageSocketOpenedMs < livenessAnchorMs
        && nowMs - firstSeenAtMs >= (long)StaleSessionGrace.TotalMilliseconds;

    /// <summary>The stale-session decision as the watcher reads it: the page-open stamp, never the open-or-close one.</summary>
    internal static bool StaleSessionDetected(
        Nexus.Service.Panel.PanelTunnelMonitor monitor, QshellEpisodeTracker episodes, string serial, long firstSeenAtMs, long nowMs) =>
        StaleSessionDetected(
            monitor.LastInboundActivityMs, monitor.LastPageSocketOpenedMs, monitor.AuthenticatedSockets,
            monitor.PageLoading(nowMs), episodes.RecentlyLive(serial, nowMs, (long)StaleSessionGrace.TotalMilliseconds),
            firstSeenAtMs, episodes.AnchorMs(serial, firstSeenAtMs), nowMs);

    /// <summary>First tunnel-port fetch of a gone record in the current run of such fetches, with the latest id; cleared by any recovery, guarded by <see cref="_recordMissingLock"/>.</summary>
    private (string Id, TimeSpan At)? _recordMissingSighting;

    /// <summary>How long a gone-record sighting may stand with no recovery before the reboot: one full SPA build-reload poll (nexus-web buildReloadWatcher POLL_MS) plus reload and refetch time.</summary>
    internal static readonly TimeSpan RecordMissingGrace = TimeSpan.FromSeconds(90);

    /// <summary>Time a panel keeps answering after <c>adb reboot</c> returns (measured 1-2 s on a Q60).</summary>
    private static readonly TimeSpan RebootShutdownMargin = TimeSpan.FromSeconds(10);

    /// <summary>Returns true when the request came over the Q-series tunnel listener, which only a Q-series panel's qshell reaches.</summary>
    public static bool NotifyTunnelRecordMissing(HttpContext ctx, IServiceProvider sp, string id)
    {
        if (sp.GetService<Nexus.Service.Panel.PanelTunnelMonitor>()?.IsTunnelRequest(ctx) != true) return false;
        sp.GetService<QSeriesPortWatcher>()?.NoteRecordMissing(id);
        return true;
    }

    /// <summary>A real record or an allocation was served on the tunnel port, so a standing sighting is void.</summary>
    public static void NotifyTunnelRecordServed(HttpContext ctx, IServiceProvider sp)
    {
        if (sp.GetService<Nexus.Service.Panel.PanelTunnelMonitor>()?.IsTunnelRequest(ctx) != true) return;
        sp.GetService<QSeriesPortWatcher>()?.NoteRecordServed();
    }

    /// <summary>Keeps the first sighting time so retries cannot postpone the fallback.</summary>
    internal void NoteRecordMissing(string id)
    {
        lock (_recordMissingLock)
        {
            _recordMissingSighting = (id, _recordMissingSighting?.At ?? MonotonicNow());
        }
    }

    internal void NoteRecordServed()
    {
        lock (_recordMissingLock) _recordMissingSighting = null;
    }

    /// <summary>Drops the sighting only while it is still the one read.</summary>
    private void DropRecordMissing(TimeSpan at)
    {
        lock (_recordMissingLock)
        {
            if (_recordMissingSighting is { } current && current.At == at) _recordMissingSighting = null;
        }
    }

    /// <summary>
    /// Stale-session reboots per serial this run. Not cleared on detach: the
    /// reboot itself detaches the panel, and a page that can never authenticate
    /// must not reboot-loop it. No spacing beyond <see cref="QshellRebootCooldown"/>:
    /// a reboot re-pairs deterministically.
    /// </summary>
    private readonly Dictionary<string, int> _staleSessionRebootCountBySerial = new(StringComparer.Ordinal);

    /// <summary>Runs after the first-sighting anchor is set.</summary>
    internal async Task TryRebootStaleSessionAsync(DeviceData device, CancellationToken ct)
    {
        if (_tunnelMonitor?.IsActive != true) return;
        if (!_firstSeenAtBySerial.TryGetValue(device.Serial, out var firstSeenAt)) return;
        if (_qshellMissingBySerial.Contains(device.Serial)) return;
        if (_configStore.Load().QSeries.ScreenOff) return;
        var now = MonotonicNow();

        string? reason = null;
        (string Id, TimeSpan At)? missing;
        lock (_recordMissingLock) missing = _recordMissingSighting;
        // Drop a sighting older than the panel sighting, inside the post-reboot margin, or already recovered from.
        if (missing is { } old
            && (old.At < firstSeenAt
                || (_lastQshellRebootBySerial.TryGetValue(device.Serial, out var rebootedAt) && old.At < rebootedAt + RebootShutdownMargin)))
        {
            DropRecordMissing(old.At);
            missing = null;
        }
        if (missing is { } sighting && now - sighting.At >= RecordMissingGrace)
        {
            reason = $"stale panel session: fetched record {sighting.Id}, which is gone and the page has not recovered {(now - sighting.At).TotalSeconds:F0}s later";
        }
        else if (StaleSessionDetected(
                     _tunnelMonitor,
                     _episodes,
                     device.Serial,
                     Ms(firstSeenAt),
                     Ms(now))
                 && !DefersPageRecoveryToQshell(device.Serial, firstSeenAt, now, "no page socket"))
        {
            reason = $"stale panel session: no page socket {(now - firstSeenAt).TotalSeconds:F0}s after first sighting";
        }
        if (reason is null) return;

        ResetBudgetForResume(
            device.Serial,
            Interlocked.Read(ref _resumeBudgetEpoch),
            _staleSessionBudgetEpochBySerial,
            _staleSessionRebootCountBySerial,
            lastEscalationBySerial: null,
            SightedSinceResume(firstSeenAt));
        _staleSessionRebootCountBySerial.TryGetValue(device.Serial, out var rebootCount);
        if (!EscalationRebootPermitted(
                rebootCount,
                _lastQshellRebootBySerial.TryGetValue(device.Serial, out var lastReboot) ? lastReboot : null,
                lastEscalationReboot: null,
                now))
        {
            return;
        }
        if (await RebootOnRequestAsync(device, $"{reason} (attempt {rebootCount + 1}/{MaxEscalationRebootsPerRun})", ct))
        {
            _staleSessionRebootCountBySerial[device.Serial] = rebootCount + 1;
        }
    }

    /// <summary>Every reboot path calls this: a sighting surviving the reboot would bounce the fresh session.</summary>
    private void ClearStaleSessionState()
    {
        lock (_recordMissingLock) _recordMissingSighting = null;
    }

    private bool TakeRebootRequest(string deviceSerial, out string reason) =>
        _rebootRequests.TryTake(deviceSerial, MonotonicNow(), SameTransport, out reason);

    /// <summary>True for the same serial, or a USB serial and the TCP serial it was promoted to.</summary>
    private bool SameTransport(string a, string b) =>
        IsSameTransport(a, b, _promoted.ToDictionary(kv => kv.Key, kv => $"{kv.Value.IpAddress}:{kv.Value.Port}", StringComparer.Ordinal));

    internal static bool IsSameTransport(string a, string b, IReadOnlyDictionary<string, string> tcpByUsbSerial) =>
        string.Equals(a, b, StringComparison.Ordinal)
        || (tcpByUsbSerial.TryGetValue(a, out var tcpA) && string.Equals(tcpA, b, StringComparison.Ordinal))
        || (tcpByUsbSerial.TryGetValue(b, out var tcpB) && string.Equals(tcpB, a, StringComparison.Ordinal));

    /// <summary>A timed-out reboot call may still have rebooted the panel, so callers count it as attempted.</summary>
    internal static bool RebootMayHaveHappened(Exception ex) => ex is TimeoutException;

    /// <summary>
    /// Shares <see cref="_lastQshellRebootBySerial"/> with the reseat and
    /// escalation paths so none of them double-reboot across the re-enumeration
    /// that follows; drops the confirmed display state because a reboot returns
    /// the panel to <c>user_rotation</c> 0 with the screen on.
    /// </summary>
    private async Task<bool> RebootOnRequestAsync(DeviceData device, string reason, CancellationToken ct)
    {
        var now = MonotonicNow();
        _lastQshellRebootBySerial[device.Serial] = now;
        _lastAppliedBySerial.Remove(device.Serial);
        _displayAppliedThisRun.Remove(device.Serial);
        try
        {
            ServiceLog.Info($"[qseries-port-watcher] {device.Serial}: {reason}; rebooting panel");
            await _client.RebootAsync(device, ct);
            ClearStaleSessionState();
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var attempted = RebootMayHaveHappened(ex);
            ServiceLog.Info(
                $"[qseries-port-watcher] {device.Serial}: reboot failed ({reason}): {ex.GetType().Name}: {ex.Message}{(attempted ? "; counted as attempted" : "")}");
            if (attempted) ClearStaleSessionState();
            return attempted;
        }
    }

    /// <summary>
    /// Last adb transport id per serial. A change (same serial) is the reliable reseat
    /// signal the 10 s poll otherwise misses; see TickAsync.
    /// </summary>
    private readonly Dictionary<string, string> _transportIdBySerial = new(StringComparer.Ordinal);

    private static readonly TimeSpan QshellRestartThrottle = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Minimum gap between reboots per serial. A reboot re-enumerates the device (new
    /// transport id), so without this a flapping connector - or the reboot's own
    /// re-attach - could reboot-loop. 2 min spans reboot + qshell bootstrap.
    /// </summary>
    internal static readonly TimeSpan QshellRebootCooldown = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Grace after first sighting before an escalation reboot when the panel cannot
    /// be proven stranded sooner (<see cref="StrandedBeforeGrace"/>): a cold
    /// bootstrap loads the SPA and opens its socket over USB-FFS within it, and a
    /// page still fetching its code bundle (<see cref="Nexus.Service.Panel.PanelTunnelMonitor.PageLoading"/>)
    /// holds the reboot off.
    /// </summary>
    internal static readonly TimeSpan EscalationGrace = TimeSpan.FromSeconds(180);

    /// <summary>
    /// Tunnel silence that proves a running qshell is stranded: its bootstrap pings
    /// every 2 s and a loaded wired page redials every 500 ms, so either reaches the
    /// tunnel within seconds of it opening.
    /// </summary>
    internal static readonly TimeSpan TunnelSilenceGrace = TimeSpan.FromSeconds(30);

    /// <summary>
    /// qshell process age past which its bootstrap is pinging or spent; a Q60 just
    /// out of boot loaded the panel page 17 s after <c>am start</c>.
    /// </summary>
    internal static readonly TimeSpan QshellBootstrapStartBound = TimeSpan.FromSeconds(60);

    /// <summary>
    /// First qshell versionCode that recovers its own page: a render watchdog from when it sets the page,
    /// reload with backoff, and a remount on renderer death (hello-nexus/hyte-qseries-android, 0.1.7). It
    /// also sends a recovering heartbeat while its page is not rendered. From here the panel app owns
    /// page-level recovery and the service reboots only for transport symptoms, or as a last resort after
    /// <see cref="QshellPageRecoveryLastResort"/>.
    /// </summary>
    internal const int QshellSelfRecoveringVersionCode = 8;

    /// <summary>How recent a recovering heartbeat must be for qshell to count as recovering; spans several heartbeats.</summary>
    internal static readonly TimeSpan QshellRecoveringGrace = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Longest the service defers page-level reboots to a self-recovering qshell: its watchdog plus its
    /// reload backoff cap make one recovery cycle a few minutes, so this spans several full cycles.
    /// </summary>
    internal static readonly TimeSpan QshellPageRecoveryLastResort = TimeSpan.FromMinutes(10);

    /// <summary>
    /// True when a page-level symptom (no page socket, stranded page) belongs to qshell: it is new enough
    /// to recover its page, it announced recovery within <see cref="QshellRecoveringGrace"/>, and the
    /// last-resort bound has not passed. A rendered page sends no heartbeat, so one whose socket never
    /// authenticates keeps the normal stale-session path. Unknown or older versions keep the service gates.
    /// The heartbeat is host-wide: every panel reverses to the same tunnel port and qshell does not know its
    /// adb serial, so with two or more panels attached one panel's heartbeat cannot be attributed and never
    /// defers another's reboot (the service gates apply to all of them).
    /// </summary>
    internal static bool QshellOwnsPageRecovery(int? versionCode, long lastRecoveringMs, long nowMs, TimeSpan sinceFirstSeen, int attachedPanels) =>
        attachedPanels == 1
        && versionCode >= QshellSelfRecoveringVersionCode
        && nowMs - lastRecoveringMs < (long)QshellRecoveringGrace.TotalMilliseconds
        && sinceFirstSeen < QshellPageRecoveryLastResort;

    /// <summary>Distinct Q-series panels online this tick; set before the per-device passes.</summary>
    private int _onlineQSeriesPanelCount;

    /// <summary>
    /// Distinct panels among the online Q-series serials. A promoted panel is online as both its USB
    /// serial and its TCP serial, which count once.
    /// </summary>
    internal static int DistinctPanelCount(IEnumerable<string> onlineSerials, IEnumerable<(string UsbSerial, string TcpSerial)> promotions)
    {
        var online = new HashSet<string>(onlineSerials, StringComparer.Ordinal);
        foreach (var (usb, tcp) in promotions)
        {
            if (online.Contains(usb)) online.Remove(tcp);
        }
        return online.Count;
    }

    private bool DefersPageRecoveryToQshell(string serial, TimeSpan firstSeenAt, TimeSpan now, string symptom)
    {
        if (_tunnelMonitor is null) return false;
        var version = _qshellVersionCodeBySerial.TryGetValue(serial, out var v) ? v : (int?)null;
        if (!QshellOwnsPageRecovery(version, _tunnelMonitor.LastQshellRecoveringMs, Ms(now), now - firstSeenAt, _onlineQSeriesPanelCount))
        {
            return false;
        }
        if (_pageRecoveryDeferredLogged.Add(serial))
        {
            ServiceLog.Info(
                $"[qseries-port-watcher] {serial}: {symptom}, but qshell versionCode={version} reports it is recovering its own page; deferring any reboot for up to {QshellPageRecoveryLastResort.TotalMinutes:F0} min");
        }
        return true;
    }

    internal static int? ParseFirstPid(string output)
    {
        var first = output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return first is not null && int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0 ? pid : null;
    }

    private readonly QshellEpisodeTracker _episodes = new();

    /// <summary>Pid of qshell, or null when it is not running; <c>Read</c> is false when the read itself failed (an exception or the bound), which says nothing about the process.</summary>
    private async Task<(bool Read, int? Pid)> ReadQshellPidAsync(DeviceData device, CancellationToken ct)
    {
        try
        {
            return (true, ParseFirstPid(await RunBoundedShellAsync(device, "pidof -s " + QshellPackage, ct)));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            ServiceLog.Info($"[qseries-port-watcher] {device.Serial}: qshell pid read failed: {ex.GetType().Name}");
            return (false, null);
        }
    }

    /// <summary>
    /// A qshell restart that leaves USB alone (install -r, force-stop, a crash) never re-arms first sighting, so a
    /// socket closed by the old page would count as liveness for the whole run. The liveness anchor moves on every
    /// restart; the episode clock restarts only when the page was seen live (see <see cref="QshellEpisodeTracker"/>).
    /// Also samples the page's liveness for the tracker. Read once per tick, after first sighting has baselined.
    /// Returns true when the restart re-armed first sighting: the tracker then already holds the new pid and the anchor.
    /// </summary>
    private async Task<bool> NoteQshellRestartAsync(DeviceData device, CancellationToken ct)
    {
        if (!_qshellFirstSeenThisRun.Contains(device.Serial)) return false;
        var (read, pid) = await ReadQshellPidAsync(device, ct);
        var nowMs = MonotonicMs();
        var socketOpen = (_tunnelMonitor?.AuthenticatedSockets ?? 0) > 0;
        var lastOpened = _tunnelMonitor?.LastPageSocketOpenedMs ?? PanelTunnelMonitor.Never;
        if (!read)
        {
            _episodes.Sample(device.Serial, nowMs, socketOpen, lastOpened);
            return false;
        }
        var change = _episodes.Observe(device.Serial, pid, nowMs, socketOpen, lastOpened);
        switch (change)
        {
            case QshellEpisodeTracker.Change.NewEpisode:
                _qshellFirstSeenThisRun.Remove(device.Serial);
                _pageRecoveryDeferredLogged.Remove(device.Serial);
                _episodeLoopLogged.Remove(device.Serial);
                ServiceLog.Info($"[qseries-port-watcher] {device.Serial}: qshell restarted after its page had been live; starting a fresh recovery episode");
                return true;
            case QshellEpisodeTracker.Change.LoopBounded:
                if (_episodeLoopLogged.Add(device.Serial))
                {
                    ServiceLog.Info(
                        $"[qseries-port-watcher] {device.Serial}: qshell restarted {_episodes.EpisodesInWindow(device.Serial, nowMs) + 1} times in {QshellEpisodeTracker.LoopWindow.TotalMinutes:F0} min, treating as a crash loop; restarts no longer reset the recovery clock and the panel reboots on the normal gates");
                }
                break;
            case QshellEpisodeTracker.Change.AnchorMoved:
                ServiceLog.Info($"[qseries-port-watcher] {device.Serial}: qshell restarted before its page was live; the recovery clock keeps running");
                break;
        }
        return false;
    }

    private readonly HashSet<string> _episodeLoopLogged = new(StringComparer.Ordinal);

    /// <summary>Spacing of version re-probes while the installed version is unknown or qshell absent.</summary>
    internal static readonly TimeSpan QshellVersionReprobeInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Whether to read the qshell versionCode again: it is missing or not installed (an early-boot probe can
    /// leave it unknown, a later install can add it), rate-limited, or an install just finished (an in-place
    /// upgrade keeps a stale value).
    /// </summary>
    internal static bool ShouldReprobeQshellVersion(int? known, TimeSpan sinceLastProbe, bool installFinished) =>
        installFinished || ((known is null or < 0) && sinceLastProbe >= QshellVersionReprobeInterval);

    private readonly Dictionary<string, TimeSpan> _lastQshellProbeBySerial = new(StringComparer.Ordinal);

    /// <summary>Serials with an install seen since their last conclusive version read; cleared by an Installed or Absent result.</summary>
    private readonly HashSet<string> _qshellReprobeAfterInstall = new(StringComparer.Ordinal);

    private readonly HashSet<string> _pageRecoveryDeferredLogged = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether a panel silent since first sighting is stranded before
    /// <see cref="EscalationGrace"/>: qshell 0.1.4 pings for ~2 min after launch,
    /// then pairs once and never retries, so a qshell that predates the tunnel
    /// can never reach it without a reboot. An open socket rules it out: an idle
    /// connected page sends only a keepalive pong per interval.
    /// </summary>
    internal static bool StrandedBeforeGrace(TimeSpan? tunnelOpenFor, TimeSpan? qshellUptime, int openSockets) =>
        openSockets == 0 && tunnelOpenFor >= TunnelSilenceGrace && qshellUptime >= QshellBootstrapStartBound;

    /// <summary>Serial → last reboot time (anti-loop cooldown). NOT cleared on detach,
    /// so it survives the reboot's own re-enumeration.</summary>
    private readonly Dictionary<string, TimeSpan> _lastQshellRebootBySerial = new(StringComparer.Ordinal);

    /// <summary>
    /// Shared flash gate. Covers a whole flash, including the download before the
    /// install and the set-home tail after it; <c>InstallInProgress</c> spans only
    /// the install itself, so it is too narrow to protect adb work from a flash.
    /// </summary>
    private readonly Nexus.Service.Devices.Firmware.FlashGate? _flashGate;

    /// <summary>True while any flash holds the gate.</summary>
    private bool FlashActive => _flashGate?.IsFlashing == true;

    /// <summary>
    /// When the "present on USB, absent from adb" state began, or null while a
    /// Q-series is visible to adb. Anchors <see cref="AdbInvisibleRecoveryThreshold"/>.
    /// </summary>
    private TimeSpan? _adbInvisibleSince;

    /// <summary>
    /// Leaves the present-but-invisible state: forgets both when it started and the
    /// lookup throttle, so a later spell starts from a clean timer rather than one
    /// left over from the last.
    /// </summary>
    private void ClearAdbInvisibleState()
    {
        _adbInvisibleSince = null;
        _lastInvisibleLookupBySerial.Clear();
        _adbBlindSince = null;
        Volatile.Write(ref _adbBlindObserved, AdbBlindNone);
    }

    /// <summary>
    /// Time a serial was first seen this run; anchors <see cref="EscalationGrace"/>.
    /// Cleared on detach (a re-attach re-arms it).
    /// </summary>
    private readonly Dictionary<string, TimeSpan> _firstSeenAtBySerial = new(StringComparer.Ordinal);

    /// <summary>
    /// Serial -> escalation reboots issued this run. Bounded by
    /// <see cref="MaxEscalationRebootsPerRun"/> and spaced by
    /// <see cref="EscalationRetryCooldown"/> so a panel whose recovery reboot
    /// lands in another wedge gets further attempts, while a dead panel can't
    /// reboot-loop. NOT cleared on detach (survives the reboot's
    /// re-enumeration); a fresh service start or a host resume re-allows.
    /// </summary>
    private readonly Dictionary<string, int> _escalationRebootCountBySerial = new(StringComparer.Ordinal);

    /// <summary>Serial -> last escalation reboot time; spaces retries.</summary>
    private readonly Dictionary<string, TimeSpan> _lastEscalationRebootBySerial = new(StringComparer.Ordinal);

    /// <summary>Minimum gap between escalation reboots for one serial.</summary>
    private static readonly TimeSpan EscalationRetryCooldown = TimeSpan.FromMinutes(30);

    /// <summary>Escalation reboots allowed per serial per service run or host resume.</summary>
    private const int MaxEscalationRebootsPerRun = 3;

    /// <summary>
    /// Serials a <c>dumpsys package</c> probe confirmed have no qshell installed
    /// (a pre-upgrade panel still on the OEM launcher). Suppresses the escalation
    /// reboot - an absent qshell is the expected pre-install state, not a USB-FFS
    /// wedge a reboot could clear.
    ///
    /// Set only from <see cref="QshellPresence.Absent"/>, never from am-start text:
    /// early in panel boot <c>am start</c> answers "Activity class ... does not
    /// exist" for an installed qshell. Cleared on detach so a re-attach re-probes.
    /// </summary>
    private readonly HashSet<string> _qshellMissingBySerial = new(StringComparer.Ordinal);

    /// <summary>
    /// Serial -> qshell versionCode from the last probe that reached the package
    /// service (-1 = confirmed absent). Only used to log the panel's app version
    /// once per attach and on change; never a gate.
    /// </summary>
    private readonly Dictionary<string, int> _qshellVersionCodeBySerial = new(StringComparer.Ordinal);

    /// <summary>Serials whose inconclusive-probe line has been logged; re-armed when
    /// the verdict resolves. A boot window re-probes every 15 s.</summary>
    private readonly HashSet<string> _qshellPresenceUnknownLogged = new(StringComparer.Ordinal);

    /// <summary>Serials whose last am-start reported the qshell activity missing while
    /// the package probe stayed inconclusive. Not a timestamp: the escalation grace is
    /// anchored by <see cref="_firstSeenAtBySerial"/>, so this only records what the
    /// most recent observation said. Cleared when am start succeeds, when the probe
    /// resolves either way, and on detach.</summary>
    private readonly HashSet<string> _activityMissingBySerial = new(StringComparer.Ordinal);

    /// <summary>Serials whose backstop-suppression line has been logged; re-armed on
    /// detach so a re-attach reports it once more.</summary>
    private readonly HashSet<string> _activityMissingSuppressLogged = new(StringComparer.Ordinal);

    /// <summary>Re-push the host clock to the panel this often; covers RTC drift
    /// without spamming set-time every tick.</summary>
    private static readonly TimeSpan ClockSyncInterval = TimeSpan.FromMinutes(30);

    /// <summary>Serial -> last device-clock sync time. Cleared on detach so a
    /// re-attach (which may have reset the clock on reboot) re-syncs at once.</summary>
    private readonly Dictionary<string, TimeSpan> _lastClockSyncBySerial = new(StringComparer.Ordinal);

    /// <summary>A detached panel syncs at once on re-attach, with its failure count cleared.</summary>
    internal void ForgetDetachedClockSync(HashSet<string> seenSerials)
    {
        foreach (var key in _lastClockSyncBySerial.Keys.Where(k => !seenSerials.Contains(k)).ToList())
        {
            _lastClockSyncBySerial.Remove(key);
            _clockSyncFailuresBySerial.Remove(key);
        }
    }

    /// <summary>Serial -> consecutive sync attempts that threw, read back NOT APPLIED or could not be verified.</summary>
    private readonly Dictionary<string, int> _clockSyncFailuresBySerial = new(StringComparer.Ordinal);

    /// <summary>Wait before the next sync attempt: a failure is retried on the next tick, then after a short back-off, then at the normal interval.</summary>
    internal static TimeSpan ClockSyncDelayAfter(int consecutiveFailures) => consecutiveFailures switch
    {
        1 => TimeSpan.Zero,
        2 => TimeSpan.FromMinutes(2),
        3 => TimeSpan.FromMinutes(5),
        _ => ClockSyncInterval,
    };

    /// <summary>
    /// Keep qshell foreground: dump <c>mCurrentFocus</c>; if something else holds
    /// focus, <c>am start</c> it. Covers first-attach (OEM launcher), post-USB-reset
    /// kill, user force-stop, and reboot. Does NOT force-stop a running qshell: it
    /// keeps its WebView mounted across a host restart and its SPA reconnects on
    /// its own, so a force-stop would gratuitously bounce the panel through the
    /// splash. First sighting this run only anchors the escalation grace.
    /// </summary>
    internal async Task EnsureQshellForegroundAsync(DeviceData device, CancellationToken ct)
    {
        var restartRearm = await NoteQshellRestartAsync(device, ct);
        if (!_qshellFirstSeenThisRun.Contains(device.Serial))
        {
            _qshellFirstSeenThisRun.Add(device.Serial);
            var seenAt = MonotonicNow();
            _firstSeenAtBySerial[device.Serial] = seenAt;
            // A restart-driven re-arm keeps the tracker's anchor and pid; any other re-arm baselines them, with the
            // anchor taken before the read so a socket opened meanwhile counts.
            if (!restartRearm)
            {
                _episodes.Baseline(device.Serial, (await ReadQshellPidAsync(device, ct)).Pid, Ms(seenAt));
            }
            _tunnelMonitor?.RequestLog.Rearm();
            _escalationSuppressLogged.Remove(device.Serial);
            // One authoritative read per attach: anchors the escalation gate before
            // EscalationGrace can elapse, and records the app version. The focus
            // check below establishes neither.
            var attached = await ProbeQshellPresenceAsync(device, "panel attached", ct);
            if (attached != QshellPresence.Unknown) _qshellReprobeAfterInstall.Remove(device.Serial);
        }
        else
        {
            var knownVersion = _qshellVersionCodeBySerial.TryGetValue(device.Serial, out var kv) ? kv : (int?)null;
            var sinceProbe = _lastQshellProbeBySerial.TryGetValue(device.Serial, out var probedAt)
                ? MonotonicNow() - probedAt
                : TimeSpan.MaxValue;
            if (ShouldReprobeQshellVersion(knownVersion, sinceProbe, _qshellReprobeAfterInstall.Contains(device.Serial)))
            {
                var reprobed = await ProbeQshellPresenceAsync(device, "version re-probe", ct);
                if (reprobed != QshellPresence.Unknown) _qshellReprobeAfterInstall.Remove(device.Serial);
            }
        }

        // Device-side grep narrows the verbose dumpsys (busybox grep present on
        // Q-series Android 11).
        var focusReceiver = new ConsoleOutputReceiver();
        try
        {
            await _client.ExecuteShellCommandAsync(device, "dumpsys window | grep mCurrentFocus", focusReceiver, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            ServiceLog.Info(
                $"[qseries-port-watcher] {device.Serial}: foreground check failed: {ex.GetType().Name}");
            return;
        }
        var focus = focusReceiver.ToString();
        if (focus.Contains(QshellFocusMarker, StringComparison.Ordinal))
        {
            _qshellMissingBySerial.Remove(device.Serial);
            _activityMissingBySerial.Remove(device.Serial);
            _homeChooserSeenBySerial.Remove(device.Serial);
            await ReassertQshellHomeAsync(device, ct);
            await EnsureQshellIsHomeTaskAsync(device, ct);
            return;
        }

        // A chooser in focus means the default was dropped after the pin latched.
        // Skipped while a pin is already failing, so the bounded give-up in
        // RecordHomePinFailure stands.
        // One repair per chooser episode: _homeChooserSeenBySerial is cleared only
        // when qshell regains focus, so a chooser that outlives the re-pin does not
        // re-shell every tick.
        if (IsChooserFocus(focus)
            && _homeChooserSeenBySerial.Add(device.Serial)
            && !_homePinFirstFailureBySerial.ContainsKey(device.Serial)
            && _homePinnedThisRun.Remove(device.Serial))
        {
            _homeTaskEnsuredThisRun.Remove(device.Serial);
            ServiceLog.Info(
                $"[qseries-port-watcher] {device.Serial}: HOME chooser in foreground; re-arming the default-HOME pin");
#if DEV_TOOLS
            await CaptureHomeDiagnosticsAsync(device, "chooser", focus, ct);
#endif
        }

        // Throttle: give a just-issued am start time to take.
        var now = MonotonicNow();
        if (_lastQshellStartBySerial.TryGetValue(device.Serial, out var last)
            && now - last < QshellRestartThrottle)
        {
            return;
        }
        _lastQshellStartBySerial[device.Serial] = now;

        var startReceiver = new ConsoleOutputReceiver();
        try
        {
            await _client.ExecuteShellCommandAsync(device, $"am start -n {QshellComponent}", startReceiver, ct);
            var startOut = startReceiver.ToString().Trim();
            // "does not exist" is ambiguous - absent package, or a package service
            // still scanning seconds into boot. Only dumpsys separates them.
            if (startOut.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
            {
                var presence = await ProbeQshellPresenceAsync(
                    device, "am start reported the activity does not exist", ct);
                if (presence == QshellPresence.Unknown) _activityMissingBySerial.Add(device.Serial);
            }
            else
            {
                _activityMissingBySerial.Remove(device.Serial);
                _qshellMissingBySerial.Remove(device.Serial);
                await ReassertQshellHomeAsync(device, ct);
            }
            ServiceLog.Info(
                $"[qseries-port-watcher] {device.Serial}: qshell not in foreground, ran am start ({startOut})");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            ServiceLog.Info(
                $"[qseries-port-watcher] {device.Serial}: am start qshell failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Whether a sustained "activity does not exist" stands in for an unresolved
    /// package probe. Requires the grace to have elapsed: the field failure this
    /// guards against was a single such report ~31 s after a reboot latching
    /// suppression on a panel that had qshell installed.
    /// </summary>
    internal static bool PreInstallSuppressesEscalation(
        bool activityMissing, TimeSpan sinceFirstSeen, TimeSpan grace)
        => activityMissing && sinceFirstSeen >= grace;

    /// <summary>
    /// Whether a serial enumerating on MediaTek's VID may be devnode-reset. 0x0E8D is
    /// the whole vendor id, so the VID alone never proves a panel. The caller supplies
    /// the proof - seen online as Q-series this run, or a Q-series USB product name.
    /// </summary>
    internal static bool IsRecoverableQSeriesSerial(string serial, bool provenQSeries, bool classifiedNonQSeries)
        => !string.IsNullOrEmpty(serial) && !classifiedNonQSeries && provenQSeries;

    /// <summary>Tri-state result of a <c>dumpsys package</c> qshell probe.</summary>
    internal enum QshellPresence
    {
        /// <summary>The package service answered; qshell is installed.</summary>
        Installed,
        /// <summary>The package service answered; qshell is not installed.</summary>
        Absent,
        /// <summary>The probe never reached the package service (early panel boot,
        /// transport blip). Not evidence either way - no gate may be set from it.</summary>
        Unknown,
    }

    /// <summary>
    /// Authoritative "is qshell installed" probe: <c>dumpsys package</c> parsed for
    /// versionCode, the same read the firmware-status route performs on this panel.
    /// <see cref="QshellPresence.Unknown"/> leaves every gate untouched, so no verdict
    /// is ever reached from a read that never got to the package service.
    ///
    /// Left un-grepped device-side (unlike the focus dump): the classifier keys off
    /// three distinct phrasings and a filtered read cannot distinguish "pattern
    /// missed" from "package absent". A few KB on attach, not a bulk transfer.
    /// </summary>
    private async Task<QshellPresence> ProbeQshellPresenceAsync(DeviceData device, string reason, CancellationToken ct)
    {
        _lastQshellProbeBySerial[device.Serial] = MonotonicNow();
        var receiver = new ConsoleOutputReceiver();
        string output;
        try
        {
            await _client.ExecuteShellCommandAsync(device, $"dumpsys package {QshellPackage}", receiver, ct);
            output = receiver.ToString();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            ServiceLog.Info(
                $"[qseries-port-watcher] {device.Serial}: qshell probe failed ({reason}): {ex.GetType().Name}; leaving presence unknown");
            return QshellPresence.Unknown;
        }

        var presence = ClassifyQshellDumpsys(output);
        switch (presence)
        {
            case QshellPresence.Installed:
                var versionCode = AdbHelpers.ParseVersionCode(output);
                _qshellMissingBySerial.Remove(device.Serial);
                _qshellPresenceUnknownLogged.Remove(device.Serial);
                _activityMissingBySerial.Remove(device.Serial);
                // Logged on first read and on change only - a per-tick version line
                // would bury the events that matter.
                if (!_qshellVersionCodeBySerial.TryGetValue(device.Serial, out var known) || known != versionCode)
                {
                    _qshellVersionCodeBySerial[device.Serial] = versionCode;
                    ServiceLog.Info(
                        $"[qseries-port-watcher] {device.Serial}: qshell installed versionCode={versionCode} versionName={AdbHelpers.ParseVersionName(output) ?? "?"} ({reason})");
                }
                break;
            case QshellPresence.Absent:
                _qshellVersionCodeBySerial[device.Serial] = -1;
                _qshellPresenceUnknownLogged.Remove(device.Serial);
                _activityMissingBySerial.Remove(device.Serial);
                if (_qshellMissingBySerial.Add(device.Serial))
                {
                    ServiceLog.Info(
                        $"[qseries-port-watcher] {device.Serial}: qshell is NOT installed ({reason}); panel stays on the OEM launcher, escalation reboot suppressed until it is installed from Devices > Firmware");
                }
                break;
            default:
                if (_qshellPresenceUnknownLogged.Add(device.Serial))
                {
                    ServiceLog.Info(
                        $"[qseries-port-watcher] {device.Serial}: qshell presence unknown ({reason}); package service not up yet, re-probing (suppressing repeats)");
                }
                break;
        }
        return presence;
    }

    /// <summary>
    /// versionCode line = installed; "Unable to find package"/"Unable to find" =
    /// absent. Before the package service is up the call answers "Can't find service"
    /// with a clean exit - the early-boot artifact <see cref="SetHomeActivityTook"/>
    /// also guards, and the reason this is tri-state rather than a bool. Anything
    /// unrecognised stays Unknown: a wrong Absent re-enables the reboot loop this
    /// suppression exists to prevent.
    /// </summary>
    internal static QshellPresence ClassifyQshellDumpsys(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return QshellPresence.Unknown;
        if (output.Contains("Can't find service", StringComparison.OrdinalIgnoreCase)) return QshellPresence.Unknown;
        if (AdbHelpers.ParseVersionCode(output) >= 0) return QshellPresence.Installed;
        if (output.Contains("Unable to find package", StringComparison.OrdinalIgnoreCase)
            || output.Contains("Unable to find", StringComparison.OrdinalIgnoreCase))
        {
            return QshellPresence.Absent;
        }
        return QshellPresence.Unknown;
    }

    /// <summary>
    /// Re-pin qshell as the panel's default HOME (<c>cmd package
    /// set-home-activity</c>) while unlatched. See <see cref="_homePinnedThisRun"/>
    /// for why the install-time pin is insufficient. Caller must have confirmed
    /// qshell is installed.
    /// </summary>
    private async Task ReassertQshellHomeAsync(DeviceData device, CancellationToken ct)
    {
        if (!_homePinnedThisRun.Add(device.Serial)) return;
        var receiver = new ConsoleOutputReceiver();
        try
        {
            await _client.ExecuteShellCommandAsync(
                device, $"cmd package set-home-activity {QshellComponent}", receiver, ct);
            var output = receiver.ToString().Trim();
            if (SetHomeActivityTook(output))
            {
                _homePinFirstFailureBySerial.Remove(device.Serial);
                ServiceLog.Info(
                    $"[qseries-port-watcher] {device.Serial}: re-pinned default HOME to qshell ({output})");
            }
            else
            {
                // Early panel boot: `cmd` answers "Can't find service: package" as
                // normal output with a clean exit, so only checking for exceptions
                // latched the pin as done without it ever landing.
                RecordHomePinFailure(device.Serial, output);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            RecordHomePinFailure(device.Serial, ex.GetType().Name);
        }
    }

    private const int HomeTaskMaxAttempts = 3;

    /// <summary>Root task line from <c>dumpsys activity activities</c>; on Android 11 a root task's stack id equals its id.</summary>
    internal readonly record struct PanelTask(int Id, string Type, string Component, int StackId, int Size);

    private static readonly Regex TaskLine = new(
        @"Task\{[0-9a-f]+ #(?<id>\d+) visible=\w+ type=(?<type>\w+) mode=\S+ translucent=\w+ (?:A=\d+:(?<cmp>\S+)|I=(?<cmp>\S+)|\?\?) U=\d+ StackId=(?<stack>\d+) sz=(?<sz>\d+)\}",
        RegexOptions.Compiled);

    internal static List<PanelTask> ParsePanelTasks(string dump)
    {
        var seen = new HashSet<int>();
        var tasks = new List<PanelTask>();
        foreach (Match m in TaskLine.Matches(dump))
        {
            var id = int.Parse(m.Groups["id"].Value);
            if (!seen.Add(id)) continue;
            tasks.Add(new PanelTask(
                id,
                m.Groups["type"].Value,
                m.Groups["cmp"].Success ? m.Groups["cmp"].Value : "",
                int.Parse(m.Groups["stack"].Value),
                int.Parse(m.Groups["sz"].Value)));
        }
        return tasks;
    }

    internal static bool IsStaleStandardTask(PanelTask t) =>
        t.Type == "standard"
        && (t.Component.Contains("ResolverActivity", StringComparison.Ordinal)
            || t.Component.StartsWith(QshellPackage, StringComparison.Ordinal));

    internal static bool IsQshellHomeTask(PanelTask t) =>
        t.Type == "home" && t.Size > 0 && t.Component.StartsWith(QshellPackage, StringComparison.Ordinal);

    /// <summary>
    /// qshell must run in the HOME task: a component start from adb (uid 2000)
    /// can only be a standard task (ActivityRecord.canLaunchHomeActivity), and an
    /// emptied standard stack hands focus to whatever is beneath - the chooser.
    /// Removing the chooser stack, then qshell's own, makes the emptied focus
    /// launch HOME as the system, through the pin. Skipped while the pin is
    /// failing, and qshell's stack stays when another app already holds home.
    /// </summary>
    private async Task EnsureQshellIsHomeTaskAsync(DeviceData device, CancellationToken ct)
    {
        if (_homeTaskEnsuredThisRun.Contains(device.Serial)) return;
        if (_homePinFirstFailureBySerial.ContainsKey(device.Serial)) return;
        var attempts = _homeTaskAttemptsBySerial.GetValueOrDefault(device.Serial);
        if (attempts >= HomeTaskMaxAttempts) return;
        _homeTaskAttemptsBySerial[device.Serial] = attempts + 1;
        var lastAttempt = attempts + 1 >= HomeTaskMaxAttempts;

        try
        {
            var raw = await DumpRawPanelTasksAsync(device, ct);
            var tasks = ParsePanelTasks(raw);
            if (attempts == 0)
            {
                ServiceLog.Info(
                    $"[qseries-port-watcher] {device.Serial}: panel tasks {(tasks.Count == 0 ? $"(none parsed from {raw.Length} chars)" : DescribeTasks(tasks))}");
            }
            if (tasks.Count == 0)
            {
                if (lastAttempt) ServiceLog.Info($"[qseries-port-watcher] {device.Serial}: no panel tasks parsed; giving up re-homing until re-attach");
                return;
            }

            // A live non-qshell home task (a "Just once" pick in the chooser is
            // HOME-typed) would be what the emptied focus resumes, so qshell's
            // standard stack stays put in that case; the chooser stack goes
            // regardless.
            var homeHeldByOther = tasks.Any(t => t.Type == "home" && t.Size > 0
                && !t.Component.StartsWith(QshellPackage, StringComparison.Ordinal));
            var stale = tasks.Where(IsStaleStandardTask)
                .Where(t => !homeHeldByOther || !t.Component.StartsWith(QshellPackage, StringComparison.Ordinal))
                .OrderBy(t => t.Component.StartsWith(QshellPackage, StringComparison.Ordinal) ? 1 : 0)
                .ToList();
            var removed = new List<string>();
            foreach (var t in stale)
            {
                await _client.ExecuteShellCommandAsync(
                    device, $"am stack remove {t.StackId}", new ConsoleOutputReceiver(), ct);
                removed.Add($"#{t.Id}:{t.Component}");
            }

            var after = ParsePanelTasks(await DumpRawPanelTasksAsync(device, ct));
            if (after.Any(IsQshellHomeTask) && !after.Any(IsStaleStandardTask))
            {
                _homeTaskEnsuredThisRun.Add(device.Serial);
                _homeTaskAttemptsBySerial.Remove(device.Serial);
                if (removed.Count > 0 || attempts > 0)
                {
                    ServiceLog.Info(
                        $"[qseries-port-watcher] {device.Serial}: qshell is the home task; removed [{string.Join(", ", removed)}]; tasks {DescribeTasks(after)}");
                }
                return;
            }
            if (homeHeldByOther)
            {
                _homeTaskEnsuredThisRun.Add(device.Serial);
                ServiceLog.Info(
                    $"[qseries-port-watcher] {device.Serial}: home task held by another app; leaving qshell as a standard task; tasks {DescribeTasks(after)}");
                return;
            }
            // The system's HOME launch is asynchronous; the next tick re-checks.
            ServiceLog.Info(
                $"[qseries-port-watcher] {device.Serial}: re-homing qshell (attempt {attempts + 1}{(lastAttempt ? ", last this attach" : "")}); removed [{string.Join(", ", removed)}]; tasks {DescribeTasks(after)}");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            ServiceLog.Info(
                $"[qseries-port-watcher] {device.Serial}: home-task check failed (attempt {attempts + 1}): {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task<string> DumpRawPanelTasksAsync(DeviceData device, CancellationToken ct)
    {
        var receiver = new ConsoleOutputReceiver();
        await _client.ExecuteShellCommandAsync(
            device, "dumpsys activity activities | grep -E \"\\* Task\\{\"", receiver, ct);
        return receiver.ToString();
    }

    private static string DescribeTasks(List<PanelTask> tasks) =>
        string.Join(" ", tasks.Select(t => $"#{t.Id}/{t.Type}/{(t.Component.Length == 0 ? "-" : t.Component)}/sz={t.Size}"));

#if DEV_TOOLS
    /// <summary>
    /// Dev-tools probe for the recurring HOME chooser: dumps the panel-side state
    /// that decides HOME resolution (candidate set, preferred record, role
    /// holders, focus) plus a bounded logcat tail into a file under the logs dir.
    /// Reads only; no bulk transfer.
    /// </summary>
    private async Task CaptureHomeDiagnosticsAsync(DeviceData device, string reason, string focus, CancellationToken ct)
    {
        var commands = new[]
        {
            "date -u +%Y-%m-%dT%H:%M:%SZ",
            "getprop ro.build.version.release; getprop ro.build.version.sdk; getprop ro.build.fingerprint",
            "cmd package query-activities --brief -a android.intent.action.MAIN -c android.intent.category.HOME",
            "cmd package resolve-activity --brief -a android.intent.action.MAIN -c android.intent.category.HOME",
            "dumpsys package preferred",
            "dumpsys role",
            "dumpsys window | grep -E \"mCurrentFocus|mFocusedApp\"",
            "dumpsys activity activities | grep -E \"ResumedActivity|mLastPausedActivity|Hist #|TaskRecord|Task\\{\" | head -40",
            "logcat -d -t 600 -v time ActivityManager:I ActivityTaskManager:I PackageManager:I AndroidRuntime:E WindowManager:I RoleControllerServiceImpl:I RoleManagerService:I Role:I *:S",
            "logcat -d -b events -t 400 -v time am_proc_died:I am_kill:I am_finish_activity:I am_destroy_activity:I am_crash:I am_anr:I am_proc_start:I am_create_activity:I am_resume_activity:I am_pause_activity:I am_task_to_front:I *:S",
        };
        var sb = new StringBuilder();
        sb.Append("host-utc ").Append(_clock.GetUtcNow().ToString("O")).Append(" reason=").Append(reason).Append('\n');
        if (focus.Length > 0) sb.Append("focus-at-trigger: ").Append(focus.Trim()).Append('\n');
        foreach (var command in commands)
        {
            sb.Append("\n===== $ ").Append(command).Append('\n');
            var receiver = new ConsoleOutputReceiver();
            try
            {
                await _client.ExecuteShellCommandAsync(device, command, receiver, ct);
                var text = receiver.ToString();
                if (text.Length > 96_000) text = text.Substring(0, 96_000) + "\n...[truncated]\n";
                sb.Append(text);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                sb.Append("!! ").Append(ex.GetType().Name).Append(": ").Append(ex.Message).Append('\n');
            }
        }
        try
        {
            var path = Path.Combine(
                ServiceLog.LogsDirectory,
                $"qseries-home-diag-{_clock.GetUtcNow():yyyyMMdd-HHmmss}-{device.Serial}-{reason}.txt");
            await File.WriteAllTextAsync(path, sb.ToString(), ct);
            ServiceLog.Info($"[qseries-port-watcher] {device.Serial}: HOME diagnostics ({reason}) -> {path} ({sb.Length} chars)");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            ServiceLog.Info($"[qseries-port-watcher] {device.Serial}: HOME diagnostics write failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
#endif

    /// <summary>
    /// Bounded pin retry: un-latch so the next tick retries, log the first
    /// failure only, and once the window elapses leave the serial latched (no
    /// further shell calls or lines until re-attach). A persistently failing pin
    /// - boot transient or not - must not shell out and log every tick until
    /// detach.
    /// </summary>
    private void RecordHomePinFailure(string serial, string detail)
    {
        var now = MonotonicNow();
        if (!_homePinFirstFailureBySerial.TryGetValue(serial, out var firstFailure))
        {
            _homePinFirstFailureBySerial[serial] = now;
            _homePinnedThisRun.Remove(serial);
            ServiceLog.Info(
                $"[qseries-port-watcher] {serial}: set-home-activity did not take ({detail}); retrying (suppressing repeats)");
            return;
        }
        // EscalationGrace spans the slowest legitimate "package service
        // not yet up" boot window.
        if (now - firstFailure >= EscalationGrace)
        {
            ServiceLog.Info(
                $"[qseries-port-watcher] {serial}: set-home-activity kept failing ({detail}); giving up until re-attach");
            return;
        }
        _homePinnedThisRun.Remove(serial);
    }

    /// <summary>
    /// <c>cmd package set-home-activity</c> prints "Success" when the pin landed.
    /// Early in panel boot the package service is not yet up and the same call
    /// prints "Can't find service: package" with a clean exit.
    /// </summary>
    internal static bool SetHomeActivityTook(string output) =>
        output.Contains("Success", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Re-assert the stored display state (orientation, brightness, screen
    /// power), once per attach, sharing one latch and one bounded retry across
    /// all three so a single stuck setting doesn't spam three separate log
    /// lines every tick. qshell is pinned as the panel's default HOME, and
    /// Android does not rotate the launcher stack; without
    /// <c>set-fix-to-user-rotation enabled</c> the locked rotation is recorded
    /// (<c>mUserRotation</c>) but the display itself never turns. None of the
    /// apply commands print output on success, so each is read back
    /// separately to confirm it took.
    /// </summary>
    private async Task ReassertPanelDisplayAsync(DeviceData device, CancellationToken ct)
    {
        if (!_displayAppliedThisRun.Add(device.Serial)) return;

        var qseries = _configStore.Load().QSeries;
        var userRotation = ToUserRotation(qseries.Orientation);
        var brightnessByte = PercentToBrightnessByte(qseries.Brightness);
        // A panel slept for the session lock stays asleep through a re-attach
        // or a reassert; without this the panel wakes mid-lock and nothing
        // turns it back off until the unlock.
        // The keyevent drives this, so the record and the diff below speak it too;
        // in the raw setting they disagree under a lock-forced sleep.
        var wantScreenOff = EffectiveScreenOff(qseries.ScreenOff, SleepingForSessionLock());
        var wantAwake = !wantScreenOff;

        // Without a record of what this panel already has, its state is unknown
        // (a reboot resets user_rotation) so everything is pushed. Afterwards
        // only the settings that changed go over the wire; re-asserting the full
        // set costs several adb round trips, one of which dumps 27 KB, where a
        // lone brightness nudge needs two.
        var known = _lastAppliedBySerial.TryGetValue(device.Serial, out var last);
        var doOrientation = !known || last.Orientation != qseries.Orientation;
        var doBrightness = !known || last.Brightness != qseries.Brightness;
        var doScreen = !known || last.ScreenOff != wantScreenOff;
        if (!doOrientation && !doBrightness && !doScreen) return;

        try
        {
            var commands = new List<string>(5);
            if (doOrientation)
            {
                commands.Add("settings put system accelerometer_rotation 0");
                commands.Add("cmd window set-fix-to-user-rotation enabled");
                commands.Add($"cmd window set-user-rotation lock {userRotation}");
            }
            if (doBrightness) commands.Add($"settings put system screen_brightness {brightnessByte}");
            if (doScreen) commands.Add($"input keyevent {(wantAwake ? KeyeventWakeup : KeyeventSleep)}");

            // Any output from these is a failure ("Can't find service: window"
            // early in panel boot, on a clean exit), so it carries the retry's
            // only diagnostic.
            var applyOutput = new StringBuilder();
            foreach (var command in commands)
            {
                var receiver = new ConsoleOutputReceiver();
                await _client.ExecuteShellCommandAsync(device, command, receiver, ct);
                var text = receiver.ToString().Trim();
                if (text.Length > 0) applyOutput.Append(text).Append("; ");
            }

            var rotationOutput = "";
            var rotationOk = true;
            if (doOrientation)
            {
                var rotationReadback = new ConsoleOutputReceiver();
                await _client.ExecuteShellCommandAsync(
                    device, "dumpsys window displays | grep mCurrentRotation", rotationReadback, ct);
                rotationOutput = rotationReadback.ToString().Trim();
                rotationOk = PanelOrientationTook(rotationOutput, userRotation);
            }

            var brightnessOutput = "";
            var brightnessOk = true;
            if (doBrightness)
            {
                // No /sys/class/backlight and dumpsys display exposes no
                // brightness field on this panel, so `settings get` is the only
                // readback.
                var brightnessReadback = new ConsoleOutputReceiver();
                await _client.ExecuteShellCommandAsync(
                    device, "settings get system screen_brightness", brightnessReadback, ct);
                brightnessOutput = brightnessReadback.ToString().Trim();
                brightnessOk = PanelBrightnessTook(brightnessOutput, brightnessByte);
            }

            var powerOutput = "";
            var powerOk = true;
            if (doScreen)
            {
                var powerReadback = new ConsoleOutputReceiver();
                await _client.ExecuteShellCommandAsync(
                    device, "dumpsys power | grep mWakefulness=", powerReadback, ct);
                powerOutput = powerReadback.ToString().Trim();
                powerOk = PanelScreenPowerTook(powerOutput, wantAwake);
            }

            if (rotationOk && brightnessOk && powerOk)
            {
                _displayFirstFailureBySerial.Remove(device.Serial);
                _lastAppliedBySerial[device.Serial] =
                    new AppliedDisplayState(qseries.Orientation, qseries.Brightness, wantScreenOff);
                var applied = string.Join(" ", new[]
                {
                    doOrientation ? $"orientation={qseries.Orientation} (userRotation={userRotation}, {rotationOutput})" : null,
                    doBrightness ? $"brightness={qseries.Brightness}% (byte={brightnessByte}, {brightnessOutput})" : null,
                    doScreen ? $"screen={(wantAwake ? "on" : "off")} ({powerOutput})" : null,
                }.Where(p => p is not null));
                ServiceLog.Info($"[qseries-port-watcher] {device.Serial}: applied display state {applied}");
            }
            else
            {
                // The panel diverged from the record, so the next attempt pushes
                // everything rather than trusting the diff.
                _lastAppliedBySerial.Remove(device.Serial);
                RecordDisplayFailure(
                    device.Serial,
                    $"rotation-ok={rotationOk} brightness-ok={brightnessOk} power-ok={powerOk} {applyOutput}{rotationOutput}; {brightnessOutput}; {powerOutput}");
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _lastAppliedBySerial.Remove(device.Serial);
            RecordDisplayFailure(device.Serial, ex.GetType().Name);
        }
    }

    /// <summary>
    /// Bounded display-apply retry: un-latch so the next tick retries, log the
    /// first failure only, and once the window elapses leave the serial latched
    /// (no further shell calls or lines until re-attach). Early in panel boot
    /// <c>cmd</c> and <c>settings</c> answer "Can't find service: X" with a
    /// clean exit, so only checking for exceptions would latch the apply as
    /// done without it ever landing.
    /// </summary>
    private void RecordDisplayFailure(string serial, string detail)
    {
        var now = MonotonicNow();
        if (!_displayFirstFailureBySerial.TryGetValue(serial, out var firstFailure))
        {
            _displayFirstFailureBySerial[serial] = now;
            _displayAppliedThisRun.Remove(serial);
            ServiceLog.Info(
                $"[qseries-port-watcher] {serial}: display state did not take ({detail}); retrying (suppressing repeats)");
            return;
        }
        // EscalationGrace spans the slowest legitimate "Can't find service"
        // boot window.
        if (now - firstFailure >= EscalationGrace)
        {
            ServiceLog.Info(
                $"[qseries-port-watcher] {serial}: display state kept failing ({detail}); giving up until re-attach");
            return;
        }
        _displayAppliedThisRun.Remove(serial);
    }

    /// <summary>180 degree flip only: Portrait maps to Android user_rotation 0,
    /// PortraitFlipped to 2. Both are portrait, so the panel resolution is
    /// unchanged and there is no axis swap to account for.</summary>
    internal static int ToUserRotation(string orientation) =>
        orientation == Nexus.Service.Models.Displays.DisplayOrientations.PortraitFlipped ? 2 : 0;

    /// <summary>0-100% mapped to the 0-255 byte `settings put system
    /// screen_brightness` expects; out-of-range input is clamped defensively
    /// even though the route already validates it.</summary>
    internal static int PercentToBrightnessByte(int pct)
    {
        var clamped = Math.Clamp(pct, 0, 100);
        return (int)Math.Round(clamped / 100.0 * 255.0, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// True when `settings get system screen_brightness` echoes exactly the
    /// byte just written. That command is the only brightness readback
    /// available: this panel has no /sys/class/backlight and dumpsys display
    /// exposes no brightness field.
    /// </summary>
    internal static bool PanelBrightnessTook(string settingsGetOutput, int expectedByte) =>
        settingsGetOutput.Trim() == expectedByte.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// True when `dumpsys power | grep mWakefulness=` reports the requested
    /// power state. KEYCODE_SLEEP/KEYCODE_WAKEUP (223/224) set the state
    /// rather than toggling it, unlike KEYCODE_POWER (26).
    /// </summary>
    internal static bool PanelScreenPowerTook(string dumpsysOutput, bool expectedAwake) =>
        dumpsysOutput.Contains(expectedAwake ? "mWakefulness=Awake" : "mWakefulness=Asleep", StringComparison.Ordinal);

    /// <summary>
    /// True when <c>dumpsys window displays | grep mCurrentRotation</c> shows
    /// the rotation the requested user_rotation should produce.
    /// <c>ROTATION_0</c> is not a substring of <c>ROTATION_180</c>, so a plain
    /// Contains distinguishes them without parsing the value. This confirms the
    /// panel reached the requested rotation, not that the commands ran: for
    /// Portrait the expected value is also the panel's boot rotation, so a
    /// silent no-op reads as success. A flip away from Portrait re-runs all
    /// three commands and is verified.
    /// </summary>
    internal static bool PanelOrientationTook(string dumpsysOutput, int userRotation) =>
        dumpsysOutput.Contains(userRotation == 0 ? "ROTATION_0" : "ROTATION_180", StringComparison.Ordinal);

    /// <summary>
    /// A reseat (same serial, new transport id) leaves a degraded USB-FFS link that
    /// strands qshell. Reboot to reset device-side adbd/FFS; the post-reboot first
    /// sighting re-anchors the grace and ensures qshell is foreground. Throttled per
    /// serial. Returns true when a reboot was issued (caller then skips this tick's
    /// reverse/qshell passes).
    /// </summary>
    private async Task<bool> TryRebootOnReseatAsync(DeviceData device, string lastTransportId, string transportId, CancellationToken ct)
    {
        var now = MonotonicNow();
        if (_lastQshellRebootBySerial.TryGetValue(device.Serial, out var lastReboot)
            && now - lastReboot < QshellRebootCooldown)
        {
            // Within cooldown: re-arm first-sighting handling instead of rebooting again.
            _qshellFirstSeenThisRun.Remove(device.Serial);
            _postRebootReenumSerials.Add(device.Serial);
            ServiceLog.Info(
                $"[qseries-port-watcher] {device.Serial}: transport id {lastTransportId} -> {transportId} (reseat) but a reboot is within cooldown; re-arming first-sighting handling instead");
            return false;
        }

        // A resume re-enumerates USB, so the transport id always changes - rebooting
        // on that is self-inflicted churn, not recovery. Re-arm first sighting (which
        // re-anchors EscalationGrace and re-probes qshell; the reverse refresh is
        // gated separately by _reverseRefreshedThisRun and does not re-run) and let
        // the panel reconnect. A panel that really is wedged is then recovered by the
        // liveness-gated escalation reboot, on its existing per-run budget.
        if (WithinResumeSettleWindow(now))
        {
            _qshellFirstSeenThisRun.Remove(device.Serial);
            ServiceLog.Info(
                $"[qseries-port-watcher] {device.Serial}: transport id {lastTransportId} -> {transportId} within {ResumeSettleWindow.TotalSeconds:F0}s of host resume; treating as resume re-enumeration, not a reseat");
            return false;
        }

        // The panel's own Android side rebinding its gadget (PID switch, hub and cooler
        // untouched) rebuilds USB-FFS itself and moves the adb transport id; a reboot on
        // top of it only re-rolls the boot-time driver binding.
        if (QSeriesUsbSwitchTracker.Shared.TryGetPanelInitiatedSwitch(device.Serial, now, out var switchDetail))
        {
            _qshellFirstSeenThisRun.Remove(device.Serial);
            ServiceLog.Info(
                $"[qseries-port-watcher] {device.Serial}: transport id {lastTransportId} -> {transportId} follows a panel-initiated USB function switch ({switchDetail}); not a reseat, no reboot");
            return false;
        }

        // The panel adds MTP to its own gadget shortly after boot, and that re-enumeration
        // can keep the same PID. A panel that has only just booted is making its own switch,
        // so a reseat verdict there reboots it for nothing (including right after a service
        // upgrade, when the previous process's reboot is not remembered). An unreadable
        // uptime keeps the reseat behavior.
        var uptime = await ReadDeviceUptimeSecondsAsync(device, ct);
        if (IsPanelBootTimeSwitch(uptime))
        {
            _qshellFirstSeenThisRun.Remove(device.Serial);
            ServiceLog.Info(
                $"[qseries-port-watcher] {device.Serial}: transport id {lastTransportId} -> {transportId} {uptime:F0}s after panel boot; treating as its own USB function switch, not a reseat, no reboot");
            return false;
        }

        _lastQshellRebootBySerial[device.Serial] = now;
        try
        {
            ServiceLog.Info(
                $"[qseries-port-watcher] {device.Serial}: transport id {lastTransportId} -> {transportId} (USB re-enumeration / reseat); rebooting device to reset USB-FFS");
            await _client.RebootAsync(device, ct);
            ClearStaleSessionState();
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            ServiceLog.Info(
                $"[qseries-port-watcher] {device.Serial}: reseat reboot failed: {ex.GetType().Name}: {ex.Message}; re-arming first-sighting handling");
            _qshellFirstSeenThisRun.Remove(device.Serial);
            return false;
        }
    }

    /// <summary>
    /// Panel uptime window in which a same-PID transport change is the panel's own boot-time
    /// USB function switch (adding MTP lands within seconds of boot), with margin for a
    /// slow boot.
    /// </summary>
    internal static readonly TimeSpan PanelBootSwitchWindow = TimeSpan.FromSeconds(90);

    internal static bool IsPanelBootTimeSwitch(double? uptimeSeconds) =>
        uptimeSeconds is double up && up >= 0 && up < PanelBootSwitchWindow.TotalSeconds;

    /// <summary>First field of <c>/proc/uptime</c> in seconds; null when absent or not a number.</summary>
    internal static double? ParseUptimeSeconds(string? output)
    {
        var first = output?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return first is not null
            && double.TryParse(first, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            && double.IsFinite(seconds)
            ? seconds
            : null;
    }

    /// <summary>Longest a diagnostic shell read may hold the tick; a degraded link can stall one for good.</summary>
    internal static readonly TimeSpan ShellProbeTimeout = TimeSpan.FromSeconds(5);

    private Task<string> RunBoundedShellAsync(DeviceData device, string command, CancellationToken ct) =>
        TimedAdbClient.Bounded($"adb shell '{command.Split(' ')[0]} ...'", ShellProbeTimeout, async t =>
        {
            var receiver = new ConsoleOutputReceiver();
            await _client.ExecuteShellCommandAsync(device, command, receiver, t);
            return receiver.ToString();
        }, ct);

    private async Task<double?> ReadDeviceUptimeSecondsAsync(DeviceData device, CancellationToken ct)
    {
        try
        {
            return ParseUptimeSeconds(await RunBoundedShellAsync(device, "cat /proc/uptime", ct));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            ServiceLog.Info($"[qseries-port-watcher] {device.Serial}: uptime unreadable ({ex.GetType().Name}); treating reseat as a reseat");
            return null;
        }
    }

    /// <summary>
    /// The Q-series panel is sealed with no NTP, so its RTC drifts (seen stuck
    /// years off), and the panel renders its clock widget from the device's own
    /// wall clock. Push the host's time + IANA timezone to it via <c>cmd
    /// alarm</c>, which the shell user can call without root. Re-synced on first
    /// sighting and every <see cref="ClockSyncInterval"/> for drift.
    /// </summary>
    internal async Task SyncDeviceClockAsync(DeviceData device, CancellationToken ct)
    {
        var now = MonotonicNow();
        if (_lastClockSyncBySerial.TryGetValue(device.Serial, out var last)
            && now - last < ClockSyncDelayAfter(_clockSyncFailuresBySerial.GetValueOrDefault(device.Serial)))
        {
            return;
        }
        _lastClockSyncBySerial[device.Serial] = now;

        try
        {
            // Timezone first so the wall clock lands in the right offset; the
            // host TZ is stable, but re-sending it is a cheap no-op.
            var iana = ResolveHostIanaTimeZone();
            var tzDetail = "skipped (host zone unmapped)";
            if (iana is not null)
            {
                var tzReceiver = new ConsoleOutputReceiver();
                await _client.ExecuteShellCommandAsync(
                    device, $"cmd alarm set-timezone {iana}", tzReceiver, ct);
                // `cmd alarm` prints nothing on success, an error line on refusal.
                var tzOut = tzReceiver.ToString().Trim();
                tzDetail = tzOut.Length == 0 ? iana : $"{iana} -> {tzOut}";
            }
            // Captured here, not at method entry: the timezone round trip above
            // would otherwise be pushed onto the panel as a stale clock and read
            // back as drift.
            var setAt = _clock.GetUtcNow();
            var timeReceiver = new ConsoleOutputReceiver();
            await _client.ExecuteShellCommandAsync(
                device, $"cmd alarm set-time {setAt.ToUnixTimeMilliseconds()}", timeReceiver, ct);
            var timeOut = timeReceiver.ToString().Trim();

            // A refused `cmd alarm set-time` can report only to logcat, so an
            // empty stdout does not mean the clock moved. Read it back.
            var readbackReceiver = new ConsoleOutputReceiver();
            await _client.ExecuteShellCommandAsync(device, ClockReadbackCommand, readbackReceiver, ct);
            var readback = readbackReceiver.ToString().Trim();
            var check = EvaluateClockReadback(
                readback, _clock.GetUtcNow().ToUnixTimeSeconds(), ClockSyncToleranceSeconds, out var driftSeconds);

            var timeDetail = check switch
            {
                ClockSyncCheck.Ok => $"ok (drift {driftSeconds}s)",
                ClockSyncCheck.Drifted => $"NOT APPLIED (drift {driftSeconds}s)",
                _ => $"unverified (readback \"{readback}\")",
            };
            if (timeOut.Length != 0)
            {
                timeDetail += $" set-time said \"{timeOut}\"";
            }

            var line = $"[qseries-port-watcher] {device.Serial}: clock sync tz={tzDetail} time={timeDetail}";
            if (check == ClockSyncCheck.Ok)
            {
                _clockSyncFailuresBySerial.Remove(device.Serial);
                ServiceLog.Info(line);
            }
            else
            {
                _clockSyncFailuresBySerial[device.Serial] = _clockSyncFailuresBySerial.GetValueOrDefault(device.Serial) + 1;
                ServiceLog.Warn(line);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _clockSyncFailuresBySerial[device.Serial] = _clockSyncFailuresBySerial.GetValueOrDefault(device.Serial) + 1;
            ServiceLog.Info(
                $"[qseries-port-watcher] {device.Serial}: clock sync failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Native toybox readback of the panel's wall clock; `input`-style
    /// commands that exec a JVM cost an order of magnitude more.</summary>
    private const string ClockReadbackCommand = "date +%s";

    /// <summary>Readback tolerance in seconds. Absorbs the set-time and readback
    /// round trips plus the panel's one-second clock granularity; the failures
    /// this catches are minutes to years off.</summary>
    private const long ClockSyncToleranceSeconds = 10;

    /// <summary>Result of comparing the panel's clock readback against the host.
    /// Unverified means the panel answered something that is not an epoch, which
    /// is never reported as success.</summary>
    internal enum ClockSyncCheck { Ok, Drifted, Unverified }

    /// <summary>Compares <see cref="ClockReadbackCommand"/> output against host
    /// epoch seconds. Any unparseable or non-positive answer is Unverified, and
    /// <paramref name="driftSeconds"/> is then zero. Both sides being positive is
    /// what keeps the subtraction from overflowing.</summary>
    internal static ClockSyncCheck EvaluateClockReadback(
        string deviceOutput, long hostUnixSeconds, long toleranceSeconds, out long driftSeconds)
    {
        driftSeconds = 0;
        if (hostUnixSeconds <= 0)
        {
            return ClockSyncCheck.Unverified;
        }

        var trimmed = deviceOutput.Trim();
        if (!long.TryParse(
                trimmed,
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out var deviceSeconds)
            || deviceSeconds <= 0)
        {
            return ClockSyncCheck.Unverified;
        }

        driftSeconds = deviceSeconds - hostUnixSeconds;
        return Math.Abs(driftSeconds) <= toleranceSeconds ? ClockSyncCheck.Ok : ClockSyncCheck.Drifted;
    }

    /// <summary>
    /// Host system timezone as an IANA id (<c>cmd alarm set-timezone</c> wants
    /// IANA, e.g. "America/Los_Angeles"); null when a Windows id has no IANA
    /// mapping, in which case the timezone is left as-is and only the clock set.
    /// <see cref="WindowsTimeZoneMap"/> is the fallback the shipping
    /// <c>InvariantGlobalization</c> publish depends on - see its remarks.
    /// </summary>
    internal static string? ResolveHostIanaTimeZone()
    {
        var local = TimeZoneInfo.Local;
        if (local.HasIanaId) return local.Id;
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(local.Id, out var iana)) return iana;
        return WindowsTimeZoneMap.ToIana(local.Id);
    }

    /// <summary>The retry cooldown is waived once per budget, for a serial that re-enumerated after our reboot.</summary>
    internal static bool RetryCooldownWaivable(bool reenumPending, bool waiverSpent) => reenumPending && !waiverSpent;

    internal static void RestoreOrRemove(Dictionary<string, TimeSpan> map, string key, TimeSpan? prior)
    {
        if (prior is { } value) map[key] = value;
        else map.Remove(key);
    }

    /// <summary>
    /// Last-resort backstop for a hard USB-FFS wedge: a host *service* restart can
    /// leave the reverse tunnel listed but passing no traffic, with no reseat to
    /// trigger <see cref="TryRebootOnReseatAsync"/>. qshell keeps its WebView up and
    /// its SPA retries the socket, but across a hard wedge that socket can never
    /// reconnect, so the panel sits on its clock failsafe. A device reboot is the
    /// only reliable clear of a hard wedge.
    ///
    /// Gated on real liveness so the common restart (tunnel fine, or a reverse
    /// remove+re-add cleared a soft wedge) never reboots. With the tunnel
    /// listener active the signal is the loaded page (<see cref="PanelContactedSince"/>):
    /// its multiplex socket, or a bundle fetch still loading. qshell's own bytes
    /// and calls do not count, and an open desktop dashboard cannot mask a stranded
    /// panel (caveats on <c>PanelTunnelMonitor</c>). Legacy
    /// fallback (tunnel port unbound): the record's <c>LastSeenAt</c>, which any
    /// local client's GET bumps - that variant risks a missed reboot while the
    /// dashboard is open, never a spurious one. A panel still silent past
    /// <see cref="EscalationGrace"/> is rebooted, or sooner once
    /// <see cref="StrandedBeforeGrace"/> holds.
    ///
    /// One transitional spurious reboot is possible on the first run after the
    /// host-side tunnel port changes: a panel whose SPA reconnected through the
    /// old mapping before the first tick re-points it produces no tunnel
    /// activity and gets bounced once; it comes back on the new mapping.
    ///
    /// Up to <see cref="MaxEscalationRebootsPerRun"/> reboots per run spaced by
    /// <see cref="EscalationRetryCooldown"/> (a recovery reboot can itself land
    /// in a fresh wedge); shares <see cref="_lastQshellRebootBySerial"/> with
    /// the reseat path so they can't double-reboot across the re-enumeration.
    /// </summary>
    internal async Task TryEscalateRebootAsync(DeviceData device, CancellationToken ct)
    {
        // No anchor -> not seen this run yet; nothing to escalate.
        if (!_firstSeenAtBySerial.TryGetValue(device.Serial, out var firstSeenAt)) return;
        // An in-flight adb install holds the transport; a reboot here would abort it.
        if (_deviceRegistry?.TryGet(QshellPackage)?.InstallInProgress == true) return;
        // qshell is not installed (pre-upgrade panel on the OEM launcher): a panel
        // running the OEM is the expected pre-install state, not a wedge to reboot.
        if (_qshellMissingBySerial.Contains(device.Serial)) return;
        if (EscalationHeldDark(_configStore.Load().QSeries.ScreenOff, SleepingForSessionLock())) return;

        var now = MonotonicNow();
        var sinceFirstSeen = now - firstSeenAt;
        var beforeGrace = sinceFirstSeen < EscalationGrace;
        // Only inbound tunnel bytes are fine-grained enough to prove a strand early.
        var tunnelOpenFor = _tunnelMonitor?.IsActive == true ? TunnelOpenFor(device.Serial, firstSeenAt, now, sinceFirstSeen) : null;
        if (beforeGrace && !(tunnelOpenFor >= TunnelSilenceGrace)) return;

        // Backstop for a probe that never resolves: "Activity class ... does not exist"
        // is the field-observed signal for an uninstalled qshell, and the classifier's
        // dumpsys literals are not backed by a capture from a real panel. Read only
        // past the grace - longer than any package-service boot window - so a booting
        // panel that says it once cannot suppress its own recovery.
        if (PreInstallSuppressesEscalation(
                _activityMissingBySerial.Contains(device.Serial), sinceFirstSeen, EscalationGrace))
        {
            if (_activityMissingSuppressLogged.Add(device.Serial))
            {
                ServiceLog.Info(
                    $"[qseries-port-watcher] {device.Serial}: am start still reports the qshell activity missing {sinceFirstSeen.TotalSeconds:F0}s after attach and the package probe never resolved; treating the panel as pre-install and suppressing the escalation reboot");
            }
            return;
        }

        // Liveness gate: skip the reboot if the panel contacted the service since we
        // started watching it this run. A reboot here would bounce a recovered panel
        // through the splash.
        if (PageContacted(
                _tunnelMonitor?.IsActive == true ? _tunnelMonitor : null,
                _episodes,
                device.Serial,
                QSeriesPanelRecordAge(),
                Ms(firstSeenAt),
                Ms(now)))
        {
            _postRebootReenumSerials.Remove(device.Serial);
            return;
        }

        // A self-recovering qshell reloads its own page while it sends the recovering heartbeat.
        if (DefersPageRecoveryToQshell(device.Serial, firstSeenAt, now, "the page is not connected")) return;

        if (ResetBudgetForResume(
                device.Serial,
                Interlocked.Read(ref _resumeBudgetEpoch),
                _escalationBudgetEpochBySerial,
                _escalationRebootCountBySerial,
                _lastEscalationRebootBySerial,
                SightedSinceResume(firstSeenAt)))
        {
            _escalationSuppressLogged.Remove(device.Serial);
            _retryCooldownWaived.Remove(device.Serial);
        }
        _escalationRebootCountBySerial.TryGetValue(device.Serial, out var rebootCount);
        var suppressed = EscalationSuppressionReason(
            rebootCount,
            _lastQshellRebootBySerial.TryGetValue(device.Serial, out var lastReboot) ? lastReboot : null,
            _lastEscalationRebootBySerial.TryGetValue(device.Serial, out var lastEscalation) ? lastEscalation : null,
            now,
            ignoreRetryCooldown: RetryCooldownWaivable(
                _postRebootReenumSerials.Contains(device.Serial), _retryCooldownWaived.Contains(device.Serial)));
        if (suppressed is not null)
        {
            if (EscalationSuppressionMessage(device.Serial, suppressed, _escalationSuppressLogged) is { } line)
            {
                ServiceLog.Info(line);
            }
            return;
        }

        var silence = $"panel page never loaded or connected {sinceFirstSeen.TotalSeconds:F0}s after first sighting";
        if (beforeGrace)
        {
            var qshellUptime = await ReadQshellUptimeAsync(device, ct);
            if (!StrandedBeforeGrace(tunnelOpenFor, qshellUptime, _tunnelMonitor!.AuthenticatedSockets)) return;
            silence += $", qshell up {qshellUptime!.Value.TotalSeconds:F0}s";
        }

        // Recorded before the call: a reboot that times out may still have rebooted the
        // panel, and the next tick must not issue another. A failure that provably did
        // not reboot (anything but a timeout) rolls the record back so it retries.
        var priorAny = _lastQshellRebootBySerial.TryGetValue(device.Serial, out var pa) ? pa : (TimeSpan?)null;
        var priorEscalation = _lastEscalationRebootBySerial.TryGetValue(device.Serial, out var pe) ? pe : (TimeSpan?)null;
        var waiverNeeded = _postRebootReenumSerials.Contains(device.Serial)
            && priorEscalation is { } prior && now - prior < EscalationRetryCooldown;
        _lastQshellRebootBySerial[device.Serial] = now;
        _lastEscalationRebootBySerial[device.Serial] = now;
        _escalationRebootCountBySerial[device.Serial] = rebootCount + 1;
        if (waiverNeeded) _retryCooldownWaived.Add(device.Serial);
        try
        {
            ServiceLog.Info(
                $"[qseries-port-watcher] {device.Serial}: {silence}; rebooting to clear a hard USB-FFS wedge or a stranded qshell (attempt {rebootCount + 1}/{MaxEscalationRebootsPerRun})");
            await _client.RebootAsync(device, ct);
            ClearStaleSessionState();
            _postRebootReenumSerials.Remove(device.Serial);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (!RebootMayHaveHappened(ex))
            {
                RestoreOrRemove(_lastQshellRebootBySerial, device.Serial, priorAny);
                RestoreOrRemove(_lastEscalationRebootBySerial, device.Serial, priorEscalation);
                _escalationRebootCountBySerial[device.Serial] = rebootCount;
                if (waiverNeeded) _retryCooldownWaived.Remove(device.Serial);
            }
            ServiceLog.Info(
                $"[qseries-port-watcher] {device.Serial}: escalation reboot failed: {ex.GetType().Name}: {ex.Message}; {(RebootMayHaveHappened(ex) ? "counted as attempted" : "will retry next tick")}");
        }
    }

    /// <summary>
    /// How long a foreground qshell has had a working tunnel: since the latest of
    /// first sighting, the standing reverse and our last <c>am start</c>. Null
    /// while no reverse stands.
    /// </summary>
    private TimeSpan? TunnelOpenFor(string serial, TimeSpan firstSeenAt, TimeSpan now, TimeSpan sinceFirstSeen)
    {
        if (!_reverseAppliedAtBySerial.TryGetValue(serial, out var openedAt)) return null;
        if (firstSeenAt > openedAt) openedAt = firstSeenAt;
        if (_lastQshellStartBySerial.TryGetValue(serial, out var startedAt) && startedAt > openedAt) openedAt = startedAt;
        var open = now - openedAt;
        return open < sinceFirstSeen ? open : sinceFirstSeen;
    }

    private const string QshellUptimeCommand = "cat /proc/uptime /proc/$(pidof -s " + QshellPackage + ")/stat";

    /// <summary>Kernel USER_HZ, the unit of <c>/proc/&lt;pid&gt;/stat</c> starttime; fixed by the kernel ABI on arm and arm64.</summary>
    private const double UserHz = 100;

    /// <summary>How long the qshell process has run; null when it is not running or the read fails.</summary>
    private async Task<TimeSpan?> ReadQshellUptimeAsync(DeviceData device, CancellationToken ct)
    {
        try
        {
            return ParseProcessUptime(await RunBoundedShellAsync(device, QshellUptimeCommand, ct));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            ServiceLog.Info($"[qseries-port-watcher] {device.Serial}: qshell uptime read failed: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>
    /// Process age from <c>/proc/uptime</c> followed by <c>/proc/&lt;pid&gt;/stat</c>;
    /// null unless both parse to an age within the uptime.
    /// </summary>
    internal static TimeSpan? ParseProcessUptime(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 2
            || !double.TryParse(lines[0].Split(' ')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var uptime))
        {
            return null;
        }
        // comm (field 2) may hold spaces or parens, so fields are counted from its
        // closing paren: state is field 3, starttime field 22.
        var close = lines[1].LastIndexOf(')');
        if (close < 0) return null;
        var fields = lines[1][(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 20
            || !long.TryParse(fields[19], NumberStyles.None, CultureInfo.InvariantCulture, out var startTicks))
        {
            return null;
        }
        var age = uptime - startTicks / UserHz;
        return age >= 0 && age <= uptime ? TimeSpan.FromSeconds(age) : null;
    }

    /// <summary>
    /// Escalation reboot budget: bounded attempts per run, spaced by
    /// <see cref="EscalationRetryCooldown"/>, and never inside the shared
    /// <see cref="QshellRebootCooldown"/> window after ANY reboot (a reseat
    /// reboot may still be playing out).
    /// </summary>
    internal static bool EscalationRebootPermitted(int rebootCount, TimeSpan? lastAnyReboot, TimeSpan? lastEscalationReboot, TimeSpan now) =>
        EscalationSuppressionReason(rebootCount, lastAnyReboot, lastEscalationReboot, now) is null;

    /// <summary>Why the budget blocks an escalation reboot, or null when one is permitted.</summary>
    internal static string? EscalationSuppressionReason(
        int rebootCount, TimeSpan? lastAnyReboot, TimeSpan? lastEscalationReboot, TimeSpan now,
        bool ignoreRetryCooldown = false)
    {
        if (rebootCount >= MaxEscalationRebootsPerRun) return $"{rebootCount}/{MaxEscalationRebootsPerRun} reboots used since the last host resume or service start";
        if (lastAnyReboot is TimeSpan any && now - any < QshellRebootCooldown) return $"another reboot {(now - any).TotalSeconds:F0}s ago";
        if (!ignoreRetryCooldown && lastEscalationReboot is TimeSpan escalation && now - escalation < EscalationRetryCooldown) return $"last escalation reboot {(now - escalation).TotalMinutes:F0}min ago, cooldown {EscalationRetryCooldown.TotalMinutes:F0}min";
        return null;
    }

    /// <summary>
    /// The escalation gate as the watcher reads it: the page is contacted when it is live since the liveness anchor
    /// or was seen live within the reconnect window (a dropped socket's gap, which a healthy page closes within the stale grace).
    /// </summary>
    internal static bool PageContacted(
        Nexus.Service.Panel.PanelTunnelMonitor? tunnel, QshellEpisodeTracker episodes, string serial, TimeSpan? recordAge, long firstSeenAtMs, long nowMs) =>
        PanelContactedSince(tunnel, recordAge, episodes.AnchorMs(serial, firstSeenAtMs), nowMs, TimeSpan.FromMilliseconds(nowMs - firstSeenAtMs))
        || (tunnel is not null && episodes.RecentlyLive(serial, nowMs, (long)StaleSessionGrace.TotalMilliseconds));

    /// <summary>
    /// Escalation liveness decision. When the tunnel monitor is active, only the page counts:
    /// a multiplex socket open or opened since first sighting, or the SPA bundle (static assets)
    /// still loading. Bytes and calls to qshell's own endpoints (ping, pair, allocate) do not: its
    /// retries produce them while the page never loads, and the record's <c>LastSeenAt</c> is
    /// ignored for the same reason (allocate touches it, as does any local client's GET, e.g.
    /// the desktop dashboard). The legacy fallback, used only when the tunnel listener could
    /// not bind, compares the record instead.
    /// </summary>
    internal static bool PanelContactedSince(Nexus.Service.Panel.PanelTunnelMonitor? tunnel, TimeSpan? recordAge, long anchorMs, long nowMs, TimeSpan sinceFirstSeen)
    {
        if (tunnel is not null)
        {
            return tunnel.PageLiveSince(anchorMs) || tunnel.PageLoading(nowMs);
        }
        return recordAge is { } age && age <= sinceFirstSeen;
    }

    /// <summary>Age of the freshest Q-series panel record; the registry stamps it in wall time, so this one elapsed reading stays on the wall clock and only feeds the legacy fallback without a tunnel listener.</summary>
    private TimeSpan? QSeriesPanelRecordAge()
    {
        var lastSeen = _panelDevices.List()
            .Where(d => string.Equals(d.Capabilities?.Surface, PanelSurfaces.Q60, StringComparison.Ordinal))
            .Select(d => (long?)d.LastSeenAt)
            .FirstOrDefault();
        return lastSeen is long ms ? _clock.GetUtcNow() - DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
    }

    private void RegisterDeviceTarget(string serial)
    {
        if (_deviceRegistry is null) return;
        if (_registeredSerial == serial) return;
        var target = new QSeriesAdbDeviceTarget(serial, _client);
        _deviceRegistry.Register(target);
        _registeredSerial = serial;
    }

    private void UnregisterDeviceTarget()
    {
        if (_deviceRegistry is null || _registeredSerial is null) return;
        _deviceRegistry.Unregister(QshellPackage);
        _registeredSerial = null;
    }

    private async Task EnsureReverseAsync(DeviceData device, CancellationToken ct)
    {
        // First sighting this run: remove + re-add the reverse to clear a soft wedge
        // (a tcp:{port} entry still listed but passing no traffic) at the moment a
        // (re)start creates it. Steady-state ticks keep the quiet rebind below; a hard
        // wedge this can't clear is TryEscalateRebootAsync's job.
        if (!_reverseRefreshedThisRun.Contains(device.Serial))
        {
            _reverseRefreshedThisRun.Add(device.Serial);
            _reverseAppliedAtBySerial.Remove(device.Serial); // re-log the apply below
            try
            {
                await _client.RemoveReverseForwardAsync(device, _deviceSpec, ct);
                ServiceLog.Info(
                    $"[qseries-port-watcher] {device.Serial}: force-refreshed reverse on first sighting this run (removed {_deviceSpec})");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // No prior reverse (fresh boot) throws here - harmless; the create installs it.
                ServiceLog.Info(
                    $"[qseries-port-watcher] {device.Serial}: reverse pre-refresh remove no-op: {ex.GetType().Name}");
            }
        }

        // allowRebind: true is idempotent - re-binds an existing reverse instead of
        // failing "cannot rebind existing socket" on later ticks. Arg order per
        // IAdbClient: remote (device-side) first, local (host-side) second.
        try
        {
            await _client.CreateReverseForwardAsync(device, _deviceSpec, _hostSpec, true, ct);
            if (!_reverseAppliedAtBySerial.ContainsKey(device.Serial))
            {
                ServiceLog.Info(
                    $"[qseries-port-watcher] reverse applied: {device.Serial} ({device.Model}) device {_deviceSpec} -> host {_hostSpec}");
                _reverseAppliedAtBySerial[device.Serial] = MonotonicNow();
            }
        }
        catch (Exception ex)
        {
            // Re-apply runs next tick; forget the applied flag so the recovery re-logs.
            _reverseAppliedAtBySerial.Remove(device.Serial);
            ServiceLog.Info(
                $"[qseries-port-watcher] reverse apply failed for {device.Serial}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private sealed class QSeriesAdbDeviceTarget : IAdbDeviceTarget
    {
        private readonly string _serial;
        private readonly TimedAdbClient _client;

        public QSeriesAdbDeviceTarget(string serial, TimedAdbClient client)
        {
            _serial = serial;
            _client = client;
        }

        public string Serial => _serial;
        public string Package => QshellPackage;
        public bool InstallInProgress { get; set; }

        public async Task<string> ShellAsync(string command, CancellationToken ct)
        {
            IEnumerable<DeviceData> devices;
            try
            {
                devices = await _client.GetDevicesAsync(ct);
            }
            catch
            {
                return string.Empty;
            }

            DeviceData? found = null;
            foreach (var d in devices)
            {
                if (string.Equals(d.Serial, _serial, StringComparison.Ordinal))
                {
                    found = d;
                    break;
                }
            }

            if (found is null || string.IsNullOrEmpty(found.Value.Serial))
            {
                return string.Empty;
            }

            var receiver = new ConsoleOutputReceiver();
            await _client.ExecuteShellCommandAsync(found.Value, command, receiver, ct);
            return receiver.ToString();
        }
    }
}
