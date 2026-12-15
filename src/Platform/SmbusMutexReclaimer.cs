using System;
using System.Runtime.ExceptionServices;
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
    internal static readonly TimeSpan KillLockWait = TimeSpan.FromSeconds(2);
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
    public static Outcome Reclaim(string reason, bool logSummary = false) =>
        ReclaimWithBackoff(reason, maxTotalWait: TimeSpan.Zero, logSummary: logSummary);

    /// <summary>
    /// Waits up to <paramref name="maxTotalWait"/> in a single WaitOne (at least <see cref="WaitTimeout"/>)
    /// so resume/spawn waits cleanly for an active SMBus user to release without sleeping between probes
    /// or overshooting the budget. Pass TimeSpan.Zero on shutdown paths.
    /// </summary>
    public static Outcome ReclaimWithBackoff(string reason, TimeSpan? maxTotalWait = null, bool logSummary = false)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Outcome.NotApplicable;
        }
        var budget = maxTotalWait ?? DefaultBackoffBudget;
        var outcome = ReclaimWithBackoff(wait => Reclaim(MutexName, wait), budget);
        LogOutcome(reason, outcome, logSummary, SmbusHolderTracker.Shared, ServiceLog.Info, ServiceLog.Warn);
        return outcome;
    }

    internal static void LogOutcome(
        string reason,
        Outcome outcome,
        bool logSummary,
        SmbusHolderTracker tracker,
        Action<string> infoLog,
        Action<string> warnLog)
    {
        if (logSummary)
        {
            if (outcome == Outcome.HeldByOther)
            {
                var detail = tracker.TryDescribeHeldOnChange(out var d) ? $"; {d}" : "";
                infoLog($"[smbus] {reason}: {outcome}{detail}");
                return;
            }
            if (outcome == Outcome.Reclaimed)
            {
                tracker.ObserveNonHeld();
                warnLog($"[smbus] reclaimed an abandoned SMBus mutex ({reason})");
                infoLog($"[smbus] {reason}: {outcome}");
                return;
            }
            if (outcome != Outcome.Failed)
            {
                tracker.ObserveNonHeld();
            }
            infoLog($"[smbus] {reason}: {outcome}");
            return;
        }

        if (outcome == Outcome.Reclaimed)
        {
            tracker.ObserveNonHeld();
            warnLog($"[smbus] reclaimed an abandoned SMBus mutex ({reason})");
        }
        else if (outcome == Outcome.HeldByOther)
        {
            if (tracker.TryDescribeHeldOnChange(out var detail))
            {
                infoLog($"[smbus] mutex not reclaimed ({reason}): {outcome}; {detail}");
            }
        }
        else if (outcome == Outcome.Failed)
        {
            infoLog($"[smbus] mutex not reclaimed ({reason}): {outcome}");
        }
        else
        {
            tracker.ObserveNonHeld();
        }
    }

    /// <summary>
    /// Takes the shared SMBus mutex on a dedicated thread with a bounded wait, runs <paramref name="action"/>
    /// while holding it so a hard kill never lands mid-transaction, and releases it on the same thread.
    /// If our own process already holds the bus (tracked in <see cref="SmbusHolderTracker"/>), kills without
    /// waiting or warning. If a foreign holder keeps the lock past <paramref name="waitTimeout"/>, logs a WARN
    /// and runs <paramref name="action"/> anyway.
    /// </summary>
    public static void RunUnderLock(string appName, TimeSpan waitTimeout, Action action)
    {
        if (!OperatingSystem.IsWindows())
        {
            action();
            return;
        }
        RunUnderLock(MutexName, appName, waitTimeout, action, ServiceLog.Warn, SmbusHolderTracker.Shared);
    }

    internal static bool RunUnderLock(
        string name,
        string appName,
        TimeSpan waitTimeout,
        Action action,
        Action<string>? warnLog = null,
        SmbusHolderTracker? tracker = null)
    {
        var holderTracker = tracker ?? SmbusHolderTracker.Shared;
        var acquired = false;
        ExceptionDispatchInfo? captured = null;
        var worker = new Thread(() =>
        {
            Mutex? mutex = null;
            try
            {
                if (Mutex.TryOpenExisting(name, out mutex))
                {
                    try
                    {
                        acquired = mutex.WaitOne(0);
                    }
                    catch (AbandonedMutexException)
                    {
                        acquired = true;
                        holderTracker.RecordAbandoned("smbus-kill-lock");
                    }

                    if (!acquired && !holderTracker.HasActive)
                    {
                        try
                        {
                            acquired = mutex.WaitOne(waitTimeout);
                        }
                        catch (AbandonedMutexException)
                        {
                            acquired = true;
                            holderTracker.RecordAbandoned("smbus-kill-lock");
                        }
                        if (!acquired && !holderTracker.HasActive)
                        {
                            (warnLog ?? ServiceLog.Warn)(
                                $"[smbus] could not acquire {name} within {(int)waitTimeout.TotalMilliseconds}ms before killing {appName}; killing anyway");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                (warnLog ?? ServiceLog.Warn)(
                    $"[smbus] failed to acquire {name} before killing {appName}: {ex.GetType().Name}: {ex.Message}; killing anyway");
            }

            try
            {
                if (acquired)
                {
                    using (holderTracker.Enter("smbus-kill-lock"))
                    {
                        action();
                    }
                }
                else
                {
                    action();
                }
            }
            catch (Exception ex)
            {
                captured = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                if (acquired && mutex is not null)
                {
                    try
                    {
                        mutex.ReleaseMutex();
                    }
                    catch (ApplicationException ex)
                    {
                        (warnLog ?? ServiceLog.Warn)($"[smbus] mutex release failed after killing {appName}: {ex.Message}");
                    }
                }
                mutex?.Dispose();
            }
        })
        {
            IsBackground = true,
            Name = "smbus-kill-lock",
        };
        worker.Start();
        worker.Join();
        captured?.Throw();
        return acquired;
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
