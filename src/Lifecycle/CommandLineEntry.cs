namespace Nexus.Service.Lifecycle;

// Early-exit CLI dispatch + flag parsing for Program.cs. Each handler
// short-circuits the daemon startup; the rest of the binary never builds
// the WebApplication. Kept here so Program.cs reads as the run-the-daemon
// path, not a switch on argv[0].
internal static class CommandLineEntry
{
#if WINDOWS
    private static readonly Dictionary<string, Func<string[], int>> WindowsHandlers =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["--install"] = WindowsServiceInstaller.RunInstall,
            ["--uninstall"] = WindowsServiceInstaller.RunUninstall,
            ["--start-service"] = static _ => WindowsServiceInstaller.RunStartService(),
            ["--helper"] = WindowsUserHelper.Run,
            // Updater splash, run from a NexusUpdater.exe copy so the installer's
            // Nexus.exe kill leaves it on screen (see UpdaterSplashWindow).
            [UpdaterSplashArgs.Flag] = UpdaterSplashWindow.Run,
            // Throwaway render-GPU probe (see GpuProbe): optionally set the
            // GpuPreference class, create a GL context, print the bound renderer.
            ["--gpu-probe"] = GpuProbe.Run,
            // Developer lighting render benchmark (see LightingBench); the child flag
            // is the per-(backend, adapter) process the parent spawns.
            ["--lighting-bench"] = Nexus.Service.Lighting.Bench.LightingBench.RunParent,
            ["--lighting-bench-child"] = Nexus.Service.Lighting.Bench.LightingBench.RunChild,
            // One-shot invoked by the service via schtasks when the desktop
            // widget context menu's "Open dashboard" item is clicked.
            ["--open-app"] = static a =>
            {
                // An optional validated route deep-links the dashboard window; the overlay navigates and foregrounds it.
                if (a.Length > 1 && Nexus.Service.Platform.OpenAppRoute.Normalize(a[1]) is { } route)
                    Nexus.Service.Platform.Windows.TrayIcon.OpenLocalWindow(path: route);
                else
                    Nexus.Service.Platform.Windows.TrayIcon.OpenLocalWindow();
                return 0;
            },
            // One-shot the service runs elevated via schtasks to focus an elevated window for the helper.
            ["--focus-window"] = static a =>
                a.Length > 2 && long.TryParse(a[1], out var hwnd) && long.TryParse(a[2], out var expected)
                && Nexus.Service.Platform.Windows.ForegroundNudge.FocusWindow(new IntPtr(hwnd), new IntPtr(expected)) ? 0 : 1,
            // One-shot invoked by the service via schtasks to switch the default
            // audio endpoint in the user session (per-user setting; IPolicyConfig
            // can't change it from Session 0).
            ["--set-audio-default"] = static a =>
            {
                if (a.Length < 2 || string.IsNullOrEmpty(a[1])) return 1;
                return new Nexus.Service.Activity.WindowsAudioDeviceProvider().SetDefaultDirect(a[1]) ? 0 : 1;
            },
            // One-shot invoked by the service via schtasks after a start-mode
            // change: syncs the per-user sign-in Run key to the new service
            // start type (HKCU is the real user here, not the LocalSystem service).
            ["--sync-autostart"] = static _ =>
            {
                WindowsStartupProvider.SyncHelperAutostart(Environment.ProcessPath ?? string.Empty);
                return 0;
            },
        };
#endif

    // Returns the process exit code if argv matched a short-circuit path,
    // otherwise null. Must run before the single-instance mutex because the
    // PawnIO install is briefly a second instance during the elevated install.
    public static int? TryEarlyExit(string[] args)
    {
#if WINDOWS
        if (args.Length > 0 && args[0] == "--install-pawnio")
        {
            return PawnIoInstaller.RunElevatedInstall(
                upgrade: args.Contains("--upgrade"),
                repair: args.Contains("--repair"));
        }
#else
        // The installer is Windows-only code; other OSes still must not fall through to a full service start.
        if (args.Length > 0 && args[0] == "--install-pawnio")
            return 1;
#endif

        // Detached finalizer spawned by POST /service/factory-reset: waits for
        // the live service to exit, wipes every Nexus data dir, then restarts.
        // A second instance by design, so - like --install-pawnio - it must run
        // before the single-instance mutex.
        if (args.Length > 0 && (args[0] == FactoryReset.FinalizeFlag || args[0] == FactoryReset.RestartFlag))
            return FactoryReset.Finalize(args);

        // Build step: inventory a publish dir into the install manifest the service verifies at
        // start. Runs after signing, so the hashes cover the final bytes. No service state touched.
        // Nexus.exe is a GUI-subsystem exe on Windows: its console output is lost and a caller cannot
        // wait on it without Start-Process, so an optional second argument names a file that receives
        // the failure message.
        if (args.Length > 1 && args[0] == "--write-install-manifest")
        {
            try
            {
                var count = Nexus.Service.Update.InstallManifest.WriteTo(args[1], BuildInfo.Version);
                Console.WriteLine($"[install-integrity] wrote {Nexus.Service.Update.InstallManifest.FileName}: {count} files");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[install-integrity] manifest write failed: {ex.Message}");
                if (args.Length > 2)
                {
                    try { File.WriteAllText(args[2], ex.ToString()); } catch { }
                }
                return 1;
            }
        }

#if MACOS
        // Detached OTA finalizer (macOS): swaps the staged Nexus.app in and relaunches.
        if (args.Length > 0 && args[0] == Nexus.Service.Update.UnixUpdateApplier.MacSwapFlag)
            return Nexus.Service.Update.UnixUpdateApplier.FinalizeMacSwap(args);
#else
        // The swap is macOS-only code; other OSes still must not fall through to a full service start.
        if (args.Length > 0 && args[0] == Nexus.Service.Update.UnixUpdateApplier.MacSwapFlag)
            return 1;
#endif

#if LINUX
        // One-shot the kiosk host runs as the session user.
        if (args.Length > 0 && args[0] == Nexus.Service.Platform.Linux.LinuxX11PanelTaskbar.Flag)
            return Nexus.Service.Platform.Linux.LinuxX11PanelTaskbar.Run(args);
#endif

#if WINDOWS
        if (args.Length > 0 && WindowsHandlers.TryGetValue(args[0], out var handler))
            return handler(args);

        // No-args means the user double-clicked Nexus.exe. With SCM owning the
        // daemon, the launcher just detects service state, spawns the tray if
        // missing, and opens the dashboard - no cold-start self-elevation.
        if (args.Length == 0)
            return WindowsLauncher.Run();

        // Protocol-handler URLs from the dashboard. start-admin is kept as a
        // legacy alias mapping onto restart-service; the service is already
        // LocalSystem so "restart as admin" is a no-op naming-wise.
        if (args.Length > 0 && (
                args[0].StartsWith("nexus://restart-service", StringComparison.OrdinalIgnoreCase)
                || args[0].StartsWith("nexus://start-admin", StringComparison.OrdinalIgnoreCase)))
        {
            return WindowsServiceInstaller.RunStartService();
        }
#endif
        return null;
    }

    // Strips the lifecycle flags Program.cs uses to gate behaviour from the
    // forwarded args, returning them as named booleans. The flag-removal order
    // mirrors the original sequence so --relaunch-elevated is checked against
    // args[0] only after --service has been pulled out.
    public static (string[] Args, bool ServiceMode, bool SuppressStartupWindow, bool RelaunchElevated)
        StripLifecycleFlags(string[] args)
    {
        var serviceMode = args.Any(static a => string.Equals(a, "--service", StringComparison.OrdinalIgnoreCase));
        if (serviceMode)
            args = args.Where(static a => !string.Equals(a, "--service", StringComparison.OrdinalIgnoreCase)).ToArray();

        var relaunchElevated = args.Length > 0 && args[0] == "--relaunch-elevated";
        if (relaunchElevated) args = args.Skip(1).ToArray();

        var suppressStartupWindow = args.Any(static a => string.Equals(a, "--no-window", StringComparison.OrdinalIgnoreCase));
        if (suppressStartupWindow)
            args = args.Where(static a => !string.Equals(a, "--no-window", StringComparison.OrdinalIgnoreCase)).ToArray();

        return (args, serviceMode, suppressStartupWindow, relaunchElevated);
    }
}
