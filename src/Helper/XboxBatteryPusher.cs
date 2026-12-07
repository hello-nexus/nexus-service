#if WINDOWS
using System;
using System.Collections.Generic;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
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

    /// <summary>
    /// Ties a controller to the Bluetooth node that holds its battery through the shared device container, never by name. Property
    /// reads only (same answer in any session), done once per snapshot and only when some Bluetooth node has a battery at all.
    /// </summary>
    private sealed class BluetoothLookup
    {
        private readonly List<RawGameController> _controllers;
        private List<BluetoothBatteryNode>? _nodes;
        private List<XboxHidNode>? _hid;

        public BluetoothLookup(List<RawGameController> controllers) => _controllers = controllers;

        public BluetoothBatteryMatch? Find(RawGameController controller)
        {
            try
            {
                _nodes ??= Nexus.Service.Platform.Windows.WindowsDevnodes.ReadBluetoothBatteryNodes();
                if (_nodes.Count == 0)
                {
                    return null;
                }
                // The controller's own node, when its id converts to a device instance id: a direct container match.
                var instanceId = XboxBluetoothBattery.InstanceIdFromInterfacePath(controller.NonRoamableId);
                if (instanceId is not null)
                {
                    var container = Nexus.Service.Platform.Windows.WindowsDevnodes.ReadContainerIdOf(instanceId);
                    if (container != Guid.Empty)
                    {
                        _hid ??= Nexus.Service.Platform.Windows.WindowsDevnodes.ReadMicrosoftHidNodes();
                        return XboxBluetoothBattery.MatchLiveContainer(container, _hid, _nodes);
                    }
                }
                var productId = controller.HardwareProductId;
                var sameProduct = 0;
                foreach (var other in _controllers)
                {
                    if (other.HardwareProductId == productId)
                    {
                        sameProduct++;
                    }
                }
                _hid ??= Nexus.Service.Platform.Windows.WindowsDevnodes.ReadMicrosoftHidNodes();
                return XboxBluetoothBattery.MatchProduct(productId, sameProduct, _hid, _nodes);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[xbox-battery] matching the Bluetooth battery failed: {ex.Message}");
                return null;
            }
        }
    }

    private static XboxBatterySnapshotPayload BuildSnapshot()
    {
        var byId = new Dictionary<string, XboxBatteryEntry>(StringComparer.Ordinal);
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
        var xbox = new List<RawGameController>();
        foreach (var controller in controllers)
        {
            try
            {
                if (controller.HardwareVendorId == XboxBatteryMapping.MicrosoftVendorId)
                {
                    xbox.Add(controller);
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[xbox-battery] reading a controller failed: {ex.Message}");
            }
        }
        var lookup = new BluetoothLookup(xbox);
        foreach (var controller in xbox)
        {
            try
            {
                var report = controller.TryGetBatteryReport();
                var match = lookup.Find(controller);
                int? bluetooth = match?.Node.Percent;
                int percent;
                int level;
                string source;
                if (bluetooth is { } exact)
                {
                    percent = exact;
                    level = -1;
                    source = match!.Value.Source;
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
                var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(controller.NonRoamableId)), 0, 4).ToLowerInvariant();
                byId[id] = new XboxBatteryEntry
                {
                    Id = id,
                    Name = XboxBatteryMapping.DisplayName(controller.HardwareProductId),
                    Percent = percent,
                    Level = level,
                    Charging = report?.Status == BatteryStatus.Charging,
                    RemainingMilliwattHours = report?.RemainingCapacityInMilliwattHours,
                    FullChargeMilliwattHours = report?.FullChargeCapacityInMilliwattHours,
                    Status = report?.Status.ToString() ?? "",
                    Wireless = controller.IsWireless,
                    VendorId = controller.HardwareVendorId,
                    ProductId = controller.HardwareProductId,
                    Source = source,
                    BluetoothPercent = bluetooth,
                    BluetoothNode = match is { } m ? XboxBluetoothBattery.MaskAddress(m.Node.InstanceId) : "",
                };
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[xbox-battery] reading a controller failed: {ex.Message}");
            }
        }
        var payload = new XboxBatterySnapshotPayload();
        payload.Controllers.AddRange(byId.Values);
        return payload;
    }
}
#endif
