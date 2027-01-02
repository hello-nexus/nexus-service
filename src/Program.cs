// Nexus local service - Minimal API host for Native AOT.
//
// Default bind: http://localhost:9400.
// Override with the first command-line arg:
//     nexus-service http://localhost:9400

using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Nexus.Service.Activity;
using Nexus.Service.Auth;
using Nexus.Service.Cooling;
using Nexus.Service.DependencyInjection;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Routes;
using Nexus.Service.Security;
using Nexus.Service.Serialization;
using Nexus.Service.Sockets;

// Linux screen-mirror capture helper: the root daemon re-invokes itself as the
// session user (setpriv) for this, because the xdg-desktop-portal ScreenCast
// portal rejects a root caller (can't read its /proc). Must be the very first
// thing - its stdout (fd 1) carries the raw RGB frame stream, so nothing else
// (not even a boot-timer line) may write to stdout before it takes over.
#if LINUX
if (args.Length > 0
    && args[0] == Nexus.Service.Lighting.Capture.LinuxScreenCastHelper.Verb)
{
    return Nexus.Service.Lighting.Capture.LinuxScreenCastHelper.Run(args);
}
#endif

Nexus.Service.Lifecycle.BootTimer.Mark("process entry");

// Before anything can spawn adb: every adb child inherits it, whichever starts the server.
Nexus.Service.Panel.AdbLocator.DisableMdnsForChildProcesses();

// Early-exit CLI flags (install/uninstall/tray/--open-app/protocol URLs,
// or no-args double-click on Windows). Each handler short-circuits the
// daemon startup. Runs before the single-instance mutex because
// --install-pawnio is briefly a second instance during the elevated install.
if (Nexus.Service.Lifecycle.CommandLineEntry.TryEarlyExit(args) is int earlyExit)
    return earlyExit;
Nexus.Service.Lifecycle.BootTimer.Mark("after CommandLineEntry.TryEarlyExit");

// Pull out the lifecycle flags that gate behaviour later (SCM service
// mode, --no-window startup suppression, --relaunch-elevated self-elevation
// follow-up). The cleaned args are forwarded to the host below.
var (cliArgs, serviceMode, suppressStartupWindow, isRelaunchElevated) =
    Nexus.Service.Lifecycle.CommandLineEntry.StripLifecycleFlags(args);
args = cliArgs;

// --emit-openapi <path>: write the generated OpenAPI document (the REST-route
// inventory in docs/openapi.json) from the real route registration, then exit
// before any hardware starts. Stripped from args so URL resolution ignores it;
// gated as a test host below so every boot side effect is skipped.
#if DEBUG
string? emitOpenApiPath = null;
{
    var kept = new List<string>(args.Length);
    for (var i = 0; i < args.Length; i++)
    {
        if (args[i] == "--emit-openapi")
        {
            // A trailing flag with no path must fail loudly, not fall through
            // to booting the hardware daemon.
            if (i + 1 >= args.Length)
            {
                Console.Error.WriteLine("--emit-openapi requires an output path");
                return 2;
            }
            emitOpenApiPath = args[++i];
            continue;
        }
        kept.Add(args[i]);
    }
    args = kept.ToArray();
}
#endif

// Integration-test host marker. The WebApplicationFactory fixture
// (tests/.../Integration/NexusAppFactory) sets NEXUS_TEST_HOST=1 before the
// entry point runs so the in-process test host skips machine-mutating boot
// side effects - single-instance mutex, HTTPS cert provisioning, GPU/profile
// init, orphan-process cleanup, OS protocol-handler registration - and the
// platform GUI/service host, falling through to a plain app.Run() that the
// factory intercepts. Production (env unset) takes the original path unchanged.
var testHost = Environment.GetEnvironmentVariable("NEXUS_TEST_HOST") == "1"
#if DEBUG
    || emitOpenApiPath is not null
#endif
    ;

// Installed before the host builds so a startup crash is captured. It consults the reporter's static consent flag,
// which defaults to allowed until the reporter exists; the reporter also checks consent when it sends.
if (!testHost && Nexus.Service.Common.ClientCredential.IsOfficial)
{
    AppDomain.CurrentDomain.UnhandledException += (_, e) =>
    {
        try
        {
            if (Nexus.Service.Telemetry.ErrorReporter.CrashFileAllowed && e.ExceptionObject is Exception ex)
                Nexus.Service.Telemetry.ErrorReporter.WriteCrashFile(ex, Nexus.Service.Telemetry.ErrorReporter.DefaultCrashFilePath());
        }
        catch
        {
            // The process is already dying; nothing to add.
        }
    };
}

// Hold LhmComputer's background Open until the boot-time PawnIO check has
// run, so a driver installed or repaired this boot is visible to SuperIO
// enumeration immediately. Armed only where WireAppWindowAndPawnIo will
// signal it; the test host and non-Windows platforms never wait.
if (OperatingSystem.IsWindows() && !testHost && Nexus.Service.Lifecycle.PawnIoPlatform.IsApplicableHere())
    Nexus.Service.Lifecycle.PawnIoBootGate.Arm();

// Root system daemon (full hardware access) adopts the active user's session
// env - D-Bus, runtime dir, display, and HOME for the desktop files we read -
// so the tray, MPRIS media, volume, and dashboard launcher keep working. No-op
// for a --user install. Returns without waiting when nobody is logged in yet;
// our own stores never ride on HOME here, so the rest of the boot is unaffected.
// Still done first, so a session that already exists is adopted before any
// desktop-derived path resolves (a wayland session still waiting for its
// compositor socket is adopted by the watch a few seconds later).
// Skipped under the test host: an integration fixture running as root would
// adopt the machine data root and leave a polling thread behind per fixture.
#if LINUX
if (!testHost)
    Nexus.Service.Platform.Linux.LinuxSession.AdoptActiveSessionEnv();
#endif

var url = ServiceLaunchIntent.ResolveServiceUrl(args);
var servicePort = ServiceLaunchIntent.ResolveServicePort(url);
Nexus.Service.Lifecycle.BootTimer.Mark("after URL resolve");

// macOS takes no named mutex (TakesSingleInstanceMutex), so a running instance is found by its
// port, before the log opens (a second boot rotates the live log away). The
// launchd agent (KeepAlive) waits for the port instead of crash-looping on bind.
// Linux has no guard either. Only a launch inside the nexus.service cgroup stands by (a
// terminal or a nexus:// handler launched from a systemd user session inherits
// INVOCATION_ID, but never runs in that cgroup): the unit's Restart=on-failure would
// otherwise retry the failed bind every few seconds. The OTA path cannot be caught in
// it: install.sh stops the unit and waits for the old process to exit before it starts
// the new one, so no Nexus is serving when the new instance probes. Any other launch
// finds the running Nexus and hands off, as the macOS app does, instead of dying on the bind.
var linuxUnitLaunch = Nexus.Service.Lifecycle.SystemdUnit.CurrentProcessIsNexusUnit();
if ((OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()) && !testHost && IsNexusServing(servicePort))
{
    if (!serviceMode && !linuxUnitLaunch)
    {
        Console.WriteLine("[nexus-service] already running, opening dashboard window");
        if (!suppressStartupWindow)
            OpenExistingServiceWindow(servicePort);
        return 0;
    }
    Console.WriteLine($"[nexus-service] another instance serves :{servicePort}; standing by");
    // The port closes before the old process flushes its stores and releases
    // devices, and another instance can bind while this one waits for it.
    do
    {
        do
            System.Threading.Thread.Sleep(5000);
        while (IsNexusServing(servicePort));
        WaitForSiblingInstancesToExit();
    }
    while (IsNexusServing(servicePort));
}

// Repair or initialize the Windows data root ACL (%ProgramData%\Nexus) before
// ServiceLog or any store creates files under it. Idempotent and non-fatal:
// errors are buffered and logged once ServiceLog opens, never aborting startup.
List<string>? startupAclWarnings = null;
if (OperatingSystem.IsWindows()
    && !testHost
    && (Nexus.Service.Platform.WindowsDirectorySecurity.IsLocalSystem()
        || Nexus.Service.Platform.ProcessElevation.GetCurrent().IsElevated))
{
    Nexus.Service.Platform.WindowsDirectorySecurity.RepairPrivateDataRoot(
        Nexus.Service.Persistence.NexusDataPaths.NexusRoot(),
        msg => (startupAclWarnings ??= new List<string>()).Add(msg));
}

// Capture stdout / stderr to a rotating nexus-service.log file before anything else
// writes to the console. Doesn't change Console behaviour - just tees output.
// Skipped under the test host: the tee is process-global and outlives the
// fixture, so every later Console write in the suite pays a locked, flushed
// file write.
if (!testHost)
{
    Nexus.Service.Platform.ServiceLog.Initialize();
    if (startupAclWarnings is not null)
    {
        foreach (var warn in startupAclWarnings)
            Nexus.Service.Platform.ServiceLog.Warn(warn);
    }
}
Nexus.Service.Lifecycle.BootTimer.Mark("after ServiceLog.Initialize");

// Single-instance guard - if another nexus-service is already running,
// open or focus the dashboard window instead of spawning a second service.
// When relaunching elevated, retry for up to 10s while the parent shuts down.
// The Windows SCM instance holds it too, so a user-mode launch while the service
// runs hands off instead of starting a second service that fails opening the
// stores the first one holds. macOS and Linux use the port check above instead.
System.Threading.Mutex? singleInstance = null;
var takesSingleInstanceMutex = ServiceLaunchIntent.TakesSingleInstanceMutex(OperatingSystem.IsWindows(), testHost);
if (takesSingleInstanceMutex && serviceMode)
{
    singleInstance = new System.Threading.Mutex(true, "Global\\NexusServiceMutex", out var ownsMutex);
    if (!ownsMutex)
    {
        singleInstance.Dispose();
        singleInstance = null;
    }
}
else if (takesSingleInstanceMutex)
{
    bool isFirst;
    var deadline = DateTime.UtcNow.AddSeconds(isRelaunchElevated ? 10 : 0);
    while (true)
    {
        try
        {
            singleInstance = new System.Threading.Mutex(true, "Global\\NexusServiceMutex", out isFirst);
        }
        catch (UnauthorizedAccessException)
        {
            // The LocalSystem service created it; its default DACL denies a standard user.
            isFirst = false;
        }
        if (isFirst) break;
        singleInstance?.Dispose();
        singleInstance = null;
        if (!isRelaunchElevated || DateTime.UtcNow >= deadline)
        {
            Console.WriteLine("[nexus-service] already running, opening dashboard window");
            if (!suppressStartupWindow)
                OpenExistingServiceWindow(servicePort);
            return 0;
        }
        System.Threading.Thread.Sleep(150);
    }
}
using var _singleInstance = singleInstance;
Nexus.Service.Lifecycle.BootTimer.Mark("after single-instance mutex");

// TEMPORARY (remove ~2026-07-20 with DataLayoutMigration): migrate the flat data
// layout to the grouped devices/ + media/ layout before any store resolves its
// directory (a store must not create the new target ahead of the move). One-shot
// and idempotent; skipped for the test/openapi hosts so doc generation never
// touches a dev's data.
if (!testHost)
{
    Nexus.Service.Lifecycle.DataLayoutMigration.Run();
    Nexus.Service.Lifecycle.BootTimer.Mark("after DataLayoutMigration");

    // db/ holds screen time, app usage and AI history. Under the root daemon's
    // shared store that has to be owner-only, and it has to be so before the
    // first store creates it with the umask's mode. No-op everywhere else.
    Nexus.Service.Persistence.NexusDataPaths.CreateRestrictedDirectory(
        Nexus.Service.Persistence.NexusDataPaths.DatabaseDir());
}

// Cold-start self-elevation: when the user double-clicks the EXE while no
// service is running and we're not yet elevated, prompt for UAC and let the
// elevated child take over the mutex. The manifest is asInvoker, so this is
// the only path that triggers a UAC prompt; subsequent double-clicks while
// the service is running hit the second-instance handoff above and never
// prompt. --no-window means schtask logon launch - skip auto-elevate so we
// don't ambush the user with UAC at sign-in. --service skips because SCM
// already runs us as LocalSystem.
if (OperatingSystem.IsWindows()
    && !testHost
    && !isRelaunchElevated
    && !suppressStartupWindow
    && !serviceMode
    && !Nexus.Service.Platform.ProcessElevation.GetCurrent().IsElevated)
{
    var coldStartElevation = Nexus.Service.Lifecycle.ProcessRelauncher.TryRelaunchAsAdmin();
    if (coldStartElevation == Nexus.Service.Lifecycle.RelaunchResult.Started)
    {
        return 0;
    }
    // UAC denied or relaunch failed: fall through and start unelevated.
}

// Bind on all interfaces so phones on the same LAN can reach the panel
// phone pairing surface without internet.
var httpsPort = servicePort == 9400 ? 9443 : servicePort + 443;

// Q-series panel tunnel listener: a second loopback-only port that
// QSeriesPortWatcher points the panel's `adb reverse` at. The adb tunnel is
// the only intended client (see PanelTunnelMonitor for the caveats), giving
// the watcher's escalation reboot an attributable liveness signal - on the
// main port, panel traffic is indistinguishable from the desktop dashboard
// (both 127.0.0.1), so an open dashboard masked a stranded panel
// indefinitely. Windows and Linux, matching the QSeriesPortWatcher
// registration. A taken port deactivates the monitor
// (watcher falls back to the legacy record-based gate) instead of failing the
// Kestrel bind and taking the service down.
var panelTunnelPort = servicePort + 1;
var panelTunnelMonitor = new Nexus.Service.Panel.PanelTunnelMonitor(
    (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) && !testHost && IsLoopbackPortFree(panelTunnelPort) ? panelTunnelPort : null);

static void InstallErrorHooks(Nexus.Service.Telemetry.ErrorReporter reporter)
{
    // Observation only: the exception is deliberately not marked observed, so runtime behavior is unchanged.
    TaskScheduler.UnobservedTaskException += (_, e) =>
    {
        if (!Nexus.Service.Telemetry.ErrorNoise.IsUnobservedLibraryTeardown(e.Exception))
            reporter.Report(e.Exception, Nexus.Service.Telemetry.ErrorKinds.UnobservedTask, null);
    };
}

static bool IsLoopbackPortFree(int port)
{
    try
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
        probe.Start();
        probe.Stop();
        return true;
    }
    catch (System.Net.Sockets.SocketException)
    {
        Console.Error.WriteLine($"[nexus-service] panel tunnel port {port} unavailable; panel liveness falls back to record-based gate");
        return false;
    }
}
X509Certificate2? localHttpsCertificate = null;
if (!testHost)
{
    try
    {
        localHttpsCertificate = LocalHttpsCertificate.LoadOrCreate();
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[nexus-service] local HTTPS disabled: {ex.Message}");
    }
}
Nexus.Service.Lifecycle.BootTimer.Mark("after LocalHttpsCertificate.LoadOrCreate");

// Wired-Android listeners. The phone's adb reverse lands on these instead of the
// main ports so its traffic is never mistaken for the loopback desktop (see
// PhoneTunnelPorts). A taken port just leaves that half unreversed.
var (phoneHttpPortWanted, phoneHttpsPortWanted) = Nexus.Service.Panel.PhoneTunnelPorts.Derive(servicePort);
var phoneTunnelPorts = new Nexus.Service.Panel.PhoneTunnelPorts(
    !testHost && IsLoopbackPortFree(phoneHttpPortWanted) ? phoneHttpPortWanted : null,
    !testHost && localHttpsCertificate is not null && IsLoopbackPortFree(phoneHttpsPortWanted) ? phoneHttpsPortWanted : null);

// Set content root to the exe's directory so wwwroot/ is found
// regardless of which directory the user double-clicks from.
var exeDir = AppContext.BaseDirectory;
var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = exeDir,
    WebRootPath = Nexus.Service.Security.WebRootResolver.Resolve(exeDir),
});
Nexus.Service.Lifecycle.BootTimer.Mark("after WebApplication.CreateSlimBuilder");
#if LINUX
// The host default can outlast a distro's stop timeout, so a wedged hosted-service stop would
// end in SIGKILL. Stay under the unit's TimeoutStopSec with room for disposal.
builder.Services.Configure<Microsoft.Extensions.Hosting.HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(20));
#endif
// Logging policy: the service's own diagnostics go through Console/ServiceLog, so
// the only ILogger output is framework noise. Drop it to Warning - in particular
// Microsoft.AspNetCore.Hosting.Diagnostics' per-request "Request starting/finished"
// Information lines, which otherwise flood nexus-service.log on every internal API call.
// Keep Microsoft.Hosting.Lifetime at Information for the useful "Now listening" /
// "Application started/stopping" boot markers.
// CreateSlimBuilder registers the console provider, which writes two untimestamped, untagged lines per
// entry. It is replaced with ServiceLog output so ILogger lines match the rest of the file; the other
// registered provider, ErrorLoggerProvider, is kept.
Nexus.Service.Platform.ServiceLogLoggerProvider.ReplaceConsoleProvider(builder.Logging);
builder.Logging.AddProvider(new Nexus.Service.Lifecycle.HostFaultTracker.Provider(Nexus.Service.Lifecycle.HostFaultTracker.Shared));
builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
builder.Logging.AddFilter("System", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);
// Kestrel + form upload body limits. Default Kestrel cap is 30 MB which drops
// larger multipart uploads before /media/import sees them (the browser then
// reports "could not reach the service"). Use the largest route cap (panel
// background media allows bigger uploads than lighting) so the route-level
// check is the only place we reject oversized uploads.
builder.WebHost.ConfigureKestrel(k =>
{
    k.Limits.MaxRequestBodySize = System.Math.Max(Nexus.Service.Media.MediaImporter.MaxFileSize, Nexus.Service.Panel.PanelBgImporter.MaxFileSize);
#if DEBUG
    if (emitOpenApiPath is not null)
    {
        // Emit mode starts the host only to register endpoints; bind an
        // ephemeral loopback port so it never collides with a running service
        // and serves no traffic. Dynamic (:0) binding requires an explicit
        // address, not ListenLocalhost.
        k.Listen(System.Net.IPAddress.Loopback, 0);
        return;
    }
#endif
    k.ListenAnyIP(servicePort);
    if (localHttpsCertificate is not null)
    {
        k.ListenAnyIP(httpsPort, o => o.UseHttps(localHttpsCertificate));
    }
    if (phoneTunnelPorts.HttpPort is int phoneHttp)
        k.Listen(System.Net.IPAddress.Loopback, phoneHttp);
    if (phoneTunnelPorts.HttpsPort is int phoneHttps && localHttpsCertificate is not null)
        k.Listen(System.Net.IPAddress.Loopback, phoneHttps, o => o.UseHttps(localHttpsCertificate));
    if (panelTunnelMonitor.Port is int tunnelPort)
    {
        // IPv4 loopback only - the adb server's host-side connect is IPv4, and
        // ListenLocalhost's dual-family bind could survive on [::1] alone,
        // leaving the monitor "active" on a socket adb can't reach.
        k.Listen(System.Net.IPAddress.Loopback, tunnelPort, lo => lo.Use(next => ctx =>
        {
            ctx.Transport = new Nexus.Service.Panel.TunnelActivityDuplexPipe(ctx.Transport, panelTunnelMonitor);
            return next(ctx);
        }));
    }
});
builder.Services.AddSingleton<Microsoft.AspNetCore.Connections.IMemoryPoolFactory<byte>, Nexus.Service.Platform.LargeBlockMemoryPoolFactory>();
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o =>
{
    o.MultipartBodyLengthLimit = System.Math.Max(Nexus.Service.Media.MediaImporter.MaxFileSize, Nexus.Service.Panel.PanelBgImporter.MaxFileSize);
    o.ValueLengthLimit = int.MaxValue;
});

// JSON - source-generated for AOT (no reflection). Enums serialize as
// integers by default; opt specific enums into string form with a typed
// JsonStringEnumConverter<TEnum> on the type, never the non-generic global
// converter (not AOT-safe).
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonContext.Default);
});

#if DEBUG
// OpenAPI route inventory (docs/openapi.json, generated by --emit-openapi).
// Debug builds only: a release build carries neither the generator nor the packages.
// AddEndpointsApiExplorer is required because CreateSlimBuilder omits the API
// Explorer services OpenAPI reads endpoints from (without it the document has
// zero paths). Title/version are pinned so the committed artifact is byte-stable
// across builds and machines.
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddOpenApi(o => o.AddDocumentTransformer((doc, _, _) =>
{
    doc.Info.Title = "Nexus local service REST API";
    doc.Info.Version = "v1";
    // Servers is auto-filled from the bind address (an ephemeral port under
    // --emit-openapi); clear it so the committed artifact is byte-stable.
    doc.Servers?.Clear();
    return Task.CompletedTask;
}));
#endif

// CORS - loopback for the bundled SPA, plus the public web app at
// hellonexus.com (HTTPS only). The hosted SPA fetches /pair to obtain a token,
// then talks to the local service on http://localhost:9400 from the browser.
// Token-based auth still gates every state-changing endpoint, so widening the
// origin list does not weaken the CSRF posture - the attacker would still need
// the per-installation token, which only loopback callers can request.
var allowedOrigins = CorsConfig.BuildAllowedOrigins(servicePort, localHttpsCertificate is not null ? httpsPort : 0);
#if DEBUG
// Debug build: accept any http://localhost:* or http://127.0.0.1:* so the
// Vite dev server on a random port (5173-5180 etc.) can reach the service
// during frontend iteration. Loopback-only, no public surface exposed.
builder.Services.AddNexusCors(allowedOrigins, debugLoopbackWildcard: true);
#else
// Release/AOT build: strict exact-match allowlist (see CorsConfig) so
// production only accepts the bundled SPA on loopback plus hellonexus.com.
builder.Services.AddNexusCors(allowedOrigins, debugLoopbackWildcard: false);
#endif

builder.Services.AddHttpClient();
builder.Services.AddSingleton(new Nexus.Service.Security.LocalHttpsCertificateHolder(localHttpsCertificate));
Nexus.Service.Lifecycle.BootTimer.Mark("after Kestrel + JSON + CORS + AddHttpClient");

// All DI registrations live in per-domain extension methods under
// src/DependencyInjection/. Order matters only where there are cross-domain
// dependencies (e.g. Lighting consumes the OpenRGB controller registered in
// AddNexusLighting before AddNexusDevices uses it as ILightingDeviceProvider).
builder.Services.AddNexusCore();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusCore");
builder.Services.AddNexusSensors();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusSensors");
builder.Services.AddNexusCooling();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusCooling");
builder.Services.AddNexusDiagnostics();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusDiagnostics");
builder.Services.AddNexusMonitoringHistory();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusMonitoringHistory");
builder.Services.AddNexusBenchmarks();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusBenchmarks");
builder.Services.AddNexusLighting();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusLighting");
builder.Services.AddNexusWebcam();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusWebcam");
builder.Services.AddNexusDevices();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusDevices");
builder.Services.AddNexusPeripherals();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusPeripherals");
builder.Services.AddNexusActivity();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusActivity");
builder.Services.AddNexusFps();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusFps");
builder.Services.AddNexusNetwork();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusNetwork");
builder.Services.AddNexusLifecycle();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusLifecycle");
builder.Services.AddNexusWeather();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusWeather");
builder.Services.AddNexusCalendar();
builder.Services.AddNexusReminders();
builder.Services.AddNexusStocks();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusStocks");
builder.Services.AddNexusWidgets();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusWidgets");
builder.Services.AddSingleton(panelTunnelMonitor);
builder.Services.AddSingleton(phoneTunnelPorts);
builder.Services.AddNexusPanel(servicePort);
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusPanel");
builder.Services.AddNexusLinuxDBus();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusLinuxDBus");
builder.Services.AddNexusHelper();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusHelper");
builder.Services.AddNexusUpdate();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusUpdate");
builder.Services.AddNexusCloud();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusCloud");
builder.Services.AddNexusMcp();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusMcp");
// Local assistant (Ollama download + model pulls): dev-tools builds only.
#if DEV_TOOLS
builder.Services.AddNexusAssistant();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusAssistant");
#endif
#if OFFICIAL_BUILD || DEV_TOOLS
builder.Services.AddNexusAssist();
Nexus.Service.Lifecycle.BootTimer.Mark("DI: AddNexusAssist");
#endif

// mDNS / Bonjour advertiser for the iOS companion app's Wi-Fi discovery.
// Reads HttpsPort + SpkiFingerprint + MachineName off PanelPhonePairingService
// after the Pairing config block below has populated them.
builder.Services.AddHostedService<Nexus.Service.Discovery.MdnsAdvertiser>();
Nexus.Service.Lifecycle.BootTimer.Mark("after MdnsAdvertiser register");

// Wallpaper-change push for panels rendering the desktop-wallpaper background.
builder.Services.AddHostedService<Nexus.Service.Panel.DesktopWallpaperWatcher>();

// Emit mode starts the host far enough to register endpoints for the OpenAPI
// document (WebApplication defers that to StartAsync); drop every hosted service
// so no background device work runs during that start.
#if DEBUG
if (emitOpenApiPath is not null)
    builder.Services.RemoveAll<Microsoft.Extensions.Hosting.IHostedService>();
#endif

// ── Build ──
var app = builder.Build();
Nexus.Service.Lifecycle.BootTimer.Mark("after builder.Build()");

// The user-facing text the service renders itself follows the saved UI language, read on every use.
// A test host keeps the English default so parallel tests never see another test's language.
if (!testHost)
{
    var languageStore = app.Services.GetRequiredService<Nexus.Service.Persistence.IConfigStore>();
    Nexus.Service.Localization.ServiceText.UseLanguageSource(() => languageStore.Load().Theme.Language);
}

// Arm before hosted services start - LhmWarmupService constructs LhmComputer
// (and with it the SuperIO/SPD enumeration) as soon as the pipeline runs.
if (!testHost)
{
    Nexus.Service.Lifecycle.StartupDelayGate.Default.ArmForBootStart(
        app.Services.GetRequiredService<Nexus.Service.Persistence.IConfigStore>()
            .Load().StartupDelaySeconds);
}

// The sensor open and the OpenRGB spawn wait while the startup sweep ends an app that uses the SMBus. The check runs
// on its own thread from here, so a PC with no such app has it done before either gets there.
if (!testHost && OperatingSystem.IsWindows())
{
    var conflictStore = app.Services.GetRequiredService<Nexus.Service.Persistence.IConfigStore>();
    Nexus.Service.Platform.SmbusKillGate.Shared.ArmStartup(() => Nexus.Service.Conflicts.ConflictStartupShutdown.HasStartupSmbusTarget(
        conflictStore.Load(),
        Nexus.Service.Conflicts.ConflictWatcher.BuildProcessNameIndex(),
        Nexus.Service.Conflicts.ConflictSignerGate.Default));
}

// One-time default Stream Deck presets; a test host starts from an empty store.
if (!testHost)
{
    Nexus.Service.Deck.DeckDefaultPresets.SeedOnce(
        app.Services.GetRequiredService<Nexus.Service.Persistence.IConfigStore>());
#if WINDOWS
    if (serviceMode && singleInstance is not null)
    {
        // Upgrade existing installs whose firewall rules do not match the
        // persisted AllowPublicNetworkLocalSubnet setting (default true).
        // Runs only in the primary Windows Service instance after acquiring
        // Global\NexusServiceMutex.
        var allowPublicLocalSubnet = app.Services
            .GetRequiredService<Nexus.Service.Persistence.IConfigStore>()
            .Load().Auth?.AllowPublicNetworkLocalSubnet ?? true;
        Nexus.Service.Lifecycle.WindowsServiceInstaller.RepairFirewallRuleIfNeeded(
            allowPublicLocalSubnet,
            Environment.ProcessPath,
            msg => Nexus.Service.Platform.ServiceLog.Warn($"[firewall] {msg}"));
    }
#endif
}

if (!testHost)
{
    _ = app.Services.GetRequiredService<Nexus.Service.Deck.ListedAppIds>();
    // Before InitializeProfiles, which can load a different profile's cooling.
    _ = app.Services.GetRequiredService<Nexus.Service.Cooling.CoolingChangeLog>();
}

// Before the fan screens' workers start, so a folded half turn is never shown as the old rotation first.
if (!testHost)
{
    app.Services.GetRequiredService<Nexus.Service.Panel.Streams.FanLcdPanelRotation>().FoldStoredHalfTurns();
}

// Connect the session D-Bus once here - single-threaded, BEFORE hosted services
// (curve engine etc.) start. A root daemon drops euid for this socket connect
// (LinuxSession.ConnectAsSessionUser); doing it now keeps that process-wide euid
// window from racing a concurrent root pwm write. Idempotent + best-effort.
#if LINUX
if (app.Services.GetService(typeof(Nexus.Service.Platform.Linux.DBus.DBusConnection))
        is Nexus.Service.Platform.Linux.DBus.DBusConnection dbus)
{
    try { dbus.StartAsync().GetAwaiter().GetResult(); }
    catch (Exception ex) { Console.Error.WriteLine($"[dbus] startup connect skipped: {ex.Message}"); }
}
#endif

if (!testHost)
{
    Nexus.Service.Lifecycle.AppBootstrap.ScheduleGpuWarmup(app);
    Nexus.Service.Lifecycle.BootTimer.Mark("after ScheduleGpuWarmup (deferred to ApplicationStarted)");
    Nexus.Service.Lifecycle.AppBootstrap.InitializeProfiles(app);
    Nexus.Service.Lifecycle.BootTimer.Mark("after InitializeProfiles");
    Nexus.Service.Lifecycle.AppBootstrap.WireBeatsAndPresence(app);
    Nexus.Service.Lifecycle.BootTimer.Mark("after WireBeatsAndPresence");
    app.Services.GetRequiredService<Nexus.Service.Telemetry.ITelemetry>()
        .Capture(Nexus.Service.Telemetry.TelemetryEvents.AppStarted);
    InstallErrorHooks(app.Services.GetRequiredService<Nexus.Service.Telemetry.ErrorReporter>());
}

// Middleware pipeline
//
// REST-over-relay capture middleware - MUST be first. The off-LAN panel tunnels
// its REST calls over the relay (rid_http); RelayHttpDispatcher re-enters this
// exact pipeline in-process to serve them. As the very first middleware, the
// `next` we close over is the complete downstream chain (security headers,
// static files, routing, CORS, auth, endpoints), so a tunneled request runs
// through identical handling to a LAN request. Captured once on the priming
// pass below; the closure is a no-op on every subsequent request.
{
    var relayHttpDispatcher = app.Services.GetRequiredService<Nexus.Service.Relay.RelayHttpDispatcher>();
    app.Use(async (ctx, next) =>
    {
        if (!relayHttpDispatcher.IsReady)
        {
            relayHttpDispatcher.SetPipeline(c => next(c));
        }
        await next(ctx);
    });
}

// Wired-Android requests arrive from loopback too; relabel them before any
// loopback-trust check (the /pair desktop token, the desktop-token lane) runs.
app.Use(async (ctx, next) =>
{
    if (!phoneTunnelPorts.Reclassify(ctx))
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    await next(ctx);
});

// Host header allowlist (DNS-rebinding defense). Skips in-process relay
// dispatches (no socket Host header); allows localhost, IP literals (including
// LAN IPs and Android PanelLoopbackProxy's 127.0.0.1:9400), MachineName,
// single-label mDNS *.local hostnames, and DNS names that resolve only to this
// machine's own addresses.
app.Use(async (ctx, next) =>
{
    if (!Nexus.Service.Auth.PathAuthMiddleware.IsTrustedRelayDispatch(ctx, out _)
        && !await Nexus.Service.Auth.AuthRequestPolicy.IsAllowedHostHeaderAsync(ctx))
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    await next(ctx);
});

// Unhandled request exceptions never reach ILogger under every host, so observe them here (report, then rethrow).
Nexus.Service.Telemetry.ErrorCaptureMiddleware.UseErrorCapture(app, app.Services.GetRequiredService<Nexus.Service.Telemetry.ErrorReporter>());
Nexus.Service.Cloud.LibraryDecisionMiddleware.UseLibraryDecisionMapping(app);

var wsOptions = new WebSocketOptions();
// Real PING/PONG keepalive. KeepAliveTimeout must be set: without it the
// runtime's keepalive is an unsolicited outbound PONG that clients never
// answer. With it, the server PINGs and the browser answers at the protocol
// layer, so a connected-but-idle panel produces steady inbound bytes on the
// tunnel listener (PanelTunnelMonitor's liveness signal) and a dead socket is
// aborted instead of lingering.
wsOptions.KeepAliveInterval = TimeSpan.FromSeconds(30);
wsOptions.KeepAliveTimeout = TimeSpan.FromSeconds(60);
// In Debug the WS handshake accepts any origin (matches the loose HTTP CORS
// above); Release pins it right after UseWebSockets. Token-based auth on the
// query string still gates authenticated endpoints.
if (panelTunnelMonitor.IsActive)
{
    app.Use((ctx, next) => Nexus.Service.Panel.TunnelRequestMiddleware.InvokeAsync(ctx, next, panelTunnelMonitor));
}
app.UseWebSockets(wsOptions);
#if !DEBUG
// Release/AOT: a WS handshake must come from one of the service's own origins, or from the page's own origin
// when its Host passes the Host allowlist (so a panel opened by a router or Tailscale name gets live updates).
var wsListedOrigins = new HashSet<string>(allowedOrigins, StringComparer.OrdinalIgnoreCase);
app.Use(async (ctx, next) =>
{
    if (ctx.WebSockets.IsWebSocketRequest
        && !await Nexus.Service.Auth.AuthRequestPolicy.IsAllowedWebSocketOriginAsync(ctx, wsListedOrigins))
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    await next(ctx);
});
#endif

app.UseNexusSecurityHeaders();

// The dashboard SPA shell must never be served off the loopback interface.
// UseStaticFiles/UseDefaultFiles serve the root index.html BEFORE the auth
// middleware runs, so gate the shell document here (any slash-spelling, see
// TargetsRootShellDocument); the SPA client-route fallback is gated inside
// UseNexusPathAuth. Static assets (/assets, fonts, favicon) stay LAN-reachable
// so the phone panel can still load.
app.Use(async (ctx, next) =>
{
    if (Nexus.Service.Auth.AuthRequestPolicy.BlocksOffLoopbackStatic(ctx))
    {
        ctx.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    await next(ctx);
});

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        var path = ctx.Context.Request.Path;
        if (!path.StartsWithSegments("/assets")) return;
        // Vite's bundles under /assets are content-hashed, so they can be
        // immutable. The device and brand icons are copied there unhashed from
        // nexus-web/public and must revalidate, or a redrawn icon never
        // reaches an install that already cached it.
        ctx.Context.Response.Headers.CacheControl =
            path.StartsWithSegments("/assets/devices") || path.StartsWithSegments("/assets/brands")
                ? "no-cache"
                : "public, max-age=31536000, immutable";
    },
});

app.UseRouting();

// Private Network Access: Chrome gates a request from a public page
// (https://my.hellonexus.com) to a loopback address (http://localhost:9400) behind
// a preflight that must be answered with Access-Control-Allow-Private-Network.
// ASP.NET's CORS middleware doesn't emit it, so echo it for our allowlisted
// origins - this is what lets the hosted web app detect and drive a local Nexus
// from the desktop browser. Only set for an allowed Origin on a PNA preflight.
var pnaAllowedOrigins = new HashSet<string>(allowedOrigins, StringComparer.OrdinalIgnoreCase);
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Method == "OPTIONS"
        && ctx.Request.Headers["Access-Control-Request-Private-Network"].ToString() == "true"
        && pnaAllowedOrigins.Contains(ctx.Request.Headers["Origin"].ToString()))
    {
        ctx.Response.OnStarting(() =>
        {
            ctx.Response.Headers["Access-Control-Allow-Private-Network"] = "true";
            return Task.CompletedTask;
        });
    }
    await next(ctx);
});

app.UseCors();

app.UseNexusPathAuth();
app.Use((HttpContext ctx, RequestDelegate next) => Nexus.Service.Auth.RemoteAssistRequest.RunGuardedAsync(ctx, next));

// After path auth, which marks a support rep's requests; an inner scope names a more specific cause.
app.Use(async (ctx, next) =>
{
    if (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method) || HttpMethods.IsOptions(ctx.Request.Method))
    {
        await next(ctx);
        return;
    }
    using var cause = Nexus.Service.Cooling.CoolingChangeCause.Begin(Nexus.Service.Auth.RemoteAssistRequest.IsRepMarked(ctx)
        ? Nexus.Service.Cooling.CoolingChangeCause.SupportRep
        : Nexus.Service.Cooling.CoolingChangeCause.User);
    await next(ctx);
});
Nexus.Service.Lifecycle.BootTimer.Mark("after middleware wire");

// ── Map all routes ──
app.MapPingEndpoints();
app.MapDefaultsEndpoints();
app.MapAuthEndpoints();
app.MapSystemEndpoints();
app.MapServiceControlEndpoints();
app.MapTelemetryEndpoints();
app.MapOnboardingEndpoints();
app.MapNexus2MigrationEndpoints();
app.MapFanControlMigrationEndpoints();
app.MapCoolingEndpoints();
app.MapBenchmarkEndpoints();
app.MapLightingEndpoints();
app.MapLightingSceneEndpoints();
app.MapPcSetupEndpoints();
app.MapCoolingLayoutEndpoints();
app.MapKeyReactiveEndpoints();
app.MapWebcamEndpoints();
app.MapObsEndpoints();
app.MapTwitchEndpoints();
app.MapKlipyEndpoints();
app.MapSteamEndpoints();
app.MapDiscordEndpoints();
app.MapDevicesEndpoints();
app.MapPeripheralEndpoints();
app.MapKeebEndpoints();
app.MapStreamDeckEndpoints();
app.MapDeckImageEndpoints();
app.MapDeckEndpoints();
app.MapHotkeyEndpoints();
app.MapDisplayEndpoints();
app.MapActivityEndpoints();
app.MapLifecycleEndpoints();
app.MapDiagnosticsEndpoints();
app.MapDiagnosticsHealthEndpoints();
app.MapAstralEndpoints();
app.MapMonitoringHistoryEndpoints();
app.MapFpsEndpoints();
app.MapFocusEndpoints();
app.MapSmartPollRoutes();
app.MapProcessDetailEndpoints();
app.MapMediaLibraryEndpoints();
app.MapPanelBgEndpoints();
app.MapGalleryEndpoints();
app.MapTransferEndpoints();
app.MapClipboardHistoryEndpoints();
app.MapProfileEndpoints();
app.MapLoadProblemEndpoints();
app.MapDashboardPresetEndpoints();
app.MapPanelEndpoints();
app.MapSentryEndpoints();
app.MapPanelDeckEndpoints();
app.MapStreamedPanelEndpoints();
app.MapOverlayEndpoints();
app.MapPerfOverlayEndpoints();
app.MapWeatherEndpoints();
app.MapCalendarEndpoints();
app.MapReminderEndpoints();
app.MapStockEndpoints();
app.MapAppEndpoints();
app.MapConflictEndpoints();
app.MapSessionEndpoints();
app.MapTryxEndpoints();
app.MapSlv3Endpoints();
app.MapSlv3LcdEndpoints();
app.MapSlv3FlexLcdEndpoints();
app.MapTlLcdEndpoints();
app.MapLianLiFlexEndpoints();
app.MapUpdateEndpoints();
app.MapCloudEndpoints();
app.MapAiEndpoints();
#if DEV_TOOLS
app.MapAiAssistantEndpoints();
app.MapDevSimEndpoints();
#endif
app.MapWebSocketEndpoints();
app.MapRtcEndpoints();
#if OFFICIAL_BUILD || DEV_TOOLS
app.MapAssistEndpoints();
#endif
Nexus.Service.Lifecycle.BootTimer.Mark("after route mapping");

#if DEBUG
// Live OpenAPI document at /openapi/v1.json for local inspection. DEBUG-only:
// a release/AOT build maps no endpoint, so production exposes nothing. The
// committed docs/openapi.json is produced by the --emit-openapi path, not this.
app.MapOpenApi();

// --emit-openapi: the routes are now registered, so the OpenAPI document is
// complete. Write it and exit before pairing/prime/hardware wiring runs.
if (emitOpenApiPath is not null)
{
    Nexus.Service.Lifecycle.OpenApiEmitter.Emit(app, emitOpenApiPath);
    return 0;
}
#endif

{
    var pairing = app.Services.GetRequiredService<Nexus.Service.Panel.PanelPhonePairingService>();
    pairing.ServicePort = servicePort;
    pairing.HttpsPort = localHttpsCertificate is not null ? httpsPort : 0;
    if (!testHost && (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()))
    {
        // A new Allow/Deny request brings the desktop window forward so the
        // dashboard's modal pops from the retained request; an open window is
        // focused without navigating.
        var systemActions = app.Services.GetRequiredService<Nexus.Service.Actions.SystemActions>();
        pairing.PairRequestCreated += () => systemActions.OpenDashboard();
    }
    pairing.SpkiFingerprint = localHttpsCertificate is not null
        ? Nexus.Service.Security.LocalHttpsCertificate.ComputeSpkiBase64Url(localHttpsCertificate)
        : string.Empty;
}
Nexus.Service.Lifecycle.BootTimer.Mark("after pairing wire (resolves PanelPhonePairingService)");

// SPA fallback. The default pattern carries a :nonfile constraint, so any path
// whose last segment holds a dot is treated as a missing static file and 404s -
// which is every store app page, since an app id is reverse-DNS
// (/store/com.hellonexus.aquarium). Map those explicitly rather than dropping
// the constraint, so a genuinely missing asset still 404s instead of being
// answered with the shell.
app.MapFallbackToFile("store/{**appId}", "index.html");
// The default :nonfile fallback drops any /system path whose last segment has a
// dot (SDK app:<id> pages, device/<key>); real /system/* endpoints are Order-0
// routes matched before this catch-all at Order int.MaxValue.
app.MapFallbackToFile("system/{**rest}", "index.html");
// Phone QR and pairing shells open without an Authorization header or Accept: text/html.
app.MapFallbackToFile("panel/phone", "index.html").AllowPublic();
app.MapFallbackToFile("index.html");
Nexus.Service.Lifecycle.BootTimer.Mark("after MapFallbackToFile");

if (!testHost)
{
    // Prime the REST-over-relay pipeline capture once the host has started. Driving
    // a synthetic in-process request through the chain head makes the first
    // (capture) middleware record the full downstream pipeline; this MUST run after
    // ApplicationStarted, because the endpoint-execution terminal WebApplication
    // appends is only present in the built pipeline once the host has started. No
    // network call, no boot delay (it's on the post-start callback, off the
    // critical path), and no race: the relay tunnel only dispatches once a phone
    // peers up, well after this. The prime path matches no route → 404, harmless.
    app.Lifetime.ApplicationStarted.Register(() =>
    {
        var relayHttpDispatcher = app.Services.GetRequiredService<Nexus.Service.Relay.RelayHttpDispatcher>();
        var primeCtx = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = app.Services };
        primeCtx.Request.Method = "GET";
        primeCtx.Request.Path = Nexus.Service.Relay.RelayHttpDispatcher.PrimePath;
        primeCtx.Response.Body = System.IO.Stream.Null;
        try { ((IApplicationBuilder)app).Build()(primeCtx).GetAwaiter().GetResult(); }
        catch (Exception ex) { Console.Error.WriteLine($"[nexus-service] relay http pipeline prime skipped: {ex.Message}"); }
    });

    // Kill orphan processes from previous crashed sessions.
    Nexus.Service.Platform.FfmpegTracker.CleanupOrphans();
    Nexus.Service.Lifecycle.BootTimer.Mark("after FfmpegTracker.CleanupOrphans");
    Nexus.Service.Panel.PanelOverlayHostLauncher.CleanupOrphans();
    Nexus.Service.Lifecycle.BootTimer.Mark("after PanelOverlayHostLauncher.CleanupOrphans");
    Nexus.Service.Lighting.Rgb.OpenRgbProcessManager.CleanupOrphans();
    Nexus.Service.Lifecycle.BootTimer.Mark("after OpenRgbProcessManager.CleanupOrphans");
    // An uninstall that kept the data leaves its release marker behind; it must never reach a later stop.
    Nexus.Service.Lighting.Rgb.DaemonReleaseMarker.Discard();

    // Lock the SDK-app roots so a non-admin user can't plant a widget the
    // service serves (prod / LocalSystem only; no-op for an interactive dev run).
    Nexus.Service.Widgets.AppInstallPaths.SecureUserRoots();

    // Register nexus:// protocol handler (idempotent - safe on every launch)
    Nexus.Service.Platform.ProtocolHandler.Register();
#if LINUX
    // A root daemon that booted before login registered into /root; re-run once
    // the real home is adopted so the handler lands in the user's own data dir.
    Nexus.Service.Platform.Linux.LinuxSession.SessionAdopted +=
        Nexus.Service.Platform.ProtocolHandler.Register;
#endif
    Nexus.Service.Lifecycle.BootTimer.Mark("after ProtocolHandler.Register");
}

app.Lifetime.ApplicationStarted.Register(() =>
{
    Console.WriteLine($"[nexus-service] listening on {url}");
    Nexus.Service.Lifecycle.BootTimer.Mark("ApplicationStarted (host start complete, Kestrel bound)");
});

// GUI/tray/overlay wiring and the platform service host. The integration-test
// host skips all of it and falls through to the plain app.Run() below, which
// WebApplicationFactory intercepts at HostBuilt before Kestrel binds.
if (!testHost)
{
if (OperatingSystem.IsWindows() && !serviceMode)
    Nexus.Service.Platform.Windows.TrayBootstrap.ConfigureTray(app);
Nexus.Service.Lifecycle.BootTimer.Mark("after TrayBootstrap.ConfigureTray (if interactive)");

#if WINDOWS
if (serviceMode)
    Nexus.Service.Platform.Windows.TrayBootstrap.WireHelperPipe(app);
Nexus.Service.Lifecycle.BootTimer.Mark("after TrayBootstrap.WireHelperPipe (if service)");
#endif

// Linux has no OS theme source; a persisted value could never be corrected.
if (OperatingSystem.IsLinux())
    Nexus.Service.Platform.HostThemeSync.ClearUnsourced(app.Services.GetRequiredService<IConfigStore>());

Nexus.Service.Panel.OverlayHostBootstrap.Wire(app);
Nexus.Service.Lifecycle.BootTimer.Mark("after OverlayHostBootstrap.Wire");

if (OperatingSystem.IsWindows())
    Nexus.Service.Platform.Windows.TrayBootstrap.WireAppWindowAndPawnIo(app, serviceMode, suppressStartupWindow);
Nexus.Service.Lifecycle.BootTimer.Mark("after WireAppWindowAndPawnIo");

#if MACOS
return Nexus.Service.Platform.Mac.MacAppBootstrap.Run(app, servicePort);
#endif

#if WINDOWS
if (serviceMode)
{
    Nexus.Service.Lifecycle.BootTimer.Mark("calling WindowsServiceHost.Run -> app.StartAsync");
    return Nexus.Service.Lifecycle.WindowsServiceHost.Run(args, async (_, ct) =>
    {
        // Shutdown is process exit, not a graceful unwind. Start the host, wait
        // for the SCM stop signal, persist the few things the OS won't, then
        // return so WindowsServiceHost reports STOPPED and Environment.Exits
        // (a faulted host exits non-zero without STOPPED, so the SCM restarts it).
        // The OS reclaims sockets/serial/HID/GPU/file handles; the
        // KILL_ON_JOB_CLOSE child job reaps OpenRGB/ffmpeg.
        Nexus.Service.Lifecycle.HostFaultTracker.Shared.LatchOnStopping(app.Lifetime);
        await app.StartAsync(CancellationToken.None).ConfigureAwait(false);
        // Wake on either the SCM stop control (ct) or an in-process
        // StopApplication. /service/stop, the tray "Shut down", factory-reset,
        // and the GPU-change restart all stop via IHostApplicationLifetime, not
        // the SCM, so the loop must observe ApplicationStopping too.
        var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping))
        {
            try { await Task.Delay(System.Threading.Timeout.Infinite, linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        // The SCM stop path does not fire ApplicationStopping; latch before teardown starts.
        Nexus.Service.Lifecycle.HostFaultTracker.Shared.BeginStopping();
        var exitCode = Nexus.Service.Lifecycle.HostFaultTracker.Shared.ExitCode;
        // A flash must finish before the process dies. No flash: returns at once.
        var flashGate = app.Services.GetService<Nexus.Service.Devices.Firmware.FlashGate>();
        if (flashGate is not null)
        {
            await Nexus.Service.Lifecycle.FlashShutdownWait.WaitAsync(
                flashGate,
                Nexus.Service.Lifecycle.HostShutdown.FlashWaitBudget,
                Nexus.Service.Lifecycle.FlashShutdownWait.PendingInterval,
                msg => Nexus.Service.Platform.ServiceLog.Info($"[shutdown] {msg}"),
                () => Nexus.Service.Lifecycle.WindowsServiceHost.ReportStopPending(
                    Nexus.Service.Lifecycle.HostShutdown.StopPendingWaitHint)).ConfigureAwait(false);
        }
        // Backstop for a teardown step that wedges ahead of the capped set; armed only
        // now, so a running flash is never cut by it.
        using var stopWatchdog = Nexus.Service.Lifecycle.StopWatchdog.Arm(
            Nexus.Service.Lifecycle.StopWatchdog.Deadline(Nexus.Service.Lifecycle.HostShutdown.IsOsShutdown),
            () =>
            {
                Nexus.Service.Platform.ServiceLog.Warn("[shutdown] teardown outlived its deadline; exiting");
                Nexus.Service.Lifecycle.WindowsServiceHost.ReportStoppedAndExit(exitCode);
            });
        FastServiceShutdown(app);
        return exitCode;
    });
}
#endif
}

Nexus.Service.Lifecycle.BootTimer.Mark("calling app.Run() (host start begins)");
// Read before Run: the host disposes its services when Run returns or throws.
var stopping = app.Lifetime.ApplicationStopping;
try
{
    app.Run();
}
catch (OperationCanceledException) when (stopping.IsCancellationRequested)
{
    // Stopped (SIGTERM, /service/stop) before the host finished starting: a clean exit, not a crash.
}
catch (Exception ex) when (ex is not OperationCanceledException && stopping.IsCancellationRequested)
{
    // A BackgroundService that threw from ExecuteAsync rethrows here once the host stops.
    // The host already logged it and stopped; keep the exit clean instead of raising a crash report.
    // A failure before any stop was requested (a startup failure) still propagates.
    Nexus.Service.Platform.ServiceLog.Error($"host stopped after a background service failed: {ex}");
}
return 0;

// ── Local functions ─────────────────────────────────────────────────────────

#if WINDOWS
// Do only what the OS won't do on process exit, concurrently under one hard cap
// (higher when the OS itself is going down - see HostShutdown): persist
// debounced settings + dirty profile, hand every fan and pump back (the hubs
// without a failsafe hold the last commanded PWM; the SmartHub's watchdog reloads
// its flash default once the fan writes stop), blank the Q-series panel and fade lighting
// out when the machine itself is going down (RGB RAM keeps its bus in S5 on a
// board without ErP, so it holds its last frame), reset any connected Stream Deck
// (it holds its last-pushed frame with no failsafe either), kill the external
// driver tools (plain Process.Start children, so no kill-job holds them), and
// reap the cross-session UI the kill-job can't hold (overlay host + tray
// helper). A wedged hub, deck, or disconnected helper can't push the exit past
// the cap, and OpenRGB is asked to finish its pending device writes and exit
// (the kill-job is the backstop); everything else - the sockets, serial,
// remaining HID, GPU - dies with the process.
static void FastServiceShutdown(WebApplication app)
{
    var sp = app.Services;
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var osShutdown = Nexus.Service.Lifecycle.HostShutdown.IsOsShutdown;
    // A conflict kill still running lets go of the SMBus mutex and a boot held for one does not start on the bus; hosted
    // services are not stopped on this path.
    Nexus.Service.Platform.SmbusKillGate.Shared.BeginShutdown();
    // Called directly, not queued: a busy thread pool, or a hanging light or fan, must not keep RAM detection on the
    // SMBus lock until the process ends.
    bool? detectionOffBus = null;
    try { detectionOffBus = Nexus.Service.Sensors.LhmComputer.StopDetection(); } catch { }
    var detectionStopMs = sw.ElapsedMilliseconds;
    // Started before any other teardown work and on its own thread: the lights-off
    // is the one item the OS-shutdown race is lost on, so it must not queue behind
    // the synchronous setup below or the thread pool's other teardown tasks. Only
    // when the OS is going down: any other stop is followed by a service that
    // comes back and repaints, so blanking there would be a blink.
    var lightsOff = osShutdown
        ? Task.Factory.StartNew(() =>
        {
            try { sp.GetService<Nexus.Service.Lighting.SleepBlackoutCoordinator>()?.OnHostShutdown(); } catch { }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
        : Task.CompletedTask;
    var detectionState = detectionOffBus switch { true => "off the bus", false => "reading or waiting for the bus", null => "stop failed" };
    Console.Error.WriteLine($"[shutdown] RAM detection told to stop at {detectionStopMs}ms ({detectionState})");
    Nexus.Service.Lifecycle.UserHelperBootstrapper.NoteServiceStopping();
    Nexus.Service.Cooling.AdlxInitGuard.Stop(Nexus.Service.Persistence.NexusDataPaths.NexusRoot());
    // Awaited past the cap below (it bounds itself): a refresh token the server
    // already rotated must reach disk, or the next start is signed out.
    var cloudQuiesce = Task.Run(() =>
    {
        try { sp.GetService<Nexus.Service.Cloud.CloudAccountService>()?.QuiesceForShutdown(); } catch { }
    });
    // Every source writes its hand-back synchronously and in parallel under one deadline (see ShutdownHandBack), before the daemon is asked to exit and refuses a Commander Core one.
    var fanRelease = Task.Run(() =>
    {
        try
        {
            // Cooling off (or undecided) forbids any fan write, shutdown included, except the one release a switch-off queued.
            if (sp.GetService<Nexus.Service.Lifecycle.FeatureGates>()?.Cooling ?? true)
            {
                sp.GetService<IFanControlProvider>()?.HandBackForShutdown(Nexus.Service.Cooling.ShutdownHandBack.FastTeardownBudget(osShutdown));
            }
            else
            {
                sp.GetService<Nexus.Service.Cooling.CurveEngine>()?.DrainPendingRelease();
                // The release a switch-off queued only reaches a Commander Core once flushed, and not after the daemon refuses it.
                sp.GetService<Nexus.Service.Cooling.CommanderCoreCoolingProvider>()?.FlushPendingAsync(Nexus.Service.Cooling.ShutdownHandBack.WriteWait(Nexus.Service.Cooling.ShutdownHandBack.FastTeardownBudget(osShutdown))).GetAwaiter().GetResult();
            }
        }
        catch { }
    });
    var done = Task.WaitAll(new[]
    {
        // The longest single item in the set: the panel-side `input keyevent`
        // execs a JVM (measured 1674 ms on a Q60), so it is queued ahead of the
        // rest to keep it off the far side of thread-pool injection on a
        // low-core host. Only at OS shutdown, as with the LED blackout below.
        Task.Run(() =>
        {
            try
            {
                if (osShutdown)
                {
                    sp.GetService<Nexus.Service.QSeries.QSeriesPortWatcher>()?.SleepPanelsForOsShutdown();
                }
            }
            catch { }
        }),
        Task.Run(() => { try { sp.GetService<Nexus.Service.Telemetry.UsageTelemetrySink>()?.PersistForShutdown(sp.GetRequiredService<IConfigStore>(), sp.GetRequiredService<Nexus.Service.Telemetry.TelemetryClient>()); } catch { } }),
#if OFFICIAL_BUILD || DEV_TOOLS
        Task.Run(() =>
        {
            try
            {
                var assist = sp.GetService<Nexus.Service.Assist.Session.AssistSessionCoordinator>();
                if (assist is not null)
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    assist.StopAsync(cts.Token).GetAwaiter().GetResult();
                }
            }
            catch { }
        }),
#endif
        Task.Run(() =>
        {
            // The fast teardown skips the hubs' disconnect, so the remembered picture is written before the flush.
            try
            {
                foreach (var hub in sp.GetServices<Nexus.Service.Peripherals.BulkPanels.BulkPanelHub>())
                {
                    hub.Driver.PersistState();
                }
            }
            catch { }
            try { sp.GetService<IConfigStore>()?.FlushNow(); } catch { }
            try { sp.GetService<ProfileManager>()?.SaveActiveProfile(); } catch { }
        }),
        fanRelease,
        lightsOff,
        // Every stop, not only a real OS shutdown: the daemon finishes the device writes it holds
        // and exits, with a kill behind its deadline. After the lights-off, whose black frames it
        // must let land, and the fan hand-back, which it would refuse. A second SPD page-0 reset runs
        // after the daemon has exited, so the daemon cannot switch a RAM page after it; with RAM
        // temperatures on, the daemon's graceful deadline leaves SpdResetReserve for it.
        Task.Run(() =>
        {
            var cap = osShutdown
                ? Nexus.Service.Lifecycle.HostShutdown.OsShutdownTeardownBudget
                : Nexus.Service.Lifecycle.HostShutdown.FastTeardownBudget;
            var maxSpdBudget = TimeSpan.FromMilliseconds(osShutdown ? 4000 : 1200);
            return Nexus.Service.Sensors.ShutdownSpdSequence.RunAsync(
                lightsOff,
                fanRelease,
                async () =>
                {
                    var rgb = sp.GetService<Nexus.Service.Lighting.Rgb.RgbBridge>();
                    if (rgb is null)
                    {
                        return true;
                    }
                    var spdActive = sp.GetService<Nexus.Service.Sensors.ISpdPageReset>()?.SpdActive == true;
                    await rgb.StopDaemonForShutdownAsync(
                        osShutdown,
                        sw.Elapsed,
                        reserve: spdActive ? Nexus.Service.Lighting.Rgb.DaemonStopBudget.SpdResetReserve : null).ConfigureAwait(false);
                    var exited = rgb.DaemonExitConfirmed;
                    if (!exited && spdActive)
                    {
                        Console.Error.WriteLine("[lhm] final DIMM SPD page reset skipped: OpenRGB may still be running");
                    }
                    return exited;
                },
                () => sp.GetService<Nexus.Service.Sensors.ISpdPageReset>()?.FenceWalks(),
                // First pass, parallel with the daemon stop: the SMBus mutex is taken per transaction, not across pages, so the
                // reset does not starve the daemon's last DIMM writes (measured: nothing pending on T1 while it ran).
                () =>
                {
                    try
                    {
                        Nexus.Service.Platform.SmbusKillGate.Shared.WaitForMutexRelease();
                        sp.GetService<Nexus.Service.Sensors.ISpdPageReset>()?.ResetSpdPages(maxSpdBudget);
                    }
                    catch { }
                },
                budget => sp.GetService<Nexus.Service.Sensors.ISpdPageReset>()?.ResetSpdPagesFinal(budget),
                () => sw.Elapsed,
                cap,
                maxSpdBudget);
        }),
        Task.Run(() => { try { sp.GetService<Nexus.Service.Peripherals.StreamDeck.StreamDeckConnectionWorker>()?.ResetConnectedSurfacesForShutdown(); } catch { } }),
        Task.Run(() => { try { sp.GetService<Nexus.Service.Peripherals.Nollie.NollieConnectionWorker>()?.ReleaseAllForShutdown(); } catch { } }),
        Task.Run(() => { try { sp.GetService<Nexus.Service.Peripherals.BulkPanels.HydroShift2CurvePlayer>()?.ReleaseForShutdown(); } catch { } }),
        Task.Run(() => { try { ReleaseUniversalScreen88(sp); } catch { } }),
        Task.Run(() => { try { ReleaseCorsairLinkLcd(sp); } catch { } }),
        Task.Run(() => { try { sp.GetService<Nexus.Service.Peripherals.CorsairLink.CorsairLinkConnectionWorker>()?.ReleaseForShutdown(); } catch { } }),
        Task.Run(() => { try { ReleaseGalleonSd(sp); } catch { } }),
        Task.Run(() => { try { sp.GetService<Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveBoard>()?.ReleaseForShutdown(TimeSpan.FromSeconds(1)); } catch { } }),
        Task.Run(() => { try { sp.GetService<Nexus.Service.Common.ExternalTools.ExternalToolManager>()?.TerminateAll(); } catch { } }),
#if DEV_TOOLS
        Task.Run(() => { try { sp.GetService<Nexus.Service.Mcp.Assistant.OllamaRuntimeManager>()?.StopChildForShutdown(); } catch { } }),
#endif
        Task.Run(() => FastWindowsUiTeardown(sp)),
    }, millisecondsTimeout: (int)(osShutdown
        ? Nexus.Service.Lifecycle.HostShutdown.OsShutdownTeardownBudget
        : Nexus.Service.Lifecycle.HostShutdown.FastTeardownBudget).TotalMilliseconds);
    Console.Error.WriteLine($"[shutdown] fast teardown {(done ? "complete" : "TIMED OUT")} in {sw.ElapsedMilliseconds}ms");
    if (done) Nexus.Service.Cooling.AdlxInitGuard.ClearFirstStrike(Nexus.Service.Persistence.NexusDataPaths.NexusRoot());
    cloudQuiesce.Wait();
}

// Disposing a hub hands the board back (hardware mode, dials autonomous) and retires it, so no worker reconnect retakes it.
static void ReleaseGalleonSd(IServiceProvider sp)
{
    sp.GetService<Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdHub>()?.Dispose();
    sp.GetService<Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdDialsHub>()?.Dispose();
}

// The fast teardown skips the connection worker's release; retired first so no reconnect retakes the glass.
static void ReleaseUniversalScreen88(IServiceProvider sp)
{
    foreach (var hub in sp.GetServices<Nexus.Service.Peripherals.BulkPanels.BulkPanelHub>())
    {
        if (hub.Driver is Nexus.Service.Peripherals.BulkPanels.UniversalScreen88Driver screen88)
        {
            screen88.Retire();
            hub.Detach();
        }
    }
}

// Hands the iCUE LINK LCD back to its stored screen; not while another program drives the hub.
static void ReleaseCorsairLinkLcd(IServiceProvider sp)
{
    var hubs = sp.GetService<Nexus.Service.Peripherals.CorsairLink.CorsairLinkHubs>();
    sp.GetService<Nexus.Service.Peripherals.CorsairLink.CorsairLinkLcd>()?
        .ReleaseForShutdown(handBack: hubs?.LcdHub is not { ForeignHostSeen: true });
}

// The overlay host and tray helper run in the user session (spawned cross-session
// via schtasks), so the KILL_ON_JOB_CLOSE job can't hold them. Reap the overlay
// directly and ask the helper to exit, briefly.
static void FastWindowsUiTeardown(IServiceProvider sp)
{
    // Stop() latches the no-respawn flag, but it reaps the overlay by a PID file
    // that the flaky cross-session schtasks spawn doesn't always write in time,
    // so also reap any nexus-overlay by image name.
    try { sp.GetService<Nexus.Service.Panel.PanelOverlayHostLauncher>()?.Stop(); } catch { }
    try
    {
        foreach (var p in System.Diagnostics.Process.GetProcessesByName("nexus-overlay"))
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            try { p.Dispose(); } catch { }
        }
    }
    catch { }
    try
    {
        var registry = sp.GetService<Nexus.Service.Helper.HelperRegistry>();
        if (registry is not null)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
            Nexus.Service.Helper.Domains.LifecycleCommands
                .SendShutdownAsync(registry, cts.Token).GetAwaiter().GetResult();
        }
    }
    catch { }
}
#endif

// Only a Nexus service counts: anything else on the port is not ours to wait for.
static bool IsNexusServing(int servicePort)
{
    try
    {
        using var http = new System.Net.Http.HttpClient(new System.Net.Http.SocketsHttpHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(2),
        };
        return http.GetStringAsync($"http://127.0.0.1:{servicePort}/ping").GetAwaiter().GetResult()
            .Contains("\"nexus-service\"", StringComparison.Ordinal);
    }
    catch
    {
        return false;
    }
}

// Same bound the OTA swap and factory reset give the old process to exit.
static void WaitForSiblingInstancesToExit()
{
    var self = Environment.ProcessPath;
    if (string.IsNullOrEmpty(self))
        return;
    foreach (var proc in System.Diagnostics.Process.GetProcessesByName(Path.GetFileNameWithoutExtension(self)))
    {
        using (proc)
        {
            try
            {
                if (proc.Id != Environment.ProcessId && string.Equals(Nexus.Service.Lifecycle.OwnNexusExe.ImagePathOf(proc.Id), self, StringComparison.Ordinal))
                    Nexus.Service.Lifecycle.FactoryReset.WaitForProcessExit(proc.Id, TimeSpan.FromSeconds(30));
            }
            catch
            {
                // Exited, or not inspectable (a root process's image path is unreadable from another user's
                // process, which only the macOS agent or a systemd unit of the same user reaches): nothing to wait for.
            }
        }
    }
}

static void OpenExistingServiceWindow(int servicePort)
{
    try
    {
        if (OperatingSystem.IsWindows())
        {
            Nexus.Service.Platform.Windows.TrayIcon.OpenLocalWindow(servicePort);
            return;
        }

        // macOS: the running instance owns the native flush window; a Chrome --app window is
        // a titled browser window, so it is only the fallback when nothing answers.
        if (OperatingSystem.IsMacOS() && ServiceLaunchIntent.TryOpenWindowViaRunningService(servicePort))
            return;

        OpenInAppMode(ServiceLaunchIntent.LocalDashboardUrl(servicePort));
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[nexus-service] second launch window handoff failed: {ex.Message}");
    }
}

static void OpenInAppMode(string url)
{
    // Find Chrome or Edge and launch with --app=URL for a chromeless window
    // (no address bar, no tabs) - similar to msedge.exe --app on Windows.
    // Fall back to the default browser if neither is installed.
    try
    {
        string? browser = null;
        string[] candidates = RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
            ? Nexus.Service.Platform.DesktopBrowserCatalog.MacAppModeBrowserPaths
            : Array.Empty<string>();

        foreach (var path in candidates)
        {
            if (System.IO.File.Exists(path))
            { browser = path; break; }
        }

        if (browser is not null)
        {
            var dataDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nexus-app");
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = browser,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add($"--app={url}");
            psi.ArgumentList.Add($"--user-data-dir={dataDir}");
            Nexus.Service.Platform.ShellLauncher.Default.Start(psi);
            return;
        }

        // Fallback: open in default browser
        Nexus.Service.Platform.ShellLauncher.Default.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = url,
            UseShellExecute = true,
        });
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[mac-status-bar] open {url} failed: {ex.Message}");
    }
}

// Exposes the implicit top-level Program type to the test assembly so
// WebApplicationFactory<Program> can host the app in-process. No members - the
// entry point is the top-level statements above. See Integration/NexusAppFactory.
public partial class Program { }
