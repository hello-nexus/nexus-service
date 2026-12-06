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
/// removed. Read-only; every WinRT callback is wrapped so a faulty controller can never take the helper down.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class XboxBatteryPusher : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    private readonly HelperOutbound _outbound;
    private readonly CancellationTokenSource _cts = new();
    private readonly EventHandler<RawGameController> _changed;
    private int _pushScheduled;
    private volatile bool _disposed;

    public XboxBatteryPusher(HelperOutbound outbound)
    {
        _outbound = outbound;
        _changed = (_, _) => SchedulePush();
        try
        {
            RawGameController.RawGameControllerAdded += _changed;
            RawGameController.RawGameControllerRemoved += _changed;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[xbox-battery] subscribing to controller events failed: {ex.Message}");
        }
        SchedulePush();
        _ = Task.Run(PollAsync);
    }

    public void Dispose()
    {
        _disposed = true;
        try
        {
            RawGameController.RawGameControllerAdded -= _changed;
            RawGameController.RawGameControllerRemoved -= _changed;
        }
        catch (Exception)
        {
            // Teardown only.
        }
        _cts.Cancel();
        _cts.Dispose();
    }

    private async Task PollAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(Interval);
            var token = _cts.Token;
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
            if (_disposed)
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
        foreach (var controller in controllers)
        {
            try
            {
                if (controller.HardwareVendorId != XboxBatteryMapping.MicrosoftVendorId)
                {
                    continue;
                }
                var report = controller.TryGetBatteryReport();
                if (report is null || report.Status == BatteryStatus.NotPresent)
                {
                    continue;
                }
                var percent = XboxBatteryMapping.Percent(report.RemainingCapacityInMilliwattHours, report.FullChargeCapacityInMilliwattHours);
                if (percent is null)
                {
                    continue;
                }
                var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(controller.NonRoamableId)), 0, 4).ToLowerInvariant();
                byId[id] = new XboxBatteryEntry
                {
                    Id = id,
                    Name = controller.DisplayName ?? "",
                    Percent = percent.Value,
                    Charging = XboxBatteryMapping.IsCharging(report.Status.ToString()),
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
