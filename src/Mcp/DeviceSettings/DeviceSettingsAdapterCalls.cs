using System;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Mcp.DeviceSettings;

/// <summary>Runs one adapter call so a slow or throwing family cannot block or fail the others.</summary>
internal static class DeviceSettingsAdapterCalls
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    /// <summary>Runs <paramref name="call"/> off the caller's thread with a time budget. Returns the value, or
    /// an error line naming the family when the call threw or ran out of time. Caller cancellation propagates.</summary>
    public static async Task<(T? Value, string? Error)> RunAsync<T>(IDeviceSettingsAdapter adapter, Func<T> call, CancellationToken ct)
    {
        try
        {
            return (await Task.Run(call, ct).WaitAsync(Budget, ct), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            return (default, $"{adapter.Family}: did not answer in time");
        }
        catch (Exception ex)
        {
            return (default, $"{adapter.Family}: {ex.Message}");
        }
    }
}
