using System;
using System.Collections.Generic;
using Nexus.Service.Platform;

namespace Nexus.Service.Sensors;

/// <summary>A Super I/O chip as the watch sees it; the LibreHardwareMonitor adapter lives in <see cref="LhmComputer"/>.</summary>
internal interface ISuperIoChip
{
    string Id { get; }

    /// <summary>Consecutive updates in which every register read returned the idle pattern; zero while the chip answers.</summary>
    int ConsecutiveDeadSweeps { get; }

    /// <summary>True when the chip was dead or a control write was dropped, so the controls must be written again once it answers.</summary>
    bool ControlsNeedReplay { get; }

    bool TryReinitialize(out string detail);

    /// <summary>Writes the chip's controls back as the caller left them. False when nothing was written and it should be tried again.</summary>
    bool ReapplyControls();
}

/// <summary>
/// Decides when a Super I/O chip that reads dead gets re-initialized, and sequences the repair: re-init, then replay the fan controls.
/// It acts only on a chip that reports dead updates, never on a healthy one, and backs off between attempts.
/// Free of LibreHardwareMonitor types so it tests on every platform. Callers hold the LHM update lock, which keeps it off the walk.
/// </summary>
internal sealed class SuperIoDeadChipWatch
{
    /// <summary>Dead updates in a row before an unprompted check acts; one transient wedge must not trigger a repair.</summary>
    internal const int DeadSweepsToAct = 3;

    /// <summary>After a resume or at startup a single dead update is enough, for this long.</summary>
    internal static readonly TimeSpan ArmedWindow = TimeSpan.FromMinutes(2);

    /// <summary>Wait after each attempt, by how many came before it; the last step repeats.</summary>
    internal static readonly TimeSpan[] Backoff =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromMinutes(5),
    ];

    /// <summary>A chip must stay healthy this long before its backoff starts over.</summary>
    internal static readonly TimeSpan HealthyReset = TimeSpan.FromMinutes(5);

    internal enum Outcome
    {
        Healthy,
        Waiting,
        BackingOff,
        Recovered,
        Failed,
        ReapplyPending,
    }

    internal static SuperIoDeadChipWatch Shared { get; } = new();

    private sealed class ChipState
    {
        public int Attempts;
        public long NextAttemptMs;
        public long? HealthySinceMs;
        public bool ReapplyPending;
    }

    private readonly Func<long> _nowMs;
    private readonly Action<string> _info;
    private readonly Action<string> _warn;
    private readonly object _gate = new();
    private readonly Dictionary<string, ChipState> _chips = new(StringComparer.Ordinal);
    private long _armedUntilMs = long.MinValue;
    private string _armReason = "";

    internal SuperIoDeadChipWatch(Func<long>? nowMs = null, Action<string>? info = null, Action<string>? warn = null)
    {
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        _info = info ?? ServiceLog.Info;
        _warn = warn ?? ServiceLog.Warn;
    }

    /// <summary>Lowers the dead-update threshold to one for a while. Safe to call from any thread; it touches no hardware.</summary>
    internal void Arm(string reason)
    {
        lock (_gate)
        {
            _armedUntilMs = _nowMs() + (long)ArmedWindow.TotalMilliseconds;
            _armReason = reason;
        }
    }

    /// <summary>Called once per walk after the chip's update.</summary>
    internal Outcome Observe(ISuperIoChip chip)
    {
        lock (_gate)
        {
            var now = _nowMs();
            if (!_chips.TryGetValue(chip.Id, out var state))
            {
                state = new ChipState();
                _chips[chip.Id] = state;
            }

            var dead = chip.ConsecutiveDeadSweeps;
            if (dead == 0)
            {
                // Also the way back from a chip that recovered on its own: a steady curve never re-sends a duty that was dropped.
                if (state.ReapplyPending || chip.ControlsNeedReplay)
                {
                    return TryReapply(chip, state) ? Outcome.Recovered : Outcome.ReapplyPending;
                }
                if (state.Attempts > 0)
                {
                    state.HealthySinceMs ??= now;
                    if (now - state.HealthySinceMs.Value >= (long)HealthyReset.TotalMilliseconds)
                    {
                        state.Attempts = 0;
                        state.NextAttemptMs = 0;
                        state.HealthySinceMs = null;
                    }
                }
                return Outcome.Healthy;
            }

            state.HealthySinceMs = null;
            var armed = now < _armedUntilMs;
            if (dead < (armed ? 1 : DeadSweepsToAct))
            {
                return Outcome.Waiting;
            }
            if (now < state.NextAttemptMs)
            {
                return Outcome.BackingOff;
            }

            var wait = Backoff[Math.Min(state.Attempts, Backoff.Length - 1)];
            state.Attempts++;
            state.NextAttemptMs = now + (long)wait.TotalMilliseconds;
            var trigger = armed ? $"{_armReason}, {dead} dead updates" : $"{dead} dead updates";

            bool ok;
            string detail;
            try
            {
                ok = chip.TryReinitialize(out detail);
            }
            catch (Exception ex)
            {
                ok = false;
                detail = $"{ex.GetType().Name}: {ex.Message}";
            }
            if (!ok)
            {
                _warn($"[superio] {chip.Id} reads dead ({trigger}); re-init failed: {detail}; next attempt in {wait.TotalSeconds:F0}s");
                return Outcome.Failed;
            }

            var replayed = Replay(chip, state);
            _info($"[superio] {chip.Id} read dead ({trigger}); re-init ok: {detail}; controls {(replayed ? "re-applied" : "replay pending, retrying on the next walk")}");
            return replayed ? Outcome.Recovered : Outcome.ReapplyPending;
        }
    }

    private bool TryReapply(ISuperIoChip chip, ChipState state)
    {
        var done = Replay(chip, state);
        if (done)
        {
            _info($"[superio] {chip.Id} controls re-applied (deferred)");
        }
        return done;
    }

    private bool Replay(ISuperIoChip chip, ChipState state)
    {
        try
        {
            state.ReapplyPending = !chip.ReapplyControls();
        }
        catch (Exception ex)
        {
            _warn($"[superio] {chip.Id} control replay threw {ex.GetType().Name}: {ex.Message}");
            state.ReapplyPending = true;
        }
        return !state.ReapplyPending;
    }
}
