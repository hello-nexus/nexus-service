using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Localization;
using Nexus.Service.Persistence;

namespace Nexus.Service.Platform.Mac;

// macOS startup. NSStatusItem + NSWindow must run on the main thread, so the
// caller starts the web host async (on background threads) and we initialize
// + run the AppKit run loop on the main thread synchronously. RunLoop()
// returns only when the user picks Quit from the status menu.
internal static class MacAppBootstrap
{
    // Long enough for host disposal (store flush) to finish behind
    // ApplicationStopped; short enough that a stop still reads as prompt.
    private static readonly TimeSpan RunLoopExitGrace = TimeSpan.FromSeconds(5);

    private static string AbbreviateHome(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return !string.IsNullOrEmpty(home) && path.StartsWith(home, StringComparison.Ordinal)
            ? "~" + path[home.Length..]
            : path;
    }

    public static int Run(WebApplication app, int servicePort)
    {
        // Auto-open the dashboard window when the .app finishes launching, so
        // double-clicking Nexus.app behaves like the Windows tray launch:
        // user always sees a window, not just a hidden menu-bar agent.
        // MacAppWindow hosts a WKWebView in-process; the chromeless window
        // is built from AppKit + WebKit, no Chrome / Edge dependency.
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            try { MacAppWindow.OpenOrFocus(OpenAppRoute.LocalUrl(servicePort, Nexus.Service.Lifecycle.ReopenRoute.ConsumeFile())); }
            catch (Exception ex) { Console.Error.WriteLine($"[nexus-service] mac auto-open failed: {ex.Message}"); }
        });

        // /service/stop, factory reset, and SIGTERM stop the host through
        // IHostApplicationLifetime without the status-bar Quit - previously the
        // only caller of StopRunLoop - leaving the main thread parked in the
        // AppKit loop after the host died: a headless shell that steals the
        // single-instance mutex from the next launch and can flush stale
        // settings over a factory-reset wipe. Unwind the loop on every host
        // stop; the watchdog waits on the real unwind signal and hard-exits
        // only when AppKit truly never unwound ([NSApp stop:] is advisory).
        // A slow post-unwind disposal is left alone - Main's return ends the
        // process at its own pace.
        var runLoopExited = new ManualResetEventSlim(false);
        app.Lifetime.ApplicationStopped.Register(() =>
        {
            MacStatusBar.StopRunLoop();
            MacStatusBar.PostRunLoopWakeEvent();
            var watchdog = new Thread(() =>
            {
                if (!runLoopExited.Wait(RunLoopExitGrace))
                {
                    Console.Error.WriteLine("[mac-app] run loop did not unwind after host stop; exiting");
                    Environment.Exit(Nexus.Service.Lifecycle.HostFaultTracker.Shared.ExitCode);
                }
            })
            { IsBackground = true, Name = "mac-exit-watchdog" };
            watchdog.Start();
        });

        // Start web host on background thread - returns immediately.
        Nexus.Service.Lifecycle.HostFaultTracker.Shared.LatchOnStopping(app.Lifetime);
        var stopping = app.Lifetime.ApplicationStopping;
        var webTask = app.RunAsync();
        MacAppWindow.ServicePort = servicePort;
        Nexus.Service.Lifecycle.MacStartupProvider.EnsureCurrentPlist();

        var store = app.Services.GetRequiredService<IConfigStore>();
        var showIcon = store.Load().Monitoring.ShowMacStatusBarIcon;
        var iconPath = Path.Combine(AppContext.BaseDirectory, "status-icon.png");

        // Transfer landed with no dashboard subscribed to the WS toast - the
        // mac analog of the Windows tray balloon. Request notification
        // permission once at startup, not on the first transfer.
        MacNotify.RequestAuthorization();
        var inbox = app.Services.GetRequiredService<Nexus.Service.Transfer.TransferInbox>();
        inbox.TransferNeedsAttention += notice =>
        {
            try
            {
                var body = notice.FolderPath is { } folder
                    ? $"{notice.Text} {ServiceText.Get("notice.savedTo", AbbreviateHome(folder))}"
                    : notice.Text;
                Nexus.Service.Notifications.NotificationGate.SendOrHold(() => MacNotify.Send(notice.Title, body));
            }
            catch { /* best-effort */ }
        };

        var diagAlerts = app.Services.GetRequiredService<Nexus.Service.Diagnostics.DiagnosticsAlertService>();
        diagAlerts.AlertNeedsAttention += notice =>
        {
            try { Nexus.Service.Notifications.NotificationGate.SendOrHold(() => MacNotify.Send(notice.Title, notice.Text), notice.Urgent); }
            catch { /* best-effort */ }
        };

        // A closed window opens straight on the stored route: loading "/" and
        // letting the SPA restore it flashes home first. An open window is only
        // brought forward, never reloaded off the page it is on.
        void OpenWindow()
        {
            MacAppWindow.OpenOrFocus(Nexus.Service.Routes.SessionRoutes.LastRouteUrl(servicePort), navigateIfOpen: false);
        }

        MacStatusBar.Initialize(
            iconPath,
            onOpenDashboard: OpenWindow,
            onOpenSettings: () => MacAppWindow.OpenOrFocus($"http://localhost:{servicePort}/system/settings"),
            onOpenDevices: () => MacAppWindow.OpenOrFocus($"http://localhost:{servicePort}/system/hardware"),
            onQuit: () =>
            {
                Console.WriteLine("[nexus-service] quit requested from status bar");
                Nexus.Service.Lifecycle.MacStartupProvider.DetachFromLaunchdForQuit();
                _ = app.StopAsync();
                MacStatusBar.StopRunLoop();
            },
            // LaunchServices delivers kAEReopenApplication when the user
            // re-launches Nexus.app while it's already running, or clicks the
            // Dock icon.
            onReopen: OpenWindow);

        MacStatusBar.SetVisible(showIcon);

        // Main thread, after AppKit is up: the focus notification is delivered on the run loop pumped below.
        if (app.Services.GetService<Nexus.Service.Activity.IScreenTimeProvider>() is Nexus.Service.Activity.MacScreenTimeProvider screenTime)
        {
            screenTime.AttachWorkspaceObserver();
        }

        // Host light/dark is the only source of Theme.ResolvedThemeMode; seeds at
        // startup and follows OS changes.
        var themeHub = app.Services.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>();
        MacHostTheme.Start(dark =>
        {
            try
            {
                if (HostThemeSync.Apply(store, dark))
                {
                    Nexus.Service.Sockets.PanelTopics.BroadcastPrefs(themeHub);
                }
            }
            catch (Exception ex) { Console.Error.WriteLine($"[mac-theme] apply failed: {ex.Message}"); }
        });

        // Lock-screen wake-on-input, as TrayBootstrap wires the Windows helper's
        // poll: one watch runs while any consumer wants it, and every input
        // reaches all of them.
        var lockBlackout = app.Services.GetService<Nexus.Service.Lighting.SleepBlackoutCoordinator>();
        var deckWorker = app.Services.GetService<Nexus.Service.Peripherals.StreamDeck.StreamDeckConnectionWorker>();
        var sentry = app.Services.GetService<Nexus.Service.Sentry.SentryCoordinator>();
        if (lockBlackout is not null || deckWorker is not null || sentry is not null)
        {
            var watch = new MacLockInputWatch(() =>
            {
                lockBlackout?.OnLockScreenInput();
                deckWorker?.OnLockScreenInput();
                sentry?.OnLockScreenInput();
            });
            var demand = new Nexus.Service.Lighting.LockInputWatchDemand(watch.Set);
            lockBlackout?.LockInputWatch = demand.Consumer(Nexus.Service.Lighting.LockInputWatchConsumer.Blackout);
            deckWorker?.LockInputWatch = demand.Consumer(Nexus.Service.Lighting.LockInputWatchConsumer.StreamDeck);
            sentry?.LockInputWatch = demand.Consumer(Nexus.Service.Lighting.LockInputWatchConsumer.Sentry);
        }

        // Idle dim: polled only while the setting is on (see MacIdleDimWatch).
        var idleDim = app.Services.GetService<Nexus.Service.Lighting.IdleDim.IdleDimController>();
        idleDim?.Watch = new MacIdleDimWatch(idleDim);

        string? shownLanguage = store.Load().Theme.Language;
        store.OnChanged += () =>
        {
            try { MacStatusBar.SetVisible(store.Load().Monitoring.ShowMacStatusBarIcon); }
            catch { /* best-effort */ }
            try
            {
                var language = store.Load().Theme.Language;
                if (!string.Equals(System.Threading.Interlocked.Exchange(ref shownLanguage, language), language, StringComparison.Ordinal))
                {
                    MacStatusBar.RefreshMenuLanguage();
                }
            }
            catch { /* best-effort */ }
        };

        // Block main thread running CFRunLoop to pump AppKit events for the menu.
        // Exits when StopRunLoop() is called from the Quit action.
        MacStatusBar.RunLoop();
        runLoopExited.Set();

        // After the run loop exits, wait for the web host to finish shutting down.
        // launchd relaunches only on a non-zero exit: a user Quit exits 0, a faulted host task exits 1.
        // A host stopped by a failing background service exits 1 too (HostFaultTracker).
        try { webTask.GetAwaiter().GetResult(); }
        catch (OperationCanceledException)
        {
            // A stop that cancelled the host task is a clean exit.
        }
        catch (Exception ex) when (stopping.IsCancellationRequested)
        {
            // Since .NET 11 a BackgroundService that threw during teardown rethrows out of RunAsync().
            // Let HostFaultTracker decide the exit code (0 on deliberate stop, 1 on worker fault).
            Console.Error.WriteLine($"[mac-app] host stopped after a background service failed: {ex.Message}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[mac-app] web host failed: {ex.Message}");
            return 1;
        }
        return Nexus.Service.Lifecycle.HostFaultTracker.Shared.ExitCode;
    }
}
