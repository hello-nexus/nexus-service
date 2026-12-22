using System;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Nexus.Service.Platform;

/// <summary>
/// Clears an abandoned system-wide SMBus mutex. A process killed while it holds the mutex leaves it abandoned, and
/// the next waiter that sees that state owns it. Taking and releasing it once on a thread of our own hands
/// it back in a clean state.
/// </summary>
internal static partial class SmbusMutexReclaimer
{
    internal const string MutexName = @"Global\Access_SMBUS.HTP.Method";

    private const int MutantOwnerInformationClass = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientId
    {
        public nint UniqueProcess;
        public nint UniqueThread;
    }

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryMutant(
        nint mutantHandle,
        int mutantInformationClass,
        out ClientId mutantInformation,
        uint mutantInformationLength,
        out uint returnLength);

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
    /// If the OS mutex is owned by our own process (queried via <c>NtQueryMutant</c>), waits at most
    /// <see cref="WaitTimeout"/> for that hold to end, then kills without warning. If a foreign holder keeps the lock past <paramref name="waitTimeout"/>, logs a WARN and runs
    /// <paramref name="action"/> anyway. If owner lookup fails and the wait times out while an in-process scope
    /// is active, logs at INFO naming that scope instead of WARN.
    /// </summary>
    public static void RunUnderLock(string appName, TimeSpan waitTimeout, Action action)
    {
        if (!OperatingSystem.IsWindows())
        {
            action();
            return;
        }
        RunUnderLock(
            MutexName,
            appName,
            waitTimeout,
            action,
            ServiceLog.Warn,
            ServiceLog.Info,
            SmbusHolderTracker.Shared,
            TryGetMutexOwnerPid,
            Environment.ProcessId);
    }

    internal static bool RunUnderLock(
        string name,
        string appName,
        TimeSpan waitTimeout,
        Action action,
        Action<string>? warnLog = null,
        Action<string>? infoLog = null,
        SmbusHolderTracker? tracker = null,
        Func<Mutex, int?>? getOwnerPid = null,
        int? currentPid = null)
    {
        var holderTracker = tracker ?? SmbusHolderTracker.Shared;
        var ownerProbe = getOwnerPid ?? TryGetMutexOwnerPid;
        var selfPid = currentPid ?? Environment.ProcessId;
        var acquired = false;
        ExceptionDispatchInfo? captured = null;
        bool TryTake(Mutex target, TimeSpan wait)
        {
            try
            {
                return target.WaitOne(wait);
            }
            catch (AbandonedMutexException)
            {
                holderTracker.RecordAbandoned("smbus-kill-lock");
                return true;
            }
        }
        var worker = new Thread(() =>
        {
            Mutex? mutex = null;
            try
            {
                if (Mutex.TryOpenExisting(name, out mutex))
                {
                    acquired = TryTake(mutex, TimeSpan.Zero);

                    if (!acquired)
                    {
                        var ownerPid = ownerProbe(mutex);
                        if (ownerPid == selfPid)
                        {
                            // Our own holds are short; once one ends, the app being killed can take the mutex next.
                            acquired = TryTake(mutex, WaitTimeout);
                            ownerPid = acquired ? selfPid : ownerProbe(mutex);
                        }
                        if (ownerPid != selfPid)
                        {
                            acquired = TryTake(mutex, waitTimeout);

                            if (!acquired)
                            {
                                var postWaitOwnerPid = ownerProbe(mutex);
                                if (postWaitOwnerPid == selfPid)
                                {
                                    // Owned by our own process now; no foreign transaction can be in flight.
                                }
                                else if (postWaitOwnerPid is null && holderTracker.TryDescribeActive(out var activeScope))
                                {
                                    (infoLog ?? ServiceLog.Info)(
                                        $"[smbus] could not acquire {name} within {(int)waitTimeout.TotalMilliseconds}ms before killing {appName} ({activeScope}); killing anyway");
                                }
                                else
                                {
                                    var ownerSuffix = postWaitOwnerPid is { } foreignPid ? $" (owner pid={foreignPid})" : "";
                                    (warnLog ?? ServiceLog.Warn)(
                                        $"[smbus] could not acquire {name} within {(int)waitTimeout.TotalMilliseconds}ms before killing {appName}{ownerSuffix}; killing anyway");
                                }
                            }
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

    internal static int? TryGetMutexOwnerPid(Mutex mutex)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        var addedRef = false;
        var handle = mutex.SafeWaitHandle;
        try
        {
            handle.DangerousAddRef(ref addedRef);
            var status = NtQueryMutant(
                handle.DangerousGetHandle(),
                MutantOwnerInformationClass,
                out var clientId,
                (uint)Unsafe.SizeOf<ClientId>(),
                out _);
            if (status != 0)
            {
                return null;
            }
            var pid = (long)clientId.UniqueProcess;
            return pid > 0 && pid <= int.MaxValue ? (int)pid : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (addedRef)
            {
                handle.DangerousRelease();
            }
        }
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
