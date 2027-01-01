using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Sensors;

/// <summary>Resets every DIMM SPD hub to page 0 so a reboot never starts with the hub on a non-zero page.</summary>
public interface ISpdPageReset
{
    /// <summary>Synchronous and bounded by <paramref name="budget"/>; never throws. Returns the DIMM count reset, 0 when SPD reading was never active.</summary>
    int ResetSpdPages(TimeSpan budget);

    /// <summary>The shutdown pass after the daemon stop: fences sensor walks, then resets inside one hold of the SMBus lock, skipping if the lock stays busy. Same contract as <see cref="ResetSpdPages"/>.</summary>
    int ResetSpdPagesFinal(TimeSpan budget);

    /// <summary>Stops further sensor walks and RAM detection for the rest of the process, so a walk in progress drains before <see cref="ResetSpdPagesFinal"/> needs the update lock.</summary>
    void FenceWalks();

    /// <summary>True while RAM temperature reads are on, the only case in which <see cref="ResetSpdPages"/> has work to do.</summary>
    bool SpdActive { get; }
}

/// <summary>The outcome of comparing the wanted SPD state with the applied one.</summary>
public readonly record struct SpdDecision(bool Wanted, bool Changed, string Reason);

/// <summary>Platform-neutral SPD read decisions, kept apart from LhmComputer so they are testable off Windows.</summary>
public static class SpdReadPolicy
{
    /// <summary>SPD reads run only while the memory device's Nexus Control gate is on AND the monitoring setting allows them.</summary>
    public static bool ReadingEnabled(bool gateEnabled, bool readRamTemperatures) => gateEnabled && readRamTemperatures;

    public static SpdDecision Decide(bool gateEnabled, bool readRamTemperatures, bool currentlyActive)
    {
        var wanted = ReadingEnabled(gateEnabled, readRamTemperatures);
        var reason = (gateEnabled, readRamTemperatures) switch
        {
            (true, true) => "Nexus Control for the memory device and the monitoring RAM temperature setting are on",
            (false, true) => "Nexus Control for the memory device is off",
            (true, false) => "the monitoring RAM temperature setting is off",
            _ => "Nexus Control for the memory device and the monitoring RAM temperature setting are off",
        };
        return new SpdDecision(wanted, wanted != currentlyActive, reason);
    }
}

/// <summary>One SMBus as the page reset sees it.</summary>
public interface ISpdBus
{
    /// <summary>Negative on a failed transaction.</summary>
    int ReadByte(byte address, byte register);
    /// <summary>Writes MR11 page 0 when the hub is off it; true when the DDR5 hub answered.</summary>
    bool ResetDdr5Page(byte address);
    /// <summary>The broadcast SPA0 write that selects DDR4 page 0 on every module of the bus.</summary>
    void SelectDdr4Page0();
}

public static class SpdPageReset
{
    private const byte Ddr5Id0 = 0x51;
    private const byte Ddr5Id1 = 0x18;

    /// <summary>Touches only the given detected addresses; MR0/MR1 are unpaged so they identify DDR5 before any write. A failed read skips the address; at most one SPA0 write per bus, and only for a bus with a non-DDR5 responder.</summary>
    public static int Run(IReadOnlyList<ISpdBus> buses, IReadOnlyCollection<byte> addresses, Func<bool> expired)
    {
        var reset = 0;
        foreach (var bus in buses)
        {
            var ddr4Seen = 0;
            foreach (var address in addresses)
            {
                if (expired())
                {
                    return reset;
                }
                var id0 = bus.ReadByte(address, 0);
                if (id0 < 0 || expired())
                {
                    continue;
                }
                var id1 = bus.ReadByte(address, 1);
                if (id1 < 0)
                {
                    continue;
                }
                if (id0 == Ddr5Id0 && id1 == Ddr5Id1)
                {
                    if (bus.ResetDdr5Page(address))
                    {
                        reset++;
                    }
                }
                else
                {
                    ddr4Seen++;
                }
            }
            if (ddr4Seen > 0 && !expired())
            {
                bus.SelectDdr4Page0();
                reset += ddr4Seen;
            }
        }
        return reset;
    }
}

/// <summary>Runs a page reset while holding the SMBus lock for the whole sequence. When the lock stays busy past <c>lockWait</c>, nothing is written.</summary>
public static class SpdResetUnderLock
{
    public delegate bool TryRunLocked(Func<int> reset, out int result, TimeSpan timeout);

    public static int Run(Func<int> reset, TimeSpan lockWait, TryRunLocked tryRunLocked, Action<string> log)
    {
        if (lockWait <= TimeSpan.Zero)
        {
            log("[lhm] DIMM SPD page reset skipped: no budget left to wait for the SMBus lock");
            return 0;
        }
        if (tryRunLocked(reset, out var count, lockWait))
        {
            return count;
        }
        log("[lhm] DIMM SPD page reset skipped: SMBus lock busy");
        return 0;
    }
}

/// <summary>
/// The final reset waits for RAM detection to let go of the SMBus before anything else, also when RAM temperatures are
/// off and the reset itself has nothing to do. Detection still busy past the budget skips the reset.
/// </summary>
public static class SpdFinalReset
{
    public static int Run(Func<TimeSpan, bool> stopDetection, Func<TimeSpan, int> reset, TimeSpan budget, Action<string> log)
    {
        var clock = Stopwatch.StartNew();
        if (!stopDetection(budget))
        {
            log("[lhm] DIMM SPD page reset skipped: RAM detection busy past the shutdown budget");
            return 0;
        }
        var remaining = budget - clock.Elapsed;
        return reset(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
    }
}

/// <summary>Runs an SPD page reset as a no-op when inactive, within a time budget, and without ever throwing.</summary>
public static class SpdPageResetRunner
{
    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(250);

    /// <summary>The reset gets an expiry probe it must poll between bus transactions; past the budget the probe turns true so an abandoned thread stops touching the bus.</summary>
    public static int Run(bool active, Func<Func<bool>, int> reset, TimeSpan budget, Action<string> log)
    {
        if (!active)
        {
            return 0;
        }
        try
        {
            var clock = Stopwatch.StartNew();
            var abandoned = false;
            bool Expired() => Volatile.Read(ref abandoned) || clock.Elapsed >= budget;
            var task = Task.Factory.StartNew(() => reset(Expired), default, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            if (!task.Wait(budget))
            {
                Volatile.Write(ref abandoned, true);
                task.Wait(Grace);
                log($"[lhm] DIMM SPD page reset timed out after {(int)budget.TotalMilliseconds}ms");
                return 0;
            }
            log($"[lhm] DIMM SPD page reset to 0 on {task.Result} DIMM(s)");
            return task.Result;
        }
        catch (Exception ex)
        {
            log($"[lhm] DIMM SPD page reset failed: {(ex is AggregateException a && a.InnerException is not null ? a.InnerException.Message : ex.Message)}");
            return 0;
        }
    }
}

/// <summary>
/// Shutdown SPD page-0 resets. The first pass starts at once, parallel with the daemon stop, so a PC is never left
/// without a reset when a later step hangs. The second pass runs after lights-off, fan hand-back and daemon exit,
/// fenced and under the SMBus lock; it is skipped at the cap or when the daemon stop fails or cannot confirm the exit, since the daemon may still be talking to the RAM.
/// </summary>
public static class ShutdownSpdSequence
{
    public static async Task RunAsync(
        Task lightsOff,
        Task fanRelease,
        Func<Task<bool>> stopDaemon,
        Action fenceWalks,
        Action firstPassReset,
        Action<TimeSpan> resetSpdPages,
        Func<TimeSpan> elapsed,
        TimeSpan teardownCap,
        TimeSpan maxSpdBudget)
    {
        var firstPass = Task.Run(firstPassReset);
        try
        {
            await SecondPassAsync(lightsOff, fanRelease, stopDaemon, fenceWalks, resetSpdPages, elapsed, teardownCap, maxSpdBudget).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await FinishesBeforeCap(firstPass, elapsed, teardownCap).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private static async Task SecondPassAsync(
        Task lightsOff,
        Task fanRelease,
        Func<Task<bool>> stopDaemon,
        Action fenceWalks,
        Action<TimeSpan> resetSpdPages,
        Func<TimeSpan> elapsed,
        TimeSpan teardownCap,
        TimeSpan maxSpdBudget)
    {
        try
        {
            if (!await FinishesBeforeCap(Task.WhenAll(lightsOff, fanRelease), elapsed, teardownCap).ConfigureAwait(false))
            {
                return;
            }
        }
        catch { }

        // Fenced only after the fan hand-back, which may still need a sensor walk to discover channels.
        try
        {
            fenceWalks();
        }
        catch { }

        try
        {
            var stop = stopDaemon();
            if (!await FinishesBeforeCap(stop, elapsed, teardownCap).ConfigureAwait(false) || !await stop.ConfigureAwait(false))
            {
                return;
            }
        }
        catch
        {
            return;
        }

        try
        {
            var remaining = teardownCap - elapsed();
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }
            var budget = remaining < maxSpdBudget ? remaining : maxSpdBudget;
            resetSpdPages(budget);
        }
        catch { }
    }

    private static async Task<bool> FinishesBeforeCap(Task step, Func<TimeSpan> elapsed, TimeSpan teardownCap)
    {
        var left = teardownCap - elapsed();
        if (left <= TimeSpan.Zero)
        {
            return step.IsCompleted;
        }
        if (await Task.WhenAny(step, Task.Delay(left)).ConfigureAwait(false) != step)
        {
            _ = step.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return false;
        }
        await step.ConfigureAwait(false);
        return true;
    }
}
