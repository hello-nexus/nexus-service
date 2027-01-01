using System;
using System.Collections.Generic;
using Nexus.Service.Activity;
using Nexus.Service.Cooling;
using Nexus.Service.DependencyInjection;
using Nexus.Service.Devices;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting;
using Nexus.Service.Persistence;
using Nexus.Service.Sensors;
using Nexus.Service.Sockets;
using Microsoft.Extensions.DependencyInjection;
using System.Linq;
using Xunit;

namespace Nexus.Service.Tests.DependencyInjection;

/// <summary>
/// Smoke tests for the per-domain DI extension methods that replaced the
/// 400-line block in Program.cs. We don't boot the full WebApplication here;
/// we just verify that every interface the extensions promise to register
/// resolves to a non-null implementation. If a typo or rename drops a
/// registration, this fires before the runtime has to.
/// </summary>
public class NexusServiceCollectionExtensionsTests
{
    internal static IServiceProvider Build(Nexus.Service.Devices.Detection.IUsbEnumerator? usb = null)
    {
        var services = new ServiceCollection();
        services
            .AddNexusCore()
            .AddNexusSensors()
            .AddNexusCooling()
            .AddNexusBenchmarks()
            .AddNexusLighting()
            .AddNexusDevices()
            .AddNexusPeripherals()
            .AddNexusActivity()
            .AddNexusNetwork()
            .AddNexusLifecycle()
            .AddNexusWeather()
            .AddNexusPanel(servicePort: 9400)
            .AddNexusLinuxDBus()
            // Registers HelperRegistry, which the Windows providers
            // (WindowsScreenTimeProvider, HelperMonitorEnumeratorProxy) depend on.
            // Program.cs registers it too; without it the graph is incomplete on Windows.
            .AddNexusHelper();
        services.AddLogging();
        services.AddHttpClient();
        if (usb is not null)
        {
            services.AddSingleton(usb);
        }
        return services.BuildServiceProvider();
    }

    [Fact]
    public async System.Threading.Tasks.Task Deck_executor_and_device_settings_resolve_with_the_real_adapter_graph()
    {
        // The executor's device setting key takes its adapters from the registrations AddNexusMcp makes,
        // which Build() leaves out, so a rename or a missing dependency there would only show in the full host.
        var services = new ServiceCollection();
        services
            .AddNexusCore().AddNexusSensors().AddNexusCooling().AddNexusBenchmarks().AddNexusLighting()
            .AddNexusDevices().AddNexusPeripherals().AddNexusActivity().AddNexusNetwork().AddNexusLifecycle()
            .AddNexusWeather().AddNexusPanel(servicePort: 9400).AddNexusLinuxDBus().AddNexusHelper().AddNexusMcp();
        services.AddLogging();
        services.AddHttpClient();
        await using var sp = services.BuildServiceProvider();

        var adapters = sp.GetServices<Nexus.Service.Mcp.DeviceSettings.IDeviceSettingsAdapter>().Select(x => x.Family).OrderBy(x => x).ToList();
        Assert.Equal(new[] { "cnvs", "display", "keeb", "lighting-device", "logitech-speaker", "qseries", "tryx" }, adapters);
        Assert.NotNull(sp.GetRequiredService<Nexus.Service.Deck.IDeckActionExecutor>());
        Assert.NotNull(sp.GetRequiredService<Nexus.Service.Mcp.DeviceSettings.DeviceSettingsService>());
    }

    [Fact]
    public void Core_resolves_token_and_config_store()
    {
        var sp = Build();
        Assert.NotNull(sp);
        Assert.NotNull(sp.GetRequiredService<Nexus.Service.Auth.TokenService>());
        Assert.NotNull(sp.GetRequiredService<IConfigStore>());
    }

    [Fact]
    public void Sensors_resolves_a_sensor_provider()
    {
        var sp = Build();
        Assert.NotNull(sp!.GetRequiredService<ISensorProvider>());
    }

    [Fact]
    public void Cooling_resolves_fan_control_and_curve_engine()
    {
        var sp = Build();
        Assert.NotNull(sp.GetRequiredService<CommanderCoreCoolingProvider>());
        Assert.NotNull(sp!.GetRequiredService<IFanControlProvider>());
        Assert.NotNull(sp.GetRequiredService<ICoolingProvider>());
        Assert.NotNull(sp.GetRequiredService<ICurveProvider>());
        Assert.NotNull(sp.GetRequiredService<CurveEngine>());
    }

    [Fact]
    public void Lighting_resolves_engine_and_provider()
    {
        var sp = Build();
        Assert.NotNull(sp!.GetRequiredService<Nexus.Service.Lighting.Engine.LightingEngine>());
        Assert.NotNull(sp.GetRequiredService<ILightingProvider>());
        // Constructs the CompositeLightingDeviceProvider and every backing provider
        // (OpenRGB/stub, NP50, MiniHub, CNVS, Q-series) - guards the composite ctor
        // arg order and that each provider's dependency graph resolves.
        Assert.NotNull(sp.GetRequiredService<Nexus.Service.Devices.ILightingDeviceProvider>());
    }

    /// <summary>
    /// The Stream Deck action executor is registered by an explicit factory
    /// (RgbBridge resolves optionally), so nothing else in the graph would
    /// catch a stale argument list - resolving it here does.
    /// </summary>
    [Fact]
    public void Peripherals_resolves_the_deck_action_executor()
    {
        var sp = Build();
        Assert.NotNull(sp!.GetRequiredService<Nexus.Service.Deck.DeckActionExecutor>());
        Assert.NotNull(sp.GetRequiredService<Nexus.Service.Deck.IDeckActionExecutor>());
    }

    [Fact]
    public void Devices_resolves_manager_and_handlers()
    {
        var sp = Build();
        Assert.NotNull(sp!.GetRequiredService<DeviceManager>());
        var handlers = sp.GetServices<IDeviceHandler>().ToArray();
        // CNVS, QSeries (Q60+Q80 collapsed), Y70, Keeb, IbpKeyboard, IbpMouse, GalleonSd, FanHub, AW5,
        // NP50, SmartHub, LianLi (one per hub slot), LianLiWireless, LianLiFlex, LianLiTl, Galahad2, RyujinExtreme, CorsairLink,
        // CorsairLinkLcd, Strimer, Nollie, AsiahorseUmbra, Tryx, LogitechSpeaker, StreamDeck, Kraken, NzxtFanController, SmbusDram (the chipset
        // bus as a device), Astral (the ROG Astral GPU), plus one JpegPanelHandler per JpegPanelModel (Galahad II LCD,
        // Corsair XC7, Corsair Elite Capellix, ID-Cooling FX-LCD).
        // ... plus one BulkPanelHandler per bulk-pipe driver (Thermalright, Trofeo Vision, Ryujin, Screen 8.8, 9.2 LCD,
        // ZMatrices Glacier Matrix, ZMatrices MAX E87, LMK100, Arc, HydroShift II, HydroShift II OLED Curved), plus the Glacial LCD and DeepCool Mystique handlers.
        // ApexOled registers only where its streamed panel does (Windows and Linux).
#if WINDOWS || LINUX
        const int platformHandlers = 1;
#else
        const int platformHandlers = 0;
#endif
        Assert.Equal(
            28 + Nexus.Service.Peripherals.LianLi.LianLiHubSet.Capacity + Nexus.Service.Peripherals.JpegPanels.JpegPanelModel.All.Length + 13 + platformHandlers,
            handlers.Length);
    }

    [Fact]
    public void Activity_resolves_core_providers()
    {
        var sp = Build();
        Assert.NotNull(sp!.GetRequiredService<IScreenTimeProvider>());
        Assert.NotNull(sp.GetRequiredService<IAppDetectionProvider>());
        Assert.NotNull(sp.GetRequiredService<IMediaProvider>());
    }

    [Fact]
    public void Lifecycle_resolves_startup_shutdown_pawnio()
    {
        var sp = Build();
        Assert.NotNull(sp!.GetRequiredService<IStartupProvider>());
        Assert.NotNull(sp.GetRequiredService<IShutdownProvider>());
        Assert.NotNull(sp.GetRequiredService<IPawnIoProvider>());
    }

    [Fact]
    public void Hub_singletons_resolve_once()
    {
        var sp = Build();
        var a = sp!.GetRequiredService<MultiplexHub>();
        var b = sp.GetRequiredService<MultiplexHub>();
        Assert.Same(a, b);
    }

    [Fact]
    public void Monitoring_broadcaster_gets_both_halves_of_the_fan_header_rename_join()
    {
        // Optional constructor parameters: an unregistered dependency binds to null and
        // turns the rename off with nothing failing anywhere else.
        var sp = Build();
        Assert.True(sp!.GetRequiredService<Nexus.Service.Monitoring.MonitoringBroadcaster>().FanHeaderRenamesWired);
    }

    [Fact]
    public void Stream_deck_worker_gets_the_fan_provider_the_rename_join_needs()
    {
        // Constructed by an explicit factory, so a missed argument there disables renamed
        // fan names on physical keys while every other deck test stays green.
        var sp = Build();
        Assert.True(sp!.GetRequiredService<Nexus.Service.Peripherals.StreamDeck.StreamDeckConnectionWorker>()
            .FanHeaderRenamesWired);
    }

    [Fact]
    public void Both_galleon_connection_workers_are_registered_as_hosted_services()
    {
        var services = new ServiceCollection();
        services.AddNexusCore().AddNexusSensors().AddNexusCooling().AddNexusBenchmarks().AddNexusLighting().AddNexusDevices().AddNexusPeripherals().AddNexusHelper();
        services.AddLogging();
        services.AddHttpClient();
        var sp = services.BuildServiceProvider();

        // Only the factories typed as the Galleon worker are invoked, so no other worker's constructor runs here.
        var ids = new List<int>();
        foreach (var d in services.Where(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
            && d.ImplementationFactory?.GetType().GenericTypeArguments is [_, var made]
            && made == typeof(Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdConnectionWorker)))
        {
            var worker = (Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdConnectionWorker)d.ImplementationFactory!(sp);
            ids.Add(worker.ProductId);
        }

        ids.Sort();
        Assert.Equal(new[] { Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdProtocol.ProductId, Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdProtocol.StreamDeckProductId }, ids);
    }

    [Fact]
    public void Every_lian_li_handler_is_known_to_the_v34_migration()
    {
        var sp = Build(new FixedUsbEnumerator());

        var lianLi = sp.GetServices<IDeviceHandler>()
            .Select(h => h.Id)
            .Where(id => id.StartsWith("lianli", StringComparison.OrdinalIgnoreCase)
                && Nexus.Service.Peripherals.LianLi.LianLiHubSet.SlotOf(id) <= 0)
            .ToList();

        Assert.NotEmpty(lianLi);
        Assert.All(lianLi, id => Assert.Contains(id, LianLiStableMigration.Handlers));
    }

    [Fact]
    public void Device_inventory_resolves_and_builds_from_idle_hubs()
    {
        var sp = Build();

        var response = sp.GetRequiredService<DeviceInventoryService>().Build();

        Assert.Empty(response.Devices);
    }

    [Fact]
    public void Device_inventory_sends_the_previous_key_hashed_as_the_key_it_replaces()
    {
        const string synthetic = "c&336b5ff6&0&0000";
        const string serial = "EA3DCFA2B70CBA";
        var entries = new List<UsbDeviceEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Nexus.Service.Devices.Detection.UsbDeviceEntryBuilder.Append(entries, seen, @"USB\VID_1B1C&PID_2B18&MI_00\" + synthetic, "CORSAIR GALLEON 100 SD", "", "", "", "", "");
        Nexus.Service.Devices.Detection.UsbDeviceEntryBuilder.Append(entries, seen, @"USB\VID_1B1C&PID_2B18\" + serial, "CORSAIR GALLEON 100 SD", "", "", "", "", "");
        var sp = Build(new FixedUsbEnumerator(entries.ToArray()));

        var row = Assert.Single(sp.GetRequiredService<DeviceInventoryService>().Build().Devices, d => d.PreviousKey is not null);

        // The key a service that kept the interface node sent: source, then the first 16 hex of SHA-256 of the raw key.
        static string Sent(string raw) => "usb:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw)))[..16].ToLowerInvariant();
        Assert.Equal(Sent("usb:1b1c:2b18:" + synthetic), row.PreviousKey);
        Assert.Equal(Sent("usb:1b1c:2b18:" + serial), row.Key);
        Assert.DoesNotContain(synthetic, row.PreviousKey);
        Assert.DoesNotContain("&", row.PreviousKey);
    }
}
