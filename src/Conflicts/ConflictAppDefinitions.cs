using System;
using System.Collections.Generic;
using Nexus.Service.Devices.Handlers;

namespace Nexus.Service.Conflicts;

/// <summary>
/// One verified way a conflicting app launches at boot, as the "Disable auto
/// start" action acts on it. Only added for a mechanism confirmed on a real
/// install and observed gone across a reboot - see <see cref="ConflictAutostart"/>.
/// </summary>
public sealed class ConflictAutostartTarget
{
    /// <summary>"runKeyMachine", "runKeyUser", "service" or "scheduledTask".</summary>
    public string Kind { get; init; } = "";

    /// <summary>Service name, for the "service" kind. Unused by the Run kinds, which match on the executable instead.</summary>
    public string Name { get; init; } = "";

    /// <summary>File names (with extension) a Run value must launch to count as this app's. Run kinds only.</summary>
    public string[] ExeNames { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Optional second gate: a path under the console user's Roaming AppData to
    /// the vendor's own settings file. An entry only counts as live when the
    /// vendor also says it will start, and an unreadable file counts as "will
    /// not start" so nothing is offered on a guess.
    /// </summary>
    public string VendorConfigAppDataPath { get; init; } = "";

    /// <summary>Name of the <c>&lt;value name="..."&gt;</c> element in that file whose text must be "true". Requires VendorConfigAppDataPath.</summary>
    public string VendorConfigXmlValue { get; init; } = "";

}

/// <summary>
/// Static catalog of third-party apps that compete with Nexus for hardware
/// control (RGB lighting, fan speeds, peripheral firmware, GPU overlays).
/// The ConflictWatcher scans running processes and surfaces any match in
/// the sidebar warning.
///
/// The watcher dedupes by Id. ProcessNames use the OS-level
/// <see cref="System.Diagnostics.Process.ProcessName"/> convention: no .exe
/// suffix on Windows, just the executable basename. Comparisons are
/// case-insensitive.
/// </summary>
public sealed class ConflictAppDefinition
{
    /// <summary>Stable identifier surfaced over the wire (kebab-case).</summary>
    public string Id { get; init; } = "";

    /// <summary>Human-readable name shown in the warning UI.</summary>
    public string DisplayName { get; init; } = "";

    /// <summary>One of "lighting", "cooling", "peripherals", "monitoring" - drives the UI hint.</summary>
    public string Category { get; init; } = "";

    /// <summary>Handler ids for the specific device(s) this app drives when its overlap with Nexus is only those devices (not a whole pillar or OpenRGB vendor). When non-empty, the app is reported while one of them is present, and ended automatically only while Nexus Control is also on for it.</summary>
    public string[] Handlers { get; init; } = Array.Empty<string>();

    /// <summary>Handler ids that carry <see cref="AlsoCategory"/> for this app. When non-empty, the app competes on that secondary pillar only while Nexus Control is on for one of them and its device is present; empty means the overlap is pillar-level (motherboard fans, generic RGB).</summary>
    public string[] AlsoHandlers { get; init; } = Array.Empty<string>();

    /// <summary>A second pillar category ("lighting" or "cooling") the app also controls, when <see cref="Category"/> names only one. Empty for single-purpose apps.</summary>
    public string AlsoCategory { get; init; } = "";

    /// <summary>Handler ids of displays or LCDs this app also drives. While Nexus Control is on for one of them and that device is present, the app competes whatever the Lighting and Cooling pillars say.</summary>
    public string[] DisplayHandlers { get; init; } = Array.Empty<string>();

    /// <summary>Process names to match against <c>Process.GetProcesses().ProcessName</c>.</summary>
    public string[] ProcessNames { get; init; } = Array.Empty<string>();

    /// <summary>Background-service process names that hold hardware with no window app running. When only one of these matches, the app is flagged only while Nexus drives one of its competing handlers, never globally.</summary>
    public string[] ServiceProcessNames { get; init; } = Array.Empty<string>();

    /// <summary>Substrings (case-insensitive) one of which the process's exe identity must contain for a name hit to count: the Authenticode signer subject, or the file's company name when unsigned. Empty keeps the name-only match. See <see cref="ConflictSignerGate"/>.</summary>
    public string[] Signers { get; init; } = Array.Empty<string>();

    /// <summary>Process names that count as the app running, so Nexus backs off, but are never ended: an installer whose interruption leaves the app half installed. Apart from <see cref="ProcessNames"/> because every end path walks that list.</summary>
    public string[] BackOffOnlyProcessNames { get; init; } = Array.Empty<string>();

    /// <summary>Process names whose top-level windows are sent the session-end messages before this app is hard-killed; the app closes itself and hands the hardware back. Empty means a hard kill straight away.</summary>
    public string[] GracefulProcessNames { get; init; } = Array.Empty<string>();

    /// <summary>Windows service names to stop, in order, when ending this app - for apps whose background service holds the hardware. Empty for most.</summary>
    public string[] WindowsServiceNames { get; init; } = Array.Empty<string>();

    /// <summary>OpenRGB vendor strings (substring, case-insensitive) whose devices this app drives. Empty for apps that map to no OpenRGB device.</summary>
    public string[] Vendors { get; init; } = Array.Empty<string>();

    /// <summary>True for universal RGB apps that drive every OpenRGB device regardless of vendor.</summary>
    public bool ClaimsAllRgb { get; init; }

    /// <summary>Verified boot-launch mechanisms. Empty - the default for most of the catalog - means the UI offers no "Disable auto start" action for this app at all.</summary>
    public IReadOnlyList<ConflictAutostartTarget> Autostart { get; init; } = Array.Empty<ConflictAutostartTarget>();

    /// <summary>Starts on the whitelist (<c>Ui.ConflictAutoKillExclusions</c>): an app that drives neither lighting nor cooling, or a device app whose device starts with Nexus Control off. Everything else is ended by default.</summary>
    public bool DefaultWhitelisted { get; init; }

    /// <summary>Ended at every service start and launch window whatever the whitelist, the startup switch or onboarding say: Nexus 3 never runs alongside it.</summary>
    public bool AlwaysEnded { get; init; }

    /// <summary>An OS setting rather than a process: detected by reading it, "ended" by turning it off, and it has no process or service names.</summary>
    public bool IsSetting { get; init; }

    /// <summary>True for apps that touch the motherboard or DRAM SMBus (RGB or sensor polling) and must be hard-killed under the shared SMBus mutex.</summary>
    public bool UsesSmbus { get; init; }
}

public static class ConflictAppCatalog
{
    /// <summary>
    /// Apps that contend with Nexus for hardware control when run alongside it.
    /// ProcessNames are the Windows
    /// <see cref="System.Diagnostics.Process.ProcessName"/> form (basename
    /// without the .exe extension).
    /// </summary>
    public static readonly IReadOnlyList<ConflictAppDefinition> All = new ConflictAppDefinition[]
    {
        // ── HYTE Nexus 2 (legacy) ──────────────────────────────────────────
        new()
        {
            Id = "hyte-nexus-2",
            UsesSmbus = true,
            AlwaysEnded = true,
            ClaimsAllRgb = true,
            DisplayName = "HYTE Nexus 2",
            Category = "lighting",
            ProcessNames = new[] { "HYTE Nexus", "HYTE.Nexus.Service" },
            // Nexus 2 arms itself with an at-logon scheduled task, not a Run
            // value - which is why a Run-key sweep finds nothing while the app
            // starts every logon. Same task the Nexus 2 migration path deletes
            // (Nexus2Detector.DisableAutostart), so both surfaces agree.
            Autostart = new ConflictAutostartTarget[]
            {
                new() { Kind = ConflictAutostart.KindScheduledTask, Name = "HYTE Nexus" },
            },
            // HYTEIO is the HYTE kernel IO driver the service holds hardware
            // through; it survives an uninstall, so it must be stopped
            // alongside the two processes for the conflict to fully clear.
            WindowsServiceNames = new[] { "HYTEIO" },
        },

        // ── Windows itself ─────────────────────────────────────────────────
        // Detected from the setting plus a present LampArray, not from a
        // process. Category lighting: it competes only while Lighting is on.
        new()
        {
            Id = WindowsDynamicLighting.ConflictId,
            IsSetting = true,
            DisplayName = "Windows Dynamic Lighting",
            Category = "lighting",
        },

        // ── NZXT ────────────────────────────────────────────────────────────
        new()
        {
            Id = "nzxt-cam",
            UsesSmbus = true,
            DefaultWhitelisted = true,
            Vendors = new[] { "NZXT" },
            DisplayName = "NZXT CAM",
            Category = "lighting",
            AlsoCategory = "cooling",
            AlsoHandlers = new[] { "nzxt-kraken", "nzxt-fan-controller" },
            DisplayHandlers = new[] { "nzxt-kraken" },
            ProcessNames = new[] { "NZXT CAM", "CAM", "NZXT CAM Beta", "NZXT CAM Service", "NZXTCAM" },
            Signers = new[] { "NZXT" },
            // Stopped alongside the processes on End task. CAMService is NZXT's
            // own; Windows' unrelated "camsvc" (svchost -k osprivacy) must never
            // appear here.
            WindowsServiceNames = new[] { "CAMService" },
            // Two mechanisms. The Automatic CAMService is CAM's background half;
            // the per-user Run value ("NZXT.CAM" -> NZXT CAM.exe --startup) is
            // what brings the UI up, and CAM writes it for itself once run, so a
            // box can gain it at any time. Listing only the service read a box
            // carrying the Run value as "nothing armed".
            Autostart = new ConflictAutostartTarget[]
            {
                new() { Kind = ConflictAutostart.KindService, Name = "CAMService" },
                new() { Kind = ConflictAutostart.KindRunKeyUser, ExeNames = new[] { "NZXT CAM.exe" } },
            },
        },
        new()
        {
            Id = "nzxt-kraken",
            DisplayName = "NZXT Kraken",
            Category = "cooling",
            AlsoCategory = "lighting",
            Handlers = new[] { "nzxt-kraken" },
            DisplayHandlers = new[] { "nzxt-kraken" },
            ProcessNames = new[] { "NZXT Kraken" },
        },

        // ── SignalRGB / OpenRGB ────────────────────────────────────────────
        new()
        {
            Id = "signalrgb",
            UsesSmbus = true,
            ClaimsAllRgb = true,
            DisplayName = "SignalRGB",
            Category = "lighting",
            ProcessNames = new[] { "SignalRgb", "SignalRgbLauncher", "SignalRgbService", "SignalRgb.Service" },
            // Stopped alongside the processes on End task; it restarts them.
            WindowsServiceNames = new[] { "SignalRgb.Service" },
            // Two mechanisms, and which one a box carries varies: the Y70 runs
            // the Automatic service with no Run value anywhere, while T1 has the
            // service Manual and a per-user Run value ("SignalRgb" ->
            // SignalRgbLauncher.exe --silent) that the app re-registers for
            // itself when launched. Listing only the service read T1 as "nothing
            // armed" while SignalRGB started every boot, so both are listed and
            // whichever is live gets reported.
            Autostart = new ConflictAutostartTarget[]
            {
                new() { Kind = ConflictAutostart.KindService, Name = "SignalRgb.Service" },
                new() { Kind = ConflictAutostart.KindRunKeyUser, ExeNames = new[] { "SignalRgbLauncher.exe", "SignalRgb.exe" } },
            },
        },
        new()
        {
            Id = "openrgb",
            UsesSmbus = true,
            ClaimsAllRgb = true,
            DisplayName = "OpenRGB",
            Category = "lighting",
            // Nexus bundles its own headless OpenRGB subprocess (see nexus-rgb). A
            // user-launched OpenRGB.exe with its own GUI will conflict, but our
            // bundled child process runs from inside our install dir, so the
            // watcher filters it out at scan time (see ConflictWatcher).
            ProcessNames = new[] { "OpenRGB" },
        },

        // ── ASUS ───────────────────────────────────────────────────────────
        new()
        {
            Id = "asus-ai-suite-3",
            UsesSmbus = true,
            DisplayName = "ASUS AI Suite 3",
            Category = "cooling",
            // AISuite3 = real binary. AlSuite3 is a propagated typo from the
            // upstream Nexus registry kept as a defensive alias.
            ProcessNames = new[] { "AISuite3", "AlSuite3" },
        },
        new()
        {
            Id = "armoury-crate",
            UsesSmbus = true,
            Vendors = new[] { "ASUS" },
            DisplayName = "ASUS Armoury Crate",
            Category = "lighting",
            DisplayHandlers = new[] { "asus-ryujin-lcd", "asus-ryujin-extreme", "asus-slc4-lcd" },
            AlsoCategory = "cooling",
            ProcessNames = new[] { "ArmouryCrate", "ArmouryCrate.Service", "ArmouryCrate.UserSessionHelper", "ArmourySocketServer", "Armoury Crate" },
        },
        new()
        {
            Id = "asus-lighting-service",
            UsesSmbus = true,
            Vendors = new[] { "ASUS" },
            DisplayName = "ASUS Lighting Service",
            Category = "lighting",
            ProcessNames = new[] { "LightingService" },
        },
        new()
        {
            Id = "aura-sync",
            UsesSmbus = true,
            Vendors = new[] { "ASUS" },
            DisplayName = "ASUS Aura Sync",
            Category = "lighting",
            ProcessNames = new[] { "AuraSync", "AsusAura" },
        },
        new()
        {
            Id = "asus-fan-xpert",
            UsesSmbus = true,
            DisplayName = "ASUS Fan Xpert",
            Category = "cooling",
            ProcessNames = new[] { "FanXpert" },
        },

        // ── ASRock ─────────────────────────────────────────────────────────
        new()
        {
            Id = "asrock-rgb-sync",
            UsesSmbus = true,
            Vendors = new[] { "ASRock" },
            DisplayName = "ASRock RGB Sync",
            Category = "lighting",
            ProcessNames = new[] { "ASRRGBLED" },
        },
        new()
        {
            Id = "asrock-polychrome",
            UsesSmbus = true,
            Vendors = new[] { "ASRock" },
            DisplayName = "ASRock Polychrome RGB",
            Category = "lighting",
            ProcessNames = new[] { "AsrPolychromeRGB" },
        },

        // ── MSI ────────────────────────────────────────────────────────────
        new()
        {
            Id = "msi-afterburner",
            DisplayName = "MSI Afterburner",
            Category = "monitoring",
            ProcessNames = new[] { "MSIAfterburner" },
            Signers = new[] { "Micro-Star" },
        },
        new()
        {
            Id = "msi-mystic-light",
            UsesSmbus = true,
            Vendors = new[] { "MSI" },
            DisplayName = "MSI Mystic Light",
            Category = "lighting",
            ProcessNames = new[] { "Mystic_Light", "MysticLight", "MysticLight_x64" },
        },
        new()
        {
            Id = "msi-center",
            UsesSmbus = true,
            Vendors = new[] { "MSI" },
            DisplayName = "MSI Center",
            Category = "lighting",
            AlsoCategory = "cooling",
            ProcessNames = new[] { "MSI.CentralServer", "MSI Center" },
        },
        new()
        {
            Id = "msi-control-center",
            UsesSmbus = true,
            DisplayName = "MSI Control Center",
            Category = "monitoring",
            ProcessNames = new[] { "ControlCenter" },
            Signers = new[] { "Micro-Star" },
        },
        new()
        {
            Id = "msi-led-keeper",
            UsesSmbus = true,
            Vendors = new[] { "MSI" },
            DisplayName = "MSI LED Keeper",
            Category = "lighting",
            ProcessNames = new[] { "LedKeeper", "LEDKeeper2" },
        },
        new()
        {
            Id = "msi-companion",
            DefaultWhitelisted = true,
            DisplayName = "MSI Companion",
            Category = "monitoring",
            ProcessNames = new[] { "MSI_Companion_Service" },
        },
        new()
        {
            Id = "msi-game-bar-tool",
            DefaultWhitelisted = true,
            DisplayName = "MSI Game Bar Tool",
            Category = "monitoring",
            ProcessNames = new[] { "MSI_GamebarTool" },
        },
        new()
        {
            Id = "msi-super-charger",
            DefaultWhitelisted = true,
            DisplayName = "MSI Super Charger",
            Category = "monitoring",
            ProcessNames = new[] { "MSI_Super_Charger_Service" },
        },

        // ── Gigabyte ───────────────────────────────────────────────────────
        new()
        {
            Id = "gigabyte-rgb-fusion",
            UsesSmbus = true,
            Vendors = new[] { "Gigabyte" },
            DisplayName = "Gigabyte RGB Fusion",
            Category = "lighting",
            ProcessNames = new[] { "RGBFusion", "RGBFusion2.0", "RGB Fusion" },
        },
        new()
        {
            // Id keeps its old MSI name: Ui.ConflictAutoKillExclusions persists it.
            Id = "msi-gaming-center",
            UsesSmbus = true,
            Vendors = new[] { "Gigabyte" },
            DisplayName = "GIGABYTE Control Center",
            Category = "lighting",
            AlsoCategory = "cooling",
            ProcessNames = new[] { "GCC" },
        },
        new()
        {
            Id = "gigabyte-aorus",
            UsesSmbus = true,
            DisplayName = "Gigabyte AORUS Engine",
            Category = "monitoring",
            ProcessNames = new[] { "AORUS" },
        },
        new()
        {
            Id = "gigabyte-smart-fan",
            UsesSmbus = true,
            DisplayName = "Gigabyte Smart Fan",
            Category = "cooling",
            ProcessNames = new[] { "SmartFan" },
        },

        // ── Corsair ────────────────────────────────────────────────────────
        new()
        {
            Id = "icue",
            UsesSmbus = true,
            DefaultWhitelisted = true,
            Vendors = new[] { "Corsair" },
            DisplayName = "Corsair iCUE",
            Category = "lighting",
            AlsoCategory = "cooling",
            AlsoHandlers = new[] { "corsair" },
            DisplayHandlers = new[] { "corsair-xc7-lcd", "corsair-capellix-lcd", "corsair-nautilus-lcd", "corsair-link-lcd" },
            ProcessNames = new[]
            {
                "iCUE", "iCUE Launcher", "iCUELauncher", "iCUEDevicePluginHost",
                "Corsair.Service", "Corsair.Service.CpuldRemote64", "Corsair.Service.DisplayAdapter",
                "CorsairDeviceControlService", "CueLLAccessService", "CorsairService",
            },
            Signers = new[] { "Corsair" },
            GracefulProcessNames = new[] { "iCUE" },
            BackOffOnlyProcessNames = new[] { "Install iCUE", "icue-uninstaller" },
            WindowsServiceNames = new[] { "CorsairDeviceListerService" },
            // The Run value alone is NOT evidence iCUE starts: "iCUE Launcher.exe
            // --autorun" runs either way and then honours iCUE's own setting.
            // Two boxes carrying an identical enabled Run value differed only in
            // config.cuecfg's StartOnStartup, and only the true one came up after
            // a reboot - hence the vendor flag as a second gate.
            Autostart = new ConflictAutostartTarget[]
            {
                new()
                {
                    Kind = ConflictAutostart.KindRunKeyMachine,
                    ExeNames = new[] { "iCUE Launcher.exe", "iCUE.exe" },
                    VendorConfigAppDataPath = @"Corsair\CUE5\config.cuecfg",
                    VendorConfigXmlValue = "StartOnStartup",
                },
                new() { Kind = ConflictAutostart.KindService, Name = "CorsairDeviceListerService" },
            },
        },
        new()
        {
            Id = "corsair-link4",
            UsesSmbus = true,
            DisplayName = "Corsair Link 4",
            Category = "cooling",
            ProcessNames = new[] { "CorsairLink4" },
        },

        // ── Razer ──────────────────────────────────────────────────────────
        new()
        {
            Id = "razer-synapse",
            Vendors = new[] { "Razer" },
            DisplayName = "Razer Synapse",
            Category = "peripherals",
            // RazerAppEngine is Synapse 4's only process - a 4.x install carries
            // none of the Synapse 3 names, so without it Synapse 4 is invisible
            // to the watcher.
            ProcessNames = new[] { "RazerAppEngine", "Razer Synapse 3", "RzSynapse", "Razer Synapse Service", "RazerCentralService", "Razer Central" },
            Signers = new[] { "Razer" },
            // Synapse 4 autostarts from a per-user Run value ("RazerAppEngine"
            // -> RazerAppEngine.exe --autoStart=1), read out of the console
            // user's hive from the LocalSystem service.
            Autostart = new ConflictAutostartTarget[]
            {
                new() { Kind = ConflictAutostart.KindRunKeyUser, ExeNames = new[] { "RazerAppEngine.exe" } },
            },
        },
        new()
        {
            Id = "razer-chroma-sdk",
            Vendors = new[] { "Razer" },
            DisplayName = "Razer Chroma SDK",
            Category = "lighting",
            ProcessNames = new[] { "Razer Chroma SDK Service" },
        },

        // ── Logitech ───────────────────────────────────────────────────────
        new()
        {
            Id = "logitech-ghub",
            Vendors = new[] { "Logitech" },
            DisplayName = "Logitech G HUB",
            Category = "peripherals",
            ProcessNames = new[] { "lghub", "lghub_agent", "lghub_system_tray", "logi_overlay" },
        },

        // ── Lian Li ────────────────────────────────────────────────────────
        new()
        {
            Id = "lian-li-l-connect",
            DefaultWhitelisted = true,
            Vendors = new[] { "Lian Li" },
            DisplayName = "Lian Li L-Connect",
            Category = "lighting",
            AlsoCategory = "cooling",
            AlsoHandlers = new[] { "lianli", "lianli2", "lianli3", "lianli4", "lianli-tl", "lianli-wireless", "lianli-flex", "lianli-aio", "lianli-hydroshift2", "lianli-hydroshift2-curve" },
            DisplayHandlers = new[] { "lianli-hydroshift-lcd", "lianli-galahad2-lcd", "lianli-screen88", "lianli-screen92", "lianli-hydroshift2", "lianli-hydroshift2-curve", "lianli-tl-lcd", "lianli-wireless", "lianli-flex" },
            ProcessNames = new[] { "L-Connect 3", "L-Connect", "LConnect3", "LConnect" },
            // The SYSTEM services hold USB/WinUSB handles with no L-Connect window running;
            // flagged only while Nexus actually drives a competing Lian Li device.
            ServiceProcessNames = new[] { "L-Connect-Service", "L-Connect-Service-Watcher" },
            // Watcher first so it cannot restart the main service.
            WindowsServiceNames = new[] { "LConnectServiceWatcher", "LConnectService" },
        },

        // ── Asiahorse ──────────────────────────────────────────────────────
        new()
        {
            // The vendor app holds the controller's HID handle and resets a device it does not know.
            Id = "asiahorse-umbra",
            Vendors = new[] { "Asiahorse" },
            DisplayName = "AsiaHorse UMBRA",
            Category = "lighting",
            AlsoCategory = "cooling",
            Handlers = new[] { "asiahorse-umbra" },
            ProcessNames = new[] { "Sync_light" },
        },

        // ── Tryx ───────────────────────────────────────────────────────────
        new()
        {
            // Tryx Panorama control app (Electron, C:\Program Files\KANALI);
            // claims the panel's USB handle Nexus drives directly.
            Id = "tryx-kanali",
            DefaultWhitelisted = true,
            DisplayName = "Tryx Kanali",
            Category = "cooling",
            Handlers = new[] { "tryx" },
            DisplayHandlers = new[] { "tryx" },
            ProcessNames = new[] { "Kanali" },
        },

        // ── ZMatrices ──────────────────────────────────────────────────────
        new()
        {
            // LCD app (Electron, C:\Program Files\ZMatrices); its sender process holds the
            // WinUSB handle of every ZMatrices glass Nexus drives directly.
            Id = "zmatrices",
            DefaultWhitelisted = true,
            DisplayName = "ZMatrices",
            Category = "cooling",
            Handlers = new[] { "zmatrices-lcd", "zmatrices-max-e87", "lmk100", "arc" },
            DisplayHandlers = new[] { "zmatrices-lcd", "zmatrices-max-e87", "lmk100", "arc" },
            ProcessNames = new[] { "ZMatrices", "zmUsbSendJpg" },
        },

        // ── DeepCool ───────────────────────────────────────────────────────
        new()
        {
            // DeepCool app (C:\DeepCool). Its deep_service helper
            // (resources\service\x64) keeps running after the app closes.
            Id = "deepcool",
            DefaultWhitelisted = true,
            DisplayName = "DeepCool",
            Category = "cooling",
            Handlers = new[] { "deepcool-mystique" },
            DisplayHandlers = new[] { "deepcool-mystique" },
            ProcessNames = new[] { "DeepCool", "deep_service" },
            // Unconfirmed as an SCM service; a missing one stops as NotFound and the process is still ended.
            WindowsServiceNames = new[] { "deep_service" },
        },

        // ── Elgato ─────────────────────────────────────────────────────────
        new()
        {
            // Elgato's own Stream Deck app can hold the same HID handle
            // concurrently as Nexus (see StreamDeckHandler.GetWarning), so
            // both apps painting the deck is a visual fight, not a
            // connection failure. Id references the same constant
            // StreamDeckRoutes surfaces as conflictAppId, so the two never
            // drift apart.
            Id = StreamDeckHandler.ElgatoConflictAppId,
            DefaultWhitelisted = true,
            Vendors = new[] { "Elgato" },
            DisplayName = "Elgato Stream Deck",
            Category = "peripherals",
            Handlers = new[] { StreamDeckHandler.HandlerId },
            // macOS runs it as "Stream Deck" (with a space).
            ProcessNames = new[] { "StreamDeck", "Stream Deck" },
            Signers = new[] { "Corsair", "Elgato" },
        },

        // ── Other peripheral / lighting vendors ────────────────────────────
        new()
        {
            Id = "glorious-core",
            Vendors = new[] { "Glorious" },
            DisplayName = "Glorious Core",
            Category = "peripherals",
            ProcessNames = new[] { "Glorious Core" },
        },
        new()
        {
            Id = "fnatic-op",
            DisplayName = "Fnatic OP",
            Category = "peripherals",
            ProcessNames = new[] { "Fnatic OP" },
        },
        new()
        {
            Id = "steelseries-engine",
            Vendors = new[] { "SteelSeries" },
            DisplayName = "SteelSeries Engine",
            Category = "peripherals",
            ProcessNames = new[] { "SteelSeriesEngine" },
        },
        new()
        {
            Id = "steelseries-gg",
            Vendors = new[] { "SteelSeries" },
            DisplayName = "SteelSeries GG",
            Category = "peripherals",
            ProcessNames = new[] { "SteelSeriesGG", "SteelSeriesGGClient" },
        },
        new()
        {
            Id = "steelseries-prism",
            Vendors = new[] { "SteelSeries" },
            DisplayName = "SteelSeries Prism",
            Category = "lighting",
            ProcessNames = new[] { "SteelSeriesPrism" },
        },
        new()
        {
            Id = "roccat-swarm",
            Vendors = new[] { "ROCCAT" },
            DisplayName = "ROCCAT Swarm",
            Category = "peripherals",
            ProcessNames = new[] { "ROCCAT_Swarm", "ROCCAT_Swarm_Monitor", "ROCCAT_dev_service" },
        },
        new()
        {
            Id = "xpg-prime",
            UsesSmbus = true,
            Vendors = new[] { "XPG", "ADATA" },
            DisplayName = "XPG Prime",
            Category = "lighting",
            ProcessNames = new[] { "XPG-Prime" },
        },

        // ── EVGA ───────────────────────────────────────────────────────────
        new()
        {
            Id = "evga-precision-x1",
            Vendors = new[] { "EVGA" },
            DisplayName = "EVGA Precision X1",
            Category = "monitoring",
            ProcessNames = new[] { "PrecisionX_x64" },
        },
        new()
        {
            Id = "evga-precision-x-server",
            DefaultWhitelisted = true,
            DisplayName = "EVGA Precision X Server",
            Category = "monitoring",
            ProcessNames = new[] { "EVGAPrecisionXServer" },
        },
        new()
        {
            Id = "evga-aio",
            DisplayName = "EVGA AIO Control",
            Category = "cooling",
            AlsoCategory = "lighting",
            ProcessNames = new[] { "EVGAAIO" },
        },

        // ── Thermaltake ────────────────────────────────────────────────────
        new()
        {
            Id = "thermaltake-itake",
            Vendors = new[] { "Thermaltake" },
            DisplayName = "Thermaltake iTAKE Engine",
            Category = "lighting",
            ProcessNames = new[] { "TT iTAKE Engine" },
        },
        new()
        {
            Id = "thermaltake-rgb-plus",
            UsesSmbus = true,
            Vendors = new[] { "Thermaltake" },
            DisplayName = "Thermaltake RGB Plus",
            Category = "lighting",
            AlsoCategory = "cooling",
            // TTRGBPlusGUI = real binary (the upstream Nexus registry has a
            // lowercase-L typo "TTRGBPlusGUl" we keep as a defensive alias).
            ProcessNames = new[] { "TTRGBPlus", "TTRGBPlusGUI", "TTRGBPlusGUl" },
        },
        new()
        {
            Id = "thermaltake-dps-g",
            DisplayName = "Thermaltake DPS G",
            Category = "monitoring",
            ProcessNames = new[] { "TT DPS G" },
        },

        // ── Cooler Master ──────────────────────────────────────────────────
        new()
        {
            Id = "cooler-master-plus",
            Vendors = new[] { "Cooler Master" },
            DisplayName = "Cooler Master MasterPlus+",
            Category = "lighting",
            AlsoCategory = "cooling",
            ProcessNames = new[] { "CoolerMasterPlus" },
        },

        // ── Fan / temp control ─────────────────────────────────────────────
        new()
        {
            Id = "fan-control",
            UsesSmbus = true,
            DisplayName = "FanControl",
            Category = "cooling",
            ProcessNames = new[] { "FanControl" },
            Signers = new[] { "Mercier" },
        },
        new()
        {
            Id = "speedfan",
            UsesSmbus = true,
            DisplayName = "SpeedFan",
            Category = "cooling",
            ProcessNames = new[] { "speedfan" },
        },
        new()
        {
            Id = "argus-monitor",
            UsesSmbus = true,
            DisplayName = "Argus Monitor",
            Category = "monitoring",
            ProcessNames = new[] { "ArgusMonitor" },
        },
        new()
        {
            Id = "notebook-fan-control",
            DisplayName = "NoteBook Fan Control",
            Category = "cooling",
            ProcessNames = new[] { "NoteBookFanControl" },
        },
        new()
        {
            Id = "fanctrl",
            UsesSmbus = true,
            DisplayName = "FanCtrl",
            Category = "cooling",
            ProcessNames = new[] { "FanCtrl" },
        },
        new()
        {
            Id = "argb-fan-master",
            DisplayName = "Argb Fan Master",
            Category = "lighting",
            ProcessNames = new[] { "ArgbFanMaster" },
        },
    };

    /// <summary>
    /// False when every pillar the app controls is off, so the conflict system
    /// ignores it, unless it drives a display Nexus is using
    /// (<paramref name="displayInUse"/> takes a handler id). Apps with
    /// <see cref="ConflictAppDefinition.Handlers"/> are reported while one of
    /// those devices is present (<paramref name="handlerPresent"/>, falling back
    /// to <paramref name="handlerInUse"/> when omitted) so the device page can
    /// prompt to close the app before Nexus Control is turned on. Other apps
    /// outside lighting and cooling (peripherals, monitoring) and
    /// <see cref="ConflictAppDefinition.AlwaysEnded"/> apps always compete.
    /// </summary>
    public static bool Competes(
        ConflictAppDefinition def,
        bool lightingOn,
        bool coolingOn,
        Func<string, bool>? displayInUse = null,
        Func<string, bool>? handlerInUse = null,
        Func<string, bool>? handlerPresent = null)
    {
        if (def.AlwaysEnded) return true;
        var primaryPillar = def.Category is "lighting" or "cooling";
        var alsoPillar = def.AlsoCategory is "lighting" or "cooling";
        var presentCheck = handlerPresent ?? handlerInUse;
        bool Any(string[] ids, Func<string, bool>? check) => check is not null && Array.Exists(ids, h => check(h));
        if (!primaryPillar && !alsoPillar)
        {
            return def.Handlers.Length == 0 || Any(def.Handlers, presentCheck);
        }
        bool On(string category) => category == "lighting" ? lightingOn : category == "cooling" && coolingOn;
        if (primaryPillar && On(def.Category)
            && (def.Handlers.Length == 0 || Any(def.Handlers, presentCheck)))
        {
            return true;
        }
        if (alsoPillar && On(def.AlsoCategory))
        {
            if (def.AlsoHandlers.Length > 0)
            {
                if (Any(def.AlsoHandlers, handlerInUse)) return true;
            }
            else if (def.Handlers.Length == 0 || Any(def.Handlers, presentCheck))
            {
                return true;
            }
        }
        return displayInUse is not null && Array.Exists(def.DisplayHandlers, h => displayInUse(h));
    }

    /// <summary>
    /// True when a background-service-only match (no window app running) should be flagged:
    /// only while Nexus actually drives a device handler that competes with <paramref name="def"/>,
    /// never globally.
    /// </summary>
    public static bool CompetesForServiceProcess(ConflictAppDefinition def, Func<string, bool>? handlerInUse)
    {
        if (handlerInUse is null) return false;
        foreach (var h in Devices.DeviceControlPolicy.HandlersFor(def.Id))
        {
            if (handlerInUse(h)) return true;
        }
        foreach (var h in def.DisplayHandlers)
        {
            if (!Devices.DeviceControlPolicy.RequiresBeta(h) && handlerInUse(h)) return true;
        }
        return false;
    }

    /// <summary>True when an automatic end path may terminate <paramref name="def"/>: always true for non-handler-gated apps, and for dedicated-device apps only while one of <see cref="ConflictAppDefinition.Handlers"/> is driven (present and Nexus Control on).</summary>
    public static bool CanAutoEnd(ConflictAppDefinition def, Func<string, bool>? handlerInUse) =>
        def.Handlers.Length == 0
        || (handlerInUse is not null && Array.Exists(def.Handlers, h => handlerInUse(h)));

    /// <summary>Ids of every <see cref="ConflictAppDefinition.DefaultWhitelisted"/> app: the whitelist a fresh install starts with.</summary>
    public static List<string> DefaultWhitelistedIds()
    {
        var ids = new List<string>();
        foreach (var def in All)
        {
            if (def.DefaultWhitelisted) ids.Add(def.Id);
        }
        return ids;
    }
}
