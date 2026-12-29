using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Nexus.Service.Platform;

/// <summary>
/// Clears an abandoned system-wide SMBus mutex. A process killed while it holds the mutex leaves it abandoned, and
/// the next waiter that sees that state owns it. BlackSharp's WorldMutex.Lock treats the abandoned wait result as a
/// failed lock and never unlocks, so the service thread keeps the mutex until exit and every other SMBus user, the
/// OpenRGB child included, waits on it without a timeout. Taking and releasing it once on a thread of our own hands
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
    internal static readonly TimeSpan StartupKillWait = TimeSpan.FromMilliseconds(1500);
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
    public static Outcome Reclaim(string reason, bool logSummary = false, TimeSpan? wait = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Outcome.NotApplicable;
        }
        var outcome = Reclaim(MutexName, wait ?? WaitTimeout);
        LogOutcome(reason, outcome, logSummary, SmbusHolderTracker.Shared, ServiceLog.Info, ServiceLog.Warn);
        return outcome;
    }

    /// <summary><paramref name="logSummary"/> adds a line for every outcome, so a log always says how the mutex was left after a conflict kill.</summary>
    internal static void LogOutcome(
        string reason,
        Outcome outcome,
        bool logSummary,
        SmbusHolderTracker tracker,
        Action<string> infoLog,
        Action<string> warnLog)
    {
        if (outcome == Outcome.Reclaimed)
        {
            warnLog($"[smbus] reclaimed an abandoned SMBus mutex ({reason})");
        }
        var holder = outcome == Outcome.HeldByOther ? $"; {tracker.DescribeCurrent()}" : "";
        if (logSummary)
        {
            infoLog($"[smbus] {reason}: {outcome}{holder}");
        }
        else if (outcome is Outcome.HeldByOther or Outcome.Failed)
        {
            infoLog($"[smbus] mutex not reclaimed ({reason}): {outcome}{holder}");
        }
    }

    /// <summary>
    /// Takes the shared SMBus mutex on a dedicated thread with a bounded wait, runs <paramref name="action"/>
    /// while holding it so a hard kill never lands mid-transaction, and releases it on the same thread.
    /// If the OS mutex is owned by our own process (queried via <c>NtQueryMutant</c>), waits at most
    /// <see cref="WaitTimeout"/> for that hold to end, then kills without warning. If a foreign holder keeps the
    /// lock past <paramref name="waitTimeout"/>, logs a WARN and runs <paramref name="action"/> anyway. If the owner
    /// lookup fails and the wait times out while an in-process scope is active, logs at INFO naming that scope.
    /// The mutex is held by a thread that does nothing else, so a stop takes it back through <paramref name="gate"/>
    /// while the action is still running.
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
            Environment.ProcessId,
            SmbusKillGate.Shared);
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
        int? currentPid = null,
        SmbusKillGate? gate = null)
    {
        var killGate = gate ?? new SmbusKillGate();
        var holderTracker = tracker ?? SmbusHolderTracker.Shared;
        var ownerProbe = getOwnerPid ?? TryGetMutexOwnerPid;
        var selfPid = currentPid ?? Environment.ProcessId;
        var acquired = false;
        using var ready = new ManualResetEventSlim();
        using var actionDone = new ManualResetEventSlim();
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
                if (!killGate.IsStopping && Mutex.TryOpenExisting(name, out mutex))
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

            var held = acquired && killGate.TryHoldMutex();
            try
            {
                if (held)
                {
                    using (holderTracker.Enter("smbus-kill-lock"))
                    {
                        ready.Set();
                        WaitHandle.WaitAny(new[] { actionDone.WaitHandle, killGate.Stopping });
                    }
                }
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
                if (held)
                {
                    killGate.MutexReleased();
                }
                mutex?.Dispose();
                ready.Set();
            }
        })
        {
            IsBackground = true,
            Name = "smbus-kill-lock",
        };
        worker.Start();
        ready.Wait();
        try
        {
            action();
        }
        finally
        {
            actionDone.Set();
            worker.Join();
        }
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
        return worker.Join(waitTimeout + JoinMargin) ? outcome : Outcome.Failed;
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
                try
                {
                    mutex.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                    return Outcome.Failed;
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
