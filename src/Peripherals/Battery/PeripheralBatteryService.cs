using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.Battery;

/// <summary>One battery reader the service drives from a loop.</summary>
public interface IBatteryReader
{
    /// <summary>One unit of work; the return value is how long to wait before the next one.</summary>
    TimeSpan Step();

    /// <summary>Closes every handle and drops what the reader published.</summary>
    void Shutdown();
}

/// <summary>
/// Runs the read-only peripheral battery readers (Corsair headset dongle, Logitech Lightspeed receivers) behind the
/// <c>monitoring.peripheralBatteries</c> switch. The switch is read from a fresh settings snapshot on every pass, so
/// turning it off closes the handles and clears the readings on the next pass. A reader looks at the bus only
/// through the presence cache and opens only its own device by vendor and product id.
/// </summary>
public sealed class PeripheralBatteryService : BackgroundService
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FailureWait = TimeSpan.FromSeconds(10);

    private readonly IConfigStore _config;
    private readonly PeripheralBatteryStore _store;
    private readonly PeripheralBatteryLog _log;
    private readonly List<IBatteryReader> _corsair;
    private readonly List<IBatteryReader> _logitech;

    public PeripheralBatteryService(IConfigStore config, IHidEnumerator hid, HardwarePresence presence, PeripheralBatteryStore store, PeripheralBatteryLog log)
        : this(
            config,
            store,
            log,
            new List<IBatteryReader> { new CorsairVirtuosoBatteryReader(hid, store, log, pid => presence.UsbPresent(CorsairVirtuosoProtocol.VendorId, pid)) },
            LogitechHidppBatteryProtocol.ReceiverProductIds
                .Select(pid => (IBatteryReader)new LogitechHidppBatteryReader(pid, hid, store, log, p => presence.UsbPresent(LogitechHidppBatteryProtocol.VendorId, p)))
                .ToList())
    {
    }

    internal PeripheralBatteryService(IConfigStore config, PeripheralBatteryStore store, PeripheralBatteryLog log, List<IBatteryReader> corsair, List<IBatteryReader> logitech)
    {
        _config = config;
        _store = store;
        _log = log;
        _corsair = corsair;
        _logitech = logitech;
    }

    /// <summary>True while the user's switch is on; a settings read that fails counts as off, so a broken read never starts queries.</summary>
    public static bool IsEnabled(IConfigStore config)
    {
        try
        {
            return config.Load().Monitoring.PeripheralBatteries;
        }
        catch (Exception)
        {
            return false;
        }
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _log.Write("battery", $"readers starting, kill switch {(IsEnabled(_config) ? "on (reading)" : "off (not reading)")}");
        var corsair = Task.Factory.StartNew(() => Run(_corsair, PeripheralBatteryStore.SourceCorsair, stoppingToken), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var logitech = Task.Factory.StartNew(() => Run(_logitech, PeripheralBatteryStore.SourceLogitech, stoppingToken), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return Task.WhenAll(corsair, logitech);
    }

    // One thread per reader family. Exposed for tests, which pass a token they cancel.
    internal void Run(IReadOnlyList<IBatteryReader> readers, string source, CancellationToken ct)
    {
        var wasOn = true;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var on = IsEnabled(_config);
                if (!on)
                {
                    if (wasOn)
                    {
                        foreach (var reader in readers)
                        {
                            reader.Shutdown();
                        }
                        _store.RemoveSource(source);
                        _log.Write("battery", $"{source} readers stopped: kill switch off");
                    }
                    wasOn = false;
                    ct.WaitHandle.WaitOne(MaxWait);
                    continue;
                }
                if (!wasOn)
                {
                    _log.Write("battery", $"{source} readers resumed: kill switch on");
                }
                wasOn = true;
                var wait = TimeSpan.MaxValue;
                foreach (var reader in readers)
                {
                    try
                    {
                        var idle = reader.Step();
                        if (idle < wait)
                        {
                            wait = idle;
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.Write("battery", $"{source} reader failed: {ex.GetType().Name}: {ex.Message}");
                        ServiceLog.Warn($"[peripheral-battery] {source} reader failed: {ex.Message}");
                        if (FailureWait < wait)
                        {
                            wait = FailureWait;
                        }
                    }
                }
                if (wait > TimeSpan.Zero)
                {
                    ct.WaitHandle.WaitOne(wait < MaxWait ? wait : MaxWait);
                }
            }
        }
        finally
        {
            foreach (var reader in readers)
            {
                reader.Shutdown();
            }
            _store.RemoveSource(source);
        }
    }
}
