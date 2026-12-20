#if WINDOWS
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Nexus.Service.Persistence;
using Nexus.Service.Platform.Windows;

namespace Nexus.Service.Lifecycle;

/// <summary>
/// Canonical install / uninstall primitive for Nexus as a Windows Service.
/// Both the Inno installer and a bare-EXE self-install invoke
/// <see cref="RunInstall"/> / <see cref="RunUninstall"/>.
///
/// Service identity: <c>NexusService</c>, running as <c>LocalSystem</c>,
/// start type <c>Automatic</c>, no SCM dependencies.
///
/// AOT-friendly: shells out to sc.exe / netsh.exe / pnputil.exe rather than
/// using <c>System.ServiceProcess</c> (which is reflection-heavy and not
/// well-suited to AOT).
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsServiceInstaller
{
    public const string ServiceName = "NexusService";

    /// <summary>
    /// Clears SCM restart failure-actions so the service is not restarted during
    /// an OTA install/swap window. RunInstall re-sets them on the next boot.
    /// </summary>
    public static void SuspendFailureActionsForUpdate()
    {
        RunSc("failure", ServiceName, "reset=", "0", "actions=", "");
    }

    public const string ServiceDisplayName = "Nexus Service";
    public const string ServiceDescription = "Nexus hardware monitoring and control";
    public const string InstallDirName = "Nexus";
    public const string BinaryName = "Nexus.exe";
    public const string FirewallRuleName = Nexus.Service.Security.FirewallRulePolicy.RuleName;
    public const string PublicFirewallRuleName = Nexus.Service.Security.FirewallRulePolicy.PublicRuleName;
    public const string GoveeFirewallRuleName = Nexus.Service.Security.FirewallRulePolicy.GoveeRuleName;
    public const string GoveePublicFirewallRuleName = Nexus.Service.Security.FirewallRulePolicy.GoveePublicRuleName;
    public const string LegacyGoveeFirewallRuleName = Nexus.Service.Security.FirewallRulePolicy.LegacyGoveeWorkaroundRuleName;
    public const string UninstallRegKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Nexus";
    public const int DefaultPort = 9400;
    public const int DefaultHttpsPort = 9443;
    internal const string FirewallProfiles = Nexus.Service.Security.FirewallRulePolicy.PrivateDomainProfiles;
    public const int DefaultMcpPort = AiIntegrationSettings.DefaultPort;

    /// <summary>
    /// `Nexus.exe --install` entry. Self-elevates if needed; copies files to
    /// %ProgramFiles%\Nexus\ if invoked from elsewhere; registers the Windows
    /// Service; installs PawnIO; opens the firewall; starts the service.
    /// Add/Remove Programs registration is owned by the Inno Setup wrapper
    /// (the {AppId}_is1 key), not by this method.
    /// </summary>
    public static int RunInstall(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("[install] --install is Windows-only");
            return 1;
        }

        if (!Platform.ProcessElevation.GetCurrent().IsElevated)
        {
            return SelfElevateAndReinvoke("--install");
        }

        try
        {
            var sourceExe = Process.GetCurrentProcess().MainModule?.FileName
                ?? throw new InvalidOperationException("can't resolve own EXE path");
            var sourceDir = Path.GetDirectoryName(sourceExe)
                ?? throw new InvalidOperationException("can't resolve own EXE dir");
            var installDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                InstallDirName);

            // 1. Copy payload to install dir if we're running from elsewhere.
            // Already in install dir = idempotent re-run, skip.
            var alreadyInPlace = string.Equals(
                Path.GetFullPath(sourceDir).TrimEnd('\\'),
                Path.GetFullPath(installDir).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase);

            // Sanity check the payload before we touch the running service.
            // `dotnet publish` without a fresh nexus-web/dist copied to
            // aot/wwwroot/ installs OK but leaves the dashboard empty.
            var sourceWwwroot = Path.Combine(sourceDir, "wwwroot");
            if (!Directory.Exists(sourceWwwroot) ||
                !File.Exists(Path.Combine(sourceWwwroot, "index.html")))
            {
                Console.Error.WriteLine(
                    $"[install] FATAL: {sourceWwwroot}\\index.html is missing. " +
                    "Did you forget to `npm run build:service` in nexus-web and copy dist/ into wwwroot/? " +
                    "Refusing to install without a populated web bundle.");
                return 4;
            }

            if (!alreadyInPlace)
            {
                Log("copying payload to install dir");
                Directory.CreateDirectory(installDir);
                StopAndDeleteServiceIfPresent();
                // Subdirs with file-name churn across releases (WinForms ->
                // AOT overlay, hashed SPA bundle chunks). CopyDirectory
                // would overwrite by-name but leaves stale entries behind,
                // bloating the install dir indefinitely. Wipe them so the
                // payload lands clean. Top-level files in installDir are
                // left alone - they're either the running EXE (locked) or
                // native deps with stable names that overwrite cleanly.
                foreach (var sub in new[] { "overlay", "wwwroot" })
                {
                    var subTarget = Path.Combine(installDir, sub);
                    if (Directory.Exists(subTarget))
                    {
                        Log($"wiping stale {sub}\\ before copy");
                        try { Directory.Delete(subTarget, recursive: true); }
                        catch (Exception ex) { Console.Error.WriteLine($"[install] wipe {sub} failed (continuing): {ex.Message}"); }
                    }
                }
                CopyDirectory(sourceDir, installDir);
            }
            else
            {
                Log("running from install dir, skipping copy");
                StopAndDeleteServiceIfPresent();
            }

            var installedExe = Path.Combine(installDir, BinaryName);
            if (!File.Exists(installedExe))
            {
                Console.Error.WriteLine($"[install] expected EXE not found at {installedExe}");
                return 2;
            }

            // 2. Create and configure the service.
            //
            // sc.exe is finicky: each `key= value` pair must be two separate
            // tokens, with the trailing-space form of the key. binPath value
            // needs internal quotes around the EXE path so the space in
            // "Program Files" doesn't split the launcher arg.
            //
            // No depend= on PawnIO: a driver that cannot start must not keep Windows
            // from starting Nexus; PawnIoGate starts it and the dashboard reports failure.
            Log("creating Windows Service");
            bool created = false;
            for (int attempt = 1; attempt <= 4 && !created; attempt++)
            {
                created = RunSc("create", ServiceName,
                    "binPath=", $"\"{installedExe}\" --service",
                    "start=", "auto",
                    "obj=", "LocalSystem",
                    "DisplayName=", ServiceDisplayName);
                if (!created)
                {
                    Log($"sc create failed (attempt {attempt}); waiting for prior service handle to release");
                    WaitForServiceDeleted(TimeSpan.FromSeconds(5));
                }
            }
            if (!created)
            {
                return 3;
            }

            RunSc("description", ServiceName, ServiceDescription);
            RunSc("failure", ServiceName,
                "reset=", "86400",
                "actions=", "restart/5000/restart/5000/restart/5000");
            ConfigurePreshutdownTimeout();

            // 3. Grant SERVICE_START to Authenticated Users (no UAC needed for
            // failsafe path - manual stop + double-click recovers without prompt).
            // Stop stays admin-only so malware can't disable.
            try
            {
                ExtendServiceDaclWithAuthUsersStart();
            }
            catch (Exception ex)
            {
                // Non-fatal: install still completes; recovery will prompt UAC.
                Log($"WARN could not extend service DACL: {ex.Message}");
            }

            // 4. Install PawnIO kernel driver, upgrading an older installed
            // driver in place (or reporting a reboot-deferred upgrade) when
            // already registered.
            if (PawnIoPlatform.IsApplicableHere())
            {
                Log("ensuring PawnIO driver is installed");
                var pawnTask = PawnIoInstaller.EnsureInstalledAsync();
                pawnTask.GetAwaiter().GetResult();
            }
            else
            {
                Log("PawnIO skipped: driver is x64 only and this OS is ARM64");
            }

            // 5. Firewall rules for LAN access.
            // Opens the HTTPS port (SPKI-pinned iOS/Android apps), the plain-HTTP
            // port (LAN browser web remote fallback, which cannot trust the
            // self-signed cert), and the MCP port (loopback-only unless the user
            // explicitly opts into remote MCP).
            // Two rules: Private+Domain keep unrestricted inbound reachability
            // (matching existing installs), while Public is scoped to
            // remoteip=localsubnet so home Wi-Fi misclassified as Public keeps
            // working without exposing ports to routed/off-subnet peers.
            // Each netsh argument goes through ArgumentList as one token, so the
            // program path and the legacy "Nexus Govee LAN" name keep their
            // spaces; neither may carry embedded quotes.
            Log("configuring firewall rules");
            // netsh has no upsert, so existing rules are removed before the add
            // or they stack up. On a first install there is nothing to remove,
            // and issuing the delete anyway is a wasted process whose command
            // line reads as firewall-rule tampering.
            if (FirewallRuleExists(FirewallRuleName))
            {
                RunNetsh("advfirewall", "firewall", "delete", "rule",
                    $"name={FirewallRuleName}");
            }
            if (FirewallRuleExists(PublicFirewallRuleName))
            {
                RunNetsh("advfirewall", "firewall", "delete", "rule",
                    $"name={PublicFirewallRuleName}");
            }
            foreach (var goveeRule in new[] { GoveeFirewallRuleName, GoveePublicFirewallRuleName, LegacyGoveeFirewallRuleName })
            {
                if (FirewallRuleExists(goveeRule))
                    RunNetsh("advfirewall", "firewall", "delete", "rule", $"name={goveeRule}");
            }
            RunNetsh("advfirewall", "firewall", "add", "rule",
                $"name={FirewallRuleName}",
                "dir=in", "action=allow",
                $"program={installedExe}",
                "protocol=TCP",
                $"localport={DefaultPort},{DefaultHttpsPort},{DefaultMcpPort}",
                $"profile={FirewallProfiles}");
            var allowPublic = ReadAllowPublicNetworkSetting();
            if (allowPublic)
            {
                RunNetsh("advfirewall", "firewall", "add", "rule",
                    $"name={PublicFirewallRuleName}",
                    "dir=in", "action=allow",
                    $"program={installedExe}",
                    "protocol=TCP",
                    $"localport={DefaultPort},{DefaultHttpsPort},{DefaultMcpPort}",
                    $"profile={Nexus.Service.Security.FirewallRulePolicy.PublicProfile}",
                    $"remoteip={Nexus.Service.Security.FirewallRulePolicy.PublicRemoteIp}");
            }
            AddGoveeLanRule(GoveeFirewallRuleName, installedExe, FirewallProfiles);
            if (allowPublic)
            {
                AddGoveeLanRule(GoveePublicFirewallRuleName, installedExe,
                    Nexus.Service.Security.FirewallRulePolicy.PublicProfile);
            }

            // 6. Add/Remove Programs registration is owned by Inno Setup
            // (the {AppId}_is1 key). We used to write our own HKLM\...\Nexus
            // entry here, which caused two rows in the Apps & Features list.
            // Inno's entry is authoritative because its uninstall flow
            // (unins000.exe) also removes the install dir on top of our
            // --uninstall step. We still try to delete the legacy "Nexus" key
            // below in case an older install left one behind.
            try { Registry.LocalMachine.DeleteSubKeyTree(UninstallRegKey, throwOnMissingSubKey: false); }
            catch (Exception ex) { Log($"WARN legacy uninstall reg cleanup failed: {ex.Message}"); }

            // 7. Start Menu shortcut (best-effort).
            try { CreateStartMenuShortcut(installedExe); }
            catch (Exception ex) { Log($"WARN Start Menu shortcut failed: {ex.Message}"); }

            // Tray autostart (HKCU\Run\HelloNexus) is synced by the user-session
            // helper on each run, not here. An OTA reinstall runs the installer
            // as SYSTEM, so an install-time Registry.CurrentUser write lands in
            // SYSTEM's hive (S-1-5-18), never the user's. The helper writes it
            // in user context instead - see WindowsStartupProvider.SyncHelperAutostart.

            // 7b. Lock %ProgramData%\Nexus (SYSTEM + Administrators full, no Users
            // read/write) so fresh installs and upgrades from older versions do not
            // expose settings.json or the local HTTPS private key to non-admin users.
            // Idempotent and non-fatal: log any ACL error and continue.
            try
            {
                Log("securing Nexus data directory ACL");
                Platform.WindowsDirectorySecurity.RepairPrivateDataRoot(
                    NexusDataPaths.NexusRoot(),
                    msg => Log($"WARN {msg}"));
            }
            catch (Exception ex)
            {
                Log($"WARN data directory ACL repair failed (continuing): {ex.Message}");
            }

            // 8. Start the service.
            Log("starting NexusService");
            RunSc("start", ServiceName);

            // 9. Wait for /ping to confirm.
            if (WaitForPing(TimeSpan.FromSeconds(20)))
            {
                Log("service is responding on /ping");
            }
            else
            {
                Log("WARN service did not respond to /ping within timeout");
            }

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[install] failed: {ex}");
            return 99;
        }
    }

    /// <summary>
    /// `Nexus.exe --uninstall` entry. Stops + deletes the service, removes the
    /// firewall rule, edge-swipe policy, Add/Remove entry, Start Menu shortcut,
    /// and the install dir (best-effort; locked files scheduled for
    /// delete-on-reboot). Does NOT delete %ProgramData%\Nexus\ by default -
    /// pass --purge to wipe user data. PawnIO is left installed (harmless and
    /// shared with other tools).
    /// </summary>
    public static int RunUninstall(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return 1;
        if (!Platform.ProcessElevation.GetCurrent().IsElevated)
        {
            return SelfElevateAndReinvoke("--uninstall");
        }
        var purge = Array.Exists(args, a => string.Equals(a, "--purge", StringComparison.OrdinalIgnoreCase));
        // Read before sc delete removes the registration. This runs from a
        // {tmp} copy, so its own path says nothing about the install.
        var serviceExe = OwnNexusExe.RegisteredServiceExe();
        var ownExes = OwnNexusExe.Known(serviceExe);

        // Covers a direct --uninstall run. Only while a service is there to consume it: after the Inno uninstaller's own
        // stop there is none, and a marker written then would sit in the data root.
        if (ServiceIsLive())
        {
            try
            { File.WriteAllText(Lighting.Rgb.DaemonReleaseMarker.PathFor(Persistence.NexusDataPaths.NexusRoot()), "1"); }
            catch (Exception ex) { Log($"WARN release marker write failed: {ex.Message}"); }
        }
        Log("stopping NexusService");
        StopServiceKeepingFlash();

        // Kill sibling Nexus / sidecar processes so sc delete can complete
        // synchronously instead of being deferred until handles release.
        // Without this the service "comes back" on the next boot.
        Log("killing tray / sidecar processes");
        KillSiblingProcesses("Nexus.exe", ownExes);
        KillSiblingProcesses("OpenRGB-headless.exe");
        KillSiblingProcesses("nexus-overlay.exe");

        Log("deleting NexusService");
        RunSc("delete", ServiceName);

        // Clear the per-user tray autostart. Same HKCU-vs-elevated-token
        // caveat as the install path - acceptable for the consent UAC flow.
        Log("removing tray autostart");
        try { new WindowsStartupProvider().SetEnabled(false, serviceExe ?? string.Empty, string.Empty); }
        catch (Exception ex) { Log($"WARN HKCU\\Run\\HelloNexus delete failed: {ex.Message}"); }

        // Other accounts' Run values: loaded hives directly, the rest through a temporary load.
        Log("removing autostart for other users");
        try { UserRunKeyCleanup.RemoveForAllUsers(Log); }
        catch (Exception ex) { Log($"WARN per-user autostart cleanup failed: {ex.Message}"); }

        Log("removing firewall rules");
        RunNetsh("advfirewall", "firewall", "delete", "rule",
            $"name={FirewallRuleName}", "dir=in");
        RunNetsh("advfirewall", "firewall", "delete", "rule",
            $"name={PublicFirewallRuleName}", "dir=in");
        RunNetsh("advfirewall", "firewall", "delete", "rule",
            $"name={GoveeFirewallRuleName}", "dir=in");
        RunNetsh("advfirewall", "firewall", "delete", "rule",
            $"name={GoveePublicFirewallRuleName}", "dir=in");
        if (FirewallRuleExists(LegacyGoveeFirewallRuleName))
        {
            RunNetsh("advfirewall", "firewall", "delete", "rule",
                $"name={LegacyGoveeFirewallRuleName}", "dir=in");
        }

        // Machine-wide policy TouchMappingGuard sets while a touch panel is
        // attached; without this it outlives the product.
        Log("removing edge-swipe policy");
        try { Platform.Displays.WindowsEdgeSwipePolicy.RemovePolicy(); }
        catch (Exception ex) { Log($"WARN edge-swipe policy delete failed: {ex.Message}"); }

        Log("removing virtual display driver");
        try { Platform.Displays.NexusVirtualMonitorHost.RemoveDriver(Log); }
        catch (Exception ex) { Log($"WARN virtual display driver removal failed: {ex.Message}"); }

        Log("removing Add/Remove Programs entry");
        try { Registry.LocalMachine.DeleteSubKeyTree(UninstallRegKey, throwOnMissingSubKey: false); }
        catch (Exception ex) { Log($"WARN reg delete failed: {ex.Message}"); }

        var installDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            InstallDirName);

        try { DeleteShortcut(installDir); } catch { /* best-effort */ }

        Log("removing install dir");
        TryDeleteOrScheduleOnReboot(installDir);

        if (purge)
        {
            var dataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                InstallDirName);
            Log($"--purge: deleting {dataDir}");
            TryDeleteOrScheduleOnReboot(dataDir);
            // Per-user data (the WebView2 profile with its cached auth token, fallback logs) lives
            // in each profile's Local\Nexus; the uninstaller runs as admin so it can reach every
            // C:\Users\* profile. Profiles of deleted accounts are not enumerated. The folder is
            // user-controlled, so junctions are refused and nothing is delayed-deleted by path.
            foreach (var profile in FactoryReset.WindowsUserProfiles())
            {
                var userDir = Path.Combine(profile, "AppData", "Local", InstallDirName);
                if (Directory.Exists(userDir))
                {
                    Log($"--purge: deleting {userDir}");
                    UserDataSafety.TryDeleteUserDir(userDir, m => Log($"WARN {m}"));
                }
            }
        }

        Log("uninstall complete");
        return 0;
    }

    /// <summary>
    /// `Nexus.exe --start-service` entry. Unprivileged: works because --install
    /// granted SERVICE_START to Authenticated Users. Useful for scripting and
    /// as an explicit recovery hook the dashboard can shell out to.
    /// </summary>
    public static int RunStartService()
    {
        if (!OperatingSystem.IsWindows()) return 1;
        if (!RunSc("start", ServiceName)) return 2;
        return WaitForPing(TimeSpan.FromSeconds(15)) ? 0 : 3;
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private static int SelfElevateAndReinvoke(string mode)
    {
        var exe = Process.GetCurrentProcess().MainModule?.FileName;
        if (string.IsNullOrEmpty(exe))
        {
            Console.Error.WriteLine("[install] cannot determine own EXE path for self-elevation");
            return 100;
        }
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = mode,
            Verb = "runas",
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            var p = Nexus.Service.Platform.ShellLauncher.Default.Start(psi);
            if (p is null) return 101;
            p.WaitForExit();
            return p.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // User cancelled UAC.
            return 1223;
        }
    }

    private static void StopAndDeleteServiceIfPresent()
    {
        if (RunScSilent("query", ServiceName))
        {
            StopServiceKeepingFlash();
            // Kill any lingering Nexus.exe (other than this --install process)
            // so the service handle releases and sc delete completes instead of
            // being deferred. Mirrors the uninstall path.
            KillSiblingProcesses(BinaryName, OwnNexusExe.Known());
            RunSc("delete", ServiceName);
            WaitForServiceDeleted(TimeSpan.FromSeconds(15));
        }
    }

    // The SCM's default preshutdown window is far shorter than a firmware flash;
    // without this a reboot mid-flash kills the service while the device sits in its bootloader.
    private static void ConfigurePreshutdownTimeout()
    {
        var hScm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
        if (hScm == IntPtr.Zero)
        {
            Log($"WARN OpenSCManager failed ({Marshal.GetLastWin32Error()}); preshutdown timeout not set");
            return;
        }
        try
        {
            var hSvc = OpenService(hScm, ServiceName, SERVICE_CHANGE_CONFIG);
            if (hSvc == IntPtr.Zero)
            {
                Log($"WARN OpenService failed ({Marshal.GetLastWin32Error()}); preshutdown timeout not set");
                return;
            }
            try
            {
                var info = new SERVICE_PRESHUTDOWN_INFO { dwPreshutdownTimeout = (uint)HostShutdown.PreshutdownTimeout.TotalMilliseconds };
                if (ChangeServiceConfig2(hSvc, SERVICE_CONFIG_PRESHUTDOWN_INFO, ref info))
                {
                    Log($"set preshutdown timeout to {info.dwPreshutdownTimeout} ms");
                }
                else
                {
                    Log($"WARN setting preshutdown timeout failed ({Marshal.GetLastWin32Error()})");
                }
            }
            finally
            {
                CloseServiceHandle(hSvc);
            }
        }
        finally
        {
            CloseServiceHandle(hScm);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_PRESHUTDOWN_INFO
    {
        public uint dwPreshutdownTimeout;
    }

    private const uint SERVICE_CHANGE_CONFIG = 0x0002;
    private const uint SERVICE_CONFIG_PRESHUTDOWN_INFO = 7;

    [DllImport("advapi32.dll", EntryPoint = "ChangeServiceConfig2W", SetLastError = true)]
    private static extern bool ChangeServiceConfig2(IntPtr hService, uint dwInfoLevel, ref SERVICE_PRESHUTDOWN_INFO lpInfo);

    private static void ExtendServiceDaclWithAuthUsersStart()
    {
        // Read the current DACL as SDDL, append an ACE granting Authenticated
        // Users SERVICE_QUERY_STATUS + SERVICE_START, write it back. Inheriting
        // the platform default keeps any future ACEs Windows adds in newer
        // releases.
        //
        // Goes through advapi32 rather than `sc.exe sdshow/sdset`: no child
        // process, so the descriptor never appears on a command line, and the
        // result is a Win32 error code instead of locale-sensitive stdout.
        // Scoped to DACL_SECURITY_INFORMATION, which leaves the SACL untouched
        // and so needs no SeSecurityPrivilege.
        var hScm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
        if (hScm == IntPtr.Zero)
        {
            Log($"WARN OpenSCManager failed ({Marshal.GetLastWin32Error()}); skipping DACL extension");
            return;
        }
        try
        {
            var hSvc = OpenService(hScm, ServiceName, READ_CONTROL | WRITE_DAC);
            if (hSvc == IntPtr.Zero)
            {
                Log($"WARN OpenService failed ({Marshal.GetLastWin32Error()}); skipping DACL extension");
                return;
            }
            try
            {
                var sddl = ReadServiceDaclSddl(hSvc);
                if (string.IsNullOrWhiteSpace(sddl))
                {
                    Log("WARN could not read service DACL; skipping DACL extension");
                    return;
                }
                var newSddl = ServiceDaclSddl.InsertAuthUsersStartAce(sddl);
                if (newSddl is null)
                {
                    Log("DACL already grants SERVICE_START to Authenticated Users");
                    return;
                }
                if (WriteServiceDaclSddl(hSvc, newSddl))
                {
                    Log("granted SERVICE_START to Authenticated Users");
                }
                else
                {
                    Log($"WARN setting service DACL failed ({Marshal.GetLastWin32Error()})");
                }
            }
            finally
            {
                CloseServiceHandle(hSvc);
            }
        }
        finally
        {
            CloseServiceHandle(hScm);
        }
    }

    // Two-call pattern: the sizing call passes a null buffer and is expected to
    // fail with ERROR_INSUFFICIENT_BUFFER while setting pcbBytesNeeded.
    private static string? ReadServiceDaclSddl(IntPtr hSvc)
    {
        if (QueryServiceObjectSecurity(hSvc, DACL_SECURITY_INFORMATION, null, 0, out var needed)
            || Marshal.GetLastWin32Error() != ERROR_INSUFFICIENT_BUFFER
            || needed == 0)
        {
            return null;
        }
        var buffer = new byte[needed];
        if (!QueryServiceObjectSecurity(hSvc, DACL_SECURITY_INFORMATION, buffer, needed, out _))
        {
            return null;
        }
        if (!ConvertSecurityDescriptorToStringSecurityDescriptorW(
                buffer, SDDL_REVISION_1, DACL_SECURITY_INFORMATION, out var sddlPtr, out _))
        {
            return null;
        }
        try
        {
            return Marshal.PtrToStringUni(sddlPtr);
        }
        finally
        {
            LocalFree(sddlPtr);
        }
    }

    private static bool WriteServiceDaclSddl(IntPtr hSvc, string sddl)
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
                sddl, SDDL_REVISION_1, out var sdPtr, out _))
        {
            return false;
        }
        try
        {
            return SetServiceObjectSecurity(hSvc, DACL_SECURITY_INFORMATION, sdPtr);
        }
        finally
        {
            LocalFree(sdPtr);
        }
    }

    private static void CreateStartMenuShortcut(string targetExe)
    {
        // A .lnk to Nexus.exe, not a .url to the dashboard URL: Windows Start
        // search only indexes .lnk shortcuts that point at an executable, so a
        // .url never surfaces when the user types "Nexus". Targeting the exe
        // with no args routes through WindowsLauncher.Run (start/recover the
        // service, then open the dashboard) - the same path as double-clicking
        // Nexus.exe.
        //
        // On a normal install the Inno [Icons] entry already wrote this same
        // {group}\Nexus.lnk natively, so this method's job there
        // is just the .url cleanup below. The IShellLink write runs only when
        // the .lnk is absent - i.e. a bare-EXE self-install
        // (WindowsLauncher.NotInstalled -> RunInstall), where Inno never runs.
        var startMenu = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu);
        var dir = Path.Combine(startMenu, "Programs", "Nexus");
        Directory.CreateDirectory(dir);

        // Remove the pre-3.x dashboard .url shortcuts (this method's and Inno's)
        // so an upgrade doesn't leave a stale, unsearchable duplicate.
        foreach (var stale in Directory.GetFiles(dir, "*.url"))
        {
            try { File.Delete(stale); } catch { /* best-effort */ }
        }

        var lnk = Path.Combine(dir, "Nexus.lnk");
        if (File.Exists(lnk)) return; // Inno already wrote it; nothing to do but the .url cleanup above.

        var workingDir = Path.GetDirectoryName(targetExe) ?? string.Empty;
        if (!WindowsShellLink.Create(lnk, targetExe, workingDir, targetExe, 0, "Open the Nexus dashboard"))
        {
            Log("WARN Start Menu .lnk creation failed");
        }
    }

    private static void DeleteShortcut(string installDir)
    {
        var startMenu = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu);
        var dir = Path.Combine(startMenu, "Programs", "Nexus");
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(dir.Replace(source, target));
        }
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            // Skip our own .git, obj, bin if present.
            if (file.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}", StringComparison.Ordinal)) continue;
            File.Copy(file, file.Replace(source, target), overwrite: true);
        }
    }

    // SERVICE_STATUS_PROCESS.dwCurrentState values (locale-neutral numeric codes from QueryServiceStatusEx).
    private const uint SERVICE_STOPPED = 1;
    private const uint SERVICE_STOP_PENDING = 3;
    private const uint SERVICE_RUNNING = 4;

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const int SC_STATUS_PROCESS_INFO = 0;

    private const uint READ_CONTROL = 0x00020000;
    private const uint WRITE_DAC = 0x00040000;
    private const uint DACL_SECURITY_INFORMATION = 0x00000004;
    private const uint SDDL_REVISION_1 = 1;
    private const int ERROR_INSUFFICIENT_BUFFER = 122;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManager(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenService(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    // InfoLevel 0 = SC_STATUS_PROCESS_INFO; returns SERVICE_STATUS_PROCESS.
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr hService, int InfoLevel,
        out SERVICE_STATUS_PROCESS lpBuffer, uint cbBufSize, out uint pcbBytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    // lpSecurityDescriptor is null on the sizing call, so the parameter is
    // declared nullable rather than as a non-null byte[].
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceObjectSecurity(IntPtr hService, uint dwSecurityInformation,
        byte[]? lpSecurityDescriptor, uint cbBufSize, out uint pcbBytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceObjectSecurity(IntPtr hService, uint dwSecurityInformation,
        IntPtr lpSecurityDescriptor);

    // advapi32 exports only the A/W-suffixed forms of both converters, so the
    // entry point is spelled out rather than left to CharSet probing.
    [DllImport("advapi32.dll", EntryPoint = "ConvertSecurityDescriptorToStringSecurityDescriptorW",
        CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptorW(
        byte[] securityDescriptor, uint requestedStringSdRevision, uint securityInformation,
        out IntPtr stringSecurityDescriptor, out uint stringSecurityDescriptorLen);

    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW",
        CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor, uint stringSdRevision,
        out IntPtr securityDescriptor, out uint securityDescriptorSize);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    // sc.exe STATE output is locale-sensitive; QueryServiceStatusEx returns a
    // numeric dwCurrentState (1=STOPPED, 2=START_PENDING, 3=STOP_PENDING, 4=RUNNING).
    // Returns 0 when the service handle cannot be opened (not installed or access denied).
    internal static uint QueryCurrentServiceState(string serviceName)
    {
        var hScm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
        if (hScm == IntPtr.Zero)
        {
            return 0;
        }
        try
        {
            var hSvc = OpenService(hScm, serviceName, SERVICE_QUERY_STATUS);
            if (hSvc == IntPtr.Zero)
            {
                return 0;
            }
            try
            {
                return QueryServiceStatusEx(hSvc, SC_STATUS_PROCESS_INFO, out var status,
                    (uint)Marshal.SizeOf<SERVICE_STATUS_PROCESS>(), out _)
                    ? status.dwCurrentState
                    : 0u;
            }
            finally
            {
                CloseServiceHandle(hSvc);
            }
        }
        finally
        {
            CloseServiceHandle(hScm);
        }
    }

    // Returns the live PID of the Windows service from SCM (works for standard
    // non-admin interactive callers because SERVICE_QUERY_STATUS is granted to
    // Authenticated Users by default).
    internal static bool TryQueryServiceProcessId(string serviceName, out uint pid)
    {
        pid = 0;
        var hScm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
        if (hScm == IntPtr.Zero)
        {
            return false;
        }
        try
        {
            var hSvc = OpenService(hScm, serviceName, SERVICE_QUERY_STATUS);
            if (hSvc == IntPtr.Zero)
            {
                return false;
            }
            try
            {
                if (!QueryServiceStatusEx(hSvc, SC_STATUS_PROCESS_INFO, out var status,
                    (uint)Marshal.SizeOf<SERVICE_STATUS_PROCESS>(), out _))
                {
                    return false;
                }
                if (status.dwProcessId == 0)
                {
                    return false;
                }
                pid = status.dwProcessId;
                return true;
            }
            finally
            {
                CloseServiceHandle(hSvc);
            }
        }
        finally
        {
            CloseServiceHandle(hScm);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileEx(string lpExistingFileName, string? lpNewFileName, uint dwFlags);
    private const uint MOVEFILE_DELAY_UNTIL_REBOOT = 0x4;

    private static void TryDeleteOrScheduleOnReboot(string path)
    {
        if (!Directory.Exists(path)) return;
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // Files in use - schedule for delete on reboot.
            foreach (var f in Directory.GetFiles(path, "*", SearchOption.AllDirectories))
            {
                MoveFileEx(f, null, MOVEFILE_DELAY_UNTIL_REBOOT);
            }
            MoveFileEx(path, null, MOVEFILE_DELAY_UNTIL_REBOOT);
            Log($"locked files in {path} scheduled for delete on reboot");
        }
        catch (UnauthorizedAccessException)
        {
            // The uninstaller usually IS the Nexus.exe being deleted, so the
            // .exe holds its own write lock. Schedule everything for delete
            // on reboot - the next start will reclaim a clean dir.
            foreach (var f in Directory.GetFiles(path, "*", SearchOption.AllDirectories))
            {
                MoveFileEx(f, null, MOVEFILE_DELAY_UNTIL_REBOOT);
            }
            MoveFileEx(path, null, MOVEFILE_DELAY_UNTIL_REBOOT);
            Log($"{path} pending delete on reboot (uninstaller holds its own EXE lock)");
        }
    }

    private static bool WaitForPing(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(1) };
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var resp = http.GetAsync($"http://localhost:{DefaultPort}/ping").GetAwaiter().GetResult();
                if (resp.IsSuccessStatusCode) return true;
            }
            catch { }
            Thread.Sleep(500);
        }
        return false;
    }

    // The kill that follows a stop would cut a running firmware flash off, so the
    // flash is waited out before the stop. After the stop the service holds at
    // most the flash budget and then exits by itself, so the SCM state alone
    // decides when the kill fallback may run.
    private static void StopServiceKeepingFlash()
    {
        WaitForFlashToEnd();
        RunSc("stop", ServiceName);
        if (!ServiceStopWait.WaitUntilStopped(ServiceIsLive, HostShutdown.StopWaitBound, StopPollInterval))
        {
            Log("WARN service still live after the stop bound; killing");
        }
    }

    // The service listens on its default port: the installed service is always
    // registered with a bare --service argument, so no other port is possible.
    private const int ServicePort = 9400;
    private static readonly TimeSpan FlashProbeTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan FlashProbeInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StopPollInterval = TimeSpan.FromMilliseconds(500);

    // A stopped service has nothing to probe: a closed loopback port is not
    // refused at once on Windows, so the probe would cost its full timeout.
    private static bool ServiceIsLive()
    {
        var state = QueryCurrentServiceState(ServiceName);
        return state == SERVICE_RUNNING || state == SERVICE_STOP_PENDING;
    }

    private static FlashProbe ProbeFlash(System.Net.Http.HttpClient http)
    {
        try
        {
            var body = http.GetStringAsync($"http://127.0.0.1:{ServicePort}/service/flash-active").GetAwaiter().GetResult();
            return body.Contains("\"active\":true", StringComparison.Ordinal) ? FlashProbe.Active : FlashProbe.Idle;
        }
        catch
        {
            return FlashProbe.NoAnswer;
        }
    }

    // Polls the loopback flash flag while the service is running or stopping, until
    // it clears or the flash budget (wall clock) runs out; FlashProbeRule decides
    // how each answer is read.
    private static void WaitForFlashToEnd()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var http = new System.Net.Http.HttpClient { Timeout = FlashProbeTimeout };
        var sawActive = false;
        var logged = false;
        while (ServiceIsLive() && clock.Elapsed < HostShutdown.FlashWaitBudget)
        {
            if (!FlashProbeRule.KeepWaiting(ProbeFlash(http), ref sawActive))
            {
                return;
            }
            if (!logged)
            {
                Log("firmware flash active; waiting for it to finish before stopping the service");
                logged = true;
            }
            Thread.Sleep(FlashProbeInterval);
        }
        if (sawActive && clock.Elapsed >= HostShutdown.FlashWaitBudget)
        {
            Log("WARN firmware flash still active after the wait budget; continuing");
        }
    }

    private static void WaitForServiceDeleted(TimeSpan timeout)
    {
        // sc delete only MARKS the service for deletion; the SCM removes it once
        // the last open handle closes. A same-name sc create while it is still
        // marked fails with 1072. During an OTA upgrade the old service process
        // was just force-killed, so a handle lingers - poll until the query
        // reports it gone before recreating.
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (!RunScSilent("query", ServiceName)) return;
            Thread.Sleep(500);
        }
        Log("WARN service still present after delete; sc create may need retries");
    }

    private static bool RunSc(params string[] args)
    {
        var (code, _) = RunCli("sc.exe", args);
        return code == 0;
    }

    private static bool RunScSilent(params string[] args)
    {
        var (code, _) = RunCli("sc.exe", args, suppressOutput: true);
        return code == 0;
    }

    private static bool RunNetsh(params string[] args)
    {
        var (code, _) = RunCli("netsh.exe", args);
        return code == 0;
    }

    private const string FirewallRulesKey =
        @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";

    /// <summary>
    /// True when a firewall rule named <see cref="FirewallRuleName"/> exists.
    /// Reads the rule store directly rather than shelling out to
    /// `netsh advfirewall firewall show rule`, which spawns a process whose
    /// command line reads as firewall reconnaissance. Each value's data is a
    /// pipe-delimited rule string carrying a Name= field.
    /// A false negative only costs a duplicate allow rule, never connectivity.
    /// </summary>
    private static readonly object FirewallLock = new();

    private static List<string>? ReadFirewallRuleValues(Action<string>? log)
    {
        var rules = new List<string>();
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(FirewallRulesKey);
            if (key is null) return null;
            foreach (var name in key.GetValueNames())
            {
                if (key.GetValue(name) is string rule)
                    rules.Add(rule);
            }
            return rules;
        }
        catch (Exception ex)
        {
            log?.Invoke($"WARN could not read firewall rule store: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Upgrades an existing install's firewall rules in place when they do not
    /// match <paramref name="allowPublicLocalSubnet"/>. Reads the registry store
    /// directly so normal boots where the rules already match spawn zero
    /// <c>netsh.exe</c> processes.
    /// </summary>
    public static bool RepairFirewallRuleIfNeeded(
        bool allowPublicLocalSubnet,
        string? exePath = null,
        Action<string>? log = null)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        lock (FirewallLock)
        {
            var rules = ReadFirewallRuleValues(log);
            if (rules is null
                || !(Nexus.Service.Security.FirewallRulePolicy.NeedsRepair(rules, allowPublicLocalSubnet)
                    || Nexus.Service.Security.FirewallRulePolicy.NeedsGoveeRepair(rules, allowPublicLocalSubnet)))
            {
                return false;
            }

            log?.Invoke(allowPublicLocalSubnet
                ? "repairing firewall rules: Private+Domain unrestricted, Public scoped to LocalSubnet"
                : "repairing firewall rules: Private+Domain unrestricted, Public blocked");
            return ApplyPublicNetworkSettingLocked(allowPublicLocalSubnet, exePath, rules, log);
        }
    }

    /// <summary>
    /// Immediately updates the Windows Firewall rules to match the user's
    /// Public-network toggle without requiring a reinstall. Private and Domain
    /// stay untouched when already compliant; Public is either scoped to
    /// <c>LocalSubnet</c> on <see cref="PublicFirewallRuleName"/> or removed
    /// completely. Fails closed if any <c>netsh</c> delete or add fails.
    /// </summary>
    public static bool ApplyPublicNetworkSetting(
        bool allowPublicLocalSubnet,
        string? exePath = null,
        Action<string>? log = null)
    {
        if (!OperatingSystem.IsWindows())
            return true;

        lock (FirewallLock)
        {
            var rules = ReadFirewallRuleValues(log);
            return ApplyPublicNetworkSettingLocked(allowPublicLocalSubnet, exePath, rules, log);
        }
    }

    private static bool ApplyPublicNetworkSettingLocked(
        bool allowPublicLocalSubnet,
        string? exePath,
        List<string>? existingRules,
        Action<string>? log)
    {
        var program = string.IsNullOrWhiteSpace(exePath) ? Environment.ProcessPath : exePath;
        if (string.IsNullOrWhiteSpace(program))
            return false;

        // Only recreate the private,domain rules when missing or non-compliant so
        // toggling Public never disturbs a healthy one.
        var needsMain = existingRules is null
            || Nexus.Service.Security.FirewallRulePolicy.NeedsMainRuleRepair(existingRules);
        var needsGovee = existingRules is null
            || Nexus.Service.Security.FirewallRulePolicy.NeedsGoveeMainRuleRepair(existingRules);

        // The private,domain TCP rule is replaced first and on its own: a later
        // failed delete must never leave it gone, because repair skips a host
        // with no NexusService rule.
        if (needsMain)
        {
            if (FirewallRuleExists(FirewallRuleName)
                && !RunNetsh("advfirewall", "firewall", "delete", "rule", $"name={FirewallRuleName}", "dir=in"))
            {
                log?.Invoke("WARN failed to delete legacy NexusService firewall rule");
                return false;
            }
            if (!RunNetsh("advfirewall", "firewall", "add", "rule",
                $"name={FirewallRuleName}",
                "dir=in", "action=allow",
                $"program={program}",
                "protocol=TCP",
                $"localport={DefaultPort},{DefaultHttpsPort},{DefaultMcpPort}",
                $"profile={FirewallProfiles}"))
            {
                log?.Invoke("WARN failed to add Private+Domain NexusService firewall rule");
                return false;
            }
        }

        // Every rule that can cover Public is deleted before any add, so a failed
        // add can never leave a Public rule open after the toggle went off.
        var deletes = new List<(string Name, bool Needed, string Label)>
        {
            (PublicFirewallRuleName, true, "NexusServicePublic"),
            (GoveeFirewallRuleName, needsGovee, "NexusGoveeLan"),
            (GoveePublicFirewallRuleName, true, "NexusGoveeLanPublic"),
            (LegacyGoveeFirewallRuleName, true, "legacy Nexus Govee LAN"),
        };
        foreach (var (name, needed, label) in deletes)
        {
            if (needed && FirewallRuleExists(name)
                && !RunNetsh("advfirewall", "firewall", "delete", "rule", $"name={name}", "dir=in"))
            {
                log?.Invoke($"WARN failed to delete {label} firewall rule");
                return false;
            }
        }

        if (allowPublicLocalSubnet
            && !RunNetsh("advfirewall", "firewall", "add", "rule",
                $"name={PublicFirewallRuleName}",
                "dir=in", "action=allow",
                $"program={program}",
                "protocol=TCP",
                $"localport={DefaultPort},{DefaultHttpsPort},{DefaultMcpPort}",
                $"profile={Nexus.Service.Security.FirewallRulePolicy.PublicProfile}",
                $"remoteip={Nexus.Service.Security.FirewallRulePolicy.PublicRemoteIp}"))
        {
            log?.Invoke("WARN failed to add LocalSubnet NexusServicePublic firewall rule");
            return false;
        }

        // Govee adds are best-effort: the TCP rules already match the setting, and the next startup repair retries.
        if (needsGovee && !AddGoveeLanRule(GoveeFirewallRuleName, program, FirewallProfiles))
        {
            log?.Invoke("WARN failed to add NexusGoveeLan firewall rule");
        }
        if (allowPublicLocalSubnet
            && !AddGoveeLanRule(GoveePublicFirewallRuleName, program,
                Nexus.Service.Security.FirewallRulePolicy.PublicProfile))
        {
            log?.Invoke("WARN failed to add NexusGoveeLanPublic firewall rule");
        }

        return true;
    }

    private static bool AddGoveeLanRule(string ruleName, string program, string profile) =>
        RunNetsh("advfirewall", "firewall", "add", "rule",
            $"name={ruleName}",
            "dir=in", "action=allow",
            $"program={program}",
            "protocol=UDP",
            $"localport={Nexus.Service.Lighting.Smart.Drivers.Govee.GoveeLanClient.DefaultListenPort}",
            $"profile={profile}",
            $"remoteip={Nexus.Service.Security.FirewallRulePolicy.PublicRemoteIp}");

    private static bool ReadAllowPublicNetworkSetting()
    {
        try
        {
            var path = Path.Combine(NexusDataPaths.NexusRoot(), "settings.json");
            if (!File.Exists(path))
                return true;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            if (TryGetPropertyIgnoreCase(doc.RootElement, "auth", out var auth)
                && TryGetPropertyIgnoreCase(auth, "allowPublicNetworkLocalSubnet", out var val)
                && val.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
            {
                return val.GetBoolean();
            }
        }
        catch
        {
            // Default ON if settings cannot be read during install.
        }
        return true;
    }

    private static bool TryGetPropertyIgnoreCase(
        System.Text.Json.JsonElement obj,
        string propertyName,
        out System.Text.Json.JsonElement value)
    {
        if (obj.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (prop.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static bool FirewallRuleExists(string ruleName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(FirewallRulesKey);
            if (key is null) return false;
            foreach (var name in key.GetValueNames())
            {
                if (key.GetValue(name) is string rule &&
                    Nexus.Service.Security.FirewallRulePolicy.IsNexusRule(rule, ruleName))
                {
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            Log($"WARN could not read firewall rule store: {ex.Message}");
        }
        return false;
    }

    private static bool KillSiblingProcesses(string imageName, IReadOnlyCollection<string?>? ownExes = null)
    {
        // In-process rather than taskkill /T: /T also descends into the
        // matched process's tree, which could include us transitively.
        // ownExes spares another product's exe of the same name.
        var self = Process.GetCurrentProcess().Id;
        var nameNoExt = imageName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? imageName[..^4]
            : imageName;
        var killedAny = false;
        try
        {
            foreach (var p in Process.GetProcessesByName(nameNoExt))
            {
                try
                {
                    if (p.Id == self) continue;
                    if (ownExes is not null && OwnNexusExe.IsForeignProcess(p.Id, ownExes))
                    {
                        Log($"leaving pid {p.Id} running: {OwnNexusExe.ImagePath(p.Id)} is not this install");
                        continue;
                    }
                    p.Kill(entireProcessTree: true);
                    killedAny = true;
                }
                catch { /* race: process exited, or access denied */ }
                finally { p.Dispose(); }
            }
        }
        catch { /* best-effort */ }
        return killedAny;
    }

    private static (int Code, string Output) RunCli(string exe, string[] args, bool suppressOutput = false)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // Pass each arg as a single token; sc.exe is picky about its tokenization.
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        if (!p.WaitForExit(15000))
        {
            try { p.Kill(entireProcessTree: true); } catch { /* best-effort */ }
            if (!suppressOutput)
                Log($"{Path.GetFileNameWithoutExtension(exe)} {string.Join(' ', args)} -> timeout");
            return (-1, stdout + stderr);
        }
        if (!suppressOutput)
        {
            Log($"{Path.GetFileNameWithoutExtension(exe)} {string.Join(' ', args)} -> {p.ExitCode}");
            if (!string.IsNullOrWhiteSpace(stderr)) Console.Error.WriteLine(stderr.TrimEnd());
        }
        return (p.ExitCode, stdout + stderr);
    }

    private static void Log(string msg) => Console.WriteLine($"[install] {msg}");
}
#endif
