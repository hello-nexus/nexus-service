using System;
using System.Threading;

namespace Nexus.Service.Platform;

/// <summary>
/// Clears an abandoned system-wide SMBus mutex. A process killed while it holds the mutex leaves it abandoned, and
/// the next waiter that sees that state owns it. Taking and releasing it once on a thread of our own hands
/// it back in a clean state.
/// </summary>
internal static class SmbusMutexReclaimer
{
    internal const string MutexName = @"Global\Access_SMBUS.HTP.Method";

    internal static readonly TimeSpan WaitTimeout = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan DefaultBackoffBudget = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan JoinMargin = TimeSpan.FromMilliseconds(750);

    internal enum Outcome
    {
        NotApplicable,
        NotPresent,
        Clean,
        Reclaimed,
        HeldByOther,
        Failed,
    }

    /// <summary>Windows only: the mutex belongs to the Windows SMBus driver stack.</summary>
    public static Outcome Reclaim(string reason) =>
        ReclaimWithBackoff(reason, maxTotalWait: TimeSpan.Zero);

    /// <summary>
    /// Waits up to <paramref name="maxTotalWait"/> in a single WaitOne (at least <see cref="WaitTimeout"/>)
    /// so resume/spawn waits cleanly for an active SMBus user to release without sleeping between probes
    /// or overshooting the budget. Pass TimeSpan.Zero on shutdown paths.
    /// </summary>
    public static Outcome ReclaimWithBackoff(string reason, TimeSpan? maxTotalWait = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Outcome.NotApplicable;
        }
        var budget = maxTotalWait ?? DefaultBackoffBudget;
        var outcome = ReclaimWithBackoff(wait => Reclaim(MutexName, wait), budget);

        if (outcome == Outcome.Reclaimed)
        {
            SmbusHolderTracker.Shared.ObserveNonHeld();
            ServiceLog.Warn($"[smbus] reclaimed an abandoned SMBus mutex ({reason})");
        }
        else if (outcome == Outcome.HeldByOther)
        {
            if (SmbusHolderTracker.Shared.TryDescribeHeldOnChange(out var detail))
            {
                ServiceLog.Info($"[smbus] mutex not reclaimed ({reason}): {outcome}; {detail}");
            }
        }
        else if (outcome == Outcome.Failed)
        {
            ServiceLog.Info($"[smbus] mutex not reclaimed ({reason}): {outcome}");
        }
        else
        {
            SmbusHolderTracker.Shared.ObserveNonHeld();
        }
        return outcome;
    }

    internal static Outcome ReclaimWithBackoff(Func<TimeSpan, Outcome> waitForBudget, TimeSpan maxTotalWait)
    {
        var effectiveWait = maxTotalWait > WaitTimeout ? maxTotalWait : WaitTimeout;
        return waitForBudget(effectiveWait);
    }

    // Mutex ownership is per thread, so wait and release must happen on the same one, and not on a pool thread.
    internal static Outcome Reclaim(string name, TimeSpan waitTimeout)
    {
        var outcome = Outcome.Failed;
        var worker = new Thread(() => outcome = ReclaimOnThisThread(name, waitTimeout))
        {
            IsBackground = true,
            Name = "smbus-mutex-reclaim",
        };
        worker.Start();
        var joinTimeout = waitTimeout + JoinMargin;
        return worker.Join(joinTimeout) ? outcome : Outcome.Failed;
    }

    private static Outcome ReclaimOnThisThread(string name, TimeSpan waitTimeout)
    {
        try
        {
            if (!Mutex.TryOpenExisting(name, out var mutex))
            {
                return Outcome.NotPresent;
            }
            using (mutex)
            {
                var abandoned = false;
                try
                {
                    if (!mutex.WaitOne(waitTimeout))
                    {
                        return Outcome.HeldByOther;
                    }
                }
                catch (AbandonedMutexException)
                {
                    abandoned = true;
                    SmbusHolderTracker.Shared.RecordAbandoned("smbus-reclaim");
                }
                using (SmbusHolderTracker.Shared.Enter("smbus-reclaim"))
                {
                    try
                    {
                        mutex.ReleaseMutex();
                    }
                    catch (ApplicationException ex)
                    {
                        ServiceLog.Warn($"[smbus] mutex release failed: {ex.Message}");
                        return Outcome.Failed;
                    }
                }
                return abandoned ? Outcome.Reclaimed : Outcome.Clean;
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[smbus] mutex reclaim failed: {ex.GetType().Name}: {ex.Message}");
            return Outcome.Failed;
        }
    }
}
