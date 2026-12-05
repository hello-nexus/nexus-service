using System.Linq;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Persistence;

namespace Nexus.Service.Cooling;

/// <summary>What a manual fan speed write did. <see cref="GuardHeld"/> is true when the thermal guard, not the requested duty, is what the fan runs at.</summary>
public readonly record struct FanSpeedWriteResult(SetFanSpeedResponse Response, bool GuardHeld);

/// <summary>
/// The manual fan speed and release-to-auto writes. The cooling routes and the app host
/// actions both run these, so a fan set from the Cooling page and one set by an app take the
/// same path: the same detach from curves, the same write chokepoint and the same stored manual
/// intent that the curve engine and the thermal guard read on every tick.
/// </summary>
public static class FanSpeedWrites
{
    /// <summary>
    /// Holds the channel at <paramref name="speed"/>. A channel the user marked not controlled
    /// takes no write and reports <see cref="FanModes.Auto"/>. While the thermal guard is overriding
    /// the channel the requested duty is stored but the guard's duty is what reaches the hardware,
    /// and the stored duty is restored when the guard stops; the response then carries the guard's
    /// duty. Otherwise the response carries the duty the hardware accepted, which a provider may
    /// have changed (some coolers enforce a pump minimum).
    /// </summary>
    public static FanSpeedWriteResult SetManual(string id, int speed, IFanControlProvider fans, IConfigStore store, CurveEngine? engine)
    {
        // A channel the user marked not controlled takes no write, so
        // recording a Manual intent for it would be a lie the UI reads back
        // as a mode - and CurveEngine would replay that duty the moment
        // control came back. Report what is actually true instead.
        if (!FanControlledState.IsControlled(id, store.Load()))
        {
            return new(new SetFanSpeedResponse { ChannelId = id, Speed = 0, Mode = FanModes.Auto }, false);
        }
        return engine is null ? Write(id, speed, fans, store, null) : engine.RunExclusive(() => Write(id, speed, fans, store, engine));
    }

    private static FanSpeedWriteResult Write(string id, int speed, IFanControlProvider fans, IConfigStore store, CurveEngine? engine)
    {
        // Detach from any curve first. Otherwise CurveEngine would
        // re-drive the fan on the next tick (silent overriding the user's
        // manual choice) and the active-preset derivation would still
        // count this fan as on the shared preset, leaving the chip lit.
        FanProfiles.DetachFanFromCurves(id, store);
        var intent = CoolingSafety.ClampDuty(speed);
        var allowed = engine is null ? intent : engine.GuardedDuty(id, intent);
        int landed;
        int stored;
        var held = false;
        if (allowed is not { } duty)
        {
            // The guard forbids writing this channel: nothing reaches the hardware.
            landed = fans.GetFanChannels().FirstOrDefault(c => c.Id == id)?.DutyPercent ?? intent;
            stored = intent;
            held = true;
        }
        else if (duty != intent)
        {
            // Driven, not set: a set would persist the guard's duty as the user's.
            fans.DriveFanSpeed(id, duty);
            engine!.NoteGuardHolding(id, duty);
            landed = duty;
            stored = intent;
            held = true;
        }
        else
        {
            landed = fans.SetFanSpeed(id, speed);
            stored = landed;
            engine?.NoteExternalWrite(id);
        }
        store.Update(s => s.Cooling.ManualSpeeds[id] = stored);
        var derivedAfterSpeed = FanProfiles.DerivePresetFromCurves(store, fans);
        store.Update(s => s.Cooling.ActivePreset = derivedAfterSpeed);
        return new(new SetFanSpeedResponse { ChannelId = id, Speed = landed, Mode = FanModes.Manual }, held);
    }

    /// <summary>Hands the channel back to its hardware's own control and drops the curve attachment and manual duty.</summary>
    public static void ReleaseToAuto(string id, IFanControlProvider fans, IConfigStore store, CurveEngine? engine)
    {
        if (engine is null)
        {
            Release(id, fans, store, null);
            return;
        }
        engine.RunExclusive(() =>
        {
            Release(id, fans, store, engine);
            return 0;
        });
    }

    private static void Release(string id, IFanControlProvider fans, IConfigStore store, CurveEngine? engine)
    {
        // Same rationale as Write: drop any curve attachment so the BIOS
        // release actually persists past the next CurveEngine tick, and so
        // derivation sees this fan as truly off-preset.
        FanProfiles.DetachFanFromCurves(id, store);
        fans.ReleaseFan(id);
        store.Update(s => s.Cooling.ManualSpeeds.Remove(id));
        var derivedAfterAuto = FanProfiles.DerivePresetFromCurves(store, fans);
        store.Update(s => s.Cooling.ActivePreset = derivedAfterAuto);
        engine?.NoteExternalWrite(id);
    }
}
