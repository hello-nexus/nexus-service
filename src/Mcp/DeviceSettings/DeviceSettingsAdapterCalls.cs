using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Mcp.DeviceSettings;

/// <summary>Runs the read-only adapter calls (<c>Owns</c>, <c>Describe</c>) so a slow or throwing family cannot
/// block or fail the others. A call that outlives its budget keeps running because it cannot be cancelled, so that
/// adapter is skipped until the call ends, which stops a hung helper from piling up threads. Writes
/// (<c>ApplyAsync</c>) do not go through here: they are never abandoned.</summary>
internal static class DeviceSettingsAdapterCalls
{
    private sealed class Slot
    {
        public Task? Abandoned;
    }

    private static readonly ConditionalWeakTable<IDeviceSettingsAdapter, Slot> Slots = new();

    /// <summary>Time one call may take before it is abandoned. Settable for tests.</summary>
    internal static TimeSpan Budget { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Runs <paramref name="call"/> off the caller's thread with a time budget. Returns the value, or
    /// an error line naming the family when the call threw, ran out of time, or an earlier call of that adapter is
    /// still running. Caller cancellation propagates.</summary>
    public static async Task<(T? Value, string? Error)> RunAsync<T>(IDeviceSettingsAdapter adapter, Func<T> call, CancellationToken ct)
    {
        var slot = Slots.GetOrCreateValue(adapter);
        Task<T> task;
        lock (slot)
        {
            if (slot.Abandoned is { IsCompleted: false })
            {
                return (default, $"{adapter.Family}: an earlier request is still running");
            }

            task = Task.Run(call, ct);
        }

        try
        {
            return (await task.WaitAsync(Budget, ct), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            lock (slot)
            {
                slot.Abandoned = task;
            }

            // The abandoned task's eventual fault must not surface as unobserved.
            _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return (default, $"{adapter.Family}: did not answer in time");
        }
        catch (Exception ex)
        {
            return (default, $"{adapter.Family}: {ex.Message}");
        }
    }
}
