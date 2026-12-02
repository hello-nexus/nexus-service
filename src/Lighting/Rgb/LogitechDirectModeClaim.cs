using System;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Platform;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>The daemon acks a Logitech mode set even when it drops it for an offline device, so there is no acceptance signal and the set is re-issued on a bounded schedule.</summary>
internal static class LogitechDirectModeClaim
{
    internal static readonly TimeSpan[] RetryDelays =
    {
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
    };

    internal static bool IsLogitech(RgbDevice device)
        => device.Vendor.Contains("Logitech", StringComparison.OrdinalIgnoreCase)
            || device.Location.Contains("VID_046D", StringComparison.OrdinalIgnoreCase);

    /// <summary>Re-issues the mode set after each delay while the controller stays listed. Returns the number of sets that went out.</summary>
    internal static async Task<int> ReissueAsync(IRgbController controller, RgbDevice device, Func<bool> stillListed, TimeSpan[] delays, CancellationToken ct = default)
    {
        var sent = 0;
        foreach (var delay in delays)
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
            if (!stillListed())
            {
                break;
            }
            try
            {
                await controller.SetDirectModeAsync(device, ct).ConfigureAwait(false);
                sent++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ServiceLog.Warn($"[rgb-bridge] logitech direct mode re-issue on controller {device.Address} failed: {ex.Message}");
                break;
            }
        }
        return sent;
    }
}
