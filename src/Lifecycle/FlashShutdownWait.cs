using System;
using System.Threading.Tasks;
using Nexus.Service.Devices.Firmware;

namespace Nexus.Service.Lifecycle;

/// <summary>
/// Holds a service stop or OS shutdown back while a firmware flash runs: cutting
/// the process off between the dfu-util steps leaves the device in its bootloader.
/// Returns at once when no flash is active, so the shutdown budgets are untouched.
/// </summary>
public static class FlashShutdownWait
{
    /// <summary>Cadence of the SCM keep-alive reports while waiting.</summary>
    public static readonly TimeSpan PendingInterval = TimeSpan.FromSeconds(5);

    /// <summary>Latches the gate against new flashes, then waits for the running one.
    /// True when no flash is active (or it finished within the budget); false when
    /// the budget expired with the flash still running.</summary>
    public static async Task<bool> WaitAsync(
        FlashGate gate,
        TimeSpan budget,
        TimeSpan pendingInterval,
        Action<string> log,
        Action? onPending = null)
    {
        gate.BeginShutdown();
        var idle = gate.WhenIdleAsync();
        if (idle.IsCompleted)
        {
            return true;
        }

        log("firmware flash active at shutdown; waiting for it to finish");
        var started = DateTime.UtcNow;
        while (!idle.IsCompleted)
        {
            var left = budget - (DateTime.UtcNow - started);
            if (left <= TimeSpan.Zero)
            {
                log($"flash still active after {(DateTime.UtcNow - started).TotalSeconds:F0}s; continuing shutdown");
                return false;
            }
            onPending?.Invoke();
            await Task.WhenAny(idle, Task.Delay(left < pendingInterval ? left : pendingInterval)).ConfigureAwait(false);
        }

        log($"flash finished after {(DateTime.UtcNow - started).TotalSeconds:F0}s; continuing shutdown");
        return true;
    }
}
