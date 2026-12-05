using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Persistence;

namespace Nexus.Service.Cooling;

/// <summary>Why a manual write did not reach the fan as asked.</summary>
public enum FanHold
{
    /// <summary>The request was written as asked (a provider may still have adjusted it).</summary>
    None,
    /// <summary>The thermal guard or the watchdog's cooling mode is driving the fan faster; the request is stored and comes back when it ends.</summary>
    GuardFaster,
    /// <summary>A GPU fan handed back to its driver: nothing was written, and the request takes effect when Nexus control resumes.</summary>
    DriverHeld,
}

/// <summary>What a manual fan speed write did. <see cref="Busy"/> means the curve engine did not free up in time and nothing was written.</summary>
public readonly record struct FanSpeedWriteResult(SetFanSpeedResponse Response, FanHold Hold, bool Busy = false);

/// <summary>
/// The manual fan speed and release-to-auto writes. The cooling routes and the app host
/// actions both run these, so a fan set from the Cooling page and one set by an app take the
/// same path: the same detach from curves, the same write chokepoint and the same stored manual
/// intent that the curve engine and the thermal guard read on every tick.
///
/// Lock scope: with an engine, the guard decision, the hardware write, the stored manual duty and the
/// engine's write record run inside <see cref="CurveEngine.TryRunExclusiveAsync{T}"/>, which excludes a tick
/// without holding a thread while it waits. Reading the channel list and deriving the active preset (both
/// can refresh the sensor library) run outside it.
/// </summary>
public static class FanSpeedWrites
{
    /// <summary>
    /// Holds the channel at <paramref name="speed"/>. A channel the user marked not controlled
    /// takes no write and reports <see cref="FanModes.Auto"/>. While the thermal guard is overriding
    /// the channel the requested duty is stored but the guard's duty is what reaches the hardware,
    /// and the stored duty is restored when the guard stops. Otherwise the response carries the duty
    /// the hardware accepted, which a provider may have changed (some coolers enforce a pump minimum).
    /// </summary>
    public static async Task<FanSpeedWriteResult> SetManualAsync(string id, int speed, IFanControlProvider fans, IConfigStore store, CurveEngine? engine)
    {
        // A channel the user marked not controlled takes no write, so
        // recording a Manual intent for it would be a lie the UI reads back
        // as a mode - and CurveEngine would replay that duty the moment
        // control came back. Report what is actually true instead.
        if (!FanControlledState.IsControlled(id, store.Load()))
        {
            return new(new SetFanSpeedResponse { ChannelId = id, Speed = 0, Mode = FanModes.Auto }, FanHold.None);
        }
        var channel = fans.GetFanChannels().FirstOrDefault(c => c.Id == id);
        FanSpeedWriteResult result;
        if (engine is null)
        {
            result = Write(id, speed, channel, fans, store, null);
        }
        else
        {
            var run = await engine.TryRunExclusiveAsync(() => Write(id, speed, channel, fans, store, engine)).ConfigureAwait(false);
            if (!run.Entered)
            {
                return new(new SetFanSpeedResponse { ChannelId = id, Speed = 0, Mode = FanModes.Auto }, FanHold.None, Busy: true);
            }
            result = run.Result;
        }
        DeriveActivePreset(store, fans);
        return result;
    }

    private static FanSpeedWriteResult Write(string id, int speed, FanChannel? channel, IFanControlProvider fans, IConfigStore store, CurveEngine? engine)
    {
        // Detach from any curve first. Otherwise CurveEngine would
        // re-drive the fan on the next tick (silent overriding the user's
        // manual choice) and the active-preset derivation would still
        // count this fan as on the shared preset, leaving the chip lit.
        FanProfiles.DetachFanFromCurves(id, store);
        var intent = CoolingSafety.ClampDuty(speed);
        var allowed = engine is null ? intent : engine.GuardedDuty(id, intent, channel);
        int landed;
        int stored;
        var hold = FanHold.None;
        var driverHeld = false;
        // A cooler's own pump minimum: a guard duty at or below it is not driven separately, but the write still carries it.
        var ownFloor = channel is { Kind: FanKinds.Pump, MinDuty: { } pumpFloor } ? pumpFloor : 0;
        if (allowed is not { } duty)
        {
            // The guard forbids writing this channel: nothing reaches the hardware.
            landed = channel?.DutyPercent ?? intent;
            stored = intent;
            hold = FanHold.DriverHeld;
            driverHeld = true;
        }
        else if (duty > System.Math.Max(intent, ownFloor))
        {
            // Driven, not set: a set would persist the guard's duty as the user's.
            fans.DriveFanSpeed(id, duty);
            engine!.NoteGuardHolding(id, duty);
            landed = duty;
            // What the normal path would store: a pump's own floor applied, so the restore matches.
            stored = System.Math.Max(intent, ownFloor);
            hold = FanHold.GuardFaster;
        }
        else
        {
            // The guard's floor is applied here, not left to a provider that may clamp only to the range.
            landed = fans.SetFanSpeed(id, System.Math.Max(speed, duty));
            stored = landed;
            engine?.NoteExternalWrite(id);
        }
        store.Update(s =>
        {
            s.Cooling.ManualSpeeds[id] = stored;
            // A GPU fan the guard backed up is put back from the backup on resume, so the latest request goes there too.
            if (driverHeld && s.Cooling.GpuManualBackup.ContainsKey(id))
            {
                s.Cooling.GpuManualBackup[id] = stored;
            }
        });
        return new(new SetFanSpeedResponse { ChannelId = id, Speed = landed, Mode = FanModes.Manual }, hold);
    }

    /// <summary>Hands the channel back to its hardware's own control and drops the curve attachment and manual duty. False when the curve engine did not free up in time and nothing was done.</summary>
    public static async Task<bool> ReleaseToAutoAsync(string id, IFanControlProvider fans, IConfigStore store, CurveEngine? engine)
    {
        if (engine is null)
        {
            Release(id, fans, store, null);
        }
        else if (!(await engine.TryRunExclusiveAsync(() =>
        {
            Release(id, fans, store, engine);
            return 0;
        }).ConfigureAwait(false)).Entered)
        {
            return false;
        }
        DeriveActivePreset(store, fans);
        return true;
    }

    // The channel list can refresh the sensor library, so it is read first and outside any lock; the preset is
    // then derived from the settings as they are at the moment of the update, so concurrent writes cannot store a stale one.
    private static void DeriveActivePreset(IConfigStore store, IFanControlProvider fans)
    {
        var channels = fans.GetFanChannels();
        store.Update(s => s.Cooling.ActivePreset = FanProfiles.DerivePresetFromCurves(s.Cooling, channels));
    }

    private static void Release(string id, IFanControlProvider fans, IConfigStore store, CurveEngine? engine)
    {
        // Same rationale as Write: drop any curve attachment so the BIOS
        // release actually persists past the next CurveEngine tick, and so
        // derivation sees this fan as truly off-preset.
        FanProfiles.DetachFanFromCurves(id, store);
        fans.ReleaseFan(id);
        store.Update(s => s.Cooling.ManualSpeeds.Remove(id));
        engine?.NoteExternalWrite(id);
    }
}
