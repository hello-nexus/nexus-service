using System.Net.Http;
using Nexus.Service.Activity;
using Nexus.Service.Auth;
using Nexus.Service.Cooling;
using Nexus.Service.Devices;
using Nexus.Service.Discord;
using Nexus.Service.Fps;
#if WINDOWS
using Nexus.Service.Helper;
#endif
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Mcp.Assistant;
using Nexus.Service.Obs;
using Nexus.Service.Peripherals.Keeb;
using Nexus.Service.Peripherals.QSeries;
using Nexus.Service.Peripherals.Y70;
using Nexus.Service.Plugins;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Sensors;
using Nexus.Service.Sockets;
using Nexus.Service.Steam;
using Nexus.Service.Update;
using Microsoft.Extensions.DependencyInjection;

namespace Nexus.Service.DependencyInjection;

/// <summary>
/// Per-domain DI extension methods. Program.cs composes them into a single
/// fluent chain instead of inlining ~400 lines of platform-conditional
/// AddSingleton blocks. Each method keeps its own #if WINDOWS / runtime
/// platform checks so the AOT trim model is unchanged.
/// </summary>
public static class NexusServiceCollectionExtensions
{
    public static IServiceCollection AddNexusCore(this IServiceCollection services)
    {
#if WINDOWS
        services.AddSingleton<LhmComputer>();
        services.AddSingleton<ISpdPageReset>(sp => sp.GetRequiredService<LhmComputer>());
        services.AddSingleton<IPerformanceProvider, Nexus.Service.Platform.Windows.WindowsPerformanceProvider>();
#else
        services.AddSingleton<IPerformanceProvider>(_ => PerformanceProviderFactory.Create());
#endif
        services.AddSingleton<IConfigStore, JsonConfigStore>();
        services.AddSingleton<TokenService>();
        services.AddSingleton<ILoopbackPeerResolver, OsLoopbackPeerResolver>();
        services.AddSingleton<DesktopCallerAuthority>();
        services.AddSingleton<SupportSessionManager>();
        services.AddSingleton<ISupportSessionState>(sp => sp.GetRequiredService<SupportSessionManager>());
        services.AddSingleton<Nexus.Service.Lifecycle.FeatureGates>();
        services.AddSingleton<Nexus.Service.Lifecycle.FeatureReconciler>();

#if WINDOWS
        services.AddSingleton<IFpsProvider, WindowsFpsProvider>();
#else
        services.AddSingleton<IFpsProvider, StubFpsProvider>();
#endif
        services.AddSingleton<MultiplexHub>();
        services.AddSingleton<LightingOutputHub>();
        services.AddSingleton<ScreenPreviewHub>();
        services.AddSingleton<Nexus.Service.Monitoring.MonitoringBroadcaster>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Monitoring.MonitoringBroadcaster>());
        services.AddHostedService<Nexus.Service.Activity.MediaTopicPublisher>();
        services.AddSingleton<Nexus.Service.Lifecycle.RestrictedModePublisher>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lifecycle.RestrictedModePublisher>());
        // ConflictWatcher polls the running process list against
        // ConflictAppCatalog and publishes to the "conflicts" multiplex
        // topic. OpenRgbProcessManager is only registered on Win/Mac, so
        // we resolve it as optional so the watcher can ignore the bundled
        // child OpenRGB process where present.
        services.AddSingleton<Nexus.Service.Conflicts.ConflictWatcher>(sp =>
            new Nexus.Service.Conflicts.ConflictWatcher(
                sp.GetRequiredService<MultiplexHub>(),
                sp.GetService<Nexus.Service.Lighting.Rgb.OpenRgbProcessManager>(),
                sp.GetRequiredService<Nexus.Service.Lifecycle.FeatureGates>(),
                handler => sp.GetService<Nexus.Service.Devices.DeviceManager>()?.IsDisplayInUse(handler) == true,
                handler => sp.GetService<Nexus.Service.Devices.DeviceManager>()?.IsHandlerInUse(handler) == true,
                handler => sp.GetService<Nexus.Service.Devices.DeviceManager>()?.IsHandlerPresent(handler) == true));
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Conflicts.ConflictWatcher>());
        services.AddSingleton<Nexus.Service.Conflicts.IConflictDetector>(
            sp => sp.GetRequiredService<Nexus.Service.Conflicts.ConflictWatcher>());
        // Opt-in one-shot startup shutdown of detected conflicting apps.
        // Registered after the watcher so its scan is served by the same
        // singleton the rest of the service reads, and as a singleton in its
        // own right so the Windows tray bootstrap can subscribe to its
        // AppsTerminated event.
        // The one way a competing app is ended from the sweep, the dashboard and the notice: a graceful close first, a hard kill as the fallback.
        services.AddSingleton(sp => new Nexus.Service.Conflicts.ConflictGracefulEnd(
            sp.GetService<Nexus.Service.Conflicts.IAppSessionEnder>(),
            message => Nexus.Service.Platform.ServiceLog.Info($"[conflicts] {message}")));
        services.AddSingleton<Nexus.Service.Conflicts.ConflictStartupShutdown>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Conflicts.ConflictStartupShutdown>());
        services.AddHostedService<Nexus.Service.Devices.VendorAppControlPause>();
        return services;
    }

    public static IServiceCollection AddNexusSensors(this IServiceCollection services)
    {
        services.AddSingleton(sp =>
        {
            var astral = new Nexus.Service.Sensors.Astral.AstralMonitor(
                sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
                sp.GetRequiredService<Nexus.Service.Platform.Power.ISystemPowerProvider>());
            // Resolved at raise time: the alert service sits behind the sensors in the graph.
            astral.AlertSink = notice => sp.GetRequiredService<Nexus.Service.Diagnostics.DiagnosticsAlertService>()
                .Raise(notice, ignoreMaster: notice.Kind == Nexus.Service.Sensors.Astral.AstralMonitor.CountdownKind);
            return astral;
        });
#if DEV_TOOLS
        services.AddSingleton<Nexus.Service.Dev.AstralSim>();
#endif
#if WINDOWS
        services.AddSingleton<ISensorProvider, LibreHardwareSensorProvider>();
#elif MACOS
        services.AddSingleton<ISensorProvider, MacSensorProvider>();
#elif LINUX
        services.AddSingleton<ISensorProvider, LinuxSensorProvider>();
#else
#error No ISensorProvider for this target - wire one when adding a platform.
#endif
        // Idle until a lighting shader reads a sensor uniform; see SensorFeed.
        services.AddSingleton(sp => new Nexus.Service.Lighting.Engine.SensorFeed(sp.GetRequiredService<ISensorProvider>(), () => sp.GetService<IFanControlProvider>()));
        services.AddSingleton<ProcessMonitor>();
        services.AddHostedService(sp => sp.GetRequiredService<ProcessMonitor>());
        services.AddSingleton<Nexus.Service.Activity.GpuProcessMonitor>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Activity.GpuProcessMonitor>());
        services.AddSingleton<SystemSpecsCollector>();
        // Pre-warms the specs cache in the background after host start so the
        // first Devices → System Specs request doesn't pay the cold reads.
        // Hard rule: this MUST stay off the startup critical path -
        // see SystemSpecsPrewarmService.ExecuteAsync.
        services.AddHostedService<SystemSpecsPrewarmService>();
        services.AddSingleton<OemInfo>();
        // Warms the SMBIOS manufacturer read off the critical path; see
        // OemInfoPrewarmService.ExecuteAsync.
        services.AddHostedService<OemInfoPrewarmService>();
        // Pushes a pairing-QR-refresh nudge to the dashboard when the host IP
        // changes (VPN/Wi-Fi↔wired/DHCP), so a displayed QR doesn't keep
        // embedding a stale LAN address until its TTL. Off the critical path -
        // it only subscribes to NetworkChange.NetworkAddressChanged.
        services.AddHostedService<Nexus.Service.Net.NetworkAddressChangeListener>();
        // One-time hardware/specs snapshot to nexus-service.log after discovery
        // settles, so a tester's log opens with the full detected picture.
        // Off the critical path; see StartupDiagnosticsDumpService.ExecuteAsync.
        services.AddHostedService<Nexus.Service.Diagnostics.StartupDiagnosticsDumpService>();
        // Anonymous fleet heartbeat - post-boot, off the critical path, gated by
        // the collect-anonymous-data setting (default on).
        services.AddHostedService<Nexus.Service.Telemetry.HeartbeatService>();
        // Product telemetry - anonymous events to nexus-api, same opt-out + install
        // id as the heartbeat. Inject ITelemetry and call Capture(...). The flush
        // worker stays dormant until a sink is enabled (official builds only).
        services.AddSingleton<Nexus.Service.Telemetry.TelemetryClient>();
#if DEV_TOOLS
        // Dev-tools simulated events: in-memory read-path overlays, never fan or settings writes.
        services.AddSingleton<Nexus.Service.Dev.DevSimEvents>(sp =>
        {
            var sim = new Nexus.Service.Dev.DevSimEvents();
            sim.EffectiveLimit = () => sp.GetService<Nexus.Service.Cooling.ThermalGuardController>()?.GetState().LimitC;
            var failureLogged = false;
            sim.Changed += () =>
            {
                try { Nexus.Service.Routes.DevSimRoutes.BroadcastAll(sp); }
                catch (Exception ex)
                {
                    // A failed broadcast must not fail the toggle; the first one is logged.
                    if (!failureLogged)
                    {
                        failureLogged = true;
                        Console.Error.WriteLine($"[dev-sim] broadcast failed: {ex.Message}");
                    }
                }
            };
            return sim;
        });
        // Dev-tools builds keep the last app_* events for GET /apps-api/telemetry/recent.
        services.AddSingleton<Nexus.Service.Telemetry.AppEventRecorder>(sp => new Nexus.Service.Telemetry.AppEventRecorder(
            sp.GetRequiredService<Nexus.Service.Telemetry.TelemetryClient>(),
            () => !sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>().Load().Telemetry.CollectAnonymousData
                ? "opted_out"
                : Nexus.Service.Common.ClientCredential.IsOfficial ? "on" : "off"));
        services.AddSingleton<Nexus.Service.Telemetry.ITelemetry>(
            sp => sp.GetRequiredService<Nexus.Service.Telemetry.AppEventRecorder>());
        services.AddSingleton(new Nexus.Service.Telemetry.AppTelemetryRateLimiter(60));
#else
        services.AddSingleton<Nexus.Service.Telemetry.ITelemetry>(
            sp => sp.GetRequiredService<Nexus.Service.Telemetry.TelemetryClient>());
#endif
        services.AddSingleton(new Nexus.Service.Telemetry.UsageTelemetrySink(Nexus.Service.Common.ClientCredential.IsOfficial));
        services.AddSingleton<Nexus.Service.Telemetry.ITelemetrySink>(
            sp => sp.GetRequiredService<Nexus.Service.Telemetry.UsageTelemetrySink>());
        if (Nexus.Service.Common.ClientCredential.IsOfficial)
        {
            services.AddSingleton<Nexus.Service.Telemetry.IUsageTransport, Nexus.Service.Telemetry.UsageTransport>();
            services.AddHostedService<Nexus.Service.Telemetry.UsageTelemetryWorker>();
        }
        services.AddHostedService<Nexus.Service.Telemetry.TelemetryFlushService>();
        // Attaches the hardware/system profile (specs + recognized connected
        // devices) to the anonymous person via Identify. Post-boot, refreshed.
        services.AddHostedService<Nexus.Service.Telemetry.SystemProfileService>();
        // Fleet events (install / specs / opt_out / opt_in) to nexus-api, with
        // persisted per-event delivered state retried at boot and hourly. The
        // consent route also calls FleetEventService directly for an
        // immediate delivery attempt on a real opt_out/opt_in transition.
        if (Nexus.Service.Common.ClientCredential.IsOfficial)
        {
            services.AddSingleton<Nexus.Service.Telemetry.IFleetEventTransport, Nexus.Service.Telemetry.FleetEventTransport>();
        }
        else
        {
            services.AddSingleton<Nexus.Service.Telemetry.IFleetEventTransport, Nexus.Service.Telemetry.NullFleetEventTransport>();
        }
        services.AddSingleton<Nexus.Service.Telemetry.FleetEventService>();
        if (Nexus.Service.Common.ClientCredential.IsOfficial)
        {
            services.AddHostedService<Nexus.Service.Telemetry.FleetTelemetryWorker>();
        }
        // Global error reporting: unhandled errors aggregate by fingerprint and ride to nexus-api's /telemetry/errors.
        if (Nexus.Service.Common.ClientCredential.IsOfficial)
        {
            services.AddSingleton<Nexus.Service.Telemetry.IErrorTransport, Nexus.Service.Telemetry.ErrorTransport>();
            services.AddHostedService<Nexus.Service.Telemetry.ErrorReportWorker>();
        }
        else
        {
            services.AddSingleton<Nexus.Service.Telemetry.IErrorTransport, Nexus.Service.Telemetry.NullErrorTransport>();
        }
        services.AddSingleton<Nexus.Service.Telemetry.ErrorReporter>();
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider, Nexus.Service.Telemetry.ErrorLoggerProvider>();
#if WINDOWS
        // Triggers the IFanControlProvider singleton ctor (which transitively
        // constructs LhmComputer + kicks off its background Open()) right
        // after host start. Same "warmup off critical path" pattern as
        // SystemSpecsPrewarmService. Windows-only because LhmComputer is the
        // only IFanControlProvider implementation that needs prewarming.
        services.AddHostedService<LhmWarmupService>();
#endif
        return services;
    }

    public static IServiceCollection AddNexusCooling(this IServiceCollection services)
    {
        // The runtime plugin-provider registry - the single seam the cooling /
        // sensor / device / DFU composites read so a plugin can add a source
        // without a rebuild. Empty until the broker (Phase 2) registers one.
        services.AddSingleton<PluginProviderRegistry>();
        services.AddSingleton<StubCoolingProvider>();
        services.AddSingleton<Nexus.Service.Cooling.CommanderCoreCoolingProvider>(sp => new Nexus.Service.Cooling.CommanderCoreCoolingProvider(
            new Nexus.Service.Cooling.RgbBridgeCommanderCoreSource(() => sp.GetRequiredService<Nexus.Service.Lighting.Rgb.RgbBridge>()),
            sp.GetRequiredService<Nexus.Service.Lighting.Rgb.IRgbController>() as Nexus.Service.Lighting.Rgb.INexusCoolingTransport
                ?? new Nexus.Service.Lighting.Rgb.NoNexusCoolingTransport(),
            sp.GetRequiredService<IConfigStore>()));
        services.AddHostedService<Nexus.Service.Cooling.CommanderCoreCoolingWorker>();
        // Pick the motherboard-side provider per platform, registered under
        // the concrete type. The public IFanControlProvider / ICoolingProvider
        // bindings below resolve to CompositeFanControlProvider so the curve
        // engine and routes see motherboard + NP50 channels through one shape.
#if WINDOWS
        services.AddSingleton<WindowsFanControlProvider>();
        services.AddSingleton<IFanControlProvider>(sp => new CompositeFanControlProvider(
            sp.GetRequiredService<WindowsFanControlProvider>(),
            sp.GetRequiredService<Np50CoolingProvider>(),
            sp.GetRequiredService<MiniHubCoolingProvider>(),
            sp.GetRequiredService<PluginProviderRegistry>(),
            sp.GetRequiredService<IConfigStore>(),
            new CompositeFanControlProvider.FanSource(
                SmartHubCoolingProvider.IsSmartHubId, sp.GetRequiredService<SmartHubCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                QSeriesCoolerCoolingProvider.IsQSeriesId, sp.GetRequiredService<QSeriesCoolerCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.LianLiCoolingProvider.IsLianLiId, sp.GetRequiredService<Nexus.Service.Cooling.LianLiCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.LianLiTlCoolingProvider.IsLianLiTlId, sp.GetRequiredService<Nexus.Service.Cooling.LianLiTlCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.Galahad2CoolingProvider.IsGalahad2Id, sp.GetRequiredService<Nexus.Service.Cooling.Galahad2CoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.KrakenCoolingProvider.IsKrakenId, sp.GetRequiredService<Nexus.Service.Cooling.KrakenCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.HydroShift2CoolingProvider.IsHydroShift2Id, sp.GetRequiredService<Nexus.Service.Cooling.HydroShift2CoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.RyujinCoolingProvider.IsRyujinId, sp.GetRequiredService<Nexus.Service.Cooling.RyujinCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.HydroShift2CurveCoolingProvider.IsHydroShift2CurveId, sp.GetRequiredService<Nexus.Service.Cooling.HydroShift2CurveCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.Galahad2LcdCoolingProvider.IsGalahad2LcdId, sp.GetRequiredService<Nexus.Service.Cooling.Galahad2LcdCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.HydroShiftCoolingProvider.IsHydroShiftLcdId, sp.GetRequiredService<Nexus.Service.Cooling.HydroShiftCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.CorsairLinkCoolingProvider.IsCorsairId, sp.GetRequiredService<Nexus.Service.Cooling.CorsairLinkCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.Slv3CoolingProvider.IsSlv3Id, sp.GetRequiredService<Nexus.Service.Cooling.Slv3CoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.FlexCoolingProvider.IsFlexId, sp.GetRequiredService<Nexus.Service.Cooling.FlexCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.TryxCoolingProvider.IsTryxId, sp.GetRequiredService<Nexus.Service.Cooling.TryxCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.AsiahorseUmbraCoolingProvider.IsUmbraId, sp.GetRequiredService<Nexus.Service.Cooling.AsiahorseUmbraCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.NzxtFanControllerCoolingProvider.IsNzxtFanControllerId, sp.GetRequiredService<Nexus.Service.Cooling.NzxtFanControllerCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.CorsairPsuCoolingProvider.IsCorsairPsuId, sp.GetRequiredService<Nexus.Service.Cooling.CorsairPsuCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.CommanderCoreCoolingProvider.IsCommanderCoreId, sp.GetRequiredService<Nexus.Service.Cooling.CommanderCoreCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.LianLiEdgeHubAdvCoolingProvider.IsEdgeHubAdvId, sp.GetRequiredService<Nexus.Service.Cooling.LianLiEdgeHubAdvCoolingProvider>())));
        services.AddSingleton<Nexus.Service.Peripherals.LianLiEdgeHubAdv.LianLiEdgeHubAdvHub>(sp =>
            new Nexus.Service.Peripherals.LianLiEdgeHubAdv.LianLiEdgeHubAdvHub(
                sp.GetRequiredService<Nexus.Service.Peripherals.Hid.IHidEnumerator>(),
                sp.GetRequiredService<Nexus.Service.Devices.Detection.HardwarePresence>()));
        services.AddSingleton<Nexus.Service.Cooling.LianLiEdgeHubAdvCoolingProvider>();
        services.AddHostedService<Nexus.Service.Peripherals.LianLiEdgeHubAdv.LianLiEdgeHubAdvWorker>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.LianLiEdgeHubAdvHandler>();
        services.AddSingleton<Nexus.Service.Cooling.CorsairPsuCoolingProvider>(sp =>
        {
            var lhm = sp.GetService<LhmComputer>();
            return new Nexus.Service.Cooling.CorsairPsuCoolingProvider(
                new Nexus.Service.Peripherals.Corsair.Psu.HidCorsairPsuTransport(sp.GetRequiredService<Nexus.Service.Peripherals.Hid.IHidEnumerator>(), sp.GetRequiredService<Nexus.Service.Devices.Detection.HardwarePresence>()),
                () => lhm is null || lhm.OpenTask.IsCompleted,
                psuTemperatures: () => lhm?.PsuTemperatures() ?? System.Array.Empty<Nexus.Service.Cooling.PsuTemperature>());
        });
        services.AddSingleton<ICoolingProvider>(sp => (ICoolingProvider)sp.GetRequiredService<IFanControlProvider>());
#elif MACOS
        services.AddSingleton<MacFanControlProvider>();
        services.AddSingleton<IFanControlProvider>(sp => new CompositeFanControlProvider(
            sp.GetRequiredService<MacFanControlProvider>(),
            sp.GetRequiredService<Np50CoolingProvider>(),
            sp.GetRequiredService<MiniHubCoolingProvider>(),
            sp.GetRequiredService<PluginProviderRegistry>(),
            sp.GetRequiredService<IConfigStore>(),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.CommanderCoreCoolingProvider.IsCommanderCoreId, sp.GetRequiredService<Nexus.Service.Cooling.CommanderCoreCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                SmartHubCoolingProvider.IsSmartHubId, sp.GetRequiredService<SmartHubCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                QSeriesCoolerCoolingProvider.IsQSeriesId, sp.GetRequiredService<QSeriesCoolerCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.LianLiCoolingProvider.IsLianLiId, sp.GetRequiredService<Nexus.Service.Cooling.LianLiCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.LianLiTlCoolingProvider.IsLianLiTlId, sp.GetRequiredService<Nexus.Service.Cooling.LianLiTlCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.Galahad2CoolingProvider.IsGalahad2Id, sp.GetRequiredService<Nexus.Service.Cooling.Galahad2CoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.KrakenCoolingProvider.IsKrakenId, sp.GetRequiredService<Nexus.Service.Cooling.KrakenCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.HydroShift2CoolingProvider.IsHydroShift2Id, sp.GetRequiredService<Nexus.Service.Cooling.HydroShift2CoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.RyujinCoolingProvider.IsRyujinId, sp.GetRequiredService<Nexus.Service.Cooling.RyujinCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.HydroShift2CurveCoolingProvider.IsHydroShift2CurveId, sp.GetRequiredService<Nexus.Service.Cooling.HydroShift2CurveCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.Galahad2LcdCoolingProvider.IsGalahad2LcdId, sp.GetRequiredService<Nexus.Service.Cooling.Galahad2LcdCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.HydroShiftCoolingProvider.IsHydroShiftLcdId, sp.GetRequiredService<Nexus.Service.Cooling.HydroShiftCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.CorsairLinkCoolingProvider.IsCorsairId, sp.GetRequiredService<Nexus.Service.Cooling.CorsairLinkCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.Slv3CoolingProvider.IsSlv3Id, sp.GetRequiredService<Nexus.Service.Cooling.Slv3CoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.FlexCoolingProvider.IsFlexId, sp.GetRequiredService<Nexus.Service.Cooling.FlexCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.TryxCoolingProvider.IsTryxId, sp.GetRequiredService<Nexus.Service.Cooling.TryxCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.AsiahorseUmbraCoolingProvider.IsUmbraId, sp.GetRequiredService<Nexus.Service.Cooling.AsiahorseUmbraCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.NzxtFanControllerCoolingProvider.IsNzxtFanControllerId, sp.GetRequiredService<Nexus.Service.Cooling.NzxtFanControllerCoolingProvider>())));
        services.AddSingleton<ICoolingProvider>(sp => (ICoolingProvider)sp.GetRequiredService<IFanControlProvider>());
#elif LINUX
        // hwmon (motherboard + AMD GPU via amdgpu) + liquidctl USB coolers
        // + NVIDIA GPU fans, layered onto the same composite the routes see.
        services.AddSingleton<LinuxFanControlProvider>();
        services.AddSingleton(sp => new LinuxLiquidctlProvider(
            sp.GetRequiredService<IConfigStore>(),
            sp.GetRequiredService<Nexus.Service.Lighting.Rgb.RgbBridge>(),
            sp.GetRequiredService<Nexus.Service.Peripherals.Nzxt.KrakenHub>(),
            sp.GetRequiredService<Nexus.Service.Devices.Detection.HardwarePresence>()));
        services.AddSingleton<LinuxNvidiaFanProvider>();
        services.AddSingleton<IFanControlProvider>(sp => new CompositeFanControlProvider(
            sp.GetRequiredService<LinuxFanControlProvider>(),
            sp.GetRequiredService<Np50CoolingProvider>(),
            sp.GetRequiredService<MiniHubCoolingProvider>(),
            sp.GetRequiredService<PluginProviderRegistry>(),
            sp.GetRequiredService<IConfigStore>(),
            new CompositeFanControlProvider.FanSource(
                SmartHubCoolingProvider.IsSmartHubId, sp.GetRequiredService<SmartHubCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                QSeriesCoolerCoolingProvider.IsQSeriesId, sp.GetRequiredService<QSeriesCoolerCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                LinuxLiquidctlProvider.IsLiquidctlId, sp.GetRequiredService<LinuxLiquidctlProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.CommanderCoreCoolingProvider.IsCommanderCoreId, sp.GetRequiredService<Nexus.Service.Cooling.CommanderCoreCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                LinuxNvidiaFanProvider.IsNvidiaId, sp.GetRequiredService<LinuxNvidiaFanProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.LianLiCoolingProvider.IsLianLiId, sp.GetRequiredService<Nexus.Service.Cooling.LianLiCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.LianLiTlCoolingProvider.IsLianLiTlId, sp.GetRequiredService<Nexus.Service.Cooling.LianLiTlCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.Galahad2CoolingProvider.IsGalahad2Id, sp.GetRequiredService<Nexus.Service.Cooling.Galahad2CoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.KrakenCoolingProvider.IsKrakenId, sp.GetRequiredService<Nexus.Service.Cooling.KrakenCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.HydroShift2CoolingProvider.IsHydroShift2Id, sp.GetRequiredService<Nexus.Service.Cooling.HydroShift2CoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.RyujinCoolingProvider.IsRyujinId, sp.GetRequiredService<Nexus.Service.Cooling.RyujinCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.HydroShift2CurveCoolingProvider.IsHydroShift2CurveId, sp.GetRequiredService<Nexus.Service.Cooling.HydroShift2CurveCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.Galahad2LcdCoolingProvider.IsGalahad2LcdId, sp.GetRequiredService<Nexus.Service.Cooling.Galahad2LcdCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.HydroShiftCoolingProvider.IsHydroShiftLcdId, sp.GetRequiredService<Nexus.Service.Cooling.HydroShiftCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.CorsairLinkCoolingProvider.IsCorsairId, sp.GetRequiredService<Nexus.Service.Cooling.CorsairLinkCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.Slv3CoolingProvider.IsSlv3Id, sp.GetRequiredService<Nexus.Service.Cooling.Slv3CoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.FlexCoolingProvider.IsFlexId, sp.GetRequiredService<Nexus.Service.Cooling.FlexCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.TryxCoolingProvider.IsTryxId, sp.GetRequiredService<Nexus.Service.Cooling.TryxCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.AsiahorseUmbraCoolingProvider.IsUmbraId, sp.GetRequiredService<Nexus.Service.Cooling.AsiahorseUmbraCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.NzxtFanControllerCoolingProvider.IsNzxtFanControllerId, sp.GetRequiredService<Nexus.Service.Cooling.NzxtFanControllerCoolingProvider>())));
        services.AddSingleton<ICoolingProvider>(sp => (ICoolingProvider)sp.GetRequiredService<IFanControlProvider>());
#else
        services.AddSingleton<IFanControlProvider>(sp => new CompositeFanControlProvider(
            sp.GetRequiredService<StubCoolingProvider>(),
            sp.GetRequiredService<Np50CoolingProvider>(),
            sp.GetRequiredService<MiniHubCoolingProvider>(),
            sp.GetRequiredService<PluginProviderRegistry>(),
            sp.GetRequiredService<IConfigStore>(),
            new CompositeFanControlProvider.FanSource(
                SmartHubCoolingProvider.IsSmartHubId, sp.GetRequiredService<SmartHubCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                QSeriesCoolerCoolingProvider.IsQSeriesId, sp.GetRequiredService<QSeriesCoolerCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.LianLiCoolingProvider.IsLianLiId, sp.GetRequiredService<Nexus.Service.Cooling.LianLiCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.LianLiTlCoolingProvider.IsLianLiTlId, sp.GetRequiredService<Nexus.Service.Cooling.LianLiTlCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.Galahad2CoolingProvider.IsGalahad2Id, sp.GetRequiredService<Nexus.Service.Cooling.Galahad2CoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.KrakenCoolingProvider.IsKrakenId, sp.GetRequiredService<Nexus.Service.Cooling.KrakenCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.HydroShift2CoolingProvider.IsHydroShift2Id, sp.GetRequiredService<Nexus.Service.Cooling.HydroShift2CoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.RyujinCoolingProvider.IsRyujinId, sp.GetRequiredService<Nexus.Service.Cooling.RyujinCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.HydroShift2CurveCoolingProvider.IsHydroShift2CurveId, sp.GetRequiredService<Nexus.Service.Cooling.HydroShift2CurveCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.Galahad2LcdCoolingProvider.IsGalahad2LcdId, sp.GetRequiredService<Nexus.Service.Cooling.Galahad2LcdCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.HydroShiftCoolingProvider.IsHydroShiftLcdId, sp.GetRequiredService<Nexus.Service.Cooling.HydroShiftCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.CorsairLinkCoolingProvider.IsCorsairId, sp.GetRequiredService<Nexus.Service.Cooling.CorsairLinkCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.Slv3CoolingProvider.IsSlv3Id, sp.GetRequiredService<Nexus.Service.Cooling.Slv3CoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.FlexCoolingProvider.IsFlexId, sp.GetRequiredService<Nexus.Service.Cooling.FlexCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.TryxCoolingProvider.IsTryxId, sp.GetRequiredService<Nexus.Service.Cooling.TryxCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.AsiahorseUmbraCoolingProvider.IsUmbraId, sp.GetRequiredService<Nexus.Service.Cooling.AsiahorseUmbraCoolingProvider>()),
            new CompositeFanControlProvider.FanSource(
                Nexus.Service.Cooling.NzxtFanControllerCoolingProvider.IsNzxtFanControllerId, sp.GetRequiredService<Nexus.Service.Cooling.NzxtFanControllerCoolingProvider>())));
        services.AddSingleton<ICoolingProvider>(sp => (ICoolingProvider)sp.GetRequiredService<IFanControlProvider>());
#endif
        services.AddSingleton<Np50CoolingProvider>();
        services.AddSingleton<MiniHubCoolingProvider>();
        services.AddSingleton<SmartHubCoolingProvider>();
        services.AddSingleton<QSeriesCoolerCoolingProvider>();
        services.AddSingleton<ICurveProvider>(sp => sp.GetRequiredService<StubCoolingProvider>());
        services.AddSingleton<ThermalGuardController>();
        services.AddSingleton(sp => new CoolingChangeLog(sp.GetRequiredService<IConfigStore>()));
        services.AddSingleton<CurveEngine>();
        services.AddHostedService(sp => sp.GetRequiredService<CurveEngine>());
        services.AddSingleton<CalibrationRunner>();
        return services;
    }

    /// <summary>
    /// Diagnostics app: SMART/NVMe storage health (LibreHardwareMonitor on
    /// Windows, smartctl on Linux), GPU health (NVML, Windows + Linux),
    /// cooling stall detection, memory (SMBIOS + Windows Memory Diagnostic),
    /// pnp problem scan, the event-log incident monitor (Windows Event Log via
    /// wevtapi, or journalctl on Linux), the health aggregator, and its
    /// background alert poller. Every platform-specific readout self-gates via
    /// OperatingSystem.IsWindows()/IsLinux() inside its own module;
    /// SmartHealthMonitor is the one type whose constructor itself differs by
    /// platform (it holds the shared LhmComputer only on Windows). Depends on
    /// IFanControlProvider (AddNexusCooling) and
    /// ISensorProvider (AddNexusSensors) having already been registered.
    /// DiagnosticsHealthModel additionally takes IMetricsHistoryStore
    /// (AddNexusMonitoringHistory, called after this) - registration order
    /// across AddNexus* calls is immaterial since IServiceCollection only
    /// accumulates registrations; nothing resolves until the container is
    /// built.
    /// </summary>
    public static IServiceCollection AddNexusDiagnostics(this IServiceCollection services)
    {
        services.AddSingleton<Nexus.Service.Diagnostics.EventLog.EventLogMonitor>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Diagnostics.EventLog.EventLogMonitor>());

#if WINDOWS
        services.AddSingleton<Nexus.Service.Diagnostics.Storage.SmartHealthMonitor>(sp =>
            new Nexus.Service.Diagnostics.Storage.SmartHealthMonitor(sp.GetRequiredService<LhmComputer>()));
#else
        services.AddSingleton<Nexus.Service.Diagnostics.Storage.SmartHealthMonitor>();
#endif

        services.AddSingleton<Nexus.Service.Diagnostics.Gpu.GpuHealthMonitor>();
        services.AddSingleton<Nexus.Service.Diagnostics.Memory.MemoryDiagnosticOrchestrator>();
        services.AddSingleton<Nexus.Service.Diagnostics.SystemInfo.PnpProblemScanner>();
        services.AddSingleton<Nexus.Service.Diagnostics.SystemInfo.HostHealthProbe>();

        services.AddSingleton<Nexus.Service.Diagnostics.Cooling.CoolingStallDetector>();
        services.AddSingleton<Nexus.Service.Diagnostics.Cooling.CoolingStallFeeder>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Diagnostics.Cooling.CoolingStallFeeder>());

        // SmartHealthMonitor stays registered under its concrete type too
        // (DiagnosticsHealthRoutes/DiagnosticsHealthModel take it directly);
        // this interface registration resolves to the same singleton instance
        // so SystemMetricsSource (AddNexusMonitoringHistory) shares state
        // rather than getting a second SMART monitor. Temperature history
        // itself lives on IMetricsHistoryStore now (AddNexusMonitoringHistory) -
        // DiagnosticsHealthModel below takes that directly.
        services.AddSingleton<Nexus.Service.Diagnostics.Storage.ISmartHealthSource>(
            sp => sp.GetRequiredService<Nexus.Service.Diagnostics.Storage.SmartHealthMonitor>());

        services.AddSingleton<Nexus.Service.Diagnostics.DiagnosticsHealthModel>();
        services.AddSingleton(sp =>
        {
            var engine = new Nexus.Service.Diagnostics.Alerts.SensorAlertEngine(
                sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
                sp.GetRequiredService<Nexus.Service.Sensors.ISensorProvider>(),
                sp.GetRequiredService<Nexus.Service.Diagnostics.Storage.ISmartHealthSource>(),
                sp.GetService<Nexus.Service.Cooling.IFanControlProvider>());
            // Resolved at raise time: the alert service sits behind the health model, which reads this engine.
            engine.NoticeSink = (notice, key) =>
                sp.GetRequiredService<Nexus.Service.Diagnostics.DiagnosticsAlertService>().RaiseCooled(key, notice);
            engine.MobileSink = (notice, key) =>
                _ = sp.GetRequiredService<Nexus.Service.Diagnostics.Alerts.SensorAlertPushSender>().Raise(key, notice);
            return engine;
        });
        // The sampler records every enabled rule's reading as a tracked-sensor series.
        services.AddSingleton<Nexus.Service.Monitoring.History.ISensorSeriesSource>(
            sp => sp.GetRequiredService<Nexus.Service.Diagnostics.Alerts.SensorAlertEngine>());
        services.AddHostedService<Nexus.Service.Diagnostics.Alerts.SensorAlertEvaluator>();
        services.AddSingleton<Nexus.Service.Diagnostics.DiagnosticsAlertService>();
        services.AddSingleton<Nexus.Service.Diagnostics.Alerts.SensorAlertPushSender>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Diagnostics.DiagnosticsAlertService>());

        services.AddSingleton<Nexus.Service.Routes.SteamGameLibraryCache>();
        return services;
    }

    /// <summary>
    /// The metrics history recording pipeline: GET /monitoring/history's
    /// backing store plus the always-on 1Hz sampler, and GET
    /// /monitoring/privacy's backing store plus the Windows-only privacy
    /// access watcher (self-gates off Windows; registered unconditionally).
    /// IMetricsHistoryStore is also GET /diagnostics/temperatures' backing
    /// store (DiagnosticsHealthModel/DiagnosticsHealthRoutes) - metrics.db is
    /// the single source for both. Depends on IPerformanceProvider
    /// (AddNexusCore), ISensorProvider (AddNexusSensors), IFanControlProvider
    /// (AddNexusCooling), and ISmartHealthSource (AddNexusDiagnostics) having
    /// already been registered.
    ///
    /// The store is Nexus.Service.Monitoring.History.Binary.BinaryMetricsHistoryStore
    /// (see its class doc); construction failing falls back to
    /// InMemoryMetricsHistoryStore.
    /// </summary>
    public static IServiceCollection AddNexusMonitoringHistory(this IServiceCollection services)
    {
        services.AddSingleton<Nexus.Service.Monitoring.History.NetworkRateReader>();
        services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>();
            return new Nexus.Service.Monitoring.History.DiskRateReader(() => config.Load().Monitoring.LiveDriveActivity);
        });
        services.AddSingleton<Nexus.Service.Monitoring.History.IMetricsSource, Nexus.Service.Monitoring.History.SystemMetricsSource>();
        services.AddSingleton<Nexus.Service.Monitoring.History.MetricsSampleBuffer>();
        services.AddSingleton<Nexus.Service.Monitoring.History.IMetricsHistoryStore>(sp =>
        {
            var retentionConfig = sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>();
            Nexus.Service.Monitoring.History.MetricsHistory.RetentionProvider = () => retentionConfig.Load().Monitoring.HistoryRetentionDays;
            try
            {
                var store = new Nexus.Service.Monitoring.History.Binary.BinaryMetricsHistoryStore();
                // Tracked-sensor series left by a deleted rule (a crash, or an older build) would otherwise count toward the series cap forever.
                try
                {
                    var ruleIds = new HashSet<string>(StringComparer.Ordinal);
                    sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>().Read(
                        s => ruleIds.UnionWith((s.Diagnostics.SensorAlerts ?? new()).Where(r => r.BuiltIn is null).Select(r => r.Id)));
                    store.PruneSensorSeries(ruleIds);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[metrics-history-store] sensor series prune skipped: {ex.Message}");
                }
                return store;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[metrics-history-store] binary store unavailable, using in-memory: {ex.Message}");
                return new Nexus.Service.Monitoring.History.InMemoryMetricsHistoryStore();
            }
        });

        // Per-app usage history: IAppUsageHistoryStore resolves the same
        // singleton instance as IMetricsHistoryStore (both interfaces land on
        // one concrete store), same pattern as IPrivacySessionStore below.
        services.AddSingleton<Nexus.Service.Monitoring.History.IAppUsageHistoryStore>(sp =>
            (Nexus.Service.Monitoring.History.IAppUsageHistoryStore)sp.GetRequiredService<Nexus.Service.Monitoring.History.IMetricsHistoryStore>());
        services.AddSingleton<Nexus.Service.Monitoring.History.IAppUsageSource, Nexus.Service.Monitoring.History.ProcessAppUsageSource>();
        services.AddSingleton<Nexus.Service.Monitoring.History.AppSampleBuffer>();
        services.AddSingleton<Nexus.Service.Monitoring.History.ProcessFirstSeenCache>();

        // Pushes each sample onto the monitoring/history-tail multiplex topic;
        // MetricsSampler resolves it as an optional constructor dependency.
        services.AddSingleton<Nexus.Service.Monitoring.History.IMetricsSampleSink,
            Nexus.Service.Monitoring.History.MonitoringHistoryTailBroadcaster>();
        services.AddSingleton<Nexus.Service.Monitoring.History.MetricsSampler>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Monitoring.History.MetricsSampler>());

        // IPrivacySessionStore wraps the same singleton instance as
        // IMetricsHistoryStore (both interfaces land on one concrete store,
        // sharing its connection and lock rather than opening a second one) in
        // BroadcastingPrivacySessionStore, so every Upsert also pushes onto
        // the monitoring/privacy multiplex topic.
        services.AddSingleton<Nexus.Service.Monitoring.History.IPrivacyAccessRegistryReader,
            Nexus.Service.Monitoring.History.PrivacyAccessRegistryReader>();
        services.AddSingleton<Nexus.Service.Monitoring.History.IPrivacySessionStore>(sp =>
            new Nexus.Service.Monitoring.History.BroadcastingPrivacySessionStore(
                (Nexus.Service.Monitoring.History.IPrivacySessionStore)sp.GetRequiredService<Nexus.Service.Monitoring.History.IMetricsHistoryStore>(),
                sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>()));
        services.AddSingleton<Nexus.Service.Monitoring.History.PrivacyAccessWatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Monitoring.History.PrivacyAccessWatcher>());

        // IMonitoringEventStore wraps the same singleton instance as
        // IMetricsHistoryStore (both interfaces land on one concrete store),
        // the same pattern as IPrivacySessionStore above, in
        // BroadcastingMonitoringEventStore, so every Append (from
        // MonitoringEventCollector or POST /monitoring/events) also pushes
        // onto the monitoring/events multiplex topic. MonitoringEventCollector
        // depends on IUsbEnumerator, registered in AddNexusDevices - DI
        // resolution is deferred to host build, so registration order across
        // AddNexusX methods does not matter.
        services.AddSingleton<Nexus.Service.Monitoring.Events.IMonitoringEventStore>(sp =>
            new Nexus.Service.Monitoring.Events.BroadcastingMonitoringEventStore(
                (Nexus.Service.Monitoring.Events.IMonitoringEventStore)sp.GetRequiredService<Nexus.Service.Monitoring.History.IMetricsHistoryStore>(),
                sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>()));
        services.AddSingleton<Nexus.Service.Monitoring.Events.MonitoringEventCollector>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Monitoring.Events.MonitoringEventCollector>());
        return services;
    }

    /// <summary>Per-game fps session recording. GameCatalog and
    /// BinaryFpsSessionStore are registered on every platform so GET
    /// /api/fps/games still answers off Windows; only FpsSessionRecorder
    /// (needs IFocusDetailsProvider) is platform-gated.</summary>
    public static IServiceCollection AddNexusFps(this IServiceCollection services)
    {
        services.AddSingleton<Nexus.Service.Games.GameCatalog>();
        services.AddSingleton<Nexus.Service.Games.IGameInstallLocator>(sp => sp.GetRequiredService<Nexus.Service.Games.GameCatalog>());
        services.AddSingleton<Nexus.Service.Games.IGameArtResolver, Nexus.Service.Games.GameArtResolver>();
        services.AddSingleton(_ => new Nexus.Service.Games.BinaryFpsSessionStore(
            System.IO.Path.Combine(NexusDataPaths.DatabaseDir(), "fps")));
        services.AddSingleton(_ => new Nexus.Service.Games.GameReportStore(
            System.IO.Path.Combine(NexusDataPaths.DatabaseDir(), "game-reports")));

        // Every platform: the game trigger is Windows-only, the modes are not.
        services.AddSingleton<Nexus.Service.FocusModes.FocusModeState>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.FocusModes.FocusModeState>());
        services.AddSingleton(sp =>
        {
            Action? wakeOverlay = null;
#if WINDOWS
            var helperRegistry = sp.GetService<Nexus.Service.Helper.HelperRegistry>();
            if (helperRegistry is not null)
            {
                wakeOverlay = () => Nexus.Service.Helper.Domains.LifecycleCommands.NotifyOverlayPrefsChangedAsync(helperRegistry).ObserveFaults();
            }
#endif
            return new Nexus.Service.FocusModes.FocusModeEffects(
                sp.GetRequiredService<Nexus.Service.FocusModes.FocusModeState>(),
                sp.GetRequiredService<IConfigStore>(),
                sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>(),
                sp.GetRequiredService<Nexus.Service.Peripherals.Y70.IY70Provider>(),
                sp.GetRequiredService<Nexus.Service.Panel.PanelKioskLauncher>(),
                sp.GetService<Nexus.Service.Panel.Streams.StreamedPanelCoordinator>(),
                wakeOverlay);
        });
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.FocusModes.FocusModeEffects>());
        services.AddHostedService(sp => new Nexus.Service.FocusModes.FocusObsTrigger(
            sp.GetRequiredService<Nexus.Service.FocusModes.FocusModeState>(),
            sp.GetRequiredService<Nexus.Service.Obs.IObsProvider>(),
            sp.GetRequiredService<IConfigStore>()));
#if WINDOWS
        services.AddSingleton<Nexus.Service.Games.FpsSessionRecorder>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Games.FpsSessionRecorder>());
        services.AddSingleton<Nexus.Service.Games.GameReportRecorder>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Games.GameReportRecorder>());

        // Uploads pending fps sessions to nexus-api, consent-gated the same
        // way fleet telemetry is; skipped entirely in an unofficial build
        // since the ingest endpoint requires the signed client credential.
        if (Nexus.Service.Common.ClientCredential.IsOfficial)
        {
            services.AddSingleton<Nexus.Service.Games.IFpsUploadTransport, Nexus.Service.Games.FpsUploadTransport>();
            services.AddHostedService<Nexus.Service.Games.FpsUploadWorker>();
        }
#endif
        return services;
    }

    public static IServiceCollection AddNexusLighting(this IServiceCollection services)
    {
        services.AddSingleton<Nexus.Service.Lighting.DevicePinTracker>();
        services.AddSingleton<Nexus.Service.Lighting.LedColorLockTracker>();
        services.AddSingleton<Nexus.Service.Lighting.KeyReactive.KeyReactiveOverlay>();
#if LINUX
        services.AddHostedService(sp =>
        {
            var gate = new Nexus.Service.Platform.Linux.LinuxKeyInputGate(
                sp.GetService<Nexus.Service.Platform.Linux.DBus.DBusConnection>());
            // Block at once on a lock or suspend; polling reopens once logind says the session is unlocked.
            if (sp.GetService<Nexus.Service.Lighting.SessionLockListener>() is { } lockListener)
            {
                lockListener.LockChanged += locked =>
                {
                    if (locked) gate.ForceBlocked("locked");
                };
            }
            if (sp.GetService<Nexus.Service.Platform.Linux.LinuxResumeListener>() is { } resume)
            {
                resume.Suspending += () => gate.ForceBlocked("suspending");
            }
            return new Nexus.Service.Platform.Linux.LinuxKeyPressWatcher(
                sp.GetRequiredService<Nexus.Service.Lighting.KeyReactive.KeyReactiveOverlay>(), gate);
        });
#endif
        services.AddSingleton<LightingEngine>(sp =>
        {
            // Property, not ctor: the engine is constructed directly in tests
            // and by hosts that assign no per-device colours.
            var engine = new LightingEngine();
            engine.Pins = sp.GetRequiredService<Nexus.Service.Lighting.DevicePinTracker>();
            engine.LedColorLocks = sp.GetRequiredService<Nexus.Service.Lighting.LedColorLockTracker>();
            engine.KeyReactive = sp.GetRequiredService<Nexus.Service.Lighting.KeyReactive.KeyReactiveOverlay>();
            var areaSettings = sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>().Load();
            engine.SetStackSlots(areaSettings.Lighting.DeviceStacks);
            var modeStore = sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>();
            engine.SamplingModeSource = () => modeStore.Load().Devices.SamplingModes;
            engine.ColorSamplingModeSource = () => modeStore.Load().Devices.ColorSamplingModes;
            return engine;
        });
        services.AddSingleton<Nexus.Service.Lighting.Scene.LightingSceneStore>(sp =>
        {
            var scene = new Nexus.Service.Lighting.Scene.LightingSceneStore();
            Nexus.Service.Routes.PcSetupRoutes.WireTopic(scene.Setup, sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>());
            Nexus.Service.Routes.CoolingLayoutRoutes.WireTopic(scene.Cooling, sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>());
            return scene;
        });
        services.AddSingleton(sp => sp.GetRequiredService<Nexus.Service.Lighting.Scene.LightingSceneStore>().Setup);
        services.AddSingleton(sp => sp.GetRequiredService<Nexus.Service.Lighting.Scene.LightingSceneStore>().Cooling);
        services.AddSingleton<Nexus.Service.Lighting.CustomEffects.CustomEffectStore>();
        services.AddSingleton<Nexus.Service.Lighting.CustomEffects.CustomFragCompiler>(sp =>
        {
            var gpu = sp.GetRequiredService<Nexus.Service.Lighting.Engine.Gpu.GpuContext>();
            return frag => Nexus.Service.Lighting.Engine.Gpu.ShaderEffect.ValidateFragment(gpu, frag);
        });
        services.AddSingleton<Nexus.Service.Lighting.Scene.LightingSceneService>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.Scene.LightingSceneService>());
        // Community LED mappings: resolver state for contributor frames, the
        // registry client (disk-cached, offline-tolerant), the apply
        // orchestrator shared by routes + auto-apply, and the first-seen
        // auto-apply worker.
        services.AddSingleton<Nexus.Service.Lighting.Mappings.ContributorFrameLayouts>();
        services.AddSingleton<Nexus.Service.Lighting.Mappings.MappingCloudClient>();
        services.AddSingleton<Nexus.Service.Lighting.Mappings.MappingApplyService>();
        // Zones model: aggregates every provider's partitionable-device
        // structures and resolves any card id to its zone + layout.
        services.AddSingleton<Nexus.Service.Lighting.Zones.ZoneTopology>();
        services.AddHostedService<Nexus.Service.Lighting.Mappings.MappingAutoApplyService>();
        // Activates a preset when an app bound to it takes focus. RgbBridge is
        // registered only on the desktop platforms, so it resolves optionally.
        services.AddHostedService(sp => new Nexus.Service.Lighting.AppPresetSwitcher(
            sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
            sp.GetRequiredService<Nexus.Service.Activity.IScreenTimeProvider>(),
            sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>(),
            sp.GetRequiredService<ILightingDeviceProvider>(),
            sp.GetRequiredService<ILightingProvider>(),
            sp.GetService<Nexus.Service.Lighting.Rgb.RgbBridge>(),
            sp.GetRequiredService<Nexus.Service.Lighting.Smart.SmartLightProvider>(),
            sp.GetRequiredService<Nexus.Service.Lighting.Engine.LightingEngine>()));
        services.AddSingleton(sp => new Nexus.Service.Lighting.Engine.Gpu.GpuContext(
            160, 90, sp.GetService<Nexus.Service.Persistence.IConfigStore>()));
        services.AddSingleton<ILightingProvider, LightingProvider>();
        services.AddSingleton<IObsProvider, ObsProvider>();
        services.AddSingleton<Nexus.Service.Twitch.ITwitchEmoteCache, Nexus.Service.Twitch.TwitchEmoteCache>();
        services.AddSingleton<Nexus.Service.Klipy.IKlipyCatalog, Nexus.Service.Klipy.KlipyCatalog>();
        services.AddSingleton<Nexus.Service.Twitch.TwitchChatHub>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Twitch.TwitchChatHub>());
        services.AddSingleton<ISteamProvider, SteamProvider>();
        services.AddSingleton<IDiscordProvider, DiscordProvider>();
        services.AddSingleton<DiscordRichPresenceService>();
        services.AddHostedService(sp => sp.GetRequiredService<DiscordRichPresenceService>());
        services.AddSingleton<Nexus.Service.Integrations.HomeAssistant.HomeAssistantClient>();
        services.AddSingleton<Nexus.Service.Integrations.HomeAssistant.HomeAssistantHub>();
        services.AddHostedService(sp =>
            sp.GetRequiredService<Nexus.Service.Integrations.HomeAssistant.HomeAssistantHub>());

        services.AddSingleton(Nexus.Service.Lighting.LightingWriteHealth.Shared);
        services.AddHostedService<Nexus.Service.Lighting.LightingWriteHealthBroadcaster>();

        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            services.AddSingleton(Nexus.Service.Sensors.RamBusState.Shared);
            services.AddSingleton<Nexus.Service.Lighting.Rgb.OpenRgbProcessManager>();
            services.AddSingleton<Nexus.Service.Lighting.Rgb.IRgbController>(sp =>
                new Nexus.Service.Lighting.Rgb.OpenRgbController(
                    authTokenProvider: () => sp.GetRequiredService<Nexus.Service.Lighting.Rgb.OpenRgbProcessManager>().AuthToken));
            services.AddSingleton<Nexus.Service.Lighting.Rgb.RgbBridge>();
            services.AddSingleton(sp => new Nexus.Service.Lighting.Rgb.OpenRgbWriteHealthPoller(
                sp.GetRequiredService<Nexus.Service.Lighting.LightingWriteHealth>(),
                sp.GetRequiredService<Nexus.Service.Lighting.Rgb.IRgbController>() as Nexus.Service.Lighting.Rgb.IOpenRgbWriteHealthTransport
                    ?? new Nexus.Service.Lighting.Rgb.NoOpenRgbWriteHealthTransport()));
            services.AddHostedService<Nexus.Service.Lighting.Rgb.OpenRgbWriteHealthWorker>();
            services.AddSingleton(sp => new Nexus.Service.Lighting.Rgb.MouseDpiStageService(
                () => sp.GetRequiredService<Nexus.Service.Lighting.Rgb.RgbBridge>().Devices,
                sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
                sp.GetRequiredService<Nexus.Service.Lighting.Rgb.IRgbController>() as Nexus.Service.Lighting.Rgb.IOpenRgbDpiTransport
                    ?? new Nexus.Service.Lighting.Rgb.NoOpenRgbDpiTransport()));
            services.AddHostedService<Nexus.Service.Lighting.Rgb.MouseDpiStageWorker>();
            // The conflict catalog is Windows-only; elsewhere the poll would enumerate processes for nothing.
            if (OperatingSystem.IsWindows())
            {
                services.AddHostedService(sp => new Nexus.Service.Conflicts.ConflictExitRecovery(
                    sp.GetRequiredService<Nexus.Service.Conflicts.IConflictDetector>(),
                    sp.GetRequiredService<Nexus.Service.Lighting.Rgb.RgbBridge>()));
                services.AddSingleton<Nexus.Service.Conflicts.ConflictLaunchNotifier>();
                services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Conflicts.ConflictLaunchNotifier>());
            }
        }
        else
        {
            services.AddSingleton<Nexus.Service.Lighting.Rgb.IRgbController, Nexus.Service.Lighting.Rgb.NoOpRgbController>();
        }

        // RgbBridge is registered only on the desktop platforms above; resolve it
        // optionally so the coordinator still blanks the non-OpenRGB writers
        // anywhere the bridge is absent.
        services.AddSingleton(sp => new Nexus.Service.Lighting.SleepBlackoutCoordinator(
            sp.GetRequiredService<Nexus.Service.Lighting.Engine.LightingEngine>(),
            sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
            sp.GetService<Nexus.Service.Lighting.Rgb.RgbBridge>(),
            sp.GetRequiredService<Nexus.Service.Lifecycle.FeatureGates>()));

        // Idle dim: the ramp is the one MasterBrightness reads on every frame;
        // the platform bootstrap binds the controller's watch.
        services.AddSingleton(Nexus.Service.Lighting.MasterBrightness.IdleRamp);
        services.AddSingleton<Nexus.Service.Lighting.IdleDim.IdleDimController>();
        services.AddHostedService<Nexus.Service.Lighting.IdleDim.IdleDimHost>();

        if (OperatingSystem.IsWindows())
        {
            // Windows only: the trigger needs the SMBus mutex, which the probe reports as n/a elsewhere.
            services.AddSingleton(sp =>
            {
                var lifetime = sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>();
                var flasher = sp.GetRequiredService<Nexus.Service.Devices.Firmware.FirmwareFlasher>();
                var updates = sp.GetRequiredService<Nexus.Service.Update.UpdateService>();
                return new Nexus.Service.Lifecycle.ResumeSelfRestart(
                    System.IO.Path.Combine(Nexus.Service.Persistence.JsonConfigStore.ResolveDataDirectory(), "resume-self-restart.stamp"),
                    () => Nexus.Service.Lifecycle.ResumeSelfRestart.Perform(
                        () => flasher.IsFlashing,
                        updates.TryHoldInstallGate,
                        updates.ReleaseInstallGate,
                        () => Nexus.Service.Lifecycle.FactoryReset.Begin(wipe: false),
                        lifetime.StopApplication));
            });
            services.AddHostedService<Nexus.Service.Lighting.Rgb.PowerEventListener>();
        }

        // Session-lock blanking. One hosted service on every desktop platform;
        // which source it uses is a compile-time branch inside it.
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            // Singleton so the Stream Deck worker can subscribe to LockChanged.
            services.AddSingleton<Nexus.Service.Lighting.SessionLockListener>();
            services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.SessionLockListener>());
            services.AddHostedService<Nexus.Service.Lighting.LcdLockBridge>();
        }

        // The lock as cooler / AIO LCD drivers see it; inert where no listener exists.
        services.AddSingleton<Nexus.Service.Lighting.LcdLockState>();

        return services;
    }

    private static Nexus.Service.Peripherals.Tryx.Panorama.TryxPanoramaHub BindTryxLock(IServiceProvider sp, Nexus.Service.Peripherals.Tryx.Panorama.TryxPanoramaHub hub)
    {
        if (sp.GetService<Nexus.Service.Lighting.LcdLockState>() is { } lockState)
        {
            hub.BindLockSleep(lockState);
        }
        return hub;
    }

    private static Nexus.Service.Peripherals.Nzxt.KrakenHub BindKrakenLock(IServiceProvider sp, Nexus.Service.Peripherals.Nzxt.KrakenHub hub)
    {
        var store = sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>();
        if (sp.GetService<Nexus.Service.Lighting.ScheduleFollow.ScheduleFollowState>() is { } follow)
        {
            const string key = Nexus.Service.Lighting.ScheduleFollow.ScheduleFollowKeys.KrakenLcd;
            hub.BindSchedule(
                slider => follow.Scale(key, slider),
                () => store.Load().Devices.DisplaySliderBrightness.TryGetValue(key, out var v) ? v : null,
                level => store.Update(st => st.Devices.DisplaySliderBrightness[key] = level),
                () => follow.Follows(store.Load(), key) || follow.NeedsRestore(key));
        }
        if (sp.GetService<Nexus.Service.Lighting.LcdLockState>() is { } lockState)
        {
            hub.BindLockSleep(
                lockState,
                () => store.Load().Devices.KrakenLcdSleepWhenLocked,
                () => store.Load().Devices.KrakenLcdLockRestore,
                level => store.Update(st => st.Devices.KrakenLcdLockRestore = level));
        }
        return hub;
    }

    public static IServiceCollection AddNexusWebcam(this IServiceCollection services)
    {
        // Linux writes MJPEG passthrough into v4l2loopback (optional env
        // override pins an explicit device node instead of the sysfs name
        // scan); Windows decodes H.264/MJPEG via Media Foundation into the
        // bundled NexusVCam MF virtual camera; macOS pipes encoded frames to
        // the bundled camera helper, which decodes and feeds the CMIO camera
        // extension's sink stream.
        if (OperatingSystem.IsLinux())
        {
            services.AddSingleton<Nexus.Service.Webcam.IVirtualCamera>(_ =>
                new Nexus.Service.Webcam.Linux.V4l2LoopbackCamera(
                    Environment.GetEnvironmentVariable("NEXUS_WEBCAM_DEVICE")));
        }
        else if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<Nexus.Service.Webcam.IVirtualCamera>(_ =>
                new Nexus.Service.Webcam.Windows.WindowsVirtualCamera());
        }
        else if (OperatingSystem.IsMacOS())
        {
            services.AddSingleton<Nexus.Service.Webcam.IVirtualCamera>(_ =>
                new Nexus.Service.Webcam.Mac.CmioCamera());
        }
        else
        {
            services.AddSingleton<Nexus.Service.Webcam.IVirtualCamera, Nexus.Service.Webcam.NullVirtualCamera>();
        }
        services.AddSingleton<Nexus.Service.Webcam.WebcamSessionManager>();
        return services;
    }

    public static IServiceCollection AddNexusDevices(this IServiceCollection services)
    {
        // CNVS hub: serial-port discovery + hub singleton + connection
        // worker that grabs COM7 at startup before OpenRGB-headless can
        // claim it (whoever opens the COM port first wins on Windows
        // serial - same race-and-hold pattern that lets NP50 and MiniHub
        // coexist with OpenRGB). Windows-only discovery; non-Windows gets
        // a stub that never finds anything.
#if WINDOWS
        services.AddSingleton<Nexus.Service.Peripherals.Hyte.Cnvs.ICnvsPortDiscovery,
                              Nexus.Service.Peripherals.Hyte.Cnvs.WindowsCnvsPortDiscovery>();
#elif LINUX
        services.AddSingleton<Nexus.Service.Peripherals.Hyte.Cnvs.ICnvsPortDiscovery,
                              Nexus.Service.Peripherals.Hyte.Cnvs.LinuxCnvsPortDiscovery>();
#else
        services.AddSingleton<Nexus.Service.Peripherals.Hyte.Cnvs.ICnvsPortDiscovery,
                              Nexus.Service.Peripherals.Hyte.Cnvs.StubCnvsPortDiscovery>();
#endif
        services.AddSingleton<Nexus.Service.Peripherals.Hyte.Cnvs.CnvsHub>();
        services.AddHostedService<Nexus.Service.Peripherals.Hyte.Cnvs.CnvsConnectionWorker>();

        services.AddSingleton<StubDeviceProvider>();
        services.AddSingleton<IDeviceProvider>(sp => sp.GetRequiredService<StubDeviceProvider>());

        // Lighting provider composition: OpenRGB (motherboard / RAM / AIO /
        // etc.) + NP50 hub (LS10 / LS30 / FP12 daisy-chained off Nexus Link
        // ports). The composite routes by id prefix so existing
        // /devices/lighting-devices/* routes don't change shape.
        // Np50LightingDeviceProvider doubles as an ILightingFrameContributor
        // so the RgbBridge can include NP50 zones in the engine's DeviceFrame
        // array and the engine's per-tick OnFrame fires for them. The
        // Np50LightingFrameWriter hosted service consumes those frames and
        // pushes per-port LED buffers to the hub.
        services.AddSingleton<Nexus.Service.Lighting.Np50IdentifyTracker>();
        services.AddSingleton<Nexus.Service.Lighting.Np50LightingDeviceProvider>();
        services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.Np50LightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.Np50LightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Np50LightingFrameWriter>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.Np50LightingFrameWriter>());

        // MiniHub: lighting-only v1, mirrors the NP50 stack with a separate
        // hub coordinator + heartbeat + frame writer. Composite lighting
        // provider routes between OpenRGB / NP50 / MiniHub / CNVS by id prefix.
        services.AddSingleton<Nexus.Service.Lighting.MiniHubLightingDeviceProvider>();
        services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.MiniHubLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.MiniHubLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.MiniHubLightingFrameWriter>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.MiniHubLightingFrameWriter>());

        // Smart Hub: ARGB + PWM-fan hub, same engine→writer pipeline as the
        // MiniHub. Surfaces four resizable ARGB ports; the writer streams them
        // at 30 Hz. Cooling side lives in SmartHubCoolingProvider.
        services.AddSingleton<Nexus.Service.Lighting.SmartHubLightingDeviceProvider>();
        services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.SmartHubLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.SmartHubLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IComposableHubSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.SmartHubLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.SmartHubLightingFrameWriter>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.SmartHubLightingFrameWriter>());

        // Nollie: multi-channel ARGB controllers driven natively over HID, or
        // over the CDC serial port on NollieOS 3 firmware. Several attach at
        // once, so the hub holds a set. Channels are always resizable - the
        // protocol reports no LED count.
        services.AddSingleton<Nexus.Service.Peripherals.Nollie.NollieHub>();
        services.AddSingleton<Nexus.Service.Peripherals.Nollie.INollieSerialPorts, Nexus.Service.Peripherals.Nollie.NollieSerialPorts>();
        services.AddSingleton<Nexus.Service.Lighting.NollieLightingDeviceProvider>();
        services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.NollieLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.NollieLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.NollieLightingFrameWriter>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.NollieLightingFrameWriter>());
        // Registered as itself too: FastServiceShutdown hands the boards to
        // their firmware through it, since the Windows service exits without
        // running hosted-service StopAsync.
        services.AddSingleton<Nexus.Service.Peripherals.Nollie.NollieConnectionWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Peripherals.Nollie.NollieConnectionWorker>());

        // CNVS lighting: CnvsHub owns COM7 (not OpenRGB). This provider
        // surfaces the 50-LED zone to the lighting engine and the writer pushes
        // 30 Hz LED frames to the hub. Reuses Np50IdentifyTracker (shared
        // identify-flash state).
        services.AddSingleton<Nexus.Service.Lighting.CnvsLightingDeviceProvider>();
        services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.CnvsLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.CnvsLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.CnvsLightingFrameWriter>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.CnvsLightingFrameWriter>());

        // Q-series cooler lighting: QSeriesCoolerHub owns the cooler's serial port
        // (OpenRGB does not drive 1st-party HYTE devices), so this provider
        // surfaces the cooler LEDs and the writer pushes 30 Hz frames. Reuses
        // Np50IdentifyTracker.
        services.AddSingleton<Nexus.Service.Lighting.QSeriesLightingDeviceProvider>();
        services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.QSeriesLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.QSeriesLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.QSeriesLightingFrameWriter>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.QSeriesLightingFrameWriter>());

        // Y70 GT backlight: Y70DisplayHub owns the panel's serial port, so this
        // provider surfaces the 5x7 matrix card (only while the connected variant
        // is the GT) and the writer streams 30 Hz frames through the hub.
        services.AddSingleton<Nexus.Service.Lighting.Y70GtLightingDeviceProvider>();
        services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.Y70GtLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.Y70GtLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Y70GtLightingFrameWriter>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.Y70GtLightingFrameWriter>());

        // Keeb TKL lighting: KeebHub owns the keyboard's vendor HID interface
        // (OpenRGB's "HYTE Keeb TKL" detector is disabled), this provider
        // surfaces the keys + underglow zones, and the writer streams 30 Hz
        // RGB frames directly over HID. Reuses Np50IdentifyTracker for the
        // shared identify-flash state.
        services.AddSingleton<Nexus.Service.Peripherals.Hyte.Keeb.KeebHub>();
        services.AddSingleton<Nexus.Service.Peripherals.Hyte.Keeb.KeebSettingsApplier>();
        services.AddSingleton<Nexus.Service.Lighting.KeebLightingDeviceProvider>();
        services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.KeebLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.KeebLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.KeebLightingFrameWriter>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.KeebLightingFrameWriter>());
        services.AddHostedService(sp => new Nexus.Service.Peripherals.Hyte.Keeb.KeebConnectionWorker(
            sp.GetRequiredService<Nexus.Service.Peripherals.Hyte.Keeb.KeebHub>(),
            sp.GetRequiredService<Nexus.Service.Peripherals.Hyte.Keeb.KeebSettingsApplier>(),
            sp.GetRequiredService<Nexus.Service.Devices.Detection.HardwarePresence>(),
            sp.GetRequiredService<Nexus.Service.Devices.DeviceControlGate>(),
            sp.GetRequiredService<Nexus.Service.Peripherals.Keeb.IKeebProvider>(),
            sp.GetRequiredService<Nexus.Service.Lighting.KeebLightingDeviceProvider>()));
        services.AddHostedService<Nexus.Service.Peripherals.Hyte.Keeb.KeebInputWorker>();

        // iBUYPOWER keyboards + mice: same shape as the Keeb stack, one hub
        // holding every unit. The bundled OpenRGB has no detector for these PIDs.
        services.AddSingleton<Nexus.Service.Peripherals.Ibp.IbpPeripheralHub>();
        services.AddSingleton<Nexus.Service.Lighting.IbpPeripheralLightingDeviceProvider>();
        services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.IbpPeripheralLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.IbpPeripheralLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.IbpPeripheralLightingFrameWriter>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.IbpPeripheralLightingFrameWriter>());
        services.AddHostedService(sp => new Nexus.Service.Peripherals.Ibp.IbpPeripheralConnectionWorker(
            sp.GetRequiredService<Nexus.Service.Peripherals.Ibp.IbpPeripheralHub>(),
            sp.GetRequiredService<Nexus.Service.Devices.Detection.HardwarePresence>(),
            sp.GetRequiredService<Nexus.Service.Devices.DeviceControlGate>(),
            sp.GetRequiredService<Nexus.Service.Lighting.IbpPeripheralLightingDeviceProvider>()));

        // Corsair Galleon 100 SD keyboard (1B1C:2B0C): native direct lighting; the bundled OpenRGB has no detector for this PID.
        // Its dial lamps (1B1C:2B18, HID LampArray collection) ride on the same lighting provider as a second device.
        services.AddSingleton<Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdHub>();
        services.AddSingleton<Nexus.Service.Lighting.GalleonSdLightingDeviceProvider>();
        services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.GalleonSdLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.GalleonSdLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdDialsHub>();
        services.AddSingleton<Nexus.Service.Peripherals.Corsair.Galleon.GalleonRingLighting>();
        services.AddSingleton<Nexus.Service.Lighting.GalleonSdLightingFrameWriter>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.GalleonSdLightingFrameWriter>());
        services.AddSingleton<Nexus.Service.Lighting.GalleonSdDialsFrameWriter>();
        services.AddHostedService(sp =>
        {
            var dials = sp.GetRequiredService<Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdDialsHub>();
            return new Nexus.Service.Conflicts.DynamicLightingReleaseWatcher(dials.OnDynamicLightingReleased, dials.FirstConnected);
        });
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.GalleonSdDialsFrameWriter>());
        services.AddHostedService(sp => new Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdConnectionWorker(
            sp.GetRequiredService<Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdHub>(),
            sp.GetRequiredService<Nexus.Service.Devices.Detection.HardwarePresence>(),
            sp.GetRequiredService<Nexus.Service.Devices.DeviceControlGate>(),
            sp.GetRequiredService<Nexus.Service.Lighting.GalleonSdLightingDeviceProvider>()));
        // The dial lamps yield to the Stream Deck driver, which lights the same rings, unless the deck's ring mode wants them. Registered directly: AddHostedService de-duplicates by implementation type and would drop this second worker.
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService, Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdConnectionWorker>(sp => new Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdConnectionWorker(
            sp.GetRequiredService<Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdDialsHub>(),
            sp.GetRequiredService<Nexus.Service.Devices.Detection.HardwarePresence>(),
            sp.GetRequiredService<Nexus.Service.Devices.DeviceControlGate>(),
            sp.GetRequiredService<Nexus.Service.Lighting.GalleonSdLightingDeviceProvider>(),
            productId: Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdProtocol.StreamDeckProductId,
            yieldToHandlerId: Nexus.Service.Devices.Handlers.StreamDeckHandler.HandlerId,
            ring: sp.GetRequiredService<Nexus.Service.Peripherals.Corsair.Galleon.GalleonRingLighting>()));

        // Stream Deck: gen1-protocol button decks (Mini bench-verified
        // 2026-07-10). Peripheral, not lighting - no frame contributor, no
        // 30 Hz tick. The
        // connection worker always starts with no simulated deck; the
        // localhost-only /streamdeck/dev/simulate route picks a model at
        // runtime via StreamDeckConnectionWorker.SetSimulatedModel, so a
        // running app constructs a SimulatedStreamDeckSurface only if that
        // route is called (a release web bundle exposes no UI to call it).
        // Lazy so resolving it does not construct StreamDeckConnectionWorker
        // right away - DeckActionExecutor needs it for deckBrightness/deckSleep,
        // but the worker also depends on IDeckActionExecutor, and a direct
        // constructor cycle would blow up at first resolution. The executor
        // instance calling .Value is already fully constructed by then, so
        // deferring the worker lookup to that point can never re-enter its
        // own construction, regardless of which caller (the worker's key
        // dispatch, or the test-press route) triggered it.
        services.AddSingleton(sp => new System.Lazy<Nexus.Service.Deck.IDeckSurfaceControl>(
            () => sp.GetRequiredService<Nexus.Service.Peripherals.StreamDeck.StreamDeckConnectionWorker>()));
        services.AddSingleton<Nexus.Service.Audio.AudioFilePlayer>();
        services.AddSingleton(sp => new Nexus.Service.Soundpad.SoundpadService(sp));
        services.AddSingleton<Nexus.Service.Audio.AudioMixerService>();
        services.AddSingleton<Nexus.Service.Activity.VolumeTargetResolver>();
        // The Deck's device setting key and the device settings routes write through the
        // adapter registry (the IDeviceSettingsAdapter singletons AddNexusMcp registers); the
        // MCP tools keep their own instance so their consent filter stays on their path only.
        services.AddSingleton<Nexus.Service.Mcp.DeviceSettings.DeviceSettingsService>();
        // Explicit factory, not convention: RgbBridge is registered on the
        // desktop platforms only, so the executor's layout-preset branch has to
        // resolve it optionally the way AppPresetSwitcher and the route do.
        services.AddSingleton(sp => new Nexus.Service.Deck.DeckActionExecutor(
            sp.GetRequiredService<Nexus.Service.Actions.SystemActions>(),
            sp.GetRequiredService<ILightingDeviceProvider>(),
            sp.GetRequiredService<ILightingProvider>(),
            sp.GetRequiredService<Nexus.Service.Cooling.IFanControlProvider>(),
            sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
            sp.GetRequiredService<Nexus.Service.Peripherals.Y70.IY70Provider>(),
            sp.GetRequiredService<Nexus.Service.Platform.Displays.DisplayBrightnessController>(),
            sp.GetRequiredService<Nexus.Service.Activity.IMediaProvider>(),
            sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>(),
            sp.GetRequiredService<System.Lazy<Nexus.Service.Deck.IDeckSurfaceControl>>(),
            sp.GetRequiredService<Nexus.Service.Audio.AudioFilePlayer>(),
            sp.GetRequiredService<Nexus.Service.Media.MediaLibrary>(),
            sp.GetService<Nexus.Service.Lighting.Rgb.RgbBridge>(),
            sp.GetRequiredService<Nexus.Service.Lighting.Smart.SmartLightProvider>(),
            sp.GetRequiredService<Nexus.Service.Lighting.Engine.LightingEngine>(),
            sp.GetRequiredService<Nexus.Service.Panel.PanelDeviceRegistry>(),
            sp.GetRequiredService<Nexus.Service.Lifecycle.FeatureGates>(),
            sp.GetRequiredService<Nexus.Service.Soundpad.SoundpadService>(),
            sp.GetRequiredService<Nexus.Service.Peripherals.Tryx.Panorama.TryxPanoramaHub>(),
            sp.GetRequiredService<Nexus.Service.Mcp.DeviceSettings.DeviceSettingsService>()));
        services.AddSingleton<Nexus.Service.Deck.IDeckActionExecutor>(sp =>
            sp.GetRequiredService<Nexus.Service.Deck.DeckActionExecutor>());
        // Global hotkeys: OS-level registration only (Carbon on macOS, the user
        // helper's RegisterHotKey on Windows); Linux reports unsupported.
#if MACOS
        // No AppKit run loop drains the main queue in a test host, so the Carbon registrar would only time out there.
        if (Environment.GetEnvironmentVariable("NEXUS_TEST_HOST") == "1")
            services.AddSingleton<Nexus.Service.Hotkeys.IHotkeyRegistrar, Nexus.Service.Hotkeys.UnsupportedHotkeyRegistrar>();
        else
            services.AddSingleton<Nexus.Service.Hotkeys.IHotkeyRegistrar, Nexus.Service.Platform.Mac.MacHotkeyRegistrar>();
#elif WINDOWS
        services.AddSingleton<Nexus.Service.Hotkeys.IHotkeyRegistrar>(sp =>
            new Nexus.Service.Platform.Windows.HelperHotkeyRegistrar(sp.GetRequiredService<Nexus.Service.Helper.HelperRegistry>()));
#else
        services.AddSingleton<Nexus.Service.Hotkeys.IHotkeyRegistrar, Nexus.Service.Hotkeys.UnsupportedHotkeyRegistrar>();
#endif
        services.AddSingleton<Nexus.Service.Hotkeys.HotkeyService>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Hotkeys.HotkeyService>());
        services.AddSingleton<Nexus.Service.Deck.IDeckDialValues>(sp => new Nexus.Service.Deck.DeckDialValueService(
            sp.GetRequiredService<Nexus.Service.Activity.IVolumeProvider>(),
            sp.GetRequiredService<Nexus.Service.Activity.IAudioDeviceProvider>(),
            sp.GetRequiredService<Nexus.Service.Audio.AudioMixerService>(),
            sp.GetRequiredService<Nexus.Service.Platform.Displays.DisplayBrightnessController>(),
            sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
            sp.GetRequiredService<Nexus.Service.Peripherals.Y70.IY70Provider>(),
            sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>()));
        services.AddSingleton<Nexus.Service.Deck.RecentAppsState>();
        services.AddSingleton(sp => new Nexus.Service.Deck.DeckNowPlaying(sp.GetRequiredService<Nexus.Service.Activity.IMediaProvider>()));
        services.AddSingleton<Nexus.Service.Peripherals.StreamDeck.StreamDeckConnectionWorker>(sp =>
        {
            var worker = new Nexus.Service.Peripherals.StreamDeck.StreamDeckConnectionWorker(
                sp.GetRequiredService<Nexus.Service.Peripherals.Hid.IHidEnumerator>(),
                sp.GetRequiredService<Nexus.Service.Devices.Detection.HardwarePresence>(),
                sp.GetRequiredService<Nexus.Service.Devices.DeviceControlGate>(),
                sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
                sp.GetRequiredService<Nexus.Service.Deck.IDeckActionExecutor>(),
                sp.GetRequiredService<Nexus.Service.Rendering.DeckKeyRenderer>(),
                sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>(),
                sp.GetRequiredService<Nexus.Service.Sensors.ISensorProvider>(),
                weather: sp.GetRequiredService<Nexus.Service.Platform.Weather.IWeatherProvider>(),
                fps: sp.GetRequiredService<Nexus.Service.Fps.IFpsProvider>(),
                fans: sp.GetRequiredService<Nexus.Service.Cooling.IFanControlProvider>(),
                sessionLock: sp.GetService<Nexus.Service.Lighting.SessionLockListener>(),
                recentAppsState: sp.GetRequiredService<Nexus.Service.Deck.RecentAppsState>(),
                recentAppsActivator: sp.GetRequiredService<Nexus.Service.Deck.RecentAppsActivator>(),
                dialValues: sp.GetRequiredService<Nexus.Service.Deck.IDeckDialValues>(),
                nowPlaying: sp.GetRequiredService<Nexus.Service.Deck.DeckNowPlaying>(),
                galleonRing: sp.GetRequiredService<Nexus.Service.Peripherals.Corsair.Galleon.GalleonRingLighting>());
#if WINDOWS
            // App icons come from the user-session helper; keys painted and
            // Deck widget icons fetched before it connects carry the generic
            // fallback until this repaint and the "icons" refetch.
            // Connected raises before the pipe's read loop starts, so the
            // repaint's blocking icon round trips run on the pool.
            var helperRegistry = sp.GetService<Nexus.Service.Helper.HelperRegistry>();
            var deckHub = sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>();
            helperRegistry?.Connected += conn => _ = Task.Run(() =>
            {
                try
                {
                    worker.OnHelperConnected();
                    Nexus.Service.Sockets.PanelTopics.BroadcastDeck(deckHub, new Nexus.Service.Models.Deck.DeckChangedFrame { Kind = "icons" });
                }
                catch (Exception ex) { ServiceLog.Warn($"[streamdeck] helper-connect repaint failed: {ex.Message}"); }
            });
#endif
            return worker;
        });
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Peripherals.StreamDeck.StreamDeckConnectionWorker>());
        services.AddSingleton<Nexus.Service.Deck.ListedAppIds>();
        services.AddSingleton<Nexus.Service.Deck.DeckPresetActivator>();
        services.AddSingleton<Nexus.Service.Deck.DeckPresetCatalog>();
        services.AddSingleton<Nexus.Service.Deck.RecentAppsActivator>(sp => new Nexus.Service.Deck.RecentAppsActivator(
            sp.GetRequiredService<Nexus.Service.Activity.IProcessActionsProvider>(),
            sp.GetRequiredService<Nexus.Service.Activity.IShortcutsProvider>(),
            sp.GetRequiredService<Nexus.Service.Actions.SystemActions>(),
            windowSet: sp.GetService<Nexus.Service.Activity.IWindowSetProvider>()));
        // Recent Apps ring: no dwell, rides the same FocusChanged event AppPresetSwitcher
        // does. Registered under its own type too (not just IHostedService) so
        // DeckRoutes can force an immediate persist after an explicit exclude/clear edit.
        services.AddSingleton(sp => new Nexus.Service.Deck.RecentAppsService(
            sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
            sp.GetRequiredService<Nexus.Service.Activity.IScreenTimeProvider>(),
            sp.GetRequiredService<Nexus.Service.Activity.IShortcutsProvider>(),
            sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>(),
            sp.GetRequiredService<Nexus.Service.Peripherals.StreamDeck.StreamDeckConnectionWorker>(),
            sp.GetRequiredService<Nexus.Service.Deck.RecentAppsState>(),
            focusDetails: sp.GetService<Nexus.Service.Activity.IFocusDetailsProvider>()));
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Deck.RecentAppsService>());
        // App Aware: activates a deck preset when an app bound to it takes focus.
        services.AddHostedService(sp => new Nexus.Service.Deck.DeckAppPresetSwitcher(
            sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
            sp.GetRequiredService<Nexus.Service.Activity.IScreenTimeProvider>(),
            sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>(),
            sp.GetRequiredService<Nexus.Service.Deck.DeckPresetActivator>()));
        // Panel presets: loads a panel's preset when an app bound to it takes focus.
        services.AddHostedService(sp => new Nexus.Service.Panel.PanelPresetSwitcher(
            sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
            sp.GetRequiredService<Nexus.Service.Activity.IScreenTimeProvider>(),
            sp.GetRequiredService<Nexus.Service.Panel.PanelDeviceRegistry>(),
            sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>()));
        // Only the Windows kiosk can be see-through.
        if (OperatingSystem.IsWindows())
        {
            services.AddHostedService(sp =>
            {
                var sockets = sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>();
                return new Nexus.Service.Panel.WallpaperEngineBackdropLatch(
                    sp.GetRequiredService<Nexus.Service.Panel.PanelDeviceRegistry>(),
                    id => Nexus.Service.Sockets.PanelTopics.BroadcastPanelDevice(sockets, id));
            });
        }

        // Elgato Stream Deck profile import: read-only against the local
        // Elgato software's own store, never touching a physical deck.
        services.AddSingleton<Nexus.Service.Peripherals.StreamDeck.ElgatoImport.ElgatoProfileLocator>();
        services.AddSingleton<Nexus.Service.Peripherals.StreamDeck.ElgatoImport.ElgatoProfileTranslator>();

        // Lian Li Uni Hubs: one HID connection worker over every hub slot, one
        // lighting writer per slot, lighting + cooling providers over the set.
        services.AddSingleton<Nexus.Service.Peripherals.LianLi.LianLiHubSet>();
        services.AddSingleton<Nexus.Service.Cooling.LianLiCoolingProvider>();
        services.AddSingleton<Nexus.Service.Lighting.LianLiLightingDeviceProvider>();
        services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.LianLiLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.LianLiLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IComposableHubSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.LianLiLightingDeviceProvider>());
        for (var slot = 0; slot < Nexus.Service.Peripherals.LianLi.LianLiHubSet.Capacity; slot++)
        {
            var hubSlot = slot;
            services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp => new Nexus.Service.Lighting.LianLiLightingFrameWriter(
                sp.GetRequiredService<Nexus.Service.Lighting.Engine.LightingEngine>(),
                sp.GetRequiredService<Nexus.Service.Peripherals.LianLi.LianLiHubSet>().Hubs[hubSlot],
                sp.GetRequiredService<IConfigStore>(),
                sp.GetRequiredService<Nexus.Service.Lighting.Np50IdentifyTracker>(),
                sp.GetService<Nexus.Service.Lifecycle.FeatureGates>()));
        }
        services.AddHostedService<Nexus.Service.Peripherals.LianLi.LianLiConnectionWorker>();

        // Lian Li L-Wireless (SLV3) dongles: TX/RX transport (WinUSB on Windows,
        // usbfs on Linux) + discovery + bind/unbind/identify connection worker.
        // macOS gets a stub discovery that finds nothing, so the hub stays disconnected.
#if WINDOWS
        services.AddSingleton<Nexus.Service.Peripherals.LianLiWireless.ISlv3Discovery,
                              Nexus.Service.Peripherals.LianLiWireless.WindowsSlv3Discovery>();
#elif LINUX
        services.AddSingleton<Nexus.Service.Peripherals.LianLiWireless.ISlv3Discovery,
                              Nexus.Service.Peripherals.LianLiWireless.LinuxSlv3Discovery>();
#else
        services.AddSingleton<Nexus.Service.Peripherals.LianLiWireless.ISlv3Discovery,
                              Nexus.Service.Peripherals.LianLiWireless.StubSlv3Discovery>();
#endif
        services.AddSingleton<Nexus.Service.Peripherals.LianLiWireless.Slv3Hub>(sp =>
        {
            var wirelessHub = new Nexus.Service.Peripherals.LianLiWireless.Slv3Hub(
                sp.GetRequiredService<Nexus.Service.Peripherals.LianLiWireless.ISlv3Discovery>(),
#if LINUX
                port => new Nexus.Service.Peripherals.LianLiWireless.LinuxSlv3Transport(port.PortName, port.Role),
#else
                port => new Nexus.Service.Peripherals.LianLiWireless.Slv3Transport(port.PortName, port.Role),
#endif
                lockState: sp.GetService<Nexus.Service.Lighting.LcdLockState>(),
                holderLookup: Nexus.Service.Conflicts.AccessDeniedHolder.Find);
#if WINDOWS
            wirelessHub.TxPortCycler = new Nexus.Service.Peripherals.LianLiWireless.WindowsSlv3TxPortCycler();
            wirelessHub.DisplayWatch = new Nexus.Service.Peripherals.LianLiWireless.WindowsDisplayStateWatch(wirelessHub.OnDisplayState);
#endif
            wirelessHub.WiredOwned = mac => sp.GetService<Nexus.Service.Peripherals.LianLiFlex.FlexHub>()?.Find(mac) is not null;
            if (sp.GetService<Nexus.Service.Peripherals.LianLiFlex.FlexHub>() is { } flexHub)
            {
                // A receiver that is removed and plugged back is the reset a USB unit's rebind is tied to.
                var knownFlex = new HashSet<string>(Array.ConvertAll(flexHub.Units, u => u.Mac), StringComparer.OrdinalIgnoreCase);
                flexHub.UnitsChanged += () =>
                {
                    var now = new HashSet<string>(Array.ConvertAll(flexHub.Units, u => u.Mac), StringComparer.OrdinalIgnoreCase);
                    lock (flexHub)
                    {
                        foreach (var mac in now)
                        {
                            if (!knownFlex.Contains(mac)) wirelessHub.NoteWiredArrival(mac);
                        }
                        knownFlex = now;
                    }
                };
            }
            wirelessHub.ChainReleased = mac => sp.GetService<Nexus.Service.Lighting.Np50IdentifyTracker>()?.ClearPrefix(Nexus.Service.Lighting.Slv3LightingDeviceProvider.DeviceIdFor(mac));
#if WINDOWS
            wirelessHub.Diag.StartWriter(Nexus.Service.Platform.ServiceLog.LogsDirectory, Nexus.Service.Peripherals.LianLiWireless.Slv3UsbParent.Resolve);
            // Which hub or controller the dongle and the HydroShift II sit behind, once, so a shared one shows in the log.
            _ = Task.Run(() =>
            {
                try
                {
                    foreach (var line in Nexus.Service.Peripherals.LianLiWireless.Slv3UsbParent.DescribeTopology())
                    {
                        Nexus.Service.Platform.ServiceLog.Info($"[lianli-wireless] usb topology: {line}");
                    }
                }
                catch (Exception ex)
                {
                    Nexus.Service.Platform.ServiceLog.Info($"[lianli-wireless] usb topology unavailable: {ex.Message}");
                }
            });
#else
            wirelessHub.Diag.StartWriter(Nexus.Service.Platform.ServiceLog.LogsDirectory);
#endif
            return wirelessHub;
        });
        services.AddSingleton<Nexus.Service.Cooling.Slv3CoolingProvider>(sp =>
        {
            var hub = sp.GetRequiredService<Nexus.Service.Peripherals.LianLiWireless.Slv3Hub>();
            // Resolved per read, not here: the sensor provider can depend on cooling.
            hub.AioSensors = () =>
            {
                var sensors = sp.GetRequiredService<Nexus.Service.Sensors.ISensorProvider>();
                return new Nexus.Service.Peripherals.LianLiWireless.Slv3AioSensors(
                    Nexus.Service.Sensors.SummarySensors.Value(sensors, Nexus.Service.Sensors.SummarySensorKind.CpuTemp),
                    Nexus.Service.Sensors.SummarySensors.Value(sensors, Nexus.Service.Sensors.SummarySensorKind.CpuUsage),
                    Nexus.Service.Sensors.SummarySensors.Value(sensors, Nexus.Service.Sensors.SummarySensorKind.GpuTemp),
                    Nexus.Service.Sensors.SummarySensors.Value(sensors, Nexus.Service.Sensors.SummarySensorKind.GpuUsage));
            };
            var store = sp.GetRequiredService<IConfigStore>();
            hub.FlexLcd = () => Nexus.Service.Routes.Slv3FlexLcdRoutes.BuildFrame(
                store,
                kind => Nexus.Service.Sensors.SummarySensors.Value(sp.GetRequiredService<Nexus.Service.Sensors.ISensorProvider>(), kind));
            var controlGate = sp.GetRequiredService<Nexus.Service.Devices.DeviceControlGate>();
            hub.FlexScreensControlled = () => controlGate.IsEnabled(Nexus.Service.Peripherals.LianLiFlex.FlexScreens.Handler);
            if (sp.GetService<Nexus.Service.Lighting.ScheduleFollow.ScheduleFollowState>() is { } aioFollow)
            {
                hub.ScheduleScale = (mac, slider) =>
                {
                    var aioKey = Nexus.Service.Lighting.ScheduleFollow.ScheduleFollowKeys.Slv3AioPrefix + mac;
                    aioFollow.Track(aioKey);
                    return aioFollow.Scale(aioKey, slider);
                };
            }
            hub.AioScreens = () =>
            {
                var screens = new Dictionary<string, Nexus.Service.Peripherals.LianLiWireless.Slv3AioScreen>(StringComparer.Ordinal);
                foreach (var (mac, s) in store.Load().Devices.LianLiWireless.AioScreens)
                {
                    screens[mac] = Nexus.Service.Peripherals.LianLiWireless.Slv3Protocol.AioScreenFrom(
                        s.Brightness, s.Theme, s.LabelColor, s.ValueColor, s.UnitColor,
                        s.ShowCpuTemp, s.ShowCpuLoad, s.ShowGpuTemp, s.ShowGpuLoad, s.ShowFanSpeed, s.LoopInterval,
                        s.SleepWhenLocked, s.NexusWidgets);
                }
                return screens;
            };
            hub.OwnedDevicesLoad = () => store.Load().Devices.LianLiWireless.OwnedDevices;
            hub.LockBoundDevices = () => store.Load().Devices.LianLiWireless.LockBoundDevices;
            hub.OwnedDevicesSave = owned => store.Update(settings =>
                settings.Devices.LianLiWireless.OwnedDevices = new Dictionary<string, int>(owned, StringComparer.Ordinal));
            // Resolved on first use: the USB AIO service itself depends on this hub.
            var usbAio = new Lazy<Nexus.Service.Peripherals.BulkPanels.HydroShift2Aio?>(
                () => sp.GetService<Nexus.Service.Peripherals.BulkPanels.HydroShift2Aio>());
            hub.UsbAioMac = () => usbAio.Value?.Params?.Mac;
            hub.UsbAioWriting = () => usbAio.Value?.IsWriting ?? false;
            var streamedStore = sp.GetService<Nexus.Service.Panel.Streams.StreamedPanelStore>();
            var streamedPanels = new Lazy<Nexus.Service.Panel.Streams.StreamedPanelCoordinator?>(
                () => sp.GetService<Nexus.Service.Panel.Streams.StreamedPanelCoordinator>());
            string? lastUsbAioPanelId = null;
            hub.UsbAioLockDark = () =>
            {
                if (streamedStore is null || streamedPanels.Value is not { } panels)
                {
                    return false;
                }
                string? panelId = null;
                if (usbAio.Value is { } aio && streamedStore.TryGetPanelId(aio.StreamSerial, out var currentPanelId))
                {
                    panelId = currentPanelId;
                    Volatile.Write(ref lastUsbAioPanelId, currentPanelId);
                }
                else
                {
                    panelId = Volatile.Read(ref lastUsbAioPanelId);
                }
                return panelId is not null && panels.IsLockSleeping(panelId);
            };
            hub.SleepBlackoutEnabled = () => store.Load().Lighting.SleepBlackout;
            var presence = sp.GetService<Nexus.Service.Devices.Detection.HardwarePresence>();
            hub.UsbAioPresent = () => presence?.UsbPresent(
                Nexus.Service.Peripherals.BulkPanels.HydroShift2Protocol.VendorId,
                Nexus.Service.Peripherals.BulkPanels.HydroShift2Protocol.ProductIdSquare,
                Nexus.Service.Peripherals.BulkPanels.HydroShift2Protocol.ProductIdCircle) == true;
            return new Nexus.Service.Cooling.Slv3CoolingProvider(hub);
        });
        services.AddHostedService<Nexus.Service.Peripherals.LianLiWireless.Slv3ConnectionWorker>();

        // SL-LCD Wireless fan screens: independent wired USB devices (not the
        // RF link). Discovered on Windows and Linux; other platforms use the
        // same discovery stub as the dongles above.
#if WINDOWS
        services.AddSingleton<Nexus.Service.Peripherals.LianLiWireless.ISlv3LcdDiscovery,
                              Nexus.Service.Peripherals.LianLiWireless.WindowsSlv3LcdDiscovery>();
#elif LINUX
        services.AddSingleton<Nexus.Service.Peripherals.LianLiWireless.ISlv3LcdDiscovery,
                              Nexus.Service.Peripherals.LianLiWireless.LinuxSlv3LcdDiscovery>();
#else
        services.AddSingleton<Nexus.Service.Peripherals.LianLiWireless.ISlv3LcdDiscovery,
                              Nexus.Service.Peripherals.LianLiWireless.StubSlv3LcdDiscovery>();
#endif
        services.AddSingleton<Nexus.Service.Peripherals.LianLiWireless.Slv3LcdHub>(sp =>
            new Nexus.Service.Peripherals.LianLiWireless.Slv3LcdHub(
                sp.GetRequiredService<Nexus.Service.Peripherals.LianLiWireless.ISlv3LcdDiscovery>(),
#if LINUX
                port => new Nexus.Service.Peripherals.LianLiWireless.LinuxSlv3LcdTransport(port.PortName),
#else
                port => new Nexus.Service.Peripherals.LianLiWireless.Slv3LcdTransport(port.PortName),
#endif
                sp.GetService<Nexus.Service.Lighting.LcdLockState>()));
        services.AddHostedService<Nexus.Service.Peripherals.LianLiWireless.Slv3LcdConnectionWorker>();
        services.AddSingleton<Nexus.Service.Peripherals.LianLiWireless.Slv3LcdMediaLibrary>();
        services.AddSingleton<Nexus.Service.Peripherals.LianLiWireless.Slv3LcdSensorReader>();
        services.AddSingleton<Nexus.Service.Peripherals.LianLiWireless.Slv3LcdScreens>();
        // One content worker and one panel discovery per fan-screen family; IHostedService is
        // registered directly because AddHostedService would collapse the two workers into one.
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp => NewFanLcdStreamingWorker(
            sp, sp.GetRequiredService<Nexus.Service.Peripherals.LianLiWireless.Slv3LcdScreens>()));
        services.AddSingleton<Nexus.Service.Panel.Streams.IStreamedPanelDiscovery>(sp =>
            new Nexus.Service.Panel.Streams.FanLcdPanelDiscovery(
                sp.GetRequiredService<Nexus.Service.Peripherals.LianLiWireless.Slv3LcdScreens>(),
                sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>()));

        // Lian Li TL LCD Flex / SL-INF LCD Flex: wired receiver (lighting, fan) plus screen per fan.
#if WINDOWS
        services.AddSingleton<Nexus.Service.Peripherals.LianLiFlex.IFlexDiscovery,
                              Nexus.Service.Peripherals.LianLiFlex.WindowsFlexDiscovery>();
#else
        services.AddSingleton<Nexus.Service.Peripherals.LianLiFlex.IFlexDiscovery,
                              Nexus.Service.Peripherals.LianLiFlex.StubFlexDiscovery>();
#endif
        services.AddSingleton(sp => new Nexus.Service.Peripherals.LianLiFlex.FlexHub(
            sp.GetRequiredService<Nexus.Service.Peripherals.LianLiFlex.IFlexDiscovery>(),
#if WINDOWS
            port => new Nexus.Service.Peripherals.LianLiFlex.FlexReceiverTransport(port.ReceiverPath)));
#else
            _ => throw new System.PlatformNotSupportedException()));
#endif
        services.AddSingleton(sp =>
        {
            var flexScreenDiscovery = new Nexus.Service.Peripherals.LianLiFlex.FlexScreenDiscovery(
                sp.GetRequiredService<Nexus.Service.Peripherals.LianLiFlex.IFlexDiscovery>());
            return new Nexus.Service.Peripherals.LianLiFlex.FlexLcdHub(
            new Nexus.Service.Peripherals.LianLiWireless.Slv3LcdHub(
                flexScreenDiscovery,
#if WINDOWS
                port => new Nexus.Service.Peripherals.LianLiFlex.FlexLcdTransport(port.PortName, port.Serial),
#else
                port => new Nexus.Service.Peripherals.LianLiWireless.Slv3LcdTransport(port.PortName),
#endif
                sp.GetService<Nexus.Service.Lighting.LcdLockState>()),
                flexScreenDiscovery);
        });
        services.AddHostedService<Nexus.Service.Peripherals.LianLiFlex.FlexConnectionWorker>();
        services.AddHostedService<Nexus.Service.Peripherals.LianLiFlex.FlexLcdConnectionWorker>();
        services.AddSingleton(sp => new Nexus.Service.Peripherals.LianLiFlex.FlexScreens(
            sp.GetRequiredService<Nexus.Service.Peripherals.LianLiFlex.FlexLcdHub>(),
            sp.GetRequiredService<Nexus.Service.Peripherals.LianLiFlex.FlexHub>(),
            null,
            mac => sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>().Load().Devices.FlexUnits.TryGetValue(mac, out var look) ? look.SortIndex : 0));
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp => NewFanLcdStreamingWorker(
            sp, sp.GetRequiredService<Nexus.Service.Peripherals.LianLiFlex.FlexScreens>()));
        services.AddSingleton<Nexus.Service.Panel.Streams.IStreamedPanelDiscovery>(sp =>
            new Nexus.Service.Panel.Streams.FanLcdPanelDiscovery(
                sp.GetRequiredService<Nexus.Service.Peripherals.LianLiFlex.FlexScreens>(),
                sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>()));
        services.AddSingleton<Nexus.Service.Cooling.FlexCoolingProvider>();
        services.AddSingleton<Nexus.Service.Lighting.FlexLightingDeviceProvider>();
        services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.FlexLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.FlexLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.FlexLightingFrameWriter>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.FlexLightingFrameWriter>());
        services.AddSingleton<Nexus.Service.Lighting.FlexGroupLighting>();

        // SLV3 wireless RGB: one lighting device per bound fan chain (inner/outer
        // ring zones), streamed to the engine as a live single-frame RF_RgbSync
        // animation. No firmware ROM-effect catalog for v1.
        services.AddSingleton<Nexus.Service.Lighting.Slv3LightingDeviceProvider>();
        services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.Slv3LightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.Slv3LightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Slv3LightingFrameWriter>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.Slv3LightingFrameWriter>());

        // Lian Li Uni Fan TL: hub + cooling provider + connection worker.
        services.AddSingleton<Nexus.Service.Peripherals.LianLiTl.TlFanHub>();
        services.AddSingleton<Nexus.Service.Cooling.LianLiTlCoolingProvider>();
        services.AddHostedService<Nexus.Service.Peripherals.LianLiTl.TlFanConnectionWorker>();
        services.AddSingleton<Nexus.Service.Lighting.TlArgbSyncSizer>();
        services.AddHostedService<Nexus.Service.Lighting.TlLightingFrameWriter>();

        // Lian Li Galahad II Trinity AIO: hub + cooling provider + lighting + connection worker.
        services.AddSingleton<Nexus.Service.Peripherals.Galahad2.Galahad2Hub>();
        services.AddSingleton<Nexus.Service.Cooling.Galahad2CoolingProvider>();
        services.AddSingleton<Nexus.Service.Lighting.Galahad2LightingDeviceProvider>();
        services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.Galahad2LightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.Galahad2LightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Galahad2LightingFrameWriter>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.Galahad2LightingFrameWriter>());
        services.AddHostedService<Nexus.Service.Peripherals.Galahad2.Galahad2ConnectionWorker>();

        // ASUS ROG Ryujin III Extreme pump and fan: its own HID handle, apart from the LCD worker.
        services.AddSingleton<Nexus.Service.Peripherals.Ryujin.RyujinCoolingHub>();
        services.AddSingleton<Nexus.Service.Cooling.RyujinCoolingProvider>();
        services.AddHostedService<Nexus.Service.Peripherals.Ryujin.RyujinCoolingWorker>();

        // Asiahorse Umbra V2 ARGB/PWM controller: hub + cooling provider + lighting + connection worker.
        services.AddSingleton<Nexus.Service.Peripherals.AsiahorseUmbra.UmbraHub>();
        services.AddSingleton<Nexus.Service.Cooling.AsiahorseUmbraCoolingProvider>();
        services.AddSingleton<Nexus.Service.Lighting.AsiahorseUmbraLightingDeviceProvider>();
        services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.AsiahorseUmbraLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.AsiahorseUmbraLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.AsiahorseUmbraLightingFrameWriter>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.AsiahorseUmbraLightingFrameWriter>());
        services.AddHostedService<Nexus.Service.Peripherals.AsiahorseUmbra.UmbraConnectionWorker>();

        // NZXT Kraken Elite V2: HID control + bulk LCD (WinUSB / usbfs), cooling + per-LED lighting.
#if WINDOWS
        services.AddSingleton<Nexus.Service.Peripherals.Nzxt.IKrakenLcdTransportFactory,
                              Nexus.Service.Peripherals.Nzxt.WindowsKrakenLcdTransportFactory>();
        services.AddSingleton(sp => BindKrakenLock(sp, new Nexus.Service.Peripherals.Nzxt.KrakenHub(
            sp.GetRequiredService<Nexus.Service.Peripherals.Nzxt.IKrakenLcdTransportFactory>())));
#elif LINUX
        services.AddSingleton<Nexus.Service.Peripherals.Nzxt.IKrakenLcdTransportFactory,
                              Nexus.Service.Peripherals.Nzxt.LinuxKrakenLcdTransportFactory>();
        services.AddSingleton(sp => BindKrakenLock(sp, new Nexus.Service.Peripherals.Nzxt.KrakenHub(
            sp.GetRequiredService<Nexus.Service.Peripherals.Nzxt.IKrakenLcdTransportFactory>())));
#else
        // No bulk pipe off Windows and Linux: HID control still works, LCD upload reports unavailable.
        services.AddSingleton(sp => BindKrakenLock(sp, new Nexus.Service.Peripherals.Nzxt.KrakenHub(null)));
#endif
        services.AddSingleton<Nexus.Service.Cooling.KrakenCoolingProvider>();
        services.AddSingleton<Nexus.Service.Lighting.KrakenLightingDeviceProvider>();
        services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.KrakenLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.KrakenLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.KrakenLightingFrameWriter>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.KrakenLightingFrameWriter>());
        services.AddHostedService<Nexus.Service.Peripherals.Nzxt.KrakenConnectionWorker>();

        // NZXT RGB & Fan Controller: fans only. Its lighting stays with OpenRGB.
        services.AddSingleton<Nexus.Service.Peripherals.Nzxt.NzxtFanControllerHub>();
        services.AddSingleton<Nexus.Service.Devices.DeviceInventoryService>();
        services.AddSingleton<Nexus.Service.Cooling.NzxtFanControllerCoolingProvider>();
        services.AddHostedService<Nexus.Service.Peripherals.Nzxt.NzxtFanControllerConnectionWorker>();

        // JPEG-over-HID cooler LCDs. One hub, worker, panel discovery and device row per
        // model; the hub is created here and captured so all four share it. Plain HID, so
        // unlike the Kraken's WinUSB bulk pipe there is nothing Windows-only about them.
        //
        // Only the HydroShift LCD has been run against hardware; the rest are transcribed,
        // and DeviceControlPolicy defaults every row OFF so a build never claims one itself.
        foreach (var jpegPanelModel in Nexus.Service.Peripherals.JpegPanels.JpegPanelModel.All)
        {
            var jpegPanelHub = new Nexus.Service.Peripherals.JpegPanels.JpegPanelHub(jpegPanelModel);
            services.AddSingleton(jpegPanelHub);
            // AddHostedService de-duplicates by implementation type, so one registration per
            // model would collapse to the first model's worker alone.
            services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp =>
                new Nexus.Service.Peripherals.JpegPanels.JpegPanelConnectionWorker(
                    sp.GetRequiredService<Nexus.Service.Peripherals.Hid.IHidEnumerator>(),
                    jpegPanelHub,
                    sp.GetRequiredService<Nexus.Service.Devices.DeviceControlGate>(),
                    sp.GetRequiredService<Nexus.Service.Devices.Detection.HardwarePresence>()));
            services.AddSingleton<Nexus.Service.Panel.Streams.IStreamedPanelDiscovery>(
                _ => new Nexus.Service.Panel.Streams.JpegPanelDiscovery(jpegPanelHub));
            services.AddSingleton<IDeviceHandler>(
                _ => new Nexus.Service.Devices.Handlers.JpegPanelHandler(jpegPanelHub));
            if (jpegPanelModel == Nexus.Service.Peripherals.JpegPanels.JpegPanelModel.GalahadIiLcd)
            {
                // Pump and coolant ride the panel's handle, so they share its gate and connection.
                var galahadAio = new Nexus.Service.Peripherals.JpegPanels.Galahad2LcdAio(jpegPanelHub);
                services.AddSingleton(galahadAio);
                services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(galahadAio);
                services.AddSingleton<Nexus.Service.Cooling.Galahad2LcdCoolingProvider>();
                services.AddSingleton<Nexus.Service.Lighting.Galahad2LcdLightingProvider>();
                services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
                    sp => sp.GetRequiredService<Nexus.Service.Lighting.Galahad2LcdLightingProvider>());
                services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
                    sp => sp.GetRequiredService<Nexus.Service.Lighting.Galahad2LcdLightingProvider>());
                services.AddHostedService<Nexus.Service.Lighting.Galahad2LcdLightingFrameWriter>();
            }
            else if (jpegPanelModel == Nexus.Service.Peripherals.JpegPanels.JpegPanelModel.HydroShiftLcd)
            {
                // The 360R's fan LEDs ride the panel's handle; the provider and writer gate to that product.
                services.AddSingleton(new Nexus.Service.Peripherals.JpegPanels.HydroShiftFanLeds(jpegPanelHub));
                // Built here, not lazily: construction hooks the keepalive and the detach hand-back onto the hub.
                services.AddSingleton(new Nexus.Service.Peripherals.JpegPanels.HydroShiftAio(jpegPanelHub));
                services.AddSingleton<Nexus.Service.Cooling.HydroShiftCoolingProvider>();
                services.AddSingleton<Nexus.Service.Lighting.HydroShiftLcdLightingProvider>();
                services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
                    sp => sp.GetRequiredService<Nexus.Service.Lighting.HydroShiftLcdLightingProvider>());
                services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
                    sp => sp.GetRequiredService<Nexus.Service.Lighting.HydroShiftLcdLightingProvider>());
                services.AddHostedService<Nexus.Service.Lighting.HydroShiftLcdLightingFrameWriter>();
            }
        }

        // The wired TL LCD puts one HID device per fan screen on the bus, so one worker holds a
        // hub per screen. The screens belong to the Uni Fan TL device: its Screens tab picks each
        // one's content, and only a screen set to a Nexus panel becomes a streamed panel.
        var tlLcdPanels = new Nexus.Service.Peripherals.JpegPanels.TlLcdPanels();
        services.AddSingleton(tlLcdPanels);
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp =>
            new Nexus.Service.Peripherals.JpegPanels.TlLcdConnectionWorker(
                sp.GetRequiredService<Nexus.Service.Peripherals.Hid.IHidEnumerator>(),
                tlLcdPanels,
                sp.GetRequiredService<Nexus.Service.Devices.DeviceControlGate>(),
                sp.GetRequiredService<Nexus.Service.Devices.Detection.HardwarePresence>()));
        services.AddSingleton(_ => new Nexus.Service.Peripherals.JpegPanels.TlLcdScreens(tlLcdPanels));
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp => NewFanLcdStreamingWorker(
            sp, sp.GetRequiredService<Nexus.Service.Peripherals.JpegPanels.TlLcdScreens>()));
        services.AddSingleton<Nexus.Service.Panel.Streams.IStreamedPanelDiscovery>(sp =>
            new Nexus.Service.Panel.Streams.FanLcdPanelDiscovery(
                sp.GetRequiredService<Nexus.Service.Peripherals.JpegPanels.TlLcdScreens>(),
                sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>()));

        // Bulk-pipe LCDs (ASUS Ryujin, Thermalright, Lian Li Universal Screen 8.8, ZMatrices incl. Arc,
        // Lian Li HydroShift II). Their pixels ride a USB bulk endpoint rather than HID: Windows
        // reaches them where WinUSB is bound, macOS through IOUSBHost, and on Linux through usbfs
        // for the Screen 8.8 only; the other panels get no pipe there. Ryujin, Thermalright and the Screen
        // 8.8 are transcribed and untested and the Lian Li units contend with L-Connect, so
        // those default OFF.
        // Only the Windows host can create a monitor; elsewhere the setting is not offered.
#if WINDOWS
        services.AddSingleton<Nexus.Service.Panel.Streams.IVirtualMonitorHost>(sp =>
            new Nexus.Service.Platform.Displays.NexusVirtualMonitorHost(
                sp.GetService<Nexus.Service.Helper.HelperRegistry>()));
#endif
        services.AddSingleton<Nexus.Service.Peripherals.BulkPanels.IBulkUsbPipeFactory>(_ =>
#if WINDOWS
            new Nexus.Service.Peripherals.BulkPanels.WindowsBulkUsbPipeFactory()
#elif MACOS
            new Nexus.Service.Peripherals.BulkPanels.MacBulkUsbPipeFactory()
#elif LINUX
            new Nexus.Service.Peripherals.BulkPanels.LinuxBulkUsbPipeFactory()
#else
            new Nexus.Service.Peripherals.BulkPanels.NullBulkUsbPipeFactory()
#endif
        );
        foreach (var bulkPanelDriver in new Nexus.Service.Peripherals.BulkPanels.IBulkPanelDriver[]
        {
            new Nexus.Service.Peripherals.BulkPanels.ThermalrightPanelDriver(),
            new Nexus.Service.Peripherals.BulkPanels.TrofeoVisionPanelDriver(),
            new Nexus.Service.Peripherals.BulkPanels.RyujinPanelDriver(),
            new Nexus.Service.Peripherals.BulkPanels.UniversalScreen88Driver(),
            new Nexus.Service.Peripherals.BulkPanels.UniversalScreen88Driver(Nexus.Service.Peripherals.BulkPanels.UniversalScreenModel.Screen92),
            new Nexus.Service.Peripherals.BulkPanels.ZMatricesPanelDriver(Nexus.Service.Peripherals.BulkPanels.ZMatricesModel.GlacierMatrix),
            new Nexus.Service.Peripherals.BulkPanels.ZMatricesPanelDriver(Nexus.Service.Peripherals.BulkPanels.ZMatricesModel.MaxE87),
            new Nexus.Service.Peripherals.BulkPanels.ZMatricesPanelDriver(Nexus.Service.Peripherals.BulkPanels.ZMatricesModel.Lmk100),
            new Nexus.Service.Peripherals.BulkPanels.ZMatricesPanelDriver(Nexus.Service.Peripherals.BulkPanels.ZMatricesModel.Arc),
            new Nexus.Service.Peripherals.BulkPanels.HydroShift2LcdDriver(),
            new Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveLcdDriver(),
        })
        {
            var bulkPanelHub = new Nexus.Service.Peripherals.BulkPanels.BulkPanelHub(bulkPanelDriver);
            services.AddSingleton(bulkPanelHub);
            // Same de-duplication as the JPEG panel loop above.
            services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp =>
            {
                if (bulkPanelDriver is Nexus.Service.Peripherals.BulkPanels.UniversalScreen88Driver screen88)
                {
                    BindScreen88Portrait(sp, screen88);
                }
                return new Nexus.Service.Peripherals.BulkPanels.BulkPanelConnectionWorker(
                    sp.GetRequiredService<Nexus.Service.Peripherals.Hid.IHidEnumerator>(),
                    sp.GetRequiredService<Nexus.Service.Peripherals.BulkPanels.IBulkUsbPipeFactory>(),
                    bulkPanelHub,
                    sp.GetRequiredService<Nexus.Service.Devices.DeviceControlGate>(),
                    sp.GetRequiredService<Nexus.Service.Devices.Detection.HardwarePresence>(),
                    holderLookup: Nexus.Service.Conflicts.AccessDeniedHolder.Find);
            });
            services.AddSingleton<Nexus.Service.Panel.Streams.IStreamedPanelDiscovery>(sp =>
            {
                // A HydroShift II the user gave to its own wireless screen streams nothing, nor
                // does a Curve while its glass plays a video.
                Func<bool>? withheld = bulkPanelDriver switch
                {
                    Nexus.Service.Peripherals.BulkPanels.HydroShift2LcdDriver =>
                        () => sp.GetService<Nexus.Service.Peripherals.BulkPanels.HydroShift2Aio>()?.ShowsOwnScreen == true,
                    Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveLcdDriver =>
                        () => sp.GetService<Nexus.Service.Peripherals.BulkPanels.HydroShift2CurvePlayer>()?.OwnsGlass == true,
                    _ => null,
                };
                return new Nexus.Service.Panel.Streams.BulkPanelDiscovery(
                    bulkPanelHub, sp.GetService<Nexus.Service.Panel.Streams.IVirtualMonitorHost>(), withheld,
                    listedWhileWithheld: bulkPanelDriver is Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveLcdDriver);
            });
            services.AddSingleton<IDeviceHandler>(
                _ => new Nexus.Service.Devices.Handlers.BulkPanelHandler(
                    bulkPanelHub,
                    bulkPanelDriver is Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveLcdDriver
                        ? new[] { new Nexus.Service.Devices.UsbId(
                            Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveProtocol.BoardVendorId,
                            Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveProtocol.BoardProductId) }
                        : null));
            if (bulkPanelDriver is Nexus.Service.Peripherals.BulkPanels.HydroShift2LcdDriver hydroShift2)
            {
                AddHydroShift2Aio(services, bulkPanelHub, hydroShift2);
            }
            if (bulkPanelDriver is Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveLcdDriver curve)
            {
                AddHydroShift2Curve(services, bulkPanelHub, curve);
            }
        }

        // ROG Crosshair X870E Glacial LCD: native modes over HID, plus a streamed-panel path that
        // uploads frames as the panel's stored custom picture. The two share one link so only one
        // of them talks to the panel at a time. The device row is the native handler's; the stream
        // driver adds no handler of its own, so the Nexus Control switch is the same one.
        var glacialLink = new Nexus.Service.Peripherals.BulkPanels.GlacialLcdLink();
        services.AddSingleton(sp =>
        {
            bool nexusPanelOn = false;
            sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>().Read(s => nexusPanelOn = s.Devices.GlacialLcdNexusPanel);
            glacialLink.NexusPanelEnabled = nexusPanelOn;
            return glacialLink;
        });
        var glacialStreamDriver = new Nexus.Service.Peripherals.BulkPanels.GlacialLcdPanelDriver(glacialLink);
        var glacialStreamHub = new Nexus.Service.Peripherals.BulkPanels.BulkPanelHub(glacialStreamDriver);
        services.AddSingleton(glacialStreamHub);
        // Hidden setting, read at start: off, the stream driver never connects and an install that
        // had the Nexus panel mode is moved to the native modes before the coordinator starts.
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp =>
        {
            var cfg = sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>();
            sp.GetRequiredService<Nexus.Service.Peripherals.BulkPanels.GlacialLcdLink>();
            bool on = glacialLink.NexusPanelEnabled;
            return new Nexus.Service.Peripherals.BulkPanels.GlacialLcdNexusPanelMigrationService(() =>
            {
                if (!on)
                {
                    Nexus.Service.Peripherals.BulkPanels.GlacialLcdNexusPanelMigration.Run(
                        cfg,
                        sp.GetRequiredService<Nexus.Service.Panel.Streams.StreamedPanelStore>(),
                        sp.GetRequiredService<Nexus.Service.Panel.PanelDeviceRegistry>().Get,
                        sp.GetRequiredService<Nexus.Service.Panel.PanelDeviceRemover>().Remove);
                }
            });
        });
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp =>
        {
            var gateStore = sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>();
            bool nexusPanel = false;
            gateStore.Read(s => nexusPanel = s.Devices.GlacialLcdNexusPanel);
            if (!nexusPanel)
            {
                return new Nexus.Service.Peripherals.BulkPanels.GlacialLcdNexusPanelMigrationService(() => { });
            }
            glacialStreamDriver.BindMemory(new Nexus.Service.Peripherals.BulkPanels.ConfigStoreLcdUploadMemory(
                sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>()));
            // Hidden: percent of the captured vendor pacing, read at the start of each upload.
            var paceStore = sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>();
            glacialStreamDriver.BindPaceScale(() =>
            {
                int stored = 0;
                paceStore.Read(s => stored = s.Devices.GlacialLcdUploadPacePercent);
                return Nexus.Service.Persistence.DevicesSettings.ResolveGlacialLcdUploadPace(stored);
            });
            return new Nexus.Service.Peripherals.BulkPanels.BulkPanelConnectionWorker(
                sp.GetRequiredService<Nexus.Service.Peripherals.Hid.IHidEnumerator>(),
                sp.GetRequiredService<Nexus.Service.Peripherals.BulkPanels.IBulkUsbPipeFactory>(),
                glacialStreamHub,
                sp.GetRequiredService<Nexus.Service.Devices.DeviceControlGate>(),
                sp.GetRequiredService<Nexus.Service.Devices.Detection.HardwarePresence>(),
                holderLookup: Nexus.Service.Conflicts.AccessDeniedHolder.Find);
        });
        services.AddSingleton<Nexus.Service.Panel.Streams.IStreamedPanelDiscovery>(sp =>
            new Nexus.Service.Panel.Streams.BulkPanelDiscovery(
                glacialStreamHub,
                sp.GetService<Nexus.Service.Panel.Streams.IVirtualMonitorHost>(),
                // The display is the stream's only when the user has picked the Nexus Panel mode; until then it keeps its own modes.
                withheld: () =>
                {
                    bool chosen = false;
                    sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>().Read(
                        s => chosen = s.Devices.GlacialLcdNexusPanel
                            && Nexus.Service.Persistence.GlacialLcdSettings.StreamChosen(s.Devices.GlacialLcd));
                    return !chosen;
                },
                listedWhileWithheld: true));
        services.AddSingleton<Nexus.Service.Peripherals.BulkPanels.GlacialLcdWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Peripherals.BulkPanels.GlacialLcdWorker>());
        services.AddSingleton<IDeviceHandler>(sp => new Nexus.Service.Devices.Handlers.GlacialLcdHandler(
            sp.GetRequiredService<Nexus.Service.Peripherals.BulkPanels.GlacialLcdWorker>()));

        // DeepCool Mystique AIO screen: bulk-pipe worker keeping it on live sensor data.
        services.AddSingleton<Nexus.Service.Peripherals.DeepCool.MystiqueWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Peripherals.DeepCool.MystiqueWorker>());
        services.AddSingleton<IDeviceHandler>(sp => new Nexus.Service.Devices.Handlers.DeepCoolMystiqueHandler(
            sp.GetRequiredService<Nexus.Service.Peripherals.DeepCool.MystiqueWorker>()));

        // Corsair iCUE LINK System Hub: HID connection worker + lighting + cooling.
        // Auto-detects the daisy chain; no composition (each device is one fixed zone).
        services.AddSingleton<Nexus.Service.Peripherals.CorsairLink.CorsairLinkHubs>();
        services.AddSingleton<Nexus.Service.Cooling.CorsairLinkCoolingProvider>();
        services.AddSingleton<Nexus.Service.Lighting.CorsairLinkLightingDeviceProvider>();
        services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.CorsairLinkLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.CorsairLinkLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.CorsairLinkLightingFrameWriter>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.CorsairLinkLightingFrameWriter>());
        services.AddSingleton<Nexus.Service.Peripherals.CorsairLink.CorsairLinkConnectionWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Peripherals.CorsairLink.CorsairLinkConnectionWorker>());
        services.AddSingleton<Nexus.Service.Peripherals.CorsairLink.CorsairLinkLcd>();
        services.AddSingleton<Nexus.Service.Peripherals.CorsairLink.CorsairLinkLcdMediaLibrary>();
        services.AddHostedService<Nexus.Service.Peripherals.CorsairLink.CorsairLinkLcdWorker>();
        // The LCD screen module is its own device row, so the glass has a Nexus Control
        // switch the hub's fans and RGB do not carry with them.
        services.AddSingleton<IDeviceHandler>(sp =>
            new Nexus.Service.Devices.Handlers.CorsairLinkLcdHandler(
                sp.GetRequiredService<Nexus.Service.Peripherals.CorsairLink.CorsairLinkLcd>(),
                sp.GetRequiredService<Nexus.Service.Peripherals.CorsairLink.CorsairLinkHubs>()));
        // The cooler's LCD is a panel like the Kraken's: widgets stream to it, and the
        // still/GIF worker above takes it back whenever no panel session holds it.
        services.AddSingleton<Nexus.Service.Panel.Streams.IStreamedPanelDiscovery>(sp =>
            new Nexus.Service.Panel.Streams.CorsairLinkPanelDiscovery(
                sp.GetRequiredService<Nexus.Service.Peripherals.CorsairLink.CorsairLinkHubs>(),
                sp.GetRequiredService<Nexus.Service.Peripherals.CorsairLink.CorsairLinkLcd>()));

        // Lian Li Strimer Plus: HID connection worker + lighting.
        services.AddSingleton<Nexus.Service.Peripherals.Strimer.StrimerUnits>();
        services.AddSingleton<Nexus.Service.Lighting.StrimerLightingDeviceProvider>();
        services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.StrimerLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.StrimerLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.StrimerLightingFrameWriter>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.StrimerLightingFrameWriter>());
        services.AddHostedService<Nexus.Service.Peripherals.Strimer.StrimerConnectionWorker>();

        // Smart (network) lights - Philips Hue, Govee today; WLED / LIFX /
        // Twinkly / WiZ / Yeelight / Elgato next. One brand-neutral provider
        // + frame writer + send throttle; per-brand behavior is an
        // ILightDriver. Joins the composite by id prefix ("hue:", …).
        // Cross-platform (pure sockets), so it runs on macOS/Linux too.
        services.AddSingleton<Nexus.Service.Lighting.Smart.Discovery.MdnsQuery>();
        services.AddSingleton<Nexus.Service.Lighting.Smart.Discovery.LanDiscovery>();
        services.AddSingleton<Nexus.Service.Lighting.Smart.NetworkSendThrottle>();
        services.AddSingleton<Nexus.Service.Lighting.Smart.Drivers.Hue.HueBridgeClient>();
        services.AddSingleton<Nexus.Service.Lighting.Smart.Drivers.Hue.HueDriver>();
        services.AddSingleton<Nexus.Service.Lighting.Smart.ILightDriver>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.Smart.Drivers.Hue.HueDriver>());
        // Nanoleaf is not registered because it is not supported yet.
        services.AddSingleton(_ => new Nexus.Service.Lighting.Smart.Drivers.Govee.GoveeLanClient());
        services.AddSingleton<Nexus.Service.Lighting.Smart.Drivers.Govee.GoveeDriver>();
        services.AddSingleton<Nexus.Service.Lighting.Smart.ILightDriver>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.Smart.Drivers.Govee.GoveeDriver>());
        services.AddSingleton<Nexus.Service.Lighting.Smart.SmartLightProvider>(sp =>
        {
            var provider = new Nexus.Service.Lighting.Smart.SmartLightProvider(
                sp.GetServices<Nexus.Service.Lighting.Smart.ILightDriver>(),
                sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
                sp.GetRequiredService<Nexus.Service.Lighting.Smart.NetworkSendThrottle>());
            provider.EffectRunning = () => sp.GetRequiredService<LightingEngine>().CurrentEffect is not null;
            return provider;
        });
        services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.Smart.SmartLightProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.Smart.SmartLightProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Smart.SmartLightFrameWriter>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.Smart.SmartLightFrameWriter>());

        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            services.AddSingleton<Nexus.Service.Lighting.Rgb.OpenRgbLightingDeviceProvider>();
            services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
                sp => sp.GetRequiredService<Nexus.Service.Lighting.Rgb.OpenRgbLightingDeviceProvider>());
            services.AddSingleton<ILightingDeviceProvider>(sp => new Nexus.Service.Lighting.CompositeLightingDeviceProvider(
                sp.GetRequiredService<Nexus.Service.Lighting.Rgb.OpenRgbLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.Np50LightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.MiniHubLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.SmartHubLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.CnvsLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.QSeriesLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.KeebLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.IbpPeripheralLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.LianLiLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.Slv3LightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.FlexLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.CorsairLinkLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.StrimerLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.Galahad2LightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.NollieLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.KrakenLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.HydroShift2LightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.HydroShift2CurveLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.Galahad2LcdLightingProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.HydroShiftLcdLightingProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.AsiahorseUmbraLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.GalleonSdLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.Y70GtLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Peripherals.LianLiTl.TlFanHub>(),
                sp.GetRequiredService<Nexus.Service.Lighting.Smart.SmartLightProvider>(),
                sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
                sp.GetRequiredService<Nexus.Service.Lighting.Engine.LightingEngine>()));
        }
        else
        {
            services.AddSingleton<ILightingDeviceProvider>(sp => new Nexus.Service.Lighting.CompositeLightingDeviceProvider(
                sp.GetRequiredService<StubDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.Np50LightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.MiniHubLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.SmartHubLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.CnvsLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.QSeriesLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.KeebLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.IbpPeripheralLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.LianLiLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.Slv3LightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.FlexLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.CorsairLinkLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.StrimerLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.Galahad2LightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.NollieLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.KrakenLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.HydroShift2LightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.HydroShift2CurveLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.Galahad2LcdLightingProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.HydroShiftLcdLightingProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.AsiahorseUmbraLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.GalleonSdLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Lighting.Y70GtLightingDeviceProvider>(),
                sp.GetRequiredService<Nexus.Service.Peripherals.LianLiTl.TlFanHub>(),
                sp.GetRequiredService<Nexus.Service.Lighting.Smart.SmartLightProvider>(),
                sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
                sp.GetRequiredService<Nexus.Service.Lighting.Engine.LightingEngine>()));
        }

        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.CnvsHandler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.AstralHandler>();
        // The chipset SMBus as a device (present on Windows only): its Nexus
        // Control toggle is what lets a user hand the DIMMs to iCUE or another
        // vendor app. LhmComputer and OpenRgbProcessManager consult the gate.
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.SmbusDramHandler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.QSeriesHandler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.Y70Handler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.KeebHandler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.IbpKeyboardHandler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.IbpMouseHandler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.GalleonSdHandler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.FanHubHandler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.Aw5Handler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.Np50Handler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.SmartHubHandler>();
        for (var slot = 0; slot < Nexus.Service.Peripherals.LianLi.LianLiHubSet.Capacity; slot++)
        {
            var hubSlot = slot;
            services.AddSingleton<IDeviceHandler>(sp => new Nexus.Service.Devices.Handlers.LianLiHandler(
                sp.GetRequiredService<Nexus.Service.Peripherals.LianLi.LianLiHubSet>(), hubSlot));
        }
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.LianLiTlHandler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.LianLiWirelessHandler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.LianLiFlexHandler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.Galahad2Handler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.RyujinExtremeHandler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.KrakenHandler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.NzxtFanControllerHandler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.CorsairLinkHandler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.StrimerHandler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.NollieHandler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.AsiahorseUmbraHandler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.TryxHandler>();
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.LogitechSpeakerHandler>();
        // Registered as itself (not just IDeviceHandler) - StreamDeckRoutes.cs
        // injects the concrete type directly for GetWarning's detectedDevices.
        services.AddSingleton<Nexus.Service.Devices.Handlers.StreamDeckHandler>();
        services.AddSingleton<IDeviceHandler>(sp => sp.GetRequiredService<Nexus.Service.Devices.Handlers.StreamDeckHandler>());

        // Read-only catalog of firmware images embedded in this build. Backs
        // the Firmware Updates page's "available version" column.
        services.AddSingleton<Nexus.Service.Devices.Firmware.BundledFirmwareCatalog>();

        // Firmware flasher: dfu-util wrapper + WinUSB installer + orchestrator.
        // CnvsHub doubles as a DFU flash target (it owns the CNVS serial port and
        // can drop the device into the bootloader).
        services.AddSingleton<Nexus.Service.Devices.Firmware.DfuUtil>(_ =>
            new Nexus.Service.Devices.Firmware.DfuUtil(Nexus.Service.Devices.Firmware.DfuUtil.ResolveDefaultPath()));
        services.AddSingleton<Nexus.Service.Devices.Firmware.WinUsbDriverInstaller>();
        services.AddSingleton<Nexus.Service.Devices.Firmware.IDfuFlashTarget>(sp =>
            sp.GetRequiredService<Nexus.Service.Peripherals.Hyte.Cnvs.CnvsHub>());
        services.AddSingleton<Nexus.Service.Devices.Firmware.IDfuFlashTarget>(sp =>
            sp.GetRequiredService<Nexus.Service.Peripherals.Hyte.Np50.Np50Hub>());
        services.AddSingleton<Nexus.Service.Devices.Firmware.IDfuFlashTarget>(sp =>
            sp.GetRequiredService<Nexus.Service.Peripherals.Ibp.MiniHub.MiniHubHub>());
        services.AddSingleton<Nexus.Service.Devices.Firmware.IDfuFlashTarget>(sp =>
            sp.GetRequiredService<Nexus.Service.Peripherals.Hyte.SmartHub.SmartHubHub>());
        services.AddSingleton<Nexus.Service.Devices.Firmware.IDfuFlashTarget>(sp =>
            sp.GetRequiredService<Nexus.Service.Peripherals.Hyte.QSeriesCooler.QSeriesCoolerHub>());
        services.AddSingleton<Nexus.Service.Devices.Firmware.IDfuFlashTarget>(sp =>
            sp.GetRequiredService<Nexus.Service.Peripherals.Hyte.Y70Display.Y70DisplayHub>());
        // Shared one-at-a-time flash gate: owns the mutex, IsFlashing flag, and Status
        // object that both FirmwareFlasher and ApkFlasher write to.
        services.AddSingleton<Nexus.Service.Devices.Firmware.FlashGate>();
        services.AddSingleton<Nexus.Service.Devices.Firmware.DfuRecoveryMonitor>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Devices.Firmware.DfuRecoveryMonitor>());
        services.AddSingleton<Nexus.Service.Devices.Firmware.FirmwareFlasher>();
        services.AddSingleton<Nexus.Service.Devices.Firmware.ApkFlasher>();

        // NP50 hub: serial port discovery + transport factory + singleton hub +
        // 2-second heartbeat poller. Windows and Linux have real port discovery;
        // other platforms get a stub that finds nothing (the hub stays
        // disconnected).
#if WINDOWS
        services.AddSingleton<Nexus.Service.Peripherals.Hyte.Np50.INp50PortDiscovery,
                              Nexus.Service.Peripherals.Hyte.Np50.WindowsNp50PortDiscovery>();
#elif LINUX
        services.AddSingleton<Nexus.Service.Peripherals.Hyte.Np50.INp50PortDiscovery,
                              Nexus.Service.Peripherals.Hyte.Np50.LinuxNp50PortDiscovery>();
#else
        services.AddSingleton<Nexus.Service.Peripherals.Hyte.Np50.INp50PortDiscovery,
                              Nexus.Service.Peripherals.Hyte.Np50.StubNp50PortDiscovery>();
#endif
        services.AddSingleton<Nexus.Service.Peripherals.Hyte.Np50.Np50Hub>(sp =>
            new Nexus.Service.Peripherals.Hyte.Np50.Np50Hub(
                sp.GetRequiredService<Nexus.Service.Peripherals.Hyte.Np50.INp50PortDiscovery>(),
                port => new Nexus.Service.Peripherals.Hyte.Np50.Np50SerialTransport(port.PortName, port.Serial)));
        services.AddSingleton<Nexus.Service.Peripherals.Hyte.Np50.Np50HeartbeatWorker>();
        services.AddHostedService(sp =>
            sp.GetRequiredService<Nexus.Service.Peripherals.Hyte.Np50.Np50HeartbeatWorker>());

        // MiniHub hub: own port-discovery instance (we don't bind it to
        // INp50PortDiscovery in DI because that interface is already taken
        // by the NP50 binding - instead the hub factory below constructs
        // the MiniHub-specific discovery inline). Transport factory reuses
        // the generic serial-port wrapper since it's product-agnostic.
        services.AddSingleton<Nexus.Service.Peripherals.Ibp.MiniHub.MiniHubHub>(sp =>
        {
            Nexus.Service.Peripherals.Hyte.Np50.INp50PortDiscovery discovery;
#if WINDOWS
            discovery = new Nexus.Service.Peripherals.Ibp.MiniHub.WindowsMiniHubPortDiscovery();
#elif LINUX
            discovery = new Nexus.Service.Peripherals.Ibp.MiniHub.LinuxMiniHubPortDiscovery();
#else
            discovery = new Nexus.Service.Peripherals.Ibp.MiniHub.StubMiniHubPortDiscovery();
#endif
            return new Nexus.Service.Peripherals.Ibp.MiniHub.MiniHubHub(
                discovery,
                port => new Nexus.Service.Peripherals.Hyte.Np50.Np50SerialTransport(port.PortName, port.Serial));
        });
        services.AddSingleton<Nexus.Service.Peripherals.Ibp.MiniHub.MiniHubHeartbeatWorker>();
        services.AddHostedService(sp =>
            sp.GetRequiredService<Nexus.Service.Peripherals.Ibp.MiniHub.MiniHubHeartbeatWorker>());

        // Smart Hub: ARGB + PWM-fan hub. Own port-discovery instance (the
        // INp50PortDiscovery binding is already taken by NP50), constructed
        // inline; reuses the product-agnostic Np50SerialTransport. Same
        // heartbeat shape as the MiniHub.
        services.AddSingleton<Nexus.Service.Peripherals.Hyte.SmartHub.SmartHubHub>(sp =>
        {
            Nexus.Service.Peripherals.Hyte.Np50.INp50PortDiscovery discovery;
#if WINDOWS
            discovery = new Nexus.Service.Peripherals.Hyte.SmartHub.WindowsSmartHubPortDiscovery();
#elif LINUX
            discovery = new Nexus.Service.Peripherals.Hyte.SmartHub.LinuxSmartHubPortDiscovery();
#else
            discovery = new Nexus.Service.Peripherals.Hyte.SmartHub.StubSmartHubPortDiscovery();
#endif
            return new Nexus.Service.Peripherals.Hyte.SmartHub.SmartHubHub(
                discovery,
                port => new Nexus.Service.Peripherals.Hyte.Np50.Np50SerialTransport(port.PortName, port.Serial));
        });
        services.AddSingleton<Nexus.Service.Peripherals.Hyte.SmartHub.SmartHubHeartbeatWorker>();
        services.AddHostedService(sp =>
            sp.GetRequiredService<Nexus.Service.Peripherals.Hyte.SmartHub.SmartHubHeartbeatWorker>());

        // Q-series cooler controller (Q60 / Q80): serial-over-USB hub mirroring
        // the MiniHub stack. Reads firmware version + variant so the Firmware
        // Updates page can show current-vs-available. Reuses the product-agnostic
        // Np50SerialTransport; discovery is Windows-only (stub elsewhere).
        services.AddSingleton<Nexus.Service.Peripherals.Hyte.QSeriesCooler.QSeriesCoolerHub>(sp =>
        {
            Nexus.Service.Peripherals.Hyte.QSeriesCooler.IQSeriesCoolerPortDiscovery discovery;
#if WINDOWS
            discovery = new Nexus.Service.Peripherals.Hyte.QSeriesCooler.WindowsQSeriesCoolerPortDiscovery();
#elif LINUX
            discovery = new Nexus.Service.Peripherals.Hyte.QSeriesCooler.LinuxQSeriesCoolerPortDiscovery();
#else
            discovery = new Nexus.Service.Peripherals.Hyte.QSeriesCooler.StubQSeriesCoolerPortDiscovery();
#endif
            return new Nexus.Service.Peripherals.Hyte.QSeriesCooler.QSeriesCoolerHub(
                discovery,
                port => new Nexus.Service.Peripherals.Hyte.Np50.Np50SerialTransport(port.PortName, port.Serial));
        });
        services.AddSingleton<Nexus.Service.Peripherals.Hyte.QSeriesCooler.QSeriesCoolerHeartbeatWorker>();
        services.AddHostedService(sp =>
            sp.GetRequiredService<Nexus.Service.Peripherals.Hyte.QSeriesCooler.QSeriesCoolerHeartbeatWorker>());

        // Y70 Touch display controller (Touch / Infinite / Truly): serial-over-USB
        // hub mirroring the Q-series stack. Reads firmware version + variant for the
        // Firmware Updates page. Reuses Np50SerialTransport; discovery is Windows-only.
        services.AddSingleton<Nexus.Service.Peripherals.Hyte.Y70Display.Y70DisplayHub>(sp =>
        {
            Nexus.Service.Peripherals.Hyte.Y70Display.IY70DisplayPortDiscovery discovery;
#if WINDOWS
            discovery = new Nexus.Service.Peripherals.Hyte.Y70Display.WindowsY70DisplayPortDiscovery();
#elif LINUX
            discovery = new Nexus.Service.Peripherals.Hyte.Y70Display.LinuxY70DisplayPortDiscovery();
#else
            discovery = new Nexus.Service.Peripherals.Hyte.Y70Display.StubY70DisplayPortDiscovery();
#endif
            return new Nexus.Service.Peripherals.Hyte.Y70Display.Y70DisplayHub(
                discovery,
                port => new Nexus.Service.Peripherals.Hyte.Np50.Np50SerialTransport(port.PortName, port.Serial));
        });
        services.AddSingleton<Nexus.Service.Peripherals.Hyte.Y70Display.Y70DisplayHeartbeatWorker>();
        services.AddHostedService(sp =>
            sp.GetRequiredService<Nexus.Service.Peripherals.Hyte.Y70Display.Y70DisplayHeartbeatWorker>());
#if WINDOWS
        services.AddHostedService<Nexus.Service.Peripherals.Hyte.Y70Display.Y70HelperConnectHook>();
#endif

        // Tryx Panorama AIO: current firmware enumerates as a Windows usbprint
        // device (VID 0x391A, "RK PANO"); Linux/other platforms still see the
        // legacy CDC-ACM serial + ADB composite identity.
#if WINDOWS
        services.AddSingleton<Nexus.Service.Peripherals.Tryx.Panorama.ITryxPanoramaPanelDiscovery,
                              Nexus.Service.Peripherals.Tryx.Panorama.WindowsTryxRkDiscovery>();
#elif LINUX
        services.AddSingleton<Nexus.Service.Peripherals.Tryx.Panorama.ITryxPanoramaPanelDiscovery,
                              Nexus.Service.Peripherals.Tryx.Panorama.LinuxTryxPanoramaPortDiscovery>();
#else
        services.AddSingleton<Nexus.Service.Peripherals.Tryx.Panorama.ITryxPanoramaPanelDiscovery,
                              Nexus.Service.Peripherals.Tryx.Panorama.StubTryxPanoramaPortDiscovery>();
#endif
        services.AddSingleton<Nexus.Service.Peripherals.Tryx.Panorama.TryxPanoramaHub>(sp =>
            BindTryxLock(sp, new Nexus.Service.Peripherals.Tryx.Panorama.TryxPanoramaHub(
                sp.GetRequiredService<Nexus.Service.Peripherals.Tryx.Panorama.ITryxPanoramaPanelDiscovery>(),
#if WINDOWS
                port => new Nexus.Service.Peripherals.Tryx.Panorama.WindowsTryxRkTransport(port.PortName, port.Serial),
#else
                port => new Nexus.Service.Peripherals.Tryx.Panorama.TryxPanoramaSerialTransport(port.PortName, port.Serial),
#endif
                sp.GetRequiredService<Nexus.Service.Sensors.ISensorProvider>(),
                sp.GetRequiredService<Nexus.Service.Fps.IFpsProvider>(),
                sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
                () => sp.GetService<IFanControlProvider>())));
        services.AddSingleton<Nexus.Service.Cooling.TryxCoolingProvider>();
        services.AddSingleton<Nexus.Service.Peripherals.Tryx.Panorama.TryxPanoramaHeartbeatWorker>();
        services.AddHostedService(sp =>
            sp.GetRequiredService<Nexus.Service.Peripherals.Tryx.Panorama.TryxPanoramaHeartbeatWorker>());

#if WINDOWS
        services.AddSingleton<Nexus.Service.Devices.Detection.WindowsUsbEnumerator>();
        // Registered as the concrete type too: UsbDeviceChangeNotifier drives
        // Invalidate/SetTtl on the cache when PnP notifications are available.
        services.AddSingleton<Nexus.Service.Devices.Detection.CachingUsbEnumerator>(sp =>
        {
            var cache = new Nexus.Service.Devices.Detection.CachingUsbEnumerator(
                sp.GetRequiredService<Nexus.Service.Devices.Detection.WindowsUsbEnumerator>());
            // The Dynamic Lighting LampArray count re-walks HID only when this bus signature changes.
            Nexus.Service.Conflicts.WindowsDynamicLighting.BusSignature =
                () => Nexus.Service.Conflicts.WindowsDynamicLighting.UsbBusSignature(cache.Enumerate());
            return cache;
        });
        services.AddSingleton<Nexus.Service.Devices.Detection.IUsbEnumerator>(sp =>
            sp.GetRequiredService<Nexus.Service.Devices.Detection.CachingUsbEnumerator>());
        services.AddSingleton<Nexus.Service.Devices.Detection.IUsbDeviceStrings, Nexus.Service.Devices.Detection.WindowsUsbDeviceStrings>();
        services.AddHostedService(sp =>
            new Nexus.Service.Devices.Detection.UsbDeviceChangeNotifier(
                sp.GetRequiredService<Nexus.Service.Devices.Detection.CachingUsbEnumerator>()));
#elif MACOS
        services.AddSingleton<Nexus.Service.Devices.Detection.IUsbDeviceStrings>(Nexus.Service.Devices.Detection.EntryUsbDeviceStrings.Instance);
        services.AddSingleton<Nexus.Service.Devices.Detection.MacUsbEnumerator>();
        services.AddSingleton<Nexus.Service.Devices.Detection.IUsbEnumerator>(sp =>
            new Nexus.Service.Devices.Detection.CachingUsbEnumerator(
                sp.GetRequiredService<Nexus.Service.Devices.Detection.MacUsbEnumerator>()));
#elif LINUX
        services.AddSingleton<Nexus.Service.Devices.Detection.IUsbDeviceStrings>(Nexus.Service.Devices.Detection.EntryUsbDeviceStrings.Instance);
        services.AddSingleton<Nexus.Service.Devices.Detection.LinuxUsbEnumerator>();
        services.AddSingleton<Nexus.Service.Devices.Detection.IUsbEnumerator>(sp =>
            new Nexus.Service.Devices.Detection.CachingUsbEnumerator(
                sp.GetRequiredService<Nexus.Service.Devices.Detection.LinuxUsbEnumerator>()));
#else
        services.AddSingleton<Nexus.Service.Devices.Detection.IUsbDeviceStrings>(Nexus.Service.Devices.Detection.EntryUsbDeviceStrings.Instance);
        services.AddSingleton<Nexus.Service.Devices.Detection.StubUsbEnumerator>();
        services.AddSingleton<Nexus.Service.Devices.Detection.IUsbEnumerator>(sp =>
            new Nexus.Service.Devices.Detection.CachingUsbEnumerator(
                sp.GetRequiredService<Nexus.Service.Devices.Detection.StubUsbEnumerator>()));
#endif
        // Shared "is this device on the bus" check over the cached USB enumerator,
        // used to gate per-device heartbeat workers so they stay silent on hosts
        // where their hardware isn't attached.
        services.AddSingleton<Nexus.Service.Devices.Detection.HardwarePresence>();
        services.AddSingleton<Nexus.Service.Conflicts.IConflictAppInstallProbe, Nexus.Service.Conflicts.ConflictAppInstallProbe>();
        services.AddSingleton<Nexus.Service.Devices.DeviceControlGate>();
        services.AddSingleton<DeviceManager>();
        services.AddSingleton<Nexus.Service.Devices.DeviceBroadcaster>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Devices.DeviceBroadcaster>());
        return services;
    }

    /// <summary>
    /// The glass's mounting lives on the panel record its stream session minted, keyed by the
    /// driver's handler id since the glass has no HID serial. A read that throws keeps the last
    /// answer: the worker would otherwise release the glass and reboot it.
    /// </summary>
    private static void BindScreen88Portrait(IServiceProvider sp, Nexus.Service.Peripherals.BulkPanels.UniversalScreen88Driver driver)
    {
        var registry = sp.GetRequiredService<Nexus.Service.Panel.PanelDeviceRegistry>();
        var streams = sp.GetRequiredService<Nexus.Service.Panel.Streams.StreamedPanelStore>();
        string? recordId = null;
        var portrait = false;
        driver.BindPortrait(() =>
        {
            try
            {
                recordId ??= streams.Load().TryGetValue(driver.HandlerId, out var rec)
                    ? rec.PanelDeviceId
                    : null;
                var record = recordId is null ? null : registry.Get(recordId);
                if (record is null)
                {
                    recordId = null;
                }
                portrait = record is not null && Nexus.Service.Panel.PanelRotation.IsPortrait(record.Rotation ?? 0);
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[{driver.HandlerId}] mounting read failed: {ex.GetType().Name}: {ex.Message}");
            }
            return portrait;
        });
    }

    /// <summary>The HydroShift II's pump, fans, coolant probe and ring, which ride its LCD's bulk pipe.</summary>
    private static void AddHydroShift2Aio(
        IServiceCollection services,
        Nexus.Service.Peripherals.BulkPanels.BulkPanelHub hub,
        Nexus.Service.Peripherals.BulkPanels.HydroShift2LcdDriver driver)
    {
        services.AddSingleton(sp =>
        {
            var wireless = sp.GetRequiredService<Nexus.Service.Peripherals.LianLiWireless.Slv3Hub>();
            var store = sp.GetRequiredService<IConfigStore>();
            // The USB params and the wireless record carry the same radio MAC (checked on a unit
            // bound both ways); until the first reading names it, any bound HydroShift II counts.
            var aio = new Nexus.Service.Peripherals.BulkPanels.HydroShift2Aio(hub, driver, mac =>
                wireless.IsConnected
                && Array.Exists(wireless.State.Fans, f => f.BoundToUs
                    && Nexus.Service.Peripherals.LianLiWireless.Slv3Protocol.IsHydroShiftDevType((byte)f.DevType)
                    && (mac is null || string.Equals(f.Mac, mac, StringComparison.OrdinalIgnoreCase))),
                mac => !store.Load().Devices.LianLiWireless.AioScreens.TryGetValue(mac, out var screen) || screen.NexusWidgets,
                ownershipMark: () => wireless.PollMark,
                ownershipSettledSince: wireless.OwnershipSettledSince);
            // Each switch to RF control redraws the AIO's own screen over the glass, so Nexus
            // widgets wipe it again. A change of owner stops or starts the stream now; the AIO's
            // own screen gets a fresh switch, acknowledged a drive tick or more after the stream
            // closes, since the frames and the connect handshake wipe what an earlier one drew.
            wireless.AioSwitched += _ => aio.ClearScreenOverlay();
            // The USB link survives a lock sleep, so the firmware redraws its own layer over the stream until a push wipes it.
            if (sp.GetService<Nexus.Service.Lighting.LcdLockState>() is { } lockState)
            {
                lockState.Changed += locked =>
                {
                    if (!locked)
                    {
                        aio.ClearScreenOverlay(Nexus.Service.Peripherals.BulkPanels.HydroShift2Aio.WakeOverlaySettleMs);
                    }
                };
            }
            aio.ScreenOwnerChanged += (mac, ownScreen) =>
            {
                sp.GetService<Nexus.Service.Panel.Streams.StreamedPanelCoordinator>()?.Wake();
                if (ownScreen)
                {
                    wireless.ResendAioSwitch(mac);
                }
            };
            return aio;
        });
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Peripherals.BulkPanels.HydroShift2Aio>());
        services.AddSingleton<Nexus.Service.Cooling.HydroShift2CoolingProvider>();
        services.AddSingleton<Nexus.Service.Lighting.HydroShift2LightingDeviceProvider>();
        services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.HydroShift2LightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.HydroShift2LightingDeviceProvider>());
        services.AddHostedService<Nexus.Service.Lighting.HydroShift2LightingFrameWriter>();
    }

    /// <summary>The HydroShift II OLED Curved's LED, pump and head-motor board, a USB function of its own beside the glass.</summary>
    private static void AddHydroShift2Curve(
        IServiceCollection services,
        Nexus.Service.Peripherals.BulkPanels.BulkPanelHub hub,
        Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveLcdDriver driver)
    {
        services.AddSingleton(driver);
        services.AddSingleton<Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveMedia>();
        services.AddSingleton(sp =>
        {
            var store = sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>();
            driver.OfflineModeSource = () => store.Load().Devices.HydroShift2Curve.OfflineMode;
            var player = new Nexus.Service.Peripherals.BulkPanels.HydroShift2CurvePlayer(
                hub, driver,
                sp.GetRequiredService<Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveMedia>(),
                store,
                sp.GetRequiredService<Nexus.Service.Panel.PanelDeviceRegistry>(),
                lockSleeping: id => sp.GetService<Nexus.Service.Panel.Streams.StreamedPanelCoordinator>()?.IsLockDark(id) == true);
            sp.GetService<Nexus.Service.Lighting.LcdLockState>()?.Changed += _ => player.Wake();
            player.GlassOwnerChanged += () => sp.GetService<Nexus.Service.Panel.Streams.StreamedPanelCoordinator>()?.Wake();
            return player;
        });
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Peripherals.BulkPanels.HydroShift2CurvePlayer>());
        services.AddSingleton(sp => new Nexus.Service.Peripherals.BulkPanels.DesktopModeExit(
            sp.GetRequiredService<Nexus.Service.Peripherals.Hid.IHidEnumerator>(),
            sp.GetRequiredService<Nexus.Service.Devices.Detection.HardwarePresence>(),
            () =>
            {
                var detector = sp.GetRequiredService<Nexus.Service.Conflicts.IConflictDetector>();
                var running = detector.IsAppRunning("lian-li-l-connect");
                return detector.DetectionReady ? running : null;
            },
            handler =>
            {
                var gate = sp.GetRequiredService<Nexus.Service.Devices.DeviceControlGate>();
                return gate.IsChosenOn(handler) || gate.HeldForMonitor(handler);
            },
            Nexus.Service.Peripherals.BulkPanels.DesktopModeExit.DescribeParents,
            exited: _ => driver.RequestReboot()));
        services.AddHostedService<Nexus.Service.Peripherals.BulkPanels.DesktopModeExitWorker>();
        services.AddSingleton<Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveBoard>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Peripherals.BulkPanels.HydroShift2CurveBoard>());
        services.AddSingleton<Nexus.Service.Cooling.HydroShift2CurveCoolingProvider>();
        services.AddSingleton<Nexus.Service.Lighting.HydroShift2CurveLightingDeviceProvider>();
        services.AddSingleton<Nexus.Service.Lighting.ILightingFrameContributor>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.HydroShift2CurveLightingDeviceProvider>());
        services.AddSingleton<Nexus.Service.Lighting.Zones.IDeviceStructureSource>(
            sp => sp.GetRequiredService<Nexus.Service.Lighting.HydroShift2CurveLightingDeviceProvider>());
        services.AddHostedService<Nexus.Service.Lighting.HydroShift2CurveLightingFrameWriter>();
    }

    public static IServiceCollection AddNexusWeather(this IServiceCollection services)
    {
        services.AddSingleton<Nexus.Service.Platform.Weather.IWeatherProvider, Nexus.Service.Platform.Weather.OpenMeteoWeatherProvider>();
        services.AddSingleton<Nexus.Service.Lighting.Sun.SunLocationResolver>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Lighting.Sun.SunLocationResolver>());
        return services;
    }

    public static IServiceCollection AddNexusCalendar(this IServiceCollection services)
    {
        services.AddSingleton<Nexus.Service.Calendar.ICalendarFetcher, Nexus.Service.Calendar.HttpCalendarFetcher>();
        services.AddSingleton(sp =>
        {
            var calendar = new Nexus.Service.Calendar.CalendarService(
                Nexus.Service.Persistence.NexusDataPaths.NexusRoot(),
                sp.GetRequiredService<Nexus.Service.Calendar.ICalendarFetcher>());
            var hub = sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>();
            calendar.Changed += () => Nexus.Service.Sockets.PanelTopics.BroadcastCalendar(hub);
            return calendar;
        });
        services.AddHostedService<Nexus.Service.Calendar.CalendarSyncWorker>();
        return services;
    }

    /// <param name="root">Data root override for tests; defaults to the machine's Nexus root.</param>
    public static IServiceCollection AddNexusReminders(this IServiceCollection services, string? root = null)
    {
        services.AddSingleton(sp =>
        {
            var reminders = new Nexus.Service.Reminders.ReminderService(root ?? Nexus.Service.Persistence.NexusDataPaths.NexusRoot());
            var hub = sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>();
            reminders.Changed += () => Nexus.Service.Sockets.PanelTopics.BroadcastReminders(hub);
            return reminders;
        });
        return services;
    }

    public static IServiceCollection AddNexusStocks(this IServiceCollection services)
    {
        services.AddSingleton<Nexus.Service.Platform.Stocks.IStockQuoteProvider, Nexus.Service.Platform.Stocks.YahooStockQuoteProvider>();
        return services;
    }

    public static IServiceCollection AddNexusPeripherals(this IServiceCollection services)
    {
#if WINDOWS
        services.AddSingleton<Nexus.Service.Peripherals.Hid.IHidEnumerator, Nexus.Service.Peripherals.Hid.WindowsHidEnumerator>();
#elif LINUX
        services.AddSingleton<Nexus.Service.Peripherals.Hid.IHidEnumerator, Nexus.Service.Peripherals.Hid.LinuxHidEnumerator>();
#elif MACOS
        services.AddSingleton<Nexus.Service.Peripherals.Hid.IHidEnumerator, Nexus.Service.Peripherals.Hid.MacHidEnumerator>();
#else
        services.AddSingleton<Nexus.Service.Peripherals.Hid.IHidEnumerator, Nexus.Service.Peripherals.Hid.StubHidEnumerator>();
#endif
        // Same instance as IHidEnumerator; every platform implementation carries the whole-bus interface.
        services.AddSingleton<Nexus.Service.Peripherals.Hid.IHidWholeBusEnumerator>(sp =>
        {
            var hid = sp.GetRequiredService<Nexus.Service.Peripherals.Hid.IHidEnumerator>();
            return hid as Nexus.Service.Peripherals.Hid.IHidWholeBusEnumerator
                ?? throw new System.InvalidOperationException($"{hid.GetType().Name} must implement IHidWholeBusEnumerator");
        });
        // Real HID-backed keeb provider. StubKeebProvider stays registered only
        // as the IInputterProvider fallback on platforms without a native inputter.
        services.AddSingleton<StubKeebProvider>();
        services.AddSingleton<RealKeebProvider>();
        services.AddSingleton<IKeebProvider>(sp => sp.GetRequiredService<RealKeebProvider>());
#if WINDOWS
        services.AddSingleton<IInputterProvider, WindowsInputter>();
        services.AddSingleton<Nexus.Service.Platform.Clipboard.IClipboardProvider>(
            sp => new Nexus.Service.Platform.Clipboard.HelperRoutedClipboardProvider(sp));
#elif MACOS
        services.AddSingleton<IInputterProvider, MacInputter>();
        services.AddSingleton<Nexus.Service.Platform.Clipboard.IClipboardProvider, Nexus.Service.Platform.Clipboard.MacClipboardProvider>();
#elif LINUX
        services.AddSingleton<IInputterProvider, LinuxInputter>();
        services.AddSingleton<Nexus.Service.Platform.Clipboard.IClipboardProvider, Nexus.Service.Platform.Clipboard.LinuxClipboardProvider>();
#else
        services.AddSingleton<IInputterProvider>(sp => sp.GetRequiredService<StubKeebProvider>());
        services.AddSingleton<Nexus.Service.Platform.Clipboard.IClipboardProvider, Nexus.Service.Platform.Clipboard.StubClipboardProvider>();
#endif

        services.AddSingleton<Nexus.Service.Transfer.TransferInbox>();

        // Clipboard history lives where the user's clipboard is visible: the user-session helper on a
        // Windows service, this process everywhere else (interactive Windows, macOS agent, Linux daemon
        // reaching the session user's clipboard tools).
#if WINDOWS
        services.AddSingleton<Nexus.Service.Platform.Clipboard.History.IClipboardHistory>(sp =>
        {
            if (!System.Environment.UserInteractive)
            {
                return new Nexus.Service.Platform.Clipboard.History.HelperRoutedClipboardHistory(
                    sp.GetRequiredService<Nexus.Service.Helper.HelperRegistry>(),
                    sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>());
            }
            var local = Nexus.Service.Platform.Clipboard.History.LocalClipboardHistory.WithPersistedPause(new Nexus.Service.Platform.Clipboard.History.WindowsClipboardSurface(), sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>());
            local.Start();
            return local;
        });
#elif MACOS
        services.AddSingleton<Nexus.Service.Platform.Clipboard.History.IClipboardHistory>(sp =>
        {
            var local = Nexus.Service.Platform.Clipboard.History.LocalClipboardHistory.WithPersistedPause(new Nexus.Service.Platform.Clipboard.History.MacClipboardSurface(), sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>());
            local.Start();
            return local;
        });
#elif LINUX
        services.AddSingleton<Nexus.Service.Platform.Clipboard.History.IClipboardHistory>(sp =>
        {
            var local = Nexus.Service.Platform.Clipboard.History.LocalClipboardHistory.WithPersistedPause(new Nexus.Service.Platform.Clipboard.History.LinuxClipboardSurface(), sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>());
            local.Start();
            return local;
        });
#else
        services.AddSingleton<Nexus.Service.Platform.Clipboard.History.IClipboardHistory>(
            _ => new Nexus.Service.Platform.Clipboard.History.LocalClipboardHistory(new Nexus.Service.Platform.Clipboard.History.NullClipboardSurface()));
#endif
        services.AddHostedService<Nexus.Service.Platform.Clipboard.History.ClipboardHistoryPublisher>();

        // Real Y70 control (serial brightness/power + DDC/CI fallback). Degrades
        // to persist-only when no panel is attached (hub disconnected + no DDC
        // match), so it works cross-platform.
        services.AddSingleton<IY70Provider, Y70Provider>();
        services.AddSingleton<IQSeriesProvider, StubQSeriesProvider>();

#if WINDOWS
        // Brightness proxies through the user-session helper - DDC/CI and
        // laptop-panel APIs are unreliable from Session 0.
        services.AddSingleton<Nexus.Service.Platform.Displays.IDisplayBrightnessProvider,
            Nexus.Service.Platform.Displays.HelperDisplayBrightnessProxy>();
        // Y70 display rotation also routes through the helper: Session 0
        // cannot ChangeDisplaySettingsEx against the user's monitors.
        services.AddSingleton<Nexus.Service.Platform.Displays.IDisplayOrientationProvider,
            Nexus.Service.Platform.Displays.HelperDisplayOrientationProxy>();
        // Monitor enumeration follows the same Session 0 limitation: DXGI
        // EnumOutputs returns nothing under LocalSystem, so the helper does
        // the enumeration and we proxy.
        services.AddSingleton<Nexus.Service.Platform.IMonitorEnumerator,
            Nexus.Service.Platform.Displays.HelperMonitorEnumeratorProxy>();
        // Display topology (positions/modes/scale) is the same Session 0
        // story: the helper runs the real provider in the user session.
        services.AddSingleton<Nexus.Service.Platform.Displays.IDisplayTopologyProvider,
            Nexus.Service.Platform.Displays.HelperDisplayTopologyProxy>();
        services.AddSingleton<Nexus.Service.Platform.Displays.DisplayTopologyWatcher>();
        services.AddHostedService(sp =>
            sp.GetRequiredService<Nexus.Service.Platform.Displays.DisplayTopologyWatcher>());
        // Touch-mapping guard: repairs a touch digitizer mis-associated with
        // the wrong monitor. Detection needs the same user-session APIs as
        // topology; the registry write and devnode restart are session-
        // independent, so only the snapshot source is helper-backed.
        services.AddSingleton<Nexus.Service.Platform.Displays.ITouchMapSnapshotSource,
            Nexus.Service.Platform.Displays.HelperTouchMapSnapshotSource>();
        services.AddSingleton<Nexus.Service.Platform.Displays.IDigimonRegistryWriter,
            Nexus.Service.Platform.Displays.WindowsDigimonRegistryWriter>();
        services.AddSingleton<Nexus.Service.Platform.Displays.ITouchDigitizerDevnodeRestarter,
            Nexus.Service.Platform.Displays.WindowsTouchDigitizerDevnodeRestarter>();
        // Edge-swipe suppression rides the guard's pass: a touch-expected
        // display attached means Windows edge overlays would open over the
        // kiosk glass. Optional on the guard, so non-Windows hosts resolve
        // without a registration.
        services.AddSingleton<Nexus.Service.Platform.Displays.IEdgeSwipePolicy,
            Nexus.Service.Platform.Displays.WindowsEdgeSwipePolicy>();
        services.AddHostedService<Nexus.Service.Platform.Displays.TouchMappingGuardService>();
        // Live touch-missing state for the device list; read-only, no repair.
        services.AddSingleton<Nexus.Service.Platform.Displays.TouchPresenceTracker>();
        services.AddHostedService<Nexus.Service.Platform.Displays.TouchPresenceService>();
        services.AddSingleton<Nexus.Service.Platform.Displays.TouchDigitizerRecovery>();
        // Screen-mirror frames also flow through the helper - DXGI desktop
        // duplication is Session 0-blind, so the helper captures + downsamples
        // and pushes canvas-resolution RGB24 over the pipe.
        services.AddSingleton<Nexus.Service.Lighting.Capture.IScreenFrameSource,
            Nexus.Service.Lighting.Capture.HelperScreenFrameSource>();
#elif MACOS
        services.AddSingleton<Nexus.Service.Platform.Displays.IDisplayBrightnessProvider,
            Nexus.Service.Platform.Displays.MacDisplayBrightnessProvider>();
        services.AddSingleton<Nexus.Service.Platform.Displays.IDisplayTopologyProvider,
            Nexus.Service.Platform.Displays.MacDisplayTopologyProvider>();
        // CoreGraphics reconfiguration callbacks stand in for the helper's
        // WM_DISPLAYCHANGE relay, so curated displays auto-promote here too.
        services.AddSingleton<Nexus.Service.Platform.Displays.MacDisplayTopologyWatcher>();
        services.AddHostedService(sp =>
            sp.GetRequiredService<Nexus.Service.Platform.Displays.MacDisplayTopologyWatcher>());
#elif LINUX
        services.AddSingleton<Nexus.Service.Platform.Displays.IDisplayBrightnessProvider,
            Nexus.Service.Platform.Displays.LinuxDisplayBrightnessProvider>();
        services.AddSingleton<Nexus.Service.Platform.Displays.IDisplayTopologyProvider,
            Nexus.Service.Platform.Displays.LinuxDisplayTopologyProvider>();
        // Screen-mirror frames come from the xdg-desktop-portal ScreenCast
        // portal (PipeWire), consumed by a gst-launch reader. The portal
        // handshake rides the session D-Bus connection (AddNexusLinuxDBus);
        // without this binding the effect's IScreenFrameSource stays null and
        // screen-mirror renders nothing on Linux.
        services.AddSingleton<Nexus.Service.Lighting.Capture.IScreenFrameSource,
            Nexus.Service.Lighting.Capture.LinuxScreenFrameSource>();
#else
        services.AddSingleton<Nexus.Service.Platform.Displays.IDisplayBrightnessProvider,
            Nexus.Service.Platform.Displays.StubDisplayBrightnessProvider>();
        services.AddSingleton<Nexus.Service.Platform.Displays.IDisplayTopologyProvider,
            Nexus.Service.Platform.Displays.StubDisplayTopologyProvider>();
#endif
#if !WINDOWS
        // Non-Windows monitor enumeration is platform-agnostic.
        services.AddSingleton<Nexus.Service.Platform.IMonitorEnumerator,
            Nexus.Service.Platform.DefaultMonitorEnumerator>();
#if MACOS
        services.AddSingleton<Nexus.Service.Platform.Displays.IDisplayOrientationProvider,
            Nexus.Service.Platform.Displays.MacDisplayOrientationProvider>();
#elif LINUX
        // Rotation is a KDE compositor setting; the connector comes from the
        // topology so no output name is hardcoded.
        services.AddSingleton<Nexus.Service.Platform.Displays.IDisplayOrientationProvider>(sp =>
            new Nexus.Service.Platform.Displays.LinuxDisplayOrientationProvider(() =>
                Nexus.Service.Platform.Linux.LinuxX11Outputs.ConnectorFromDisplayId(
                    sp.GetRequiredService<Nexus.Service.Platform.Displays.DisplayTopologyService>().Y70DisplayId())));
#else
        services.AddSingleton<Nexus.Service.Platform.Displays.IDisplayOrientationProvider,
            Nexus.Service.Platform.Displays.NoopDisplayOrientationProvider>();
#endif
        // No touch-mapping mechanism outside Windows; the stub snapshot
        // source always reports "no helper", so TouchMappingGuard stays a
        // permanent no-op and never reaches the registry writer/restarter.
        services.AddSingleton<Nexus.Service.Platform.Displays.ITouchMapSnapshotSource,
            Nexus.Service.Platform.Displays.StubTouchMapSnapshotSource>();
        services.AddSingleton<Nexus.Service.Platform.Displays.IDigimonRegistryWriter,
            Nexus.Service.Platform.Displays.NullDigimonRegistryWriter>();
        services.AddSingleton<Nexus.Service.Platform.Displays.ITouchDigitizerDevnodeRestarter,
            Nexus.Service.Platform.Displays.NullTouchDigitizerDevnodeRestarter>();
#endif
        services.AddSingleton(sp => new Nexus.Service.Platform.Displays.TouchMappingGuard(
            sp.GetRequiredService<Nexus.Service.Platform.Displays.ITouchMapSnapshotSource>(),
            sp.GetRequiredService<Nexus.Service.Platform.Displays.IDigimonRegistryWriter>(),
            sp.GetRequiredService<Nexus.Service.Platform.Displays.ITouchDigitizerDevnodeRestarter>(),
            sp.GetService<Nexus.Service.Platform.Displays.IEdgeSwipePolicy>(),
            recovery: sp.GetService<Nexus.Service.Platform.Displays.TouchDigitizerRecovery>()));
        services.AddSingleton<Nexus.Service.Platform.Displays.DisplayBrightnessController>();
        services.AddSingleton<Nexus.Service.Lighting.ScheduleFollow.ScheduleFollowState>();
        services.AddSingleton<Nexus.Service.Lighting.ScheduleFollow.IScheduleSurface>(sp => new Nexus.Service.Lighting.ScheduleFollow.DdcScheduleSurface(
            sp.GetRequiredService<Nexus.Service.Platform.Displays.DisplayBrightnessController>(),
            store: sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
            registry: sp.GetRequiredService<Nexus.Service.Panel.PanelDeviceRegistry>(),
            state: sp.GetRequiredService<Nexus.Service.Lighting.ScheduleFollow.ScheduleFollowState>()));
        services.AddSingleton<Nexus.Service.Lighting.ScheduleFollow.IScheduleSurface>(sp => new Nexus.Service.Lighting.ScheduleFollow.XeneonScheduleSurface(
            sp.GetRequiredService<Nexus.Service.Panel.PanelDeviceRegistry>(),
            sp.GetRequiredService<Nexus.Service.Peripherals.Corsair.XeneonEdge.XeneonEdgeOrientationWorker>(),
            sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>()));
        services.AddSingleton<Nexus.Service.Lighting.ScheduleFollow.IScheduleSurface>(sp => new Nexus.Service.Lighting.ScheduleFollow.KrakenScheduleSurface(
            sp.GetRequiredService<Nexus.Service.Peripherals.Nzxt.KrakenHub>()));
        services.AddSingleton<Nexus.Service.Lighting.ScheduleFollow.IScheduleSurface>(sp => new Nexus.Service.Lighting.ScheduleFollow.PanelLcdScheduleSurface(
            sp.GetRequiredService<Nexus.Service.Panel.Streams.StreamedPanelCoordinator>()));
        services.AddHostedService<Nexus.Service.Lighting.ScheduleFollow.ScheduleFollowWorker>();
        services.AddSingleton<Nexus.Service.Platform.Displays.DisplayTopologyService>();
        services.AddSingleton<Nexus.Service.Platform.Displays.TouchRoutingStatus>();
        return services;
    }

    public static IServiceCollection AddNexusActivity(this IServiceCollection services)
    {
        services.AddSingleton<Nexus.Service.Activity.Storage.IScreenTimeStore>(_ =>
        {
            try
            {
                return new Nexus.Service.Activity.Storage.Binary.BinaryScreenTimeStore(
                    System.IO.Path.Combine(NexusDataPaths.DatabaseDir(), "screentime"));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[screentime-store] binary store unavailable, using in-memory: {ex.Message}");
                return new Nexus.Service.Activity.Storage.InMemoryScreenTimeStore();
            }
        });

        // Windows/macOS push the accent from their native shell; the Linux
        // block below overrides this with the portal reader (last registration
        // wins for the resolved instance).
        services.AddSingleton<ISystemAccentProvider, NullSystemAccentProvider>();
#if WINDOWS
        // Registered under its concrete type so IScreenTimeProvider and
        // IFocusDetailsProvider resolve the same instance (one helper-envelope
        // listener, one in-memory focus snapshot), the same pattern
        // AddNexusMonitoringHistory uses for IMetricsHistoryStore's sibling
        // interfaces.
        services.AddSingleton<WindowsScreenTimeProvider>();
        services.AddSingleton<IScreenTimeProvider>(sp => sp.GetRequiredService<WindowsScreenTimeProvider>());
        services.AddSingleton<IFocusDetailsProvider>(sp => sp.GetRequiredService<WindowsScreenTimeProvider>());
        services.AddSingleton<IAppDetectionProvider, StubAppDetectionProvider>();
        // Enumeration (Get-StartApps) is per-user and empty from Session 0, so
        // route it through the user-session helper. Launch stays direct (explorer).
        services.AddSingleton<IShortcutsProvider, HelperShortcutsProxy>();
        services.AddSingleton<IProcessIconProvider, HelperProcessIconProxy>();
        services.AddSingleton<IProcessActionsProvider, HelperProcessActionsProxy>();
        services.AddSingleton<Nexus.Service.Conflicts.IAppSessionEnder, HelperAppSessionEnder>();
        services.AddSingleton<IMediaProvider, WindowsMediaProvider>();
        services.AddSingleton<IVolumeProvider, WindowsVolumeProvider>();
        services.AddSingleton<Nexus.Service.Platform.Radios.IRadioProvider, Nexus.Service.Platform.Radios.WindowsRadioProvider>();
        // Explicit factory: the two constructors would otherwise leave which one
        // DI picks (and so whether the helper route is wired) to overload rules.
        services.AddSingleton<IAudioDeviceProvider>(sp =>
            new WindowsAudioDeviceProvider(sp.GetRequiredService<Nexus.Service.Helper.HelperRegistry>()));
        // Audio sessions belong to the interactive logon session, so the walk
        // runs in the helper and this side caches its pushes.
        services.AddSingleton<IAudioSessionProvider, WindowsAudioSessionProvider>();
        services.AddSingleton<IBeatsProvider, WasapiLoopbackBeatsProvider>();
        services.AddSingleton<IWindowSetProvider, WindowsWindowSetProvider>();
        // Tells the helper to stop enumerating when the Monitoring gate is off.
        services.AddHostedService<Nexus.Service.Activity.WindowSetDemandService>();
#elif MACOS
        // One instance behind IScreenTimeProvider and IFocusDetailsProvider, as on Windows.
        services.AddSingleton<MacScreenTimeProvider>();
        services.AddSingleton<IScreenTimeProvider>(sp => sp.GetRequiredService<MacScreenTimeProvider>());
        services.AddSingleton<IFocusDetailsProvider>(sp => sp.GetRequiredService<MacScreenTimeProvider>());
        services.AddSingleton<IAppDetectionProvider, MacAppDetectionProvider>();
        // One extractor (one AppKit worker thread) behind both icon surfaces.
        services.AddSingleton<MacAppIconExtractor>();
        services.AddSingleton<IShortcutsProvider, MacShortcutsProvider>();
        services.AddSingleton<IProcessIconProvider, MacProcessIconProvider>();
        services.AddSingleton<IProcessActionsProvider, DirectProcessActionsProvider>();
        services.AddSingleton<IMediaProvider, MacMediaProvider>();
        services.AddSingleton<IVolumeProvider, MacVolumeProvider>();
        services.AddSingleton<Nexus.Service.Platform.Radios.IRadioProvider, Nexus.Service.Platform.Radios.StubRadioProvider>();
        services.AddSingleton<IAudioDeviceProvider, MacAudioDeviceProvider>();
        // macOS exposes no per-app volume API; the only implementations ship a
        // HAL driver, which Nexus does not.
        services.AddSingleton<IAudioSessionProvider, StubAudioSessionProvider>();
        services.AddSingleton<IBeatsProvider, MacAudioBeatsProvider>();
#elif LINUX
        services.AddSingleton<Nexus.Service.Activity.LinuxScreenTimeProvider>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Activity.LinuxScreenTimeProvider>());
        services.AddSingleton<IScreenTimeProvider>(sp => sp.GetRequiredService<Nexus.Service.Activity.LinuxScreenTimeProvider>());
        services.AddSingleton<IFocusDetailsProvider>(sp => sp.GetRequiredService<Nexus.Service.Activity.LinuxScreenTimeProvider>());
        services.AddSingleton<IAppDetectionProvider, StubAppDetectionProvider>();
        services.AddSingleton<IShortcutsProvider, LinuxShortcutsProvider>();
        services.AddSingleton<IProcessIconProvider, LinuxProcessIconProvider>();
        services.AddSingleton<IProcessActionsProvider, DirectProcessActionsProvider>();
        services.AddSingleton<ISystemAccentProvider, Nexus.Service.Platform.Linux.LinuxSystemAccentProvider>();
        services.AddSingleton<IMediaProvider, LinuxMediaProvider>();
        services.AddSingleton<IVolumeProvider, LinuxVolumeProvider>();
        services.AddSingleton<Nexus.Service.Platform.Radios.IRadioProvider, Nexus.Service.Platform.Radios.StubRadioProvider>();
        services.AddSingleton<IAudioDeviceProvider, LinuxAudioDeviceProvider>();
        // PipeWire/PulseAudio do expose per-sink-input volume; not wired yet.
        services.AddSingleton<IAudioSessionProvider, StubAudioSessionProvider>();
        services.AddSingleton<IBeatsProvider, BeatsProvider>();
#else
        services.AddSingleton<IScreenTimeProvider, StubScreenTimeProvider>();
        services.AddSingleton<IAppDetectionProvider, StubAppDetectionProvider>();
        services.AddSingleton<IShortcutsProvider, StubShortcutsProvider>();
        services.AddSingleton<IProcessIconProvider, StubProcessIconProvider>();
        services.AddSingleton<IProcessActionsProvider, DirectProcessActionsProvider>();
        services.AddSingleton<IMediaProvider, StubMediaProvider>();
        services.AddSingleton<IVolumeProvider, StubVolumeProvider>();
        services.AddSingleton<Nexus.Service.Platform.Radios.IRadioProvider, Nexus.Service.Platform.Radios.StubRadioProvider>();
        services.AddSingleton<IAudioDeviceProvider, StubAudioDeviceProvider>();
        services.AddSingleton<IAudioSessionProvider, StubAudioSessionProvider>();
        services.AddSingleton<IBeatsProvider, StubBeatsProvider>();
#endif
        services.AddSingleton<IAlbumArtHdResolver, AlbumArtHdResolver>();
        services.AddSingleton<ILyricsResolver, LyricsResolver>();
        services.AddSingleton<ProcessIconCache>();
        services.AddSingleton<ProcessHashCache>();
        services.AddSingleton<IProcessDetailProvider, ProcessDetailProvider>();
        return services;
    }

    public static IServiceCollection AddNexusNetwork(this IServiceCollection services)
    {
#if WINDOWS
        services.AddSingleton<WindowsNetworkProvider>();
        services.AddHostedService(sp => sp.GetRequiredService<WindowsNetworkProvider>());
        services.AddSingleton<INetworkProvider>(sp => sp.GetRequiredService<WindowsNetworkProvider>());
#elif MACOS
        services.AddSingleton<MacNetworkProvider>();
        services.AddHostedService(sp => sp.GetRequiredService<MacNetworkProvider>());
        services.AddSingleton<INetworkProvider>(sp => sp.GetRequiredService<MacNetworkProvider>());
#elif LINUX
        services.AddSingleton<LinuxNetworkProvider>();
        services.AddHostedService(sp => sp.GetRequiredService<LinuxNetworkProvider>());
        services.AddSingleton<INetworkProvider>(sp => sp.GetRequiredService<LinuxNetworkProvider>());
#else
        services.AddSingleton<INetworkProvider, StubNetworkProvider>();
#endif
        return services;
    }

    public static IServiceCollection AddNexusLifecycle(this IServiceCollection services)
    {
#if WINDOWS
        services.AddSingleton<IStartupProvider, WindowsStartupProvider>();
#elif MACOS
        services.AddSingleton<IStartupProvider, MacStartupProvider>();
#elif LINUX
        services.AddSingleton<IStartupProvider, LinuxStartupProvider>();
#else
        services.AddSingleton<IStartupProvider, StubStartupProvider>();
#endif

        services.AddSingleton<IShutdownProvider, StubShutdownProvider>();
#if WINDOWS
        services.AddSingleton<Nexus.Service.Platform.Power.ISystemPowerProvider, Nexus.Service.Platform.Power.WindowsSystemPowerProvider>();
#elif MACOS
        services.AddSingleton<Nexus.Service.Platform.Power.ISystemPowerProvider, Nexus.Service.Platform.Power.MacSystemPowerProvider>();
#elif LINUX
        services.AddSingleton<Nexus.Service.Platform.Power.ISystemPowerProvider, Nexus.Service.Platform.Power.LinuxSystemPowerProvider>();
#else
        services.AddSingleton<Nexus.Service.Platform.Power.ISystemPowerProvider, Nexus.Service.Platform.Power.StubSystemPowerProvider>();
#endif
#if WINDOWS
        services.AddSingleton<IPawnIoProvider, PawnIoProvider>();
#else
        services.AddSingleton<IPawnIoProvider, StubPawnIoProvider>();
#endif
        services.AddSingleton<IPawnIoSystem, WindowsPawnIoSystem>();
        services.AddSingleton<PawnIoGate>();

        services.AddSingleton<Nexus.Service.Platform.IShellLauncher>(Nexus.Service.Platform.ShellLauncher.Default);
        // Extracted body of SystemRoutes.cs so the Stream Deck executor can
        // drive the same OS-level actions headless (no loopback HTTP call).
        services.AddSingleton<Nexus.Service.Actions.SystemActions>();

        // Nexus 2 (legacy HYTE Nexus) returning-user welcome screen detection
        // + personalization import. Windows-only feature; each type's own
        // #if WINDOWS / #else split picks the right implementation, so the
        // registration itself needs no platform branch.
#if DEV_TOOLS
        // NEXUS_SIM_NEXUS2=1 swaps in a fake Nexus 2 install (detector,
        // config source, and target panel records) so the returning-user
        // screen and import run on machines without one.
        if (Nexus.Service.Migration.SimulatedNexus2.Enabled)
        {
            services.AddSingleton<Nexus.Service.Migration.INexus2Detector, Nexus.Service.Migration.SimulatedNexus2Detector>();
            services.AddSingleton<Nexus.Service.Migration.INexus2ConfigReader, Nexus.Service.Migration.SimulatedNexus2ConfigReader>();
            services.AddHostedService<Nexus.Service.Migration.SimulatedNexus2Seeder>();
        }
        else
#endif
        {
            services.AddSingleton<Nexus.Service.Migration.INexus2Detector, Nexus.Service.Migration.Nexus2Detector>();
            services.AddSingleton<Nexus.Service.Migration.INexus2ConfigReader, Nexus.Service.Migration.Nexus2ConfigReader>();
        }
        services.AddSingleton<Nexus.Service.Migration.Nexus2MigrationService>();
        services.AddSingleton<Nexus.Service.Migration.FanControl.IFanControlDetector, Nexus.Service.Migration.FanControl.FanControlDetector>();
        services.AddSingleton<Nexus.Service.Migration.FanControl.FanControlImportService>();

        // Replay persisted lighting + cooling state to hardware on startup.
        // Lives in Lifecycle because it doesn't belong to a single domain.
        services.AddHostedService<AutoRestoreOnStart>();
        return services;
    }

    public static IServiceCollection AddNexusBenchmarks(this IServiceCollection services)
    {
        // The bench bundle (primesieve / clpeak / vkpeak / STREAM / DiskSpd) is
        // Windows-only in the tree, so everywhere else the external-tool
        // provider would report every axis as "tool not bundled". Non-Windows
        // runs the in-process kernels instead, under their own scoring version.
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<Nexus.Service.Benchmarks.IBenchmarkProvider, Nexus.Service.Benchmarks.Providers.ExternalToolBenchmarkProvider>();
        }
        else
        {
            services.AddSingleton<Nexus.Service.Benchmarks.IBenchmarkProvider>(sp =>
                new Nexus.Service.Benchmarks.Providers.ManagedBenchmarkProvider(
                    sp.GetService<Nexus.Service.Lighting.Engine.Gpu.GpuContext>()));
        }
        services.AddSingleton<Nexus.Service.Benchmarks.BenchmarkRunner>();
        services.AddSingleton<ProfileManager>();
#if WINDOWS
        services.AddSingleton<Nexus.Service.Profiles.Sessions.IActiveSessionUserSource, Nexus.Service.Profiles.Sessions.WindowsActiveSessionUserSource>();
        services.AddSingleton<Nexus.Service.Profiles.Sessions.IAccountDirectory, Nexus.Service.Profiles.Sessions.WindowsAccountDirectory>();
#else
        services.AddSingleton<Nexus.Service.Profiles.Sessions.IActiveSessionUserSource, Nexus.Service.Profiles.Sessions.NullActiveSessionUserSource>();
        services.AddSingleton<Nexus.Service.Profiles.Sessions.IAccountDirectory, Nexus.Service.Profiles.Sessions.NullAccountDirectory>();
#endif
        services.AddSingleton<Nexus.Service.Profiles.Sessions.ProfileSwitchGuard>();
        services.AddSingleton(_ => new Nexus.Service.Profiles.Sessions.SessionUserDirectory(sessionId =>
        {
#if WINDOWS
            if (OperatingSystem.IsWindows() && Nexus.Service.Lifecycle.ConsoleSessionAccount.TryResolveUser((uint)sessionId) is { } u)
            {
                return new Nexus.Service.Profiles.Sessions.SessionUser(u.Sid, u.DisplayName, u.IsAdmin);
            }
#endif
            return null;
        }));
        services.AddSingleton(sp =>
        {
            var hub = sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>();
            return new Nexus.Service.Profiles.Sessions.ProfileSessionFollower(
                sp.GetRequiredService<IConfigStore>(),
                sp.GetRequiredService<ProfileManager>(),
                sp.GetRequiredService<Nexus.Service.Profiles.Sessions.IActiveSessionUserSource>(),
                () =>
                {
                    Nexus.Service.Sockets.PanelTopics.BroadcastPrefs(hub);
                    Nexus.Service.Sockets.PanelTopics.BroadcastLighting(hub);
                    Nexus.Service.Sockets.PanelTopics.BroadcastCooling(hub);
                },
                () => Nexus.Service.Sockets.PanelTopics.BroadcastPrefs(hub),
                TimeSpan.FromMilliseconds(750));
        });
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Profiles.Sessions.ProfileSessionFollower>());
        services.AddSingleton<Nexus.Service.Profiles.Sessions.ProfileAssignmentService>();
        services.AddSingleton<Nexus.Service.Media.MediaLibrary>();
        services.AddSingleton<Nexus.Service.Panel.PanelBgLibrary>();
        services.AddSingleton<Nexus.Service.Panel.PanelDeviceRemover>();
        services.AddSingleton<Nexus.Service.Deck.DeckImageStore>();
        services.AddSingleton<Nexus.Service.Deck.ISiteIconResolver, Nexus.Service.Deck.SiteIconResolver>();
        services.AddSingleton(sp => new Nexus.Service.Deck.NumLockState(NumLockReader(sp)));
        services.AddSingleton<Nexus.Service.Rendering.DeckKeyRenderer>();
        services.AddSingleton<Nexus.Service.Gallery.GalleryLibrary>();
        services.AddSingleton<Nexus.Service.Gallery.GalleryResizeCache>();
        // Also consumed by /system/pick-path (SystemRoutes.cs), not just gallery.
        services.AddSingleton<Nexus.Service.Platform.IFileDialogPicker, Nexus.Service.Platform.FileDialogPicker>();
        return services;
    }

    /// <summary>
    /// Widget runtime services. Serving routes are wired in
    /// <see cref="Nexus.Service.Routes.AppRoutes.MapAppEndpoints"/>
    /// in Program.cs.
    /// </summary>
    public static IServiceCollection AddNexusWidgets(this IServiceCollection services)
    {
        services.AddSingleton<Nexus.Service.Widgets.AppRegistry>();
        services.AddSingleton(sp => Nexus.Service.Widgets.WidgetSettingsServiceWiring.Create(
            sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
            sp.GetRequiredService<Nexus.Service.Widgets.AppRegistry>(),
            sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>()));
        services.AddSingleton<Nexus.Service.Widgets.AppProxyService>();
        // Every widget fetch runs through this one: a followed redirect would
        // escape the proxy's host allowlist and carry the build credential off
        // our own API host, so the widget receives the 3xx instead.
        services.AddHttpClient(Nexus.Service.Widgets.AppProxyService.ClientName)
            .ConfigurePrimaryHttpMessageHandler(static () => Nexus.Service.Widgets.AppProxyService.CreateHandler());
#if OFFICIAL_BUILD || DEV_TOOLS
        services.AddSingleton<Nexus.Service.Store.StoreProvenanceStore>();
        services.AddSingleton<Nexus.Service.Widgets.AppInstaller>(sp => new Nexus.Service.Widgets.AppInstaller(
            sp.GetRequiredService<Nexus.Service.Widgets.AppRegistry>(),
            sp.GetRequiredService<OemInfo>(),
            sp.GetRequiredService<Nexus.Service.Telemetry.ITelemetry>(),
            provenance: sp.GetRequiredService<Nexus.Service.Store.StoreProvenanceStore>()));
        services.AddSingleton<Nexus.Service.Store.StoreInstaller>(sp => new Nexus.Service.Store.StoreInstaller(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("StoreInstall"),
            sp.GetRequiredService<Nexus.Service.Widgets.AppRegistry>(),
            sp.GetRequiredService<Nexus.Service.Telemetry.ITelemetry>(),
            sp.GetRequiredService<Nexus.Service.Store.StoreProvenanceStore>()));
#else
        services.AddSingleton<Nexus.Service.Widgets.AppInstaller>(sp => new Nexus.Service.Widgets.AppInstaller(
            sp.GetRequiredService<Nexus.Service.Widgets.AppRegistry>(),
            sp.GetRequiredService<OemInfo>(),
            sp.GetRequiredService<Nexus.Service.Telemetry.ITelemetry>(),
            provenance: null));
        services.AddSingleton<Nexus.Service.Store.StoreInstaller>(sp => new Nexus.Service.Store.StoreInstaller(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("StoreInstall"),
            sp.GetRequiredService<Nexus.Service.Widgets.AppRegistry>(),
            sp.GetRequiredService<Nexus.Service.Telemetry.ITelemetry>(),
            provenance: null));
#endif
        services.AddSingleton<Nexus.Service.Telemetry.AppUsageTracker>(sp => new Nexus.Service.Telemetry.AppUsageTracker(
            sp.GetRequiredService<Nexus.Service.Telemetry.ITelemetry>()));
        services.AddSingleton<Nexus.Service.Store.StoreCatalogProxy>(sp => new Nexus.Service.Store.StoreCatalogProxy(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("StoreCatalog")));
        services.AddSingleton<Nexus.Service.Store.StoreEntitlements>();
        services.AddSingleton<Nexus.Service.Store.HardwareAppCatalog>();
        services.AddHostedService<Nexus.Service.Store.HardwareAppInstaller>();
        services.AddHostedService<Nexus.Service.Store.StoreAppUpdater>();
        services.AddHostedService<Nexus.Service.Store.StoreRevocationWatcher>();
        services.AddSingleton<Nexus.Service.Widgets.AppCodeSessionService>();
        services.AddSingleton<Nexus.Service.Widgets.AppActionRegistry>(sp =>
        {
            var registry = new Nexus.Service.Widgets.AppActionRegistry();
            // First-party action modules. Each registers its own actions
            // by name; the manifest's capabilities.dispatch allowlist
            // gates per-widget access.
            Nexus.Service.Widgets.AppActions.DisplayActions.RegisterAll(registry);
            Nexus.Service.Widgets.AppActions.ScreentimeActions.RegisterAll(registry);
            Nexus.Service.Widgets.AppActions.MediaActions.RegisterAll(registry);
            Nexus.Service.Widgets.AppActions.CoolingActions.RegisterAll(registry);
            Nexus.Service.Widgets.AppActions.LightingActions.RegisterAll(registry);
            Nexus.Service.Widgets.AppActions.AppInstallActions.RegisterAll(registry);
            Nexus.Service.Widgets.AppActions.SystemSpecsActions.RegisterAll(registry);
            Nexus.Service.Widgets.AppActions.DeviceListActions.RegisterAll(registry);
            Nexus.Service.Widgets.AppActions.OpenUrlActions.RegisterAll(registry);
            return registry;
        });
#if WINDOWS
        // Logitech speaker acoustics (G560): G HUB's EQ, DTS surround and channel volumes
        // through Logitech's speaker effect, the subwoofer level over HID++.
        services.AddSingleton<Nexus.Service.Peripherals.LogitechAudio.WindowsLogitechSpeakerApo>();
        services.AddSingleton(sp =>
            new Nexus.Service.Peripherals.LogitechAudio.HidppSpeakerBass(sp.GetRequiredService<Nexus.Service.Peripherals.Hid.IHidEnumerator>()));
#endif
#if DEV_TOOLS
        services.AddSingleton(sp => new Nexus.Service.Dev.LogitechSpeakerSim(
#if WINDOWS
            sp.GetRequiredService<Nexus.Service.Peripherals.LogitechAudio.WindowsLogitechSpeakerApo>(),
            sp.GetRequiredService<Nexus.Service.Peripherals.LogitechAudio.HidppSpeakerBass>()));
#else
            null,
            null));
#endif
        services.AddSingleton<Nexus.Service.Peripherals.LogitechAudio.ILogitechSpeakerApo>(sp => sp.GetRequiredService<Nexus.Service.Dev.LogitechSpeakerSim>());
        services.AddSingleton<Nexus.Service.Peripherals.LogitechAudio.ILogitechSpeakerBass>(sp => sp.GetRequiredService<Nexus.Service.Dev.LogitechSpeakerSim>());
#elif WINDOWS
        services.AddSingleton<Nexus.Service.Peripherals.LogitechAudio.ILogitechSpeakerApo>(sp => sp.GetRequiredService<Nexus.Service.Peripherals.LogitechAudio.WindowsLogitechSpeakerApo>());
        services.AddSingleton<Nexus.Service.Peripherals.LogitechAudio.ILogitechSpeakerBass>(sp => sp.GetRequiredService<Nexus.Service.Peripherals.LogitechAudio.HidppSpeakerBass>());
#endif
#if WINDOWS || DEV_TOOLS
        services.AddSingleton<Nexus.Service.Peripherals.LogitechAudio.LogitechSpeakerService>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Peripherals.LogitechAudio.LogitechSpeakerService>());
#endif
        services.AddSingleton<Nexus.Service.Widgets.AppDispatchRateLimiter>();
        services.AddSingleton(sp => Nexus.Service.Widgets.AppDataStoreWiring.Create(
            sp.GetRequiredService<ProfileManager>(),
            sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>()));
        services.AddSingleton<Nexus.Service.Widgets.AppDataWriteRateLimiter>();

        // Generic external-tool manager (NEX-13): fetches + installs a device's
        // sidecar payload, routed to a per-target strategy. Hosted so its StopAsync
        // tears down every tracked tool on service shutdown.
        services.AddSingleton<Nexus.Service.Common.ExternalTools.IAdbDeviceRegistry,
            Nexus.Service.Common.ExternalTools.AdbDeviceRegistry>();
        services.AddSingleton<Nexus.Service.Common.ExternalTools.IToolInstallStrategy,
            Nexus.Service.Common.ExternalTools.HostExeInstallStrategy>();
        services.AddSingleton<Nexus.Service.Common.ExternalTools.IToolInstallStrategy,
            Nexus.Service.Common.ExternalTools.AndroidAdbInstallStrategy>();
        services.AddSingleton<Nexus.Service.Common.ExternalTools.ExternalToolManager>();
        services.AddHostedService(sp =>
            sp.GetRequiredService<Nexus.Service.Common.ExternalTools.ExternalToolManager>());
        // Fires only when a driver app's device gate goes off, so it is dormant while
        // no app declares a driver block.
        services.AddSingleton<Nexus.Service.Common.ExternalTools.IDriverGateStopHook, Nexus.Service.Peripherals.Aw5.Aw5PanelBlanker>();
        // Auto-launches each installed driver app's binary when its device is present
        // (runs at boot, pre-login). The path is open to any app declaring a driver
        // block; no shipped app does, and the AW5 that used to is driven natively below.
        services.AddSingleton(new Nexus.Service.Common.ExternalTools.DriverExePolicy(enabled: true));
        services.AddHostedService<Nexus.Service.Common.ExternalTools.DriverAutoLaunchWorker>();

        // Drives the AW5 pump displays. The vendor driver .exe it replaced is no longer
        // reachable: the app manifest carries no driver block for it.
        services.AddSingleton<Nexus.Service.Peripherals.Aw5.Aw5Hub>();
        services.AddSingleton<Nexus.Service.Peripherals.Aw5.Aw5SensorReader>();
        services.AddHostedService<Nexus.Service.Peripherals.Aw5.Aw5PanelWorker>();
        return services;
    }

    public static IServiceCollection AddNexusPanel(this IServiceCollection services, int servicePort)
    {
        // QSeriesPortWatcher keeps `adb reverse tcp:{servicePort}` alive
        // while a HYTE Q60 / Q80 USB display is attached. Without it,
        // every time Y70's adb-server restarts the panel's multiplex
        // WebSocket on the Q-series silently freezes. Windows and Linux only:
        // macOS has no native Q-series cooler stack and the panel path is
        // untested there.
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            services.AddSingleton<Nexus.Service.QSeries.QSeriesPortWatcher>(
                sp => new Nexus.Service.QSeries.QSeriesPortWatcher(
                    servicePort,
                    sp.GetRequiredService<Nexus.Service.Devices.Detection.HardwarePresence>(),
                    sp.GetRequiredService<Nexus.Service.Panel.PanelDeviceRegistry>(),
                    sp.GetRequiredService<Nexus.Service.Devices.DeviceControlGate>(),
                    sp.GetRequiredService<IConfigStore>(),
                    sp.GetRequiredService<Nexus.Service.Common.ExternalTools.IAdbDeviceRegistry>(),
                    sp.GetService<Nexus.Service.Panel.PanelTunnelMonitor>(),
                    sp.GetRequiredService<Nexus.Service.Devices.Firmware.FlashGate>()));
            services.AddHostedService(sp =>
                sp.GetRequiredService<Nexus.Service.QSeries.QSeriesPortWatcher>());
        }

        services.AddSingleton<Nexus.Service.Panel.UsbPhoneWatcher>(
            sp => new Nexus.Service.Panel.UsbPhoneWatcher(
                sp.GetRequiredService<Nexus.Service.Panel.PhoneTunnelPorts>(),
                sp.GetRequiredService<Nexus.Service.Devices.Detection.HardwarePresence>(),
                sp.GetRequiredService<IConfigStore>()));
        services.AddHostedService(sp =>
            sp.GetRequiredService<Nexus.Service.Panel.UsbPhoneWatcher>());

        services.AddSingleton<Nexus.Service.Panel.PanelKioskLauncher>();
        services.AddSingleton<Nexus.Service.Panel.PanelOverlayHostLauncher>();
        // IOverlayHost picks the right impl per OS. Mac spawns the Swift
        // sidecar nexus-overlay-helper (transparent NSWindow + WKWebView
        // per NSScreen, plus fullscreen panel kiosks). Windows spawns
        // nexus-overlay.exe (WinForms + WebView2). Linux widgets are a
        // no-op until an X11/Wayland surface is added; monitor-panel
        // kiosks run through LinuxPanelKioskHost instead.
#if MACOS
        Nexus.Service.Platform.Mac.MacOverlayHostLauncher.Configure(servicePort);
        services.AddSingleton<Nexus.Service.Panel.IOverlayHost, Nexus.Service.Platform.Mac.MacOverlayHostLauncher>();
#elif WINDOWS
        services.AddSingleton<Nexus.Service.Panel.IOverlayHost>(sp =>
            sp.GetRequiredService<Nexus.Service.Panel.PanelOverlayHostLauncher>());
#elif LINUX
        // The Y70 kiosk is the only overlay-host duty Linux has; it rides the
        // same Chromium kiosk host as promoted monitors.
        services.AddSingleton<Nexus.Service.Panel.IOverlayHost, Nexus.Service.Platform.Linux.LinuxOverlayHost>();
#else
        services.AddSingleton<Nexus.Service.Panel.IOverlayHost, Nexus.Service.Panel.NoopOverlayHost>();
#endif
#if LINUX
        Nexus.Service.Platform.Linux.LinuxPanelKioskHost.Configure(servicePort);
        services.AddSingleton<Nexus.Service.Platform.Linux.LinuxPanelKioskHost>();
        services.AddHostedService(sp => new Nexus.Service.Platform.Linux.LinuxY70DisplayWatcher(
            sp.GetRequiredService<Nexus.Service.Platform.Linux.LinuxPanelKioskHost>()));
        Nexus.Service.Platform.Linux.LinuxStreamRenderHost.Configure(servicePort);
        services.AddHostedService(sp => new Nexus.Service.Platform.Linux.LinuxStreamRenderHost(
            sp.GetRequiredService<Nexus.Service.Panel.Streams.StreamedPanelCoordinator>(),
            sp.GetRequiredService<Nexus.Service.Auth.TokenService>()));
#endif
        services.AddSingleton(sp =>
        {
            Action? wakeOverlay = null;
#if WINDOWS
            // Same wake OverlayHostBootstrap sends: the overlay refetches /overlay/state, which carries the identify.
            var helperRegistry = sp.GetService<Nexus.Service.Helper.HelperRegistry>();
            if (helperRegistry is not null)
            {
                wakeOverlay = () =>
                {
                    try { Nexus.Service.Helper.Domains.LifecycleCommands.NotifyOverlayPrefsChangedAsync(helperRegistry).ObserveFaults(); }
                    catch { }
                };
            }
#endif
            return new Nexus.Service.Panel.DisplayIdentifyService(
                sp.GetRequiredService<Nexus.Service.Panel.IOverlayHost>(), wakeOverlay, null,
                () => sp.GetService<Nexus.Service.Platform.Displays.DisplayTopologyService>()?.GetTopology().Displays.Select(d => d.Id));
        });
        services.AddHostedService(sp => new Nexus.Service.Panel.OverlaySupervisor(
            sp.GetRequiredService<Nexus.Service.Panel.IOverlayHost>(),
            sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
            () => sp.GetRequiredService<Nexus.Service.Peripherals.Hyte.Y70Display.Y70DisplayHeartbeatWorker>().Detected,
            () =>
            {
                var streams = sp.GetRequiredService<Nexus.Service.Panel.Streams.StreamedPanelCoordinator>();
                return streams.GetAssignments().Assignments.Count > 0 || streams.MonitorProjectedPanelId() is not null;
            },
            () => sp.GetRequiredService<Nexus.Service.Panel.DisplayIdentifyService>().IsActive,
            settings => sp.GetRequiredService<Nexus.Service.Panel.DesktopWidgetsMigration>().HostCanAdvance(settings),
            sp.GetRequiredService<Nexus.Service.Profiles.Sessions.IActiveSessionUserSource>(),
            sp.GetRequiredService<Nexus.Service.PerfOverlay.PerfOverlayEditing>()));
        services.AddSingleton<Nexus.Service.PerfOverlay.PerfOverlayEditing>();
        services.AddSingleton(sp => new Nexus.Service.PerfOverlay.PerfOverlayFeed(
            sp.GetRequiredService<Nexus.Service.Sensors.ISensorProvider>(),
            sp.GetRequiredService<Nexus.Service.Fps.IFpsProvider>(),
            sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
            sp.GetService<Nexus.Service.Activity.IFocusDetailsProvider>(),
            sp.GetService<Nexus.Service.Games.GameCatalog>(),
            sp.GetRequiredService<Nexus.Service.PerfOverlay.PerfOverlayEditing>()));
        services.AddSingleton<Nexus.Service.Panel.PanelPhonePairingService>();

        // Registered on every OS so GET /sentry can answer supported:false where
        // no lock input watch is wired (Linux). Hosted so it is built at startup
        // and a persisted armed state resumes.
        services.AddSingleton(sp => new Nexus.Service.Sentry.SentryCoordinator(
            sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
            sp.GetRequiredService<Nexus.Service.Panel.PanelPhonePairingService>(),
            sp.GetRequiredService<Nexus.Service.Cloud.ICloudApiClient>(),
            sp.GetRequiredService<Nexus.Service.Platform.Power.ISystemPowerProvider>(),
            sp.GetService<Nexus.Service.Lighting.SessionLockListener>()));
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Sentry.SentryCoordinator>());
        services.AddSingleton<Nexus.Service.Panel.PanelDeviceRegistry>();
        services.AddSingleton<Nexus.Service.Panel.PanelAutoPromotion>();
        services.AddSingleton<Nexus.Service.Panel.OverlayMonitorMap>();
        services.AddSingleton(sp => new Nexus.Service.Panel.DesktopWidgetsMigration(
            sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
            sp.GetRequiredService<Nexus.Service.Panel.OverlayMonitorMap>(),
            sp.GetRequiredService<Nexus.Service.Platform.Displays.DisplayTopologyService>(),
            sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>(),
            sp.GetService<Nexus.Service.Persistence.ProfileManager>()));

        // Corsair Xeneon Edge auto-orientation + native settings: reads the
        // panel's hardware orientation sensor over vendor HID and applies the
        // matching OS display rotation (Windows and macOS). Cross-platform HID
        // read like the Keeb workers; the apply side on Linux is
        // LinuxDisplayOrientationProvider (KDE only). Registered as a plain singleton
        // (in addition to IHostedService below) so the /displays/{id}/xeneon-
        // settings routes can resolve it directly to reach
        // ReadSettingsAsync/SetControlAsync - it is the single owner of the
        // HID handle those calls must serialize through.
        services.AddSingleton<Nexus.Service.Peripherals.Corsair.XeneonEdge.XeneonEdgeOrientationWorker>();
        services.AddHostedService(sp =>
            sp.GetRequiredService<Nexus.Service.Peripherals.Corsair.XeneonEdge.XeneonEdgeOrientationWorker>());

        // Streamed panels: panels rendered off-screen by the overlay's stream
        // engine and piped as H.264 to USB display devices through swappable
        // IStreamedPanelTransport implementations. The D213 reference device
        // is DEV_TOOLS-only (final hardware undefined; a release must never
        // claim a consumer gadget whose adb serial happens to match) and
        // Windows-only (the render engine needs WGC/MF in the session-1
        // overlay). The coordinator idles when no discovery is registered.
        services.AddSingleton<Nexus.Service.Panel.Streams.StreamedPanelStore>();
        services.AddSingleton(sp => new Nexus.Service.Panel.Streams.FanLcdPanelRotation(
            sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
            sp.GetRequiredService<Nexus.Service.Panel.Streams.StreamedPanelStore>(),
            sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>()));
        services.AddSingleton<Nexus.Service.Panel.Streams.IFirmwareRotationSource>(
            sp => sp.GetRequiredService<Nexus.Service.Panel.Streams.FanLcdPanelRotation>());
#if DEV_TOOLS
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<Nexus.Service.Panel.Streams.IStreamedPanelDiscovery>(sp =>
                new Nexus.Service.Panel.Streams.D213PanelDiscovery(
                    sp.GetRequiredService<Nexus.Service.Panel.Streams.StreamedPanelStore>()));
        }
#endif
#if WINDOWS || LINUX
        // The Kraken LCD rides a bulk pipe (WinUSB on Windows, usbfs on Linux), so macOS has
        // no panel, but unlike the D213 bench board it is a shipping device and is not dev-tools gated.
        services.AddSingleton<Nexus.Service.Panel.Streams.IStreamedPanelDiscovery>(sp =>
            new Nexus.Service.Panel.Streams.KrakenPanelDiscovery(
                sp.GetRequiredService<Nexus.Service.Peripherals.Nzxt.KrakenHub>()));
#endif
#if WINDOWS || LINUX
        // The Apex Pro TKL OLED is plain HID, but macOS has no streamed-panel renderer, so it is a Windows and Linux panel. Its
        // lock hand-back reads the same LcdLockState the cooler LCDs do.
        services.AddSingleton<Nexus.Service.Panel.Streams.IStreamedPanelDiscovery>(sp =>
            new Nexus.Service.Panel.Streams.ApexOledPanelDiscovery(
                sp.GetRequiredService<Nexus.Service.Peripherals.Hid.IHidEnumerator>(),
                sp.GetService<Nexus.Service.Devices.Detection.HardwarePresence>(),
                sp.GetService<Nexus.Service.Lighting.LcdLockState>()));
        services.AddSingleton<IDeviceHandler, Nexus.Service.Devices.Handlers.ApexOledHandler>();
#endif
        services.AddSingleton<Nexus.Service.Panel.Streams.StreamedPanelCoordinator>(sp =>
        {
            Action? notifyOverlay = null;
#if WINDOWS
            // Same push nudge OverlayHostBootstrap uses: the overlay refetches
            // prefs AND stream assignments on it, so no new IPC message exists.
            var helperRegistry = sp.GetService<Nexus.Service.Helper.HelperRegistry>();
            if (helperRegistry is not null)
            {
                notifyOverlay = () =>
                {
                    try { Nexus.Service.Helper.Domains.LifecycleCommands.NotifyOverlayPrefsChangedAsync(helperRegistry).ObserveFaults(); }
                    catch { }
                };
            }
#endif
            var sockets = sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>();
            var configStore = sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>();
            var coordinator = new Nexus.Service.Panel.Streams.StreamedPanelCoordinator(
                sp.GetServices<Nexus.Service.Panel.Streams.IStreamedPanelDiscovery>(),
                sp.GetRequiredService<Nexus.Service.Panel.Streams.StreamedPanelStore>(),
                sp.GetRequiredService<Nexus.Service.Panel.PanelDeviceRegistry>(),
                sp.GetRequiredService<Nexus.Service.Devices.DeviceControlGate>(),
                notifyOverlay,
                notifyPanelChanged: id => Nexus.Service.Sockets.PanelTopics.BroadcastPanelDevice(sockets, id),
                lockState: sp.GetService<Nexus.Service.Lighting.LcdLockState>(),
                removePanel: sp.GetRequiredService<Nexus.Service.Panel.PanelDeviceRemover>().Remove,
                isCustomized: sp.GetRequiredService<Nexus.Service.Panel.PanelDeviceRemover>().IsCustomized);
            coordinator.ScheduleFollow = sp.GetService<Nexus.Service.Lighting.ScheduleFollow.ScheduleFollowState>();
            return coordinator;
        });
        services.AddHostedService(sp =>
            sp.GetRequiredService<Nexus.Service.Panel.Streams.StreamedPanelCoordinator>());

        // Cloud-relay transport: holds one outbound relay socket per paired
        // phone session when the user has opted in (RemoteControl + Relay). It
        // bridges relayed, end-to-end-encrypted frames into the same
        // MultiplexHub the LAN /ws path uses, so the killswitch already applies.
        // Event-driven off IConfigStore.OnChanged; no poll loop.
        // REST-over-relay tunnel dispatcher: runs a tunneled request through the
        // service's OWN endpoint pipeline, authorized as the relay session. The
        // pipeline is captured + primed in Program.cs after the app is built.
        services.AddSingleton<Nexus.Service.Relay.RelayHttpDispatcher>();
        services.AddSingleton<Nexus.Service.Relay.RelayConnectionService>();
        // The singleton stays registered for the panel/ws/rtc routes; not starting it leaves
        // _started false, so Reconcile no-ops - the relay-disabled shape. LAN pairing is unaffected.
        if (Nexus.Service.Common.ClientCredential.IsOfficial)
        {
            services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Relay.RelayConnectionService>());
        }

        // WebRTC DataChannel direct P2P transport: STUN-only fallback-free path
        // that rides the SAME sealed framing as the relay, over data channels
        // instead of a relay WebSocket. Endpoint-driven singleton, not a hosted
        // service - see RtcSessionManager's class doc.
        services.AddSingleton<Nexus.Service.Rtc.RtcSessionManager>();
        return services;
    }

    public static IServiceCollection AddNexusLinuxDBus(this IServiceCollection services)
    {
#if LINUX
        services.AddSingleton<Nexus.Service.Platform.Linux.DBus.DBusConnection>();
        services.AddHostedService<Nexus.Service.Platform.Linux.LinuxTrayService>();
        // Singleton so the key-press gate can subscribe to Suspending.
        services.AddSingleton<Nexus.Service.Platform.Linux.LinuxResumeListener>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Platform.Linux.LinuxResumeListener>());
        services.AddHostedService<Nexus.Service.Platform.Linux.LinuxIdleDimWatch>();
#endif
        return services;
    }

    /// <summary>
    /// OTA self-update engine. Cross-platform compile; install handoff is
    /// Windows-only and is gated internally by platform checks.
    /// </summary>
    public static IServiceCollection AddNexusUpdate(this IServiceCollection services)
    {
        services.AddSingleton<IUpdateSource>(sp =>
            new GitHubReleaseProvider(sp.GetRequiredService<IHttpClientFactory>()));
        services.AddSingleton<UpdateDownloader>();
        // UpdateService is both a singleton (for route access) and a hosted
        // service (for the background poll loop). The same instance is reused.
        services.AddSingleton<UpdateService>();
        services.AddHostedService(sp => sp.GetRequiredService<UpdateService>());
        return services;
    }

    /// <summary>
    /// Cloud accounts: token-holder client, profile sync, and device
    /// reporting. Zero cost when logged out - CloudProfileSyncService and
    /// CloudDeviceReporter both idle until CloudAccountService reports an
    /// active account.
    /// </summary>
    public static IServiceCollection AddNexusCloud(this IServiceCollection services)
    {
        // Routes stay mapped either way; the stand-in reports Offline instead of dialing api.hellonexus.com.
        if (Nexus.Service.Common.ClientCredential.IsOfficial)
        {
            services.AddSingleton<Nexus.Service.Cloud.ICloudApiClient, Nexus.Service.Cloud.CloudApiClient>();
        }
        else
        {
            services.AddSingleton<Nexus.Service.Cloud.ICloudApiClient, Nexus.Service.Cloud.OfflineCloudApiClient>();
        }
        services.AddSingleton<Nexus.Service.Cloud.CloudAccountService>();
        services.AddSingleton<Nexus.Service.Persistence.MachineCaseStore>();
        services.AddSingleton<Nexus.Service.Persistence.SystemPreviewStore>();
        services.AddSingleton<Nexus.Service.Cloud.SystemCaseService>(sp =>
        {
            var cases = new Nexus.Service.Cloud.SystemCaseService(
                sp.GetRequiredService<Nexus.Service.Persistence.MachineCaseStore>(),
                sp.GetRequiredService<Nexus.Service.Cloud.CloudAccountService>(),
                sp.GetRequiredService<Nexus.Service.Cloud.ICloudApiClient>());
            var hub = sp.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>();
            cases.Changed += id => Nexus.Service.Sockets.PanelTopics.BroadcastSystemCase(hub, id);
            return cases;
        });
        services.AddSingleton<Nexus.Service.Peripherals.Y70.Y70CaseAssigner>();
        services.AddSingleton<Nexus.Service.Cloud.CloudProfileSyncService>();
        services.AddSingleton<Nexus.Service.Cloud.CloudProfileLibraryService>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Cloud.CloudProfileSyncService>());
        services.AddSingleton<Nexus.Service.Cloud.CloudDeviceReporter>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Cloud.CloudDeviceReporter>());
        return services;
    }

    /// <summary>
    /// Windows user-session helper IPC. The named-pipe server, registry, and
    /// typed command client. Other platforms run their providers natively in
    /// the user-context daemon, so no helper subsystem is registered.
    /// </summary>
    public static IServiceCollection AddNexusHelper(this IServiceCollection services)
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<Nexus.Service.Helper.HelperRegistry>();
            services.AddSingleton<Nexus.Service.Helper.HelperPipeServer>();
            services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Helper.HelperPipeServer>());
        }
#endif
        return services;
    }

    /// <summary>
    /// AI Integration: the read-only telemetry/history and cooling/lighting/profile
    /// write MCP tools, the consent-gated registry that dispatches them, the
    /// binary-file-backed audit event log + sink, and McpServerHost - the
    /// MCP listener (loopback unless AllowRemote), off by default (AiIntegrationSettings
    /// .Enabled). Depends on IConfigStore (AddNexusCore), ISensorProvider
    /// (AddNexusSensors), IFanControlProvider / ICurveProvider (AddNexusCooling),
    /// ILightingProvider / LightingEngine (AddNexusLighting), ProfileManager
    /// (AddNexusLifecycle), MultiplexHub (AddNexusCore), and IMetricsHistoryStore /
    /// IAppUsageHistoryStore (AddNexusMonitoringHistory) already being registered -
    /// the history/app-usage read tools serve straight from that always-on store,
    /// there is no AI-specific sample collection. IAiEventLog falls back to a
    /// no-op log if the file can't open, the same pattern as IMetricsHistoryStore
    /// in AddNexusMonitoringHistory.
    /// </summary>
    public static IServiceCollection AddNexusMcp(this IServiceCollection services)
    {
        services.AddSingleton<Nexus.Service.Mcp.History.IAiEventLog>(_ =>
        {
            try
            {
                return new Nexus.Service.Mcp.History.Binary.BinaryAiEventLog(
                    System.IO.Path.Combine(NexusDataPaths.DatabaseDir(), "ai-history"));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[ai-event-log] binary log unavailable, event audit disabled: {ex.Message}");
                return new Nexus.Service.Mcp.History.UnavailableAiEventLog();
            }
        });
        services.AddSingleton<Nexus.Service.Mcp.History.MonitoringSensorHistoryReader>();

        services.AddSingleton<Nexus.Service.Mcp.IMcpAuditSink, Nexus.Service.Mcp.History.AiEventAuditSink>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.GetSystemOverviewTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.GetSensorsTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.GetCoolingStateTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.GetLightingStateTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.ApplyCoolingPresetTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.SetGlobalFanSpeedTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.SetFanCurveTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.ApplyLightingScenarioTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.SetStaticColorTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.SetBrightnessTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.StopLightingTool>();
        services.AddSingleton<Nexus.Service.Mcp.DeviceSettings.IDeviceSettingsAdapter, Nexus.Service.Mcp.DeviceSettings.KeebFirmwareLightingAdapter>();
        services.AddSingleton<Nexus.Service.Mcp.DeviceSettings.IDeviceSettingsAdapter, Nexus.Service.Mcp.DeviceSettings.LightingDeviceBrightnessAdapter>();
        services.AddSingleton<Nexus.Service.Mcp.DeviceSettings.IDeviceSettingsAdapter>(sp =>
            new Nexus.Service.Mcp.DeviceSettings.TryxPanoramaSettingsAdapter(
                new Nexus.Service.Mcp.DeviceSettings.TryxHubSettingsPort(
                    sp.GetRequiredService<Nexus.Service.Peripherals.Tryx.Panorama.TryxPanoramaHub>(),
                    sp.GetRequiredService<IConfigStore>(),
                    sp.GetRequiredService<DeviceControlGate>())));
        services.AddSingleton<Nexus.Service.Mcp.DeviceSettings.IDeviceSettingsAdapter>(sp =>
            new Nexus.Service.Mcp.DeviceSettings.QSeriesCoolerSettingsAdapter(
                new Nexus.Service.Mcp.DeviceSettings.QSeriesHubSettingsPort(
                    sp.GetRequiredService<Nexus.Service.Peripherals.Hyte.QSeriesCooler.QSeriesCoolerHub>(),
                    sp.GetRequiredService<IConfigStore>())));
        services.AddSingleton<Nexus.Service.Mcp.DeviceSettings.IDeviceSettingsAdapter>(sp =>
            new Nexus.Service.Mcp.DeviceSettings.CnvsSettingsAdapter(
                sp.GetRequiredService<IDeviceProvider>(),
                () => sp.GetRequiredService<DeviceManager>().GetAll()
                    .Exists(d => d.Id == Nexus.Service.Mcp.DeviceSettings.CnvsSettingsAdapter.DeviceId && d.Connected)));
        services.AddSingleton<Nexus.Service.Mcp.DeviceSettings.IDeviceSettingsAdapter>(sp =>
            new Nexus.Service.Mcp.DeviceSettings.LogitechSpeakerSettingsAdapter(
                () => sp.GetService<Nexus.Service.Peripherals.LogitechAudio.LogitechSpeakerService>()));
        // Last: its ownership check reads the display helper, the slowest of the families.
        services.AddSingleton<Nexus.Service.Mcp.DeviceSettings.IDeviceSettingsAdapter, Nexus.Service.Mcp.DeviceSettings.DisplayBrightnessAdapter>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.ListDeviceSettingsTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.SetDeviceSettingTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.ListProfilesTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.ApplyProfileTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.QuerySensorHistoryTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.GetHistorySummaryTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.QueryEventsTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.GetTopAppsTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.QueryAppHistoryTool>();
        // Diagnostics read tools
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.GetHealthTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.GetStorageHealthTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.GetGpuHealthTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.GetSystemSpecsTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.GetConflictsTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.GetUpdateStatusTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.GetMemoryInfoTool>();

        // History and action tools
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.GetIncidentsTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.GetTemperatureHistoryTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.GetGameSessionsTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.GetScreenTimeTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.GetProcessInfoTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.AddMonitoringEventTool>();
        services.AddSingleton<Nexus.Service.Mcp.IMcpTool, Nexus.Service.Mcp.Tools.CalibrateFansTool>();

        services.AddSingleton<Nexus.Service.Mcp.McpToolRegistry>();
        services.AddSingleton<Nexus.Service.Mcp.McpServerHost>();
        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Mcp.McpServerHost>());
        return services;
    }

    /// <summary>Local AI assistant: managed Ollama runtime + the agentic query
    /// loop over the MCP tool registry. Depends on AddNexusMcp having already
    /// registered McpToolRegistry.</summary>
    public static IServiceCollection AddNexusAssistant(this IServiceCollection services)
    {
        services.AddSingleton<OllamaRuntimeManager>(sp =>
        {
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient("OllamaRuntime");
            // The runtime archive is hundreds of MB and a model pull can be
            // several GB; the default 100s HttpClient timeout would abort
            // both mid-transfer (see UpdateDownloader's identical override).
            http.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
            var store = sp.GetRequiredService<IConfigStore>();
            var hub = sp.GetRequiredService<MultiplexHub>();
            return new OllamaRuntimeManager(http, store, hub);
        });
        services.AddHostedService(sp => sp.GetRequiredService<OllamaRuntimeManager>());
        services.AddSingleton<LocalAssistant>();
        return services;
    }

#if OFFICIAL_BUILD || DEV_TOOLS
    /// <summary>
    /// Registers the Nexus Assist host (Phase 1 view-only).
    /// Compiled only into official builds (with ClientCredential) or DEV_TOOLS builds (PLAN.md Section 7.3).
    /// Without a build credential every route answers 404; without an approved app nothing reaches the network.
    /// </summary>
    public static IServiceCollection AddNexusAssist(this IServiceCollection services)
    {
#if !DEV_TOOLS
        if (!Nexus.Service.Common.ClientCredential.IsOfficial)
            return services;
#endif

#if DEV_TOOLS
        var devHarness = Nexus.Service.Assist.Dev.AssistDevHarness.LoadFromEnvironment();
        services.AddSingleton(devHarness);
#endif

        services.AddSingleton(new Nexus.Service.Assist.Session.AssistBuildCredential(
#if DEV_TOOLS
            devHarness.RelayBuildCredentialOverride ??
#endif
            Nexus.Service.Common.ClientCredential.Token));

        services.AddSingleton<Nexus.Service.Assist.Session.IAssistClock>(
            Nexus.Service.Assist.Session.SystemAssistClock.Instance);

        services.AddSingleton<Nexus.Service.Assist.Identity.IDeviceIdentityKeyProvider>(_ =>
            Nexus.Service.Assist.Identity.DeviceIdentityKeyProviderFactory.CreateDefault());

        services.AddSingleton<Nexus.Service.Assist.Enrollment.ISmbiosProofChecker>(sp =>
        {
            var oemInfo = sp.GetRequiredService<OemInfo>();
#if DEV_TOOLS
            if (!string.IsNullOrEmpty(devHarness.SmbiosManufacturerOverride))
            {
                return new Nexus.Service.Assist.Enrollment.SmbiosProofChecker(
                    () => (devHarness.SmbiosManufacturerOverride, devHarness.SmbiosModelOverride ?? oemInfo.Model));
            }
#endif
            return new Nexus.Service.Assist.Enrollment.SmbiosProofChecker(oemInfo);
        });

        services.AddSingleton<Nexus.Service.Assist.Session.IAssistApiClient>(sp =>
        {
#if DEV_TOOLS
            var apiBase = devHarness.ApiBaseUrl;
#else
            var apiBase = Nexus.Service.Cloud.CloudApiEndpoint.DefaultBaseUrl;
#endif
            return new Nexus.Service.Assist.Session.HttpAssistApiClient(
                apiBase,
                buildCredential: sp.GetRequiredService<Nexus.Service.Assist.Session.AssistBuildCredential>().Value);
        });

        services.AddSingleton<Nexus.Service.Assist.Session.ISupportRelayTransport>(_ =>
            new Nexus.Service.Assist.Session.WebSocketSupportRelayTransport());

        services.AddSingleton<Nexus.Service.Assist.Session.AssistBrandLookup>();

        services.AddSingleton<Nexus.Service.Assist.Enrollment.MarketplaceAppEligibilityChecker>(sp =>
            new Nexus.Service.Assist.Enrollment.MarketplaceAppEligibilityChecker(
                sp.GetRequiredService<Nexus.Service.Widgets.AppRegistry>(),
                sp.GetRequiredService<Nexus.Service.Store.StoreProvenanceStore>()));

        services.AddSingleton<Nexus.Service.Assist.Session.IAppEligibilityChecker>(sp =>
        {
            var marketplace = sp.GetRequiredService<Nexus.Service.Assist.Enrollment.MarketplaceAppEligibilityChecker>();
#if DEV_TOOLS
            return new Nexus.Service.Assist.Dev.DevAppEligibilityChecker(
                marketplace,
                devHarness.EligibleAppIdOverride);
#else
            return marketplace;
#endif
        });

#if WINDOWS
        services.AddSingleton<Nexus.Service.Assist.Session.WindowsSessionEnvironmentMonitor>(sp =>
            new Nexus.Service.Assist.Session.WindowsSessionEnvironmentMonitor(
                sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(),
                sp.GetService<Nexus.Service.Update.UpdateService>()));
        services.AddSingleton<Nexus.Service.Assist.Session.ISessionEnvironmentMonitor>(sp =>
            sp.GetRequiredService<Nexus.Service.Assist.Session.WindowsSessionEnvironmentMonitor>());
#else
        services.AddSingleton<Nexus.Service.Assist.Session.PosixSessionEnvironmentMonitor>(sp =>
        {
#if MACOS
            Func<bool?>? isLocked = Nexus.Service.Platform.Mac.MacSessionLock.IsLocked;
            const bool pollWake = true;
#else
            Func<bool?>? isLocked = null;
            const bool pollWake = false;
#endif
            var monitor = new Nexus.Service.Assist.Session.PosixSessionEnvironmentMonitor(
                sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(),
                sp.GetService<Nexus.Service.Update.UpdateService>(),
                isLocked: isLocked,
                pollWake: pollWake);
#if LINUX
            if (sp.GetService<Nexus.Service.Platform.Linux.LinuxResumeListener>() is { } resume)
            {
                resume.Suspending += monitor.OnSuspending;
            }
#endif
            return monitor;
        });
        services.AddSingleton<Nexus.Service.Assist.Session.ISessionEnvironmentMonitor>(sp =>
            sp.GetRequiredService<Nexus.Service.Assist.Session.PosixSessionEnvironmentMonitor>());
#endif
        services.AddSingleton<Nexus.Service.Assist.Session.ISupportHostUiSink>(
            Nexus.Service.Assist.Session.NullSupportHostUiSink.Instance);
        services.AddSingleton<Nexus.Service.Assist.Session.InAppApprovalService>();
        services.AddSingleton<Nexus.Service.Assist.Session.IApprovalService>(sp =>
            sp.GetRequiredService<Nexus.Service.Assist.Session.InAppApprovalService>());

        services.AddSingleton<Nexus.Service.Assist.Session.AssistSessionCoordinator>(sp =>
        {
            var serviceVersion = BuildInfo.Version.TrimStart('v', 'V');
#if DEV_TOOLS
            var webCommitOverridden = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Nexus.Service.Assist.Dev.AssistDevHarness.EnvWebCommit));
            var webCommit = Nexus.Service.Assist.Session.WebBuildInfo.ResolveWebCommit(
                sp.GetService<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>()?.WebRootPath,
                webCommitOverridden ? static _ => { } : null);
            if (webCommitOverridden)
                webCommit = devHarness.WebCommit;
#else
            var webCommit = Nexus.Service.Assist.Session.WebBuildInfo.ResolveWebCommit(
                sp.GetService<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>()?.WebRootPath);
#endif
            var options = new Nexus.Service.Assist.Session.AssistCoordinatorOptions(
                ServiceVersion: string.IsNullOrWhiteSpace(serviceVersion) ? "0.0.0" : serviceVersion,
                WebCommit: webCommit,
                RelayBuildCredential: sp.GetRequiredService<Nexus.Service.Assist.Session.AssistBuildCredential>().Value);

            var coordinator = new Nexus.Service.Assist.Session.AssistSessionCoordinator(
                deviceKeyProvider: sp.GetRequiredService<Nexus.Service.Assist.Identity.IDeviceIdentityKeyProvider>(),
                smbiosProofChecker: sp.GetRequiredService<Nexus.Service.Assist.Enrollment.ISmbiosProofChecker>(),
                apiClient: sp.GetRequiredService<Nexus.Service.Assist.Session.IAssistApiClient>(),
                relayTransport: sp.GetRequiredService<Nexus.Service.Assist.Session.ISupportRelayTransport>(),
                authSessionManager: sp.GetRequiredService<SupportSessionManager>(),
                options: options,
                multiplexHub: sp.GetRequiredService<MultiplexHub>(),
                uiSink: sp.GetRequiredService<Nexus.Service.Assist.Session.ISupportHostUiSink>(),
                approval: sp.GetRequiredService<Nexus.Service.Assist.Session.IApprovalService>(),
                environmentMonitor: sp.GetRequiredService<Nexus.Service.Assist.Session.ISessionEnvironmentMonitor>(),
                appEligibility: sp.GetRequiredService<Nexus.Service.Assist.Session.IAppEligibilityChecker>(),
                clock: sp.GetRequiredService<Nexus.Service.Assist.Session.IAssistClock>(),
                history: new Nexus.Service.Assist.Session.AssistSessionHistory());

            var provenance = sp.GetRequiredService<Nexus.Service.Store.StoreProvenanceStore>();
            coordinator.AttachProvenanceStore(provenance);
#if WINDOWS
            sp.GetRequiredService<Nexus.Service.Assist.Session.WindowsSessionEnvironmentMonitor>().AttachCoordinator(coordinator);
#else
            sp.GetRequiredService<Nexus.Service.Assist.Session.PosixSessionEnvironmentMonitor>().AttachCoordinator(coordinator);
#endif

            return coordinator;
        });

        services.AddHostedService(sp => sp.GetRequiredService<Nexus.Service.Assist.Session.AssistSessionCoordinator>());

        return services;
    }
#endif

    private static Nexus.Service.Peripherals.FanLcd.FanLcdStreamingWorker NewFanLcdStreamingWorker(
        IServiceProvider sp, Nexus.Service.Peripherals.FanLcd.IFanLcdScreens screens) =>
        new(screens,
            sp.GetRequiredService<Nexus.Service.Peripherals.LianLiWireless.Slv3LcdMediaLibrary>(),
            sp.GetRequiredService<Nexus.Service.Peripherals.LianLiWireless.Slv3LcdSensorReader>(),
            sp.GetRequiredService<Nexus.Service.Persistence.IConfigStore>(),
            sp.GetRequiredService<Nexus.Service.Devices.DeviceControlGate>());

    /// <summary>How this host reads Num Lock for deck keys: the Windows user-session helper (the service's Session 0 has no keyboard state of its own), the keyboard LEDs on Linux, none on macOS, which has no Num Lock.</summary>
    private static Func<CancellationToken, Task<bool?>>? NumLockReader(IServiceProvider sp)
    {
#if WINDOWS
        return new Nexus.Service.Helper.Domains.HelperNumLockReader(sp.GetService<Nexus.Service.Helper.HelperRegistry>()).ReadAsync;
#elif LINUX
        return _ => Task.FromResult(Nexus.Service.Deck.NumLockState.ReadLinuxLeds());
#else
        return null;
#endif
    }
}
