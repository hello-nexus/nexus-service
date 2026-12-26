#if WINDOWS
using System;
using System.Collections.Generic;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Peripherals.Battery;
using Nexus.Service.Serialization;
using Windows.Gaming.Input;
using Windows.System.Power;

namespace Nexus.Service.Helper;

/// <summary>
/// Helper-side Xbox controller battery bridge. Windows.Gaming.Input only answers inside the user's session, so the read
/// lives here and a <c>battery.xbox</c> snapshot goes to the service on a timer and whenever a controller is added or
/// removed, while the service has it armed. Read-only; every WinRT callback is wrapped so a faulty controller can never take the helper down.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class XboxBatteryPusher : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    private readonly HelperOutbound _outbound;
    private readonly EventHandler<RawGameController> _changed;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private int _pushScheduled;
    private volatile bool _disposed;

    /// <summary>Idle until the service arms it with <see cref="SetArmed"/>: a helper that is not routed, or a switch that is off, polls nothing.</summary>
    public XboxBatteryPusher(HelperOutbound outbound)
    {
        _outbound = outbound;
        _changed = (_, _) => SchedulePush();
    }

    /// <summary>Starts or stops the controller events and the timer.</summary>
    public void SetArmed(bool armed)
    {
        lock (_gate)
        {
            if (_disposed || armed == (_cts is not null))
            {
                return;
            }
            if (armed)
            {
                try
                {
                    RawGameController.RawGameControllerAdded += _changed;
                    RawGameController.RawGameControllerRemoved += _changed;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[xbox-battery] subscribing to controller events failed: {ex.Message}");
                }
                _cts = new CancellationTokenSource();
                var token = _cts.Token;
                _ = Task.Run(() => PollAsync(token));
                SchedulePush();
                return;
            }
            Unsubscribe();
            _cts!.Cancel();
            _cts.Dispose();
            _cts = null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            if (_cts is null)
            {
                return;
            }
            Unsubscribe();
            _cts.Cancel();
            _cts.Dispose();
            _cts = null;
        }
    }

    private void Unsubscribe()
    {
        try
        {
            RawGameController.RawGameControllerAdded -= _changed;
            RawGameController.RawGameControllerRemoved -= _changed;
        }
        catch (Exception)
        {
            // Teardown only.
        }
    }

    private async Task PollAsync(CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(Interval);
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                SchedulePush();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    // Folds a burst of add and remove events into one push, after the controller has settled.
    private void SchedulePush()
    {
        if (Interlocked.Exchange(ref _pushScheduled, 1) != 0)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            await Task.Delay(500).ConfigureAwait(false);
            Interlocked.Exchange(ref _pushScheduled, 0);
            if (_disposed || Volatile.Read(ref _cts) is null)
            {
                return;
            }
            try
            {
                await _outbound.SendAsync(
                    XboxBatteryMapping.EnvelopeType,
                    BuildSnapshot(),
                    AppJsonContext.Default.XboxBatterySnapshotPayload).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[xbox-battery] push failed: {ex.Message}");
            }
        });
    }

    // Pad key to device container, kept across snapshots so a pad keeps its row when a second pad of its model connects.
    private readonly Dictionary<string, Guid> _knownContainers = new(StringComparer.Ordinal);

    private XboxBatterySnapshotPayload BuildSnapshot()
    {
        IReadOnlyList<RawGameController> controllers;
        try
        {
            controllers = RawGameController.RawGameControllers;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[xbox-battery] listing controllers failed: {ex.Message}");
            return new XboxBatterySnapshotPayload();
        }
        var byKey = new Dictionary<string, RawGameController>(StringComparer.Ordinal);
        var pads = new List<XboxPad>();
        List<BluetoothBatteryNode> nodes;
        List<XboxHidNode> hid;
        try
        {
            nodes = Nexus.Service.Platform.Windows.WindowsDevnodes.ReadBluetoothBatteryNodes();
            hid = nodes.Count == 0 ? new List<XboxHidNode>() : Nexus.Service.Platform.Windows.WindowsDevnodes.ReadMicrosoftHidNodes();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[xbox-battery] reading the Bluetooth batteries failed: {ex.Message}");
            nodes = new List<BluetoothBatteryNode>();
            hid = new List<XboxHidNode>();
        }
        foreach (var controller in controllers)
        {
            try
            {
                if (controller.HardwareVendorId != XboxBatteryMapping.MicrosoftVendorId)
                {
                    continue;
                }
                var key = XboxBluetoothBattery.ShortId(controller.NonRoamableId);
                var container = Guid.Empty;
                if (nodes.Count > 0 && XboxBluetoothBattery.InstanceIdFromInterfacePath(controller.NonRoamableId) is { } instanceId)
                {
                    container = Nexus.Service.Platform.Windows.WindowsDevnodes.ReadContainerIdOf(instanceId);
                }
                byKey[key] = controller;
                pads.Add(new XboxPad(key, controller.HardwareProductId, container));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[xbox-battery] reading a controller failed: {ex.Message}");
            }
        }
        var payload = new XboxBatterySnapshotPayload();
        List<XboxBatteryRow> rows;
        lock (_knownContainers)
        {
            rows = XboxBluetoothBattery.Assign(pads, hid, nodes, _knownContainers);
        }
        foreach (var row in rows)
        {
            try
            {
                var controller = row.PadKey is { } padKey ? byKey[padKey] : null;
                var productId = row.ProductId;
                var report = controller?.TryGetBatteryReport();
                int percent;
                int level;
                string source;
                if (row.Match is { } match)
                {
                    percent = match.Node.Percent;
                    level = -1;
                    source = match.Source;
                }
                else
                {
                    if (report is null || report.Status == BatteryStatus.NotPresent)
                    {
                        continue;
                    }
                    var scaled = XboxBatteryMapping.Percent(report.RemainingCapacityInMilliwattHours, report.FullChargeCapacityInMilliwattHours);
                    if (scaled is null)
                    {
                        continue;
                    }
                    level = XboxBatteryMapping.Level(scaled.Value);
                    percent = XboxBatteryMapping.NominalPercent(level);
                    source = XboxBluetoothBattery.SourceWgi;
                }
                payload.Controllers.Add(new XboxBatteryEntry
                {
                    Id = row.Id,
                    Name = XboxBatteryMapping.DisplayName(productId),
                    Percent = percent,
                    Level = level,
                    Charging = report?.Status == BatteryStatus.Charging,
                    RemainingMilliwattHours = report?.RemainingCapacityInMilliwattHours,
                    FullChargeMilliwattHours = report?.FullChargeCapacityInMilliwattHours,
                    Status = report?.Status.ToString() ?? "",
                    Wireless = controller?.IsWireless,
                    VendorId = XboxBatteryMapping.MicrosoftVendorId,
                    ProductId = productId,
                    Source = source,
                    BluetoothPercent = row.Match?.Node.Percent,
                    BluetoothNode = row.Match is { } m ? XboxBluetoothBattery.MaskAddress(m.Node.InstanceId) : "",
                });
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[xbox-battery] reading a controller failed: {ex.Message}");
            }
        }
        return payload;
    }
}
#endif
