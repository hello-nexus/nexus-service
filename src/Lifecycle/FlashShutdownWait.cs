using System;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Lifecycle;

/// <summary>
/// Holds a service stop or OS shutdown back while a firmware flash runs: cutting
/// the process off between the dfu-util steps leaves the device in its bootloader.
/// Returns at once when no flash is active, so the shutdown budgets are untouched.
/// </summary>
public static class FlashShutdownWait
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    /// <summary>True when no flash is active (or it finished within the budget);
    /// false when the budget expired with the flash still running.</summary>
    public static async Task<bool> WaitAsync(
        Func<bool> isFlashing,
        TimeSpan budget,
        TimeSpan pollInterval,
        Action<string> log,
        Action? onPending = null)
    {
        if (!isFlashing())
        {
            return true;
        }

        log("firmware flash active at shutdown; waiting for it to finish");
        var started = DateTime.UtcNow;
        while (isFlashing())
        {
            var elapsed = DateTime.UtcNow - started;
            if (elapsed >= budget)
            {
                log($"flash still active after {elapsed.TotalSeconds:F0}s; continuing shutdown");
                return false;
            }
            onPending?.Invoke();
            await Task.Delay(pollInterval).ConfigureAwait(false);
        }

        log($"flash finished after {(DateTime.UtcNow - started).TotalSeconds:F0}s; continuing shutdown");
        return true;
    }
}
