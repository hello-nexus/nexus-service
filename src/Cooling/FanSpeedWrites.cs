using Nexus.Service.Models.Cooling;
using Nexus.Service.Persistence;

namespace Nexus.Service.Cooling;

/// <summary>
/// The manual fan speed and release-to-auto writes. The cooling routes and the app host
/// actions both run these, so a fan set from the Cooling page and one set by an app take the
/// same path: the same detach from curves, the same write chokepoint (the duty clamp and each
/// provider's own pump and fan minimums) and the same stored manual intent that the curve engine
/// and the thermal guard read on every tick.
/// </summary>
public static class FanSpeedWrites
{
    /// <summary>
    /// Holds the channel at <paramref name="speed"/>. A channel the user marked not controlled
    /// takes no write and reports <see cref="FanModes.Auto"/>; otherwise the response carries the
    /// duty the hardware actually accepted, which the provider may have raised to its minimum.
    /// </summary>
    public static SetFanSpeedResponse SetManual(string id, int speed, IFanControlProvider fans, IConfigStore store, CurveEngine? engine)
    {
        // A channel the user marked not controlled takes no write, so
        // recording a Manual intent for it would be a lie the UI reads back
        // as a mode - and CurveEngine would replay that duty the moment
        // control came back. Report what is actually true instead.
        if (!FanControlledState.IsControlled(id, store.Load()))
        {
            return new SetFanSpeedResponse { ChannelId = id, Speed = 0, Mode = FanModes.Auto };
        }
        // Detach from any curve first. Otherwise CurveEngine would
        // re-drive the fan on the next tick (silent overriding the user's
        // manual choice) and the active-preset derivation would still
        // count this fan as on the shared preset, leaving the chip lit.
        FanProfiles.DetachFanFromCurves(id, store);
        var actual = fans.SetFanSpeed(id, speed);
        store.Update(s => s.Cooling.ManualSpeeds[id] = actual);
        var derivedAfterSpeed = FanProfiles.DerivePresetFromCurves(store, fans);
        store.Update(s => s.Cooling.ActivePreset = derivedAfterSpeed);
        // After the intent is stored: the next tick reads it and lets the thermal guard raise it.
        engine?.NoteExternalWrite(id);
        return new SetFanSpeedResponse { ChannelId = id, Speed = actual, Mode = FanModes.Manual };
    }

    /// <summary>Hands the channel back to its hardware's own control and drops the curve attachment and manual duty.</summary>
    public static void ReleaseToAuto(string id, IFanControlProvider fans, IConfigStore store, CurveEngine? engine)
    {
        // Same rationale as SetManual: drop any curve attachment so the BIOS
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
