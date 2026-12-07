using System.Collections.Generic;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Localization;
using Nexus.Service.Cloud;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Sockets;
#if WINDOWS
using Nexus.Service.Helper;
using Nexus.Service.Helper.Domains;
using Nexus.Service.Serialization;
#endif

namespace Nexus.Service.Platform.Windows;

// Windows-only post-Build wiring for the tray icon, helper-pipe sync, and
// the app-window auto-launch on startup. Each piece is gated by the calling
// context (--service vs interactive) so the Session-0 daemon never tries
// to materialise an interactive NotifyIcon.
[SupportedOSPlatform("windows")]
internal static class TrayBootstrap
{
    /// <summary>
    /// Where the conflict notice's button lands: the dashboard opens Settings
    /// and shines the Conflicting apps row (Dashboard.tsx reads the query).
    /// </summary>
    private const string ConflictSettingsPath = "/?manageConflicts=1";
    private static string ConflictNoticeTitle => ServiceText.Get("conflict.closedTitle");
    private static string ConflictNoticeButton => ServiceText.Get("conflict.openSettings");

    private static string ConflictLaunchEndLabel(Nexus.Service.Models.Conflicts.DetectedConflict app) =>
        ServiceText.Get(app.IsSetting ? "conflict.turnOff" : "conflict.endTask");

    // A setting is turned on and off, not opened and closed.
    private static string ConflictLaunchTitle(Nexus.Service.Models.Conflicts.DetectedConflict app) =>
        ServiceText.Get(app.IsSetting ? "conflict.turnedOn" : "conflict.opened", app.DisplayName);

    private static string ConflictSurvivorTitle(Nexus.Service.Models.Conflicts.DetectedConflict app) =>
        ServiceText.Get(app.IsSetting ? "conflict.cantTurnOff" : "conflict.cantClose", app.DisplayName);

    private static string? SettingDisplayName() =>
        Nexus.Service.Conflicts.ConflictWatcher.FindById(Nexus.Service.Conflicts.WindowsDynamicLighting.ConflictId)?.DisplayName;

    private static string ConflictNoticeTitleFor(IReadOnlyList<string> names) =>
        names.Count == 1 && names[0] == SettingDisplayName() ? ServiceText.Get("conflict.turnedOff", names[0]) : ConflictNoticeTitle;

    private static string ConflictLaunchText(Nexus.Service.Models.Conflicts.DetectedConflict app) => app.Category switch
    {
        "lighting" => ServiceText.Get("conflict.fightLighting"),
        "cooling" => ServiceText.Get("conflict.fightFans"),
        "peripherals" => ServiceText.Get("conflict.fightPeripherals"),
        _ => ServiceText.Get("conflict.fightHardware"),
    };

    private static string FormatConflictNotice(IReadOnlyList<string> allNames)
    {
        var setting = SettingDisplayName();
        var names = allNames.Where(n => n != setting).ToList();
        var settingOff = names.Count < allNames.Count;
        var apps = names.Count == 1
            ? ServiceText.Get("conflict.closedOne", names[0])
            : ServiceText.Get("conflict.closedMany", names.Count, string.Join(", ", names));
        if (!settingOff) return apps;
        return names.Count == 0
            ? ServiceText.Get("conflict.turnedOffLighting", setting ?? "")
            : ServiceText.Get("conflict.alsoTurnedOff", apps, setting ?? "");
    }

    // Interactive Windows session: hides console, shows tray with right-click menu.
    // Skipped under --service: Session 0 cannot show UI, so the tray must be a
    // separate user-session process (Nexus.exe --helper). Leaving the
    // tray init in here would create a stale NotifyIcon in Session 0.
    public static void ConfigureTray(WebApplication app)
    {
        var panelLauncher = app.Services.GetRequiredService<PanelKioskLauncher>();
        var store = app.Services.GetRequiredService<IConfigStore>();
        var desktopHostForTray = app.Services.GetRequiredService<PanelOverlayHostLauncher>();
        TrayIcon.Configure(
            9400,
            onExit: () =>
            {
                panelLauncher.Close();
                try { desktopHostForTray.Stop(); } catch { /* best-effort */ }
                Environment.Exit(0);
            },
            onTogglePanel: () =>
            {
                // Flip the AutoLaunch / Show Panel setting; the overlay-host
                // watcher mirrors it onto the nexus-overlay kiosk window. The
                // OnChanged cascade broadcasts /prefs on its own.
                store.Update(s => s.Panel.AutoLaunch = !s.Panel.AutoLaunch);
            },
            // Tray checkmark reflects actual kiosk-window state via FindWindow,
            // not the persisted setting - that way a dead/crashed overlay
            // shows unchecked even if AutoLaunch is still true.
            isPanelRunning: () => panelLauncher.IsRunning);

        // Interactive run: the tray lives in this process, so the startup
        // shutdown's notice goes straight to it rather than down the helper
        // pipe. Same sweep runs in both modes; without this it would kill
        // apps silently here.
        var interactiveShutdown = app.Services.GetRequiredService<Nexus.Service.Conflicts.ConflictStartupShutdown>();
        interactiveShutdown.AppsTerminated += names =>
        {
            try { TrayIcon.ShowNoticeBalloon(ConflictNoticeTitleFor(names), FormatConflictNotice(names), null, ConflictSettingsPath); }
            catch (Exception ex) { Console.Error.WriteLine($"[conflict-notify] interactive show failed: {ex.Message}"); }
        };
        // The in-process tray has no toast path, so the launch notice is a
        // balloon here; its click opens the conflict settings.
        var interactiveLaunches = app.Services.GetService<Nexus.Service.Conflicts.ConflictLaunchNotifier>();
        interactiveLaunches?.AppLaunched += launched =>
        {
            try { TrayIcon.ShowNoticeBalloon(ConflictLaunchTitle(launched), ConflictLaunchText(launched), null, ConflictSettingsPath); }
            catch (Exception ex) { Console.Error.WriteLine($"[conflict-notify] interactive launch notice failed: {ex.Message}"); }
        };
        interactiveShutdown.AppSurvived += survivor =>
        {
            try { TrayIcon.ShowNoticeBalloon(ConflictSurvivorTitle(survivor), ConflictLaunchText(survivor), null, ConflictSettingsPath); }
            catch (Exception ex) { Console.Error.WriteLine($"[conflict-notify] interactive survivor notice failed: {ex.Message}"); }
        };

        var hub = app.Services.GetRequiredService<MultiplexHub>();

        var pm = app.Services.GetRequiredService<ProfileManager>();
        var libraryStore = app.Services.GetRequiredService<IConfigStore>();
        var switchGuard = app.Services.GetRequiredService<Nexus.Service.Profiles.Sessions.ProfileSwitchGuard>();
        TrayIcon.ConfigureProfiles(
            getProfiles: () =>
            {
                var (visible, activeId) = LibraryProfileView.Visible(pm, libraryStore);
                var locked = LibraryProfileView.LockedProfiles(libraryStore, () => switchGuard.LockedProfiles());
                var items = visible
                    .Select(p => (p.Id, locked.TryGetValue(p.Id, out var owner) ? $"{p.Name} ({owner})" : p.Name))
                    .ToList();
                return (items, activeId);
            },
            isLocked: id => !switchGuard.Authorize(id).Allowed,
            onSwitchProfile: id =>
            {
                try
                {
                    if (!switchGuard.Authorize(id).Allowed)
                    {
                        return;
                    }
                    if (!LibraryProfileView.TrySwitch(pm, libraryStore, id, "tray"))
                    {
                        return;
                    }
                    PanelTopics.BroadcastPrefs(hub);
                    PanelTopics.BroadcastLighting(hub);
                    PanelTopics.BroadcastCooling(hub);
                }
                catch (KeyNotFoundException) { /* stale id; ignore */ }
            });

        // Same toggle the Ctrl+Alt+F10 hotkey fires; an open Settings page refetches on prefs.
        TrayIcon.ConfigurePerfOverlay(
            isEnabled: () => Nexus.Service.PerfOverlay.PerfOverlayRules.IsActive(store.Load().PerfOverlay),
            onToggle: () =>
            {
                store.Update(s => s.PerfOverlay = Nexus.Service.PerfOverlay.PerfOverlayRules.Toggle(s.PerfOverlay));
                PanelTopics.BroadcastPrefs(hub);
            });

        // Interactive run: the tray lives in this process, so the snapshot goes straight to it.
        var interactiveBatteryStore = app.Services.GetRequiredService<Nexus.Service.Peripherals.Battery.PeripheralBatteryStore>();
        IReadOnlyList<Nexus.Service.Peripherals.Battery.TrayBatteryRow> interactiveBatteries = new List<Nexus.Service.Peripherals.Battery.TrayBatteryRow>();
        TrayIcon.ConfigureBatteries(() => System.Threading.Volatile.Read(ref interactiveBatteries));
        var interactiveBatteryPublisher = new Nexus.Service.Peripherals.Battery.TrayBatteryPublisher(
            () => Nexus.Service.Peripherals.Battery.TrayBatterySnapshot.Build(
                interactiveBatteryStore.Readings(),
                Nexus.Service.Peripherals.Battery.PeripheralBatteryService.IsEnabled(store)),
            payload =>
            {
                System.Threading.Volatile.Write(ref interactiveBatteries, payload.Rows);
                TrayIcon.SetBatteryTip(Nexus.Service.Peripherals.Battery.TrayBatterySnapshot.Tooltip(payload.Rows));
                return Task.CompletedTask;
            });
        interactiveBatteryStore.Changed += () => interactiveBatteryPublisher.Signal();
        store.OnChanged += () => interactiveBatteryPublisher.Signal();
        interactiveBatteryPublisher.Signal(force: true);

        TrayIcon.SetVisible(store.Load().Monitoring.ShowWindowsTrayIcon);

        store.OnChanged += () =>
        {
            try { TrayIcon.SetVisible(store.Load().Monitoring.ShowWindowsTrayIcon); }
            catch { /* best-effort */ }
        };

        // Surface a tray balloon when a phone pair request arrives with no
        // dashboard open. Interactive mode hosts the tray in-process, so the
        // notification calls TrayIcon directly (service mode routes the same
        // events down the helper pipe - see WireHelperPipe).
        var pairing = app.Services.GetRequiredService<PanelPhonePairingService>();
        pairing.PairRequestNeedsAttention += notice =>
        {
            try { Nexus.Service.Notifications.NotificationGate.SendOrHold(() => TrayIcon.ShowPairBalloon(notice.FormatDisplayLabel())); }
            catch { /* best-effort */ }
        };
        pairing.PairRequestResolved += () =>
        {
            try { TrayIcon.ClearPairBalloon(); }
            catch { /* best-effort */ }
        };

        // Same dashboard-closed gate, transfer flavor: a phone→PC item landed
        // with nobody subscribed to the WS toast.
        var inbox = app.Services.GetRequiredService<Nexus.Service.Transfer.TransferInbox>();
        inbox.TransferNeedsAttention += notice =>
        {
            try { Nexus.Service.Notifications.NotificationGate.SendOrHold(() => TrayIcon.ShowNoticeBalloon(notice.Title, notice.Text, notice.FolderPath)); }
            catch { /* best-effort */ }
        };

        // Diagnostics alerts: same generic notice balloon, gated by the
        // user's notification settings inside DiagnosticsAlertService itself.
        var diagAlerts = app.Services.GetRequiredService<Nexus.Service.Diagnostics.DiagnosticsAlertService>();
        diagAlerts.AlertNeedsAttention += notice =>
        {
            try { Nexus.Service.Notifications.NotificationGate.SendOrHold(() => TrayIcon.ShowNoticeBalloon(notice.Title, notice.Text, null, Nexus.Service.Diagnostics.DiagnosticsAlertService.AlertPath(notice.Kind), notice.Severity), notice.Urgent); }
            catch { /* best-effort */ }
        };
    }

#if WINDOWS
    // Service mode: the helper is a separate long-lived user-session process
    // connected over a named pipe. ShowWindowsTrayIcon does not control the
    // helper's existence (it always runs so providers like screen-time stay
    // alive); we push the visibility flip down the pipe and let the helper
    // hide/show its NotifyIcon in place. Also wires the "Shut down" item back
    // through the helper-pipe - the service's SCM DACL only grants
    // Authenticated Users QUERY_STATUS + START, not STOP, so the helper
    // can't sc.exe-stop us itself.
    public static void WireHelperPipe(WebApplication app)
    {
        var trayStore = app.Services.GetRequiredService<IConfigStore>();
        var helperRegistry = app.Services.GetRequiredService<HelperRegistry>();
        var pm = app.Services.GetRequiredService<ProfileManager>();
        var hub = app.Services.GetRequiredService<MultiplexHub>();
        var profileSwitchGuard = app.Services.GetRequiredService<Nexus.Service.Profiles.Sessions.ProfileSwitchGuard>();
        var lastVisible = trayStore.Load().Monitoring.ShowWindowsTrayIcon;

        // Watches and change-only pushes follow the console user's helper.
        ConsoleHelperHandoff.Wire(helperRegistry);

        // Each helper is its own session's user, so locks are computed per helper and a tray switch is
        // judged as that user, not as whoever holds the console.
        var sessionUsers = app.Services.GetRequiredService<Nexus.Service.Profiles.Sessions.SessionUserDirectory>();
        helperRegistry.Disconnected += conn => sessionUsers.Invalidate(conn.SessionId);

        void PushProfiles()
        {
            var (visible, activeId) = LibraryProfileView.Visible(pm, trayStore);
            // A hidden library sends no profile names, ids or the owners they are locked to.
            ProfileCommands.PushListAsync(helperRegistry, visible, activeId,
                lockedFor: conn => LibraryProfileView.LockedProfiles(trayStore, () => profileSwitchGuard.LockedProfiles(sessionUsers.ForSession(conn.SessionId)))).ObserveFaults();
        }

        // Surface a native tray balloon when a phone pair request arrives and
        // no dashboard is open to show the Allow/Deny modal. The service runs
        // in Session 0 and can't draw UI, so the notification is pushed down
        // the pipe to the user-session helper, which owns the tray icon.
        // Clicking the balloon opens the dashboard; the snapshot provider then
        // replays the pending request so the modal pops.
        var pairing = app.Services.GetRequiredService<PanelPhonePairingService>();
        pairing.PairRequestNeedsAttention += notice =>
        {
            try { TrayCommands.PairNoticeAsync(helperRegistry, true, notice.FormatDisplayLabel()).ObserveFaults(); }
            catch (Exception ex) { Console.Error.WriteLine($"[pair-notify] show failed: {ex.Message}"); }
        };
        pairing.PairRequestResolved += () =>
        {
            try { TrayCommands.PairNoticeAsync(helperRegistry, false, "").ObserveFaults(); }
            catch (Exception ex) { Console.Error.WriteLine($"[pair-notify] dismiss failed: {ex.Message}"); }
        };

        // Same dashboard-closed gate, transfer flavor - pushed down the pipe
        // because Session 0 can't draw UI.
        var inbox = app.Services.GetRequiredService<Nexus.Service.Transfer.TransferInbox>();
        inbox.TransferNeedsAttention += notice =>
        {
            try { TrayCommands.NoticeAsync(helperRegistry, notice.Title, notice.Text, notice.FolderPath).ObserveFaults(); }
            catch (Exception ex) { Console.Error.WriteLine($"[transfer-notify] show failed: {ex.Message}"); }
        };

        // Diagnostics alerts - pushed down the pipe, same as pairing/transfer.
        var diagAlerts = app.Services.GetRequiredService<Nexus.Service.Diagnostics.DiagnosticsAlertService>();
        void SendDiagnosticsNotice(Nexus.Service.Diagnostics.DiagnosticsAlertNotice notice, HelperConnection? target = null)
        {
            try
            {
                var path = Nexus.Service.Diagnostics.DiagnosticsAlertService.AlertPath(notice.Kind);
                if (notice.Kind == Nexus.Service.Sensors.Astral.AstralMonitor.CountdownKind)
                {
                    AstralNoticeCommands.NoticeAsync(helperRegistry, new AstralNoticePayload
                    {
                        Title = notice.Title,
                        Text = notice.Text,
                        CancelLabel = notice.ActionId is null ? "" : ServiceText.Get("astral.cancel"),
                        CancelId = notice.ActionId,
                        WindowPath = path ?? "",
                    }, target).ObserveFaults();
                }
                else
                {
                    TrayCommands.NoticeAsync(helperRegistry, notice.Title, notice.Text, null, path, urgent: notice.Urgent, severity: notice.Severity).ObserveFaults();
                }
            }
            catch (Exception ex) { Console.Error.WriteLine($"[diagnostics-notify] show failed: {ex.Message}"); }
        }
        diagAlerts.AlertNeedsAttention += notice => SendDiagnosticsNotice(notice);

        // Cancel on an Astral countdown notice applies to the countdown it was made for; a helper that
        // connects mid-countdown is shown the notice again.
        var astral = app.Services.GetRequiredService<Nexus.Service.Sensors.Astral.AstralMonitor>();
        helperRegistry.InboundEnvelope += (_, env) =>
        {
            if (env.Type != AstralNoticeCommands.CancelType || env.Payload is null) return;
            try
            {
                var p = System.Text.Json.JsonSerializer.Deserialize(env.Payload.Value, AppJsonContext.Default.AstralCancelPayload);
                if (p is not null) astral.CancelCountdown(p.Id);
            }
            catch (Exception ex) { ServiceLog.Warn($"[astral] cancel from notice: bad payload: {ex.Message}"); }
        };
        helperRegistry.Connected += conn =>
        {
            if (astral.CurrentCountdownNotice() is { } running) SendDiagnosticsNotice(running, conn);
        };

        // Startup conflict shutdown - a native notification listing what it
        // ended. The sweep and the logon window run before the user-session
        // helper has connected, so a notice raised with no helper present is
        // held and flushed on the next connect instead of dropped.
        var startupShutdown = app.Services.GetRequiredService<Nexus.Service.Conflicts.ConflictStartupShutdown>();

        // Store-then-drain, both sides under one lock. Checking IsAnyConnected
        // first and only then storing loses the notice entirely when a helper
        // connects in between: the Connected handler drains an empty slot, and
        // nothing raises it again until the helper next restarts.
        var conflictNoticeGate = new object();
        // Accumulates: the logon window can end apps in several batches before the helper connects.
        var pendingConflictNames = new List<string>();

        void DrainConflictNotice()
        {
            string text;
            string noticeTitle;
            lock (conflictNoticeGate)
            {
                if (!helperRegistry.IsAnyConnected || pendingConflictNames.Count == 0) return;
                var pending = pendingConflictNames.Distinct().ToArray();
                noticeTitle = ConflictNoticeTitleFor(pending);
                text = FormatConflictNotice(pending);
                pendingConflictNames.Clear();
            }
            try
            {
                TrayCommands.NoticeAsync(
                    helperRegistry, noticeTitle, text, null,
                    windowPath: ConflictSettingsPath, buttonLabel: ConflictNoticeButton).ObserveFaults();
            }
            catch (Exception ex) { Console.Error.WriteLine($"[conflict-notify] show failed: {ex.Message}"); }
        }

        startupShutdown.AppsTerminated += names =>
        {
            lock (conflictNoticeGate) { pendingConflictNames.AddRange(names); }
            DrainConflictNotice();
        };

        // One toast when the boot check confirms the driver is unusable; held until a helper connects.
        var pawnIoGate = app.Services.GetRequiredService<Nexus.Service.Lifecycle.PawnIoGate>();
        var pawnIoToastSent = 0;
        void SendPawnIoToast()
        {
            if (!pawnIoGate.IsNotOkConfirmed || !helperRegistry.IsAnyConnected) return;
            if (System.Threading.Interlocked.Exchange(ref pawnIoToastSent, 1) != 0) return;
            try
            {
                TrayCommands.NoticeAsync(
                    helperRegistry, ServiceText.Get("driver.title"),
                    ServiceText.Get("driver.text"),
                    null, windowPath: "/", buttonLabel: ServiceText.Get("driver.fix")).ObserveFaults();
            }
            catch (Exception ex) { Console.Error.WriteLine($"[pawnio-notify] show failed: {ex.Message}"); }
        }
        pawnIoGate.NotOkConfirmed += _ => SendPawnIoToast();
        helperRegistry.Connected += _ => SendPawnIoToast();

        // Push current state on every fresh helper connect: first bootstrap,
        // service restart, helper crash-and-respawn.
        helperRegistry.Connected += conn =>
        {
            try
            {
                var current = trayStore.Load().Monitoring.ShowWindowsTrayIcon;
                TrayCommands.SetVisibleAsync(helperRegistry, current).ObserveFaults();
            }
            catch (Exception ex) { Console.Error.WriteLine($"[helper-sync] initial state failed: {ex.Message}"); }

            // Flush a startup-shutdown notice raised before any helper existed.
            DrainConflictNotice();
        };

        // Conflict app launched mid-session. A vendor app autostarting at
        // logon can beat the helper's connect, so launches are held and
        // flushed on connect, same as the startup notice; one that has
        // exited by then is dropped.
        var launchNotifier = app.Services.GetService<Nexus.Service.Conflicts.ConflictLaunchNotifier>();
        if (launchNotifier is not null)
        {
            var detector = app.Services.GetRequiredService<Nexus.Service.Conflicts.IConflictDetector>();
            var launchGate = new object();
            // Keyed by app id: relaunches while no helper is connected collapse to one notice.
            // Survived marks an app the end-on-launch switch could not end; same End task notice, its own title.
            var pendingLaunches = new Dictionary<string, (Nexus.Service.Models.Conflicts.DetectedConflict App, bool Survived)>(StringComparer.OrdinalIgnoreCase);

            void DrainLaunchNotices()
            {
                List<(Nexus.Service.Models.Conflicts.DetectedConflict App, bool Survived)> due;
                lock (launchGate)
                {
                    if (!helperRegistry.IsAnyConnected || pendingLaunches.Count == 0) return;
                    due = new List<(Nexus.Service.Models.Conflicts.DetectedConflict App, bool Survived)>(pendingLaunches.Values);
                    pendingLaunches.Clear();
                }
                foreach (var (launched, survived) in due)
                {
                    if (!detector.IsAppRunning(launched.Id)) continue;
                    try
                    {
                        ConflictNoticeCommands.LaunchNoticeAsync(helperRegistry, new ConflictLaunchNoticePayload
                        {
                            AppId = launched.Id,
                            Title = survived ? ConflictSurvivorTitle(launched) : ConflictLaunchTitle(launched),
                            Text = ConflictLaunchText(launched),
                            EndLabel = ConflictLaunchEndLabel(launched),
                            WindowPath = ConflictSettingsPath,
                        }).ObserveFaults();
                    }
                    catch (Exception ex) { Console.Error.WriteLine($"[conflict-notify] launch notice failed: {ex.Message}"); }
                }
            }

            launchNotifier.AppLaunched += launched =>
            {
                lock (launchGate) { pendingLaunches[launched.Id] = (launched, false); }
                DrainLaunchNotices();
            };
            startupShutdown.AppSurvived += survivor =>
            {
                lock (launchGate) { pendingLaunches[survivor.Id] = (survivor, true); }
                DrainLaunchNotices();
            };
            helperRegistry.Connected += _ => DrainLaunchNotices();
        }

        // End task on a launch notice. Ended here, not in the helper: the
        // service runs as LocalSystem and can end an elevated vendor app.
        var noticeWatcher = app.Services.GetService<Nexus.Service.Conflicts.ConflictWatcher>();
        var noticeEnder = app.Services.GetService<Nexus.Service.Conflicts.ConflictGracefulEnd>();
        helperRegistry.InboundEnvelope += (_, env) => EndConflictFromNotice(env, noticeWatcher, noticeEnder);

        // Theme.ResolvedThemeMode is the Windows light/dark theme and this is its
        // only writer. The helper reports it on every connect and on change; each user's theme can
        // differ, so only the console user's helper counts.
        helperRegistry.ConsoleInboundEnvelope += (_, env) =>
        {
            if (env.Type != SystemCommands.ThemeChangedType || env.Payload is null) return;
            try
            {
                var p = System.Text.Json.JsonSerializer.Deserialize(env.Payload.Value, AppJsonContext.Default.SystemThemePayload);
                if (p is null) return;
                var resolved = p.Dark ? "dark" : "light";
                if (!Nexus.Service.Platform.HostThemeSync.Apply(trayStore, p.Dark)) return;
                PanelTopics.BroadcastPrefs(hub);
                Console.WriteLine($"[theme-sync] resolvedThemeMode -> {resolved} (Windows theme)");
            }
            catch (Exception ex) { Console.Error.WriteLine($"[theme-sync] apply failed: {ex.Message}"); }
        };

        static void EndConflictFromNotice(HelperEnvelope env, Nexus.Service.Conflicts.ConflictWatcher? watcher, Nexus.Service.Conflicts.ConflictGracefulEnd? graceful)
        {
            if (env.Type != ConflictNoticeCommands.EndType || env.Payload is null) return;
            Nexus.Service.Conflicts.ConflictAppDefinition? def;
            try
            {
                var p = System.Text.Json.JsonSerializer.Deserialize(env.Payload.Value, AppJsonContext.Default.ConflictEndPayload);
                def = p is null ? null : Nexus.Service.Conflicts.ConflictWatcher.FindById(p.AppId);
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[conflicts] end task from notice: bad payload: {ex.Message}");
                return;
            }
            if (def is null) return;
            // Off the pipe's read loop: the kill waits for the process to exit.
            _ = Task.Run(() =>
            {
                try
                {
                    var outcome = (graceful ?? new Nexus.Service.Conflicts.ConflictGracefulEnd(null)).EndWithOutcome(def);
                    ServiceLog.Info($"[conflicts] end task from notice: {def.DisplayName} runningBefore={outcome.RunningBefore} runningAfter={outcome.RunningAfter}");
                    // Rescans like the kill route, so the dashboard sees the setting go off at once.
                    if (def.IsSetting) watcher?.PillarsChanged();
                }
                catch (Exception ex) { ServiceLog.Warn($"[conflicts] end task from notice failed: {ex.Message}"); }
            });
        }

        // Re-assert the Y70 panel's display orientation on every fresh helper
        // connect. Windows defaults a freshly attached portrait panel to
        // landscape; this drives it to the stored orientation (PortraitFlipped
        // by default) so the panel never comes up sideways. The Win32
        // ChangeDisplaySettingsEx call runs in the helper (user session, where
        // it can see the monitors); a no-op when Windows is already in the
        // target orientation.
        helperRegistry.Connected += async conn =>
        {
            try
            {
                var y70 = trayStore.Load().Y70;
                var orientation = y70.ForceOrientation ? "PortraitFlipped" : y70.Orientation;
                var res = await OrientationCommands.SetAsync(helperRegistry, orientation);
                ServiceLog.Info($"[y70-sync] orientation re-assert requested='{orientation}' ok={res.Ok} detail='{res.Error}'");
            }
            catch (Exception ex) { Console.Error.WriteLine($"[y70-sync] initial orientation failed: {ex.Message}"); }
        };

        // The tray item's checkmark follows the overlay switch: pushed on connect and on every change.
        // Single-flight latest-value sender: one push runs at a time and re-reads the store before each, so the last
        // push to complete always carries the current value, whatever order connects and changes arrive in.
        var perfOverlayGate = new object();
        var perfOverlaySending = false;
        var perfOverlayAgain = false;
        var perfOverlayForce = false;
        string? lastPerfOverlay = null;
        void PushPerfOverlay(bool force)
        {
            lock (perfOverlayGate)
            {
                perfOverlayForce |= force;
                if (perfOverlaySending)
                {
                    perfOverlayAgain = true;
                    return;
                }
                perfOverlaySending = true;
            }
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    string value;
                    bool send;
                    lock (perfOverlayGate)
                    {
                        perfOverlayAgain = false;
                        value = Nexus.Service.PerfOverlay.PerfOverlayRules.NormalizedMode(trayStore.Load().PerfOverlay.Mode);
                        send = perfOverlayForce || lastPerfOverlay != value;
                        perfOverlayForce = false;
                        if (send) lastPerfOverlay = value;
                    }
                    if (send)
                    {
                        try { await PerfOverlayCommands.PushStateAsync(helperRegistry, value).ConfigureAwait(false); }
                        catch (Exception ex) { Console.Error.WriteLine($"[perf-overlay-tray] push failed: {ex.Message}"); }
                    }
                    lock (perfOverlayGate)
                    {
                        if (!perfOverlayAgain)
                        {
                            perfOverlaySending = false;
                            return;
                        }
                    }
                }
            });
        }
        helperRegistry.Connected += _ => PushPerfOverlay(force: true);

        // The helper renders the tray menu and balloons, so it needs the saved UI language: sent to each helper on
        // connect and to all of them when the setting changes.
        string? lastLanguage = null;
        helperRegistry.Connected += conn =>
        {
            try { UiLanguageCommands.PushAsync(conn, trayStore.Load().Theme.Language).ObserveFaults(); }
            catch (Exception ex) { Console.Error.WriteLine($"[ui-language] push on connect failed: {ex.Message}"); }
        };
        trayStore.OnChanged += () =>
        {
            try
            {
                var language = trayStore.Load().Theme.Language;
                if (string.Equals(System.Threading.Interlocked.Exchange(ref lastLanguage, language), language, StringComparison.Ordinal))
                {
                    return;
                }
                UiLanguageCommands.PushAsync(helperRegistry, language).ObserveFaults();
            }
            catch (Exception ex) { Console.Error.WriteLine($"[ui-language] push on change failed: {ex.Message}"); }
        };
        trayStore.OnChanged += () => PushPerfOverlay(force: false);
        helperRegistry.InboundEnvelope += (_, env) =>
        {
            if (env.Type != PerfOverlayCommands.ToggleType) return;
            try
            {
                trayStore.Update(s => s.PerfOverlay = Nexus.Service.PerfOverlay.PerfOverlayRules.Toggle(s.PerfOverlay));
                PanelTopics.BroadcastPrefs(hub);
            }
            catch (Exception ex) { Console.Error.WriteLine($"[perf-overlay-tray] toggle failed: {ex.Message}"); }
        };

        helperRegistry.Connected += conn =>
        {
            // A helper connecting is the other sign a session's token became available. The list push below
            // does not wait for this: each helper's lock is resolved from its own session, and the console
            // source announces a change through Changed, which pushes again.
            sessionUsers.Invalidate(conn.SessionId);
            try { app.Services.GetRequiredService<Nexus.Service.Profiles.Sessions.IActiveSessionUserSource>().Refresh(); }
            catch (Exception ex) { Console.Error.WriteLine($"[profiles-sync] session refresh on connect failed: {ex.Message}"); }
            try { PushProfiles(); }
            catch (Exception ex) { Console.Error.WriteLine($"[profiles-sync] push on connect failed: {ex.Message}"); }
            // Provision this interactive user's scoped Edge fallback profile dir inside
            // %ProgramData%\Nexus\DashboardEdge\<userSid> on demand (non-inherited ACL).
            if (sessionUsers.ForSession(conn.SessionId) is { UserId: { Length: > 0 } userSid })
            {
                Nexus.Service.Platform.WindowsDirectorySecurity.EnsureUserDashboardEdgeDir(
                    Nexus.Service.Persistence.NexusDataPaths.NexusRoot(),
                    userSid,
                    msg => ServiceLog.Warn(msg));
            }
            var updateState = app.Services.GetService<Nexus.Service.Update.UpdateService>()?.Status.State;
            if (!string.Equals(updateState, "installing", StringComparison.Ordinal)
                && Nexus.Service.Lifecycle.DashboardReopenFlag.TryConsume(out var reopenRoute))
            {
                try { LifecycleCommands.ReopenDashboardAsync(conn, reopenRoute).ObserveFaults(); }
                catch (Exception ex) { Console.Error.WriteLine($"[helper-sync] dashboard reopen push failed: {ex.Message}"); }
            }
        };

        // Peripheral batteries for the tray tooltip and submenu: pushed on connect and on change only.
        var batteryStore = app.Services.GetRequiredService<Nexus.Service.Peripherals.Battery.PeripheralBatteryStore>();
        var batteryPublisher = new Nexus.Service.Peripherals.Battery.TrayBatteryPublisher(
            () => Nexus.Service.Peripherals.Battery.TrayBatterySnapshot.Build(
                batteryStore.Readings(),
                Nexus.Service.Peripherals.Battery.PeripheralBatteryService.IsEnabled(trayStore)),
            payload => BatteriesCommands.PushSnapshotAsync(helperRegistry, payload));
        helperRegistry.Connected += _ => batteryPublisher.Signal(force: true);
        batteryStore.Changed += () => batteryPublisher.Signal();
        // The kill switch can flip with no store change, and the publisher skips an identical payload.
        trayStore.OnChanged += () => batteryPublisher.Signal();

        pm.OnProfileSwitched += () =>
        {
            try { PushProfiles(); }
            catch (Exception ex) { Console.Error.WriteLine($"[profiles-sync] push on switch failed: {ex.Message}"); }
        };

        // The listed profiles change with sign-in, logout and the keep-or-replace answer.
        if (app.Services.GetService<Nexus.Service.Cloud.CloudProfileSyncService>() is { } librarySync)
        {
            librarySync.OnLibraryDecisionChanged += () =>
            {
                try { PushProfiles(); }
                catch (Exception ex) { Console.Error.WriteLine($"[profiles-sync] push on library decision failed: {ex.Message}"); }
            };
        }

        // Assignment and console-user changes push through the same hidden-aware list.
        void PushProfilesQuietly()
        {
            try { PushProfiles(); }
            catch (Exception ex) { Console.Error.WriteLine($"[profiles-sync] push on assignment change failed: {ex.Message}"); }
        }
        app.Services.GetRequiredService<Nexus.Service.Profiles.Sessions.ProfileAssignmentService>().Changed += PushProfilesQuietly;
        app.Services.GetRequiredService<Nexus.Service.Profiles.Sessions.IActiveSessionUserSource>().Changed += user =>
        {
            if (user is { UserId: { Length: > 0 } userSid })
            {
                Nexus.Service.Platform.WindowsDirectorySecurity.EnsureUserDashboardEdgeDir(
                    Nexus.Service.Persistence.NexusDataPaths.NexusRoot(),
                    userSid,
                    msg => ServiceLog.Warn(msg));
            }
            PushProfilesQuietly();
        };

        trayStore.OnChanged += () =>
        {
            try
            {
                var nowVisible = trayStore.Load().Monitoring.ShowWindowsTrayIcon;
                if (nowVisible == lastVisible) return;
                lastVisible = nowVisible;
                TrayCommands.SetVisibleAsync(helperRegistry, nowVisible).ObserveFaults();
            }
            catch (Exception ex) { Console.Error.WriteLine($"[helper-sync] {ex.Message}"); }
        };

        helperRegistry.InboundEnvelope += (conn, env) =>
        {
            if (env.Type != "service.requestStop") return;
            var activeConsole = Nexus.Service.Helper.HelperRegistry.ActiveConsoleSessionId();
            var isConsoleSession = activeConsole > 0 && conn.SessionId == activeConsole;
            if (!conn.IsVerifiedOwnBinary || (!isConsoleSession && !conn.IsAdmin))
            {
                Console.Error.WriteLine($"[helper-sync] requestStop refused for session={conn.SessionId} console={activeConsole} sid={conn.UserSid} own={conn.IsVerifiedOwnBinary} admin={conn.IsAdmin}");
                return;
            }
            try { app.Lifetime.StopApplication(); }
            catch (Exception ex) { Console.Error.WriteLine($"[helper-sync] requestStop failed: {ex.Message}"); }
        };

        helperRegistry.InboundEnvelope += (conn, env) =>
        {
            if (env.Type != Nexus.Service.Helper.Domains.SystemCommands.FocusWindowElevatedType || env.Payload is null) return;
            try
            {
                var p = System.Text.Json.JsonSerializer.Deserialize(env.Payload.Value, Nexus.Service.Serialization.AppJsonContext.Default.FocusWindowPayload);
                if (p is null) return;
                var session = conn.SessionId;
                Task.Run(() => Nexus.Service.Lifecycle.UserHelperBootstrapper.FocusWindowElevated(session, p.Hwnd, p.ExpectedForeground));
            }
            catch (Exception ex) { Console.Error.WriteLine($"[helper-sync] focusWindowElevated failed: {ex.Message}"); }
        };

        // Lock-screen wake-on-input. The helper owns the poll because
        // GetLastInputInfo is session-scoped and this service runs in Session 0;
        // each consumer (lighting blackout, Stream Deck lock sleep, Sentry)
        // say when it is worth polling, and it runs while any of them wants it.
        var lockBlackout = app.Services.GetService<Nexus.Service.Lighting.SleepBlackoutCoordinator>();
        var deckWorker = app.Services.GetService<Nexus.Service.Peripherals.StreamDeck.StreamDeckConnectionWorker>();
        var sentry = app.Services.GetService<Nexus.Service.Sentry.SentryCoordinator>();
        if (lockBlackout is not null || deckWorker is not null || sentry is not null)
        {
            var demand = new Nexus.Service.Lighting.LockInputWatchDemand(armed =>
            {
                Nexus.Service.Helper.Domains.LockLightingCommands.SetLockInputWatchAsync(helperRegistry, armed).ObserveFaults();
            });
            lockBlackout?.LockInputWatch = demand.Consumer(Nexus.Service.Lighting.LockInputWatchConsumer.Blackout);
            deckWorker?.LockInputWatch = demand.Consumer(Nexus.Service.Lighting.LockInputWatchConsumer.StreamDeck);
            sentry?.LockInputWatch = demand.Consumer(Nexus.Service.Lighting.LockInputWatchConsumer.Sentry);
            // A reboot's first sign-in is a logon, never an unlock.
            if (sentry is not null)
            {
                // Off the SCM control-handler thread, which waits on this callback.
                Nexus.Service.Lifecycle.WindowsServiceHost.SessionLogon += () => _ = Task.Run(() =>
                {
                    try { sentry.OnSessionLogon(); }
                    catch (Exception ex) { Console.Error.WriteLine($"[sentry] logon disarm failed: {ex.Message}"); }
                });
            }
            // The push is dropped when no helper is connected, so a lock that
            // spans a helper reconnect would come back with the poll in the
            // wrong state - silently off for that lock, or armed for the rest
            // of the session. Re-assert on connect, like the tray and
            // orientation state above.
            helperRegistry.Connected += conn =>
            {
                Nexus.Service.Helper.Domains.LockLightingCommands.SetLockInputWatchAsync(helperRegistry, demand.Armed).ObserveFaults();
            };
            helperRegistry.ConsoleInboundEnvelope += (conn, env) =>
            {
                if (env.Type != Nexus.Service.Helper.Domains.LockLightingCommands.InputSeenType) return;
                lockBlackout?.OnLockScreenInput();
                // Off the read loop: the deck lock can be held across an icon
                // round trip that only this loop can answer.
                if (deckWorker is not null)
                {
                    _ = Task.Run(() =>
                    {
                        try { deckWorker.OnLockScreenInput(); }
                        catch (Exception ex) { ServiceLog.Warn($"[streamdeck] lock-screen wake failed: {ex.Message}"); }
                    });
                }
                sentry?.OnLockScreenInput();
            };
        }

        // Idle dim: the helper reads session idle time and the user's display
        // state (the Session 0 service can read neither) while it is armed.
        var idleDim = app.Services.GetService<Nexus.Service.Lighting.IdleDim.IdleDimController>();
        if (idleDim is not null)
        {
            var idleWatch = new Nexus.Service.Platform.Windows.HelperIdleDimWatch(helperRegistry);
            idleDim.Watch = idleWatch;
            // Clients show the OS timeout beside "when my screen turns off"; refresh them when it changes.
            var screenOffWatch = new Nexus.Service.Lighting.IdleDim.ScreenOffTimeoutWatch(
                Nexus.Service.Lighting.IdleDim.OsScreenOffTimeout.ReadSeconds,
                seconds =>
                {
                    ServiceLog.Info($"[idle-dim] OS screen-off timeout now {(seconds is null ? "unknown" : $"{seconds}s")}");
                    PanelTopics.BroadcastLighting(hub);
                });
            // The push is dropped when no helper is connected; re-assert on connect.
            helperRegistry.Connected += _ =>
            {
                if (idleWatch.Armed) idleWatch.Push();
            };
            // A dead helper must never hold the dim: with none left, nothing
            // can report the user back.
            helperRegistry.Disconnected += _ =>
            {
                // Clear regardless: under fast user switching the helper that
                // went may have been the armed one. A remaining helper reports
                // its own state when re-armed.
                idleDim.OnInputIdle(false);
                idleDim.OnDisplayOff(false);
                if (helperRegistry.IsAnyConnected && idleWatch.Armed) idleWatch.Push();
            };
            // The previous console user's idle and display state is not the new one's.
            helperRegistry.ConsoleHelperChanged += (previous, current) =>
            {
                if (!ConsolePreference.IsHandoff(previous?.SessionId, current?.SessionId)) return;
                idleDim.OnInputIdle(false);
                idleDim.OnDisplayOff(false);
            };
            helperRegistry.ConsoleInboundEnvelope += (_, env) =>
            {
                try
                {
                    if (env.Type == Nexus.Service.Helper.Domains.IdleDimCommands.IdleStateType && env.Payload is not null)
                    {
                        var p = System.Text.Json.JsonSerializer.Deserialize(env.Payload.Value, Nexus.Service.Serialization.AppJsonContext.Default.IdleStatePayload);
                        if (p is not null) idleDim.OnInputIdle(p.Idle);
                    }
                    else if (env.Type == Nexus.Service.Helper.Domains.IdleDimCommands.DisplayStateType && env.Payload is not null)
                    {
                        var p = System.Text.Json.JsonSerializer.Deserialize(env.Payload.Value, Nexus.Service.Serialization.AppJsonContext.Default.DisplayStatePayload);
                        if (p is not null) idleDim.OnDisplayOff(p.Off);
                    }
                    else if (env.Type == Nexus.Service.Helper.Domains.IdleDimCommands.ScreenOffTimeoutChangedType)
                    {
                        screenOffWatch.OnHint();
                    }
                }
                catch (Exception ex) { Console.Error.WriteLine($"[idle-dim] envelope failed: {ex.Message}"); }
            };
        }

        // Key reactions: the helper's Raw Input watcher runs only while some
        // keyboard has reactions on. Re-asserted on connect, like the lock watch.
        var keyReactive = app.Services.GetService<Nexus.Service.Lighting.KeyReactive.KeyReactiveOverlay>();
        if (keyReactive is not null)
        {
            keyReactive.InputAvailable = () => helperRegistry.IsAnyConnected;
            // Sends the current state rather than the event's, so a late
            // delivery can never leave the helper in a superseded one.
            keyReactive.ArmedChanged += armed =>
            {
                Nexus.Service.Helper.Domains.KeyReactiveCommands.SetKeyWatchAsync(helperRegistry, keyReactive.Armed).ObserveFaults();
            };
            helperRegistry.Connected += conn =>
            {
                Nexus.Service.Helper.Domains.KeyReactiveCommands.SetKeyWatchAsync(helperRegistry, keyReactive.Armed).ObserveFaults();
            };
            helperRegistry.ConsoleInboundEnvelope += (_, env) =>
            {
                if (env.Type != Nexus.Service.Helper.Domains.KeyReactiveCommands.KeyPressedType) return;
                foreach (var key in Nexus.Service.Helper.Domains.KeyReactiveCommands.ParsePressed(env))
                {
                    keyReactive.PressKey(key);
                }
            };
        }

        helperRegistry.InboundEnvelope += (conn, env) =>
        {
            if (env.Type != "profiles.switch") return;
            if (env.Payload is null) return;
            try
            {
                var p = System.Text.Json.JsonSerializer.Deserialize(
                    env.Payload.Value,
                    AppJsonContext.Default.ProfileSwitchPayload);
                if (p is null) return;
                if (!profileSwitchGuard.Authorize(p.Id, sessionUsers.ForSession(conn.SessionId)).Allowed)
                {
                    Console.Error.WriteLine($"[profiles-switch] refused: profile {p.Id} is assigned to another user");
                    return;
                }
                if (!LibraryProfileView.TrySwitch(pm, trayStore, p.Id, "helper")) return;
                PanelTopics.BroadcastPrefs(hub);
                PanelTopics.BroadcastLighting(hub);
                PanelTopics.BroadcastCooling(hub);
            }
            catch (KeyNotFoundException) { /* stale id; ignore */ }
            catch (Exception ex) { Console.Error.WriteLine($"[profiles-switch] failed: {ex.Message}"); }
        };

        // Quitting must take the user-session UI with it: close the --app
        // window and exit the helper so the tray icon disappears. Without
        // this, "Stop Nexus" leaves an orphaned Edge --app window pointing at
        // a dead port and a stale tray icon in the user session.
        app.Lifetime.ApplicationStopping.Register(() =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                LifecycleCommands.SendShutdownAsync(helperRegistry, cts.Token).GetAwaiter().GetResult();
            }
            catch { /* helper may not be connected */ }
        });
    }
#endif

    // Wires the on-Started auto-launch of the dashboard window (or helper in
    // service mode), the on-Stopping panel-kiosk close + state flush, and
    // the background PawnIO install. Windows-only.
    public static void WireAppWindowAndPawnIo(WebApplication app, bool serviceMode, bool suppressStartupWindow)
    {
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            if (serviceMode)
            {
                Console.WriteLine("[nexus-service] startup window suppressed (LocalSystem session 0 has no interactive desktop)");
#if WINDOWS
                // Scrub a stray autostart Run key from LocalSystem's own hive
                // (older SYSTEM-context installs misfiled it there); self-heals.
                Nexus.Service.Lifecycle.WindowsStartupProvider.ScrubSystemHiveAutostart();
                // Always launch the user-session helper. Its lifetime is decoupled
                // from any pref - the helper hosts the tray icon, screen-time
                // poller, media/brightness providers, etc.
                Nexus.Service.Lifecycle.UserHelperBootstrapper.EnsureLaunched(
                    app.Services.GetRequiredService<HelperRegistry>(), app.Lifetime.ApplicationStopping);
#endif
            }
            else if (suppressStartupWindow)
            {
                Console.WriteLine("[nexus-service] startup window suppressed (--no-window)");
            }
            else
            {
                TrayIcon.OpenLocalWindow();
                Console.WriteLine("[nexus-service] app window launched");
            }
        });

        // Kill panel kiosk webview AND the overlay host (nexus-overlay.exe) on
        // any shutdown (Ctrl+C, Task Manager, Stop-Process, the tray "Shut
        // down", /service/stop, etc.) and flush in-memory settings + active
        // profile to disk so recent mutations survive a graceful stop. Without
        // the overlay Stop() the host - spawned cross-session via schtasks, so
        // the KILL_ON_JOB_CLOSE job never holds it - outlives the service: the
        // service stops and the tray goes, but nexus-overlay.exe (and any
        // dashboard/widget window) lingers. The interactive tray's onExit kills
        // it directly; service mode (the shipped path) only runs this handler.
        app.Lifetime.ApplicationStopping.Register(() =>
        {
            var launcher = app.Services.GetRequiredService<PanelKioskLauncher>();
            launcher.Close();
            try { app.Services.GetRequiredService<PanelOverlayHostLauncher>().Stop(); }
            catch { /* best-effort */ }
            try { app.Services.GetRequiredService<IConfigStore>().FlushNow(); }
            catch { /* best-effort */ }
            try { app.Services.GetRequiredService<ProfileManager>().SaveActiveProfile(); }
            catch { /* best-effort */ }
        });

        // Auto-install the bundled PawnIO kernel driver if not already
        // installed, and repair a registered driver whose device is dead.
        // Fire-and-forget; on unelevated interactive hosts an install or
        // repair prompts UAC (the LocalSystem service elevates silently).
        // LhmComputer's background Open waits on PawnIoBootGate so a driver
        // installed or repaired here is enumerable in the same boot - signal
        // it on every outcome or LHM waits out the full cap.
        // Service runs start the driver before the install check so the check sees an open device.
        var pawnIoGate = app.Services.GetRequiredService<Nexus.Service.Lifecycle.PawnIoGate>();
        _ = Task.Run(async () =>
        {
            try
            {
                if (serviceMode)
                {
                    await pawnIoGate.EnsureRunningAsync(Nexus.Service.Lifecycle.PawnIoGate.StartWait);
                }
                var result = await Nexus.Service.Lifecycle.PawnIoInstaller.EnsureInstalledAsync();
                pawnIoGate.RecordOutcome(result);
                ServiceLog.Info($"[pawnio] driver state: {result}");
            }
            catch (Exception ex)
            {
                ServiceLog.Error($"[pawnio] install check failed: {ex.Message}");
            }
            finally
            {
                Nexus.Service.Lifecycle.PawnIoBootGate.Signal();
            }

            try
            {
                await pawnIoGate.ConfirmAfterBootAsync();
            }
            catch (Exception ex)
            {
                ServiceLog.Error($"[pawnio] driver confirm failed: {ex.Message}");
            }
        });
    }
}
