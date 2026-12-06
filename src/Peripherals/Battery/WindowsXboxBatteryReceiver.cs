#if WINDOWS
using System;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Helper;
using Nexus.Service.Helper.Domains;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;

namespace Nexus.Service.Peripherals.Battery;

/// <summary>
/// Service side of the Xbox battery bridge: arms the routed helper's controller polling while the switch is on, listens for
/// its <c>battery.xbox</c> snapshots and hands them to <see cref="XboxBatteryIngest"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsXboxBatteryReceiver : IHostedService
{
    private readonly HelperRegistry _helper;
    private readonly XboxBatteryIngest _ingest;
    private readonly PeripheralBatteryLog _log;
    private readonly IConfigStore _config;
    private bool? _lastArmed;

    public WindowsXboxBatteryReceiver(HelperRegistry helper, IConfigStore config, PeripheralBatteryStore store, PeripheralBatteryLog log)
    {
        _helper = helper;
        _config = config;
        _log = log;
        _ingest = new XboxBatteryIngest(store, () => PeripheralBatteryService.IsEnabled(config), log);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _helper.ConsoleInboundEnvelope += OnEnvelope;
        _helper.ConsoleHelperChanged += OnRoutedChanged;
        _helper.Connected += OnConnected;
        _config.OnChanged += OnSettingsChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _helper.ConsoleInboundEnvelope -= OnEnvelope;
        _helper.ConsoleHelperChanged -= OnRoutedChanged;
        _helper.Connected -= OnConnected;
        _config.OnChanged -= OnSettingsChanged;
        _ingest.Clear();
        return Task.CompletedTask;
    }

    // The push is dropped when no helper is connected, so a helper that connects is told the current state.
    private void OnConnected(HelperConnection conn) => SendArm(PeripheralBatteryService.IsEnabled(_config));

    private void OnSettingsChanged()
    {
        var armed = PeripheralBatteryService.IsEnabled(_config);
        if (_lastArmed == armed)
        {
            return;
        }
        SendArm(armed);
        if (!armed)
        {
            _ingest.Clear();
        }
    }

    private void SendArm(bool armed)
    {
        _lastArmed = armed;
        var conn = _helper.GetAny();
        if (conn is not null)
        {
            XboxBatteryCommands.SetWatchAsync(conn, armed).ObserveFaults();
        }
    }

    private void OnRoutedChanged(HelperConnection? previous, HelperConnection? current) => _ingest.Clear();

    private void OnEnvelope(HelperConnection _, HelperEnvelope env)
    {
        if (env.Type != XboxBatteryMapping.EnvelopeType || env.Payload is null)
        {
            return;
        }
        try
        {
            var payload = JsonSerializer.Deserialize(env.Payload.Value, AppJsonContext.Default.XboxBatterySnapshotPayload);
            if (payload is not null)
            {
                _ingest.Apply(payload);
            }
        }
        catch (Exception ex)
        {
            _log.Write("xbox", $"snapshot decode failed: {ex.Message}");
        }
    }
}
#endif
