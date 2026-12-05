using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Defaults;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Persistence;

namespace Nexus.Service.Cooling;

/// <summary>
/// Built-in fan presets: Off, Silent, Balanced, Turbo, Max, Custom.
///
/// Max is a fixed duty (a Flat curve), not a temperature-driven one; the
/// other three ride a multi-point Graph.
///
/// Applying Silent / Balanced / Turbo / Max ensures a single shared "preset
/// curve" exists with id `preset-{name}`, attaches every non-pinned fan to
/// it, and detaches those fans from any user curve. User curves are NOT
/// deleted. Pinned channels (pumps and GPU fans by default, or any channel the user
/// pinned via <see cref="IsPinned"/>) are exempt and keep whatever already
/// drives them.
///
/// Applying Custom restores the last-known per-fan curve assignments and
/// manual duties that were active before a preset took over. Pinned channels
/// are exempt.
///
/// Applying Off detaches every non-pinned fan from every curve and releases
/// every non-pinned fan to BIOS Control.
///
/// The preset curve's parameters survive round-trips: re-applying a preset
/// after the user edits its MinTemp/MaxTemp/etc. keeps the user's edits.
/// Deleting a preset curve is allowed; the next activation recreates it
/// with the default values from PresetDefaults.
/// </summary>
public static class FanProfiles
{
    /// <summary>
    /// True when a channel is exempt from Silent/Balanced/Turbo/Max/Off/Custom
    /// preset applies. An explicit entry in <paramref name="overrides"/> wins;
    /// absent from the dict falls back to <see cref="IsPinnedByDefault"/>.
    /// </summary>
    public static bool IsPinned(FanChannel ch, IReadOnlyDictionary<string, bool> overrides) =>
        overrides.TryGetValue(ch.Id, out var v) ? v : IsPinnedByDefault(ch);

    /// <summary>
    /// Channels a preset must not retarget unless the user says otherwise,
    /// all of them decided by the hardware rather than by a name:
    /// <list type="bullet">
    /// <item>Pump heads, whose duty is not a cooling preference.</item>
    /// <item>GPU fans, because a preset curve reads a CPU temperature sensor
    /// (<see cref="PreferredInput"/>), so pointing it at the graphics card's
    /// fans tracks the wrong die.</item>
    /// <item>HydroShift II fans, which share one frame with the pump.</item>
    /// </list>
    /// Every other fan channel, including hub, AIO radiator and Q-series fan
    /// ports, follows the active preset. Each pinned channel keeps whatever
    /// already drives it; the user can still pin or unlock any channel from the
    /// fan card.
    /// </summary>
    public static bool IsPinnedByDefault(FanChannel ch) =>
        ch.Kind == FanKinds.Pump || ch.IsGpu
        // HydroShift II sends the pump and fans in one frame, so driving a fan changes the pump.
        || HydroShift2CoolingProvider.IsHydroShift2Id(ch.Id);

    /// <summary>
    /// Write ch's pin override, collapsing to "no entry" when the requested
    /// value matches the channel's default (see <see cref="IsPinned"/>) so
    /// the dict only holds real deviations.
    /// </summary>
    public static void SetPinOverride(FanChannel ch, bool pinned, IConfigStore store)
    {
        var def = IsPinnedByDefault(ch);
        store.Update(s =>
        {
            if (pinned == def)
            {
                s.Cooling.FanPinOverrides.Remove(ch.Id);
            }
            else
            {
                s.Cooling.FanPinOverrides[ch.Id] = pinned;
            }
        });
    }

    /// <summary>
    /// Write ch's display/monitoring-grouping role, collapsing to "no entry"
    /// when the requested role is <see cref="FanRoleKind.None"/> so the dict only
    /// holds real assignments. Display metadata only: never touches fan
    /// control, pinning, or preset logic.
    /// </summary>
    public static void SetFanRole(FanChannel ch, string role, IConfigStore store)
    {
        var normalized = role.ToLowerInvariant();
        if (!FanRoleKind.Valid.Contains(normalized))
        {
            throw new ArgumentException($"Invalid fan role: {role}", nameof(role));
        }

        store.Update(s =>
        {
            if (normalized == FanRoleKind.None)
            {
                s.Cooling.FanRoles.Remove(ch.Id);
            }
            else
            {
                s.Cooling.FanRoles[ch.Id] = normalized;
            }
        });
    }

    public static List<FanProfile> GetBuiltInProfiles() => new()
    {
        new FanProfile { Name = "off", Description = "All fans released to hardware control" },
        new FanProfile { Name = "silent", Description = "Quiet operation - fans stay low until temperatures demand it" },
        new FanProfile { Name = "balanced", Description = "Moderate cooling - responsive but not aggressive" },
        new FanProfile { Name = "turbo", Description = "Maximum cooling - fans run fast to keep temperatures low" },
        new FanProfile { Name = "max", Description = "Every fan pinned at 100% regardless of temperature" },
        new FanProfile { Name = "custom", Description = "User-defined per-fan curve assignments" },
    };

    /// <summary>
    /// The canonical built-in profile name for a caller-supplied one, case-insensitive, with "auto"
    /// read as "off"; null when no built-in profile carries it. The cooling route and the app
    /// action both resolve through here, so they accept the same names.
    /// </summary>
    public static string? ResolveBuiltInName(string? name)
    {
        if (string.Equals(name, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return "off";
        }
        return GetBuiltInProfiles().Find(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))?.Name;
    }

    /// <summary>
    /// Apply the named preset. Returns the canonical preset name actually applied.
    /// "auto" is treated as a synonym for "off" for backward compatibility.
    /// </summary>
    public static string Apply(string profileName, IFanControlProvider fans, IConfigStore store, bool forceCustomRestore = false)
        => ApplyCore(profileName, fans, store, forceCustomRestore, null)!;

    /// <summary>
    /// Apply for callers that must not race a settings change: <paramref name="guard"/> runs inside the store
    /// update, and a false result aborts before anything is written (returns null).
    /// </summary>
    public static string? TryApplyGuarded(string profileName, IFanControlProvider fans, IConfigStore store, Func<NexusSettings, bool> guard)
        => ApplyCore(profileName, fans, store, false, guard);

    private static string? ApplyCore(string profileName, IFanControlProvider fans, IConfigStore store, bool forceCustomRestore, Func<NexusSettings, bool>? guard)
    {
        var canonical = Canonicalize(profileName);
        var allChannels = fans.GetFanChannels();
        // Channels not enumerated right now (a hub that is slow to connect, a dongle
        // mid re-enumeration) keep every persisted assignment: only an explicit user
        // action may drop one, never a preset apply that merely cannot see the fan.
        var presentIds = allChannels.Select(c => c.Id).ToHashSet();
        var temps = fans.GetTemperatureSources();
        var inputSensor = PreferredInput(temps);

        // Settings-dependent sets are read inside the update below, so they match what is written.
        HashSet<string> uncontrolledIds = new();
        IReadOnlyList<FanChannel> channels = allChannels;
        HashSet<string> fanIds = new();
        HashSet<string> pinnedIds = new();
        var aborted = false;

        List<(string FanId, int Duty)>? restoredManual = null;
        store.Update(s =>
        {
            if (guard is not null && !guard(s))
            {
                aborted = true;
                return;
            }
            // A channel the user marked not controlled is not this preset's to
            // retarget - that marker outliving a preset apply is the whole point of
            // it, and is what BIOS Control (a bare absence of assignment) cannot do.
            // Dropping it here keeps it out of fanIds too, so Off neither detaches
            // nor re-releases a channel already handed back.
            uncontrolledIds = s.Cooling.UncontrolledFanChannels.ToHashSet();
            channels = allChannels.Where(c => !uncontrolledIds.Contains(c.Id)).ToList();
            fanIds = channels.Select(c => c.Id).ToHashSet();
            // Pinned channels (pumps by default, or any channel the user pinned) are
            // excluded from the Silent/Balanced/Turbo/Max and Custom presets, which must
            // not retarget what drives them. Off still releases every channel to
            // BIOS, pinned or not.
            pinnedIds = channels.Where(c => IsPinned(c, s.Cooling.FanPinOverrides)).Select(c => c.Id).ToHashSet();
            s.Cooling.ClearHeal($"profile-apply:{canonical}");
            // Snapshot the user's custom mapping on the way out of "custom":
            // curve assignments and manual duties both, so Custom restores the
            // full arrangement. The manual copy is load-bearing for the Off
            // round-trip - Off clears the live ManualSpeeds entries below.
            if (s.Cooling.ActivePreset == "custom" && canonical != "custom")
            {
                var exitSnapshot = SnapshotMapping(s.Cooling.Curves, uncontrolledIds);
                // An absent fan that sat on a preset curve has no custom entry in the
                // live curves; carry its previous snapshot entry forward.
                foreach (var (fanId, curveId) in s.Cooling.CustomFanCurveAssignments ?? new Dictionary<string, string>())
                {
                    if (!presentIds.Contains(fanId) && !exitSnapshot.ContainsKey(fanId))
                    {
                        exitSnapshot[fanId] = curveId;
                    }
                }
                s.Cooling.CustomFanCurveAssignments = exitSnapshot;
                s.Cooling.CustomManualSpeeds = new Dictionary<string, int>(s.Cooling.ManualSpeeds);
            }

            switch (canonical)
            {
                case "silent":
                case "balanced":
                case "turbo":
                case "max":
                    {
                        var presetCurve = EnsurePresetCurve(s.Cooling.Curves, canonical, inputSensor);
                        // Detach fans (not pinned channels) from non-preset curves so the
                        // preset curve owns them; a pinned channel on its own curve stays
                        // attached.
                        // Absent outputs carry over from the preset curve that was active; coming from
                        // Custom they can sit on any preset curve. Apply never put a default-pinned
                        // channel on a preset curve, so whatever is there belongs there.
                        var previousPreset = s.Cooling.ActivePreset is "silent" or "balanced" or "turbo" or "max"
                            ? $"preset-{s.Cooling.ActivePreset}"
                            : null;
                        var carriedAbsent = new List<CurveOutputDocument>();
                        foreach (var curve in s.Cooling.Curves)
                        {
                            if (curve.Preset is null && curve.Id != presetCurve.Id)
                            {
                                curve.Outputs.RemoveAll(o => fanIds.Contains(o.Id) && !pinnedIds.Contains(o.Id));
                            }
                            else if (curve.Preset is not null && curve.Id != presetCurve.Id)
                            {
                                // Other preset curves (not the active one) keep only
                                // pinned channels, so a fan pinned onto that preset stays
                                // put when the user activates a different one. An absent
                                // fan moves with the switch instead of being dropped.
                                if (previousPreset is null || curve.Id == previousPreset)
                                {
                                    carriedAbsent.AddRange(curve.Outputs.Where(o => !presentIds.Contains(o.Id)
                                        && !uncontrolledIds.Contains(o.Id)
                                        && !(s.Cooling.FanPinOverrides.TryGetValue(o.Id, out var pin) && pin)));
                                }
                                curve.Outputs.RemoveAll(o => !pinnedIds.Contains(o.Id));
                            }
                        }
                        // Preserve pinned channels already attached to THIS curve (e.g. a
                        // fan pinned while sitting on this preset) alongside every
                        // non-pinned channel, which this preset now claims.
                        var keepPinned = presetCurve.Outputs.Where(o => pinnedIds.Contains(o.Id)).ToList();
                        var keepAbsent = presetCurve.Outputs.Where(o => !presentIds.Contains(o.Id)).Concat(carriedAbsent);
                        presetCurve.Outputs = channels
                            .Where(c => !pinnedIds.Contains(c.Id))
                            .Select(c => new CurveOutputDocument { Id = c.Id, Type = "Fan" })
                            .Concat(keepPinned)
                            .Concat(keepAbsent)
                            .GroupBy(o => o.Id)
                            .Select(g => g.First())
                            .ToList();
                        s.Cooling.ActivePreset = canonical;
                        break;
                    }
                case "custom":
                    {
                        // forceCustomRestore: activating a saved preset whose mode is
                        // custom must restore its manual duties even when custom is
                        // already active, which the plain re-apply deliberately skips.
                        var wasCustom = s.Cooling.ActivePreset == "custom" && !forceCustomRestore;
                        // Detach every preset curve, except pinned channels already
                        // sitting on one - a pinned channel must not move.
                        // An absent fan stays on its preset curve unless the saved
                        // mapping below re-homes it.
                        var snapshot = s.Cooling.CustomFanCurveAssignments ?? new Dictionary<string, string>();
                        foreach (var curve in s.Cooling.Curves.Where(c => c.Preset is not null))
                        {
                            curve.Outputs.RemoveAll(o => !pinnedIds.Contains(o.Id)
                                && (presentIds.Contains(o.Id) || snapshot.ContainsKey(o.Id)));
                        }
                        // Restore the saved custom mapping. Any present fan missing from the
                        // snapshot stays unattached -> falls through to BIOS Control.
                        // First clear every non-preset curve's outputs for fans we know about,
                        // so we don't leave stale attachments from a prior state. Pinned
                        // channels are left alone.
                        foreach (var curve in s.Cooling.Curves.Where(c => c.Preset is null))
                        {
                            curve.Outputs.RemoveAll(o => !pinnedIds.Contains(o.Id)
                                && (fanIds.Contains(o.Id) || (!presentIds.Contains(o.Id) && snapshot.ContainsKey(o.Id))));
                        }
                        foreach (var (fanId, curveId) in snapshot)
                        {
                            // Present fans must be controlled (fanIds); an absent one
                            // is attached anyway so it is driven the moment it appears.
                            if (presentIds.Contains(fanId) ? !fanIds.Contains(fanId) : uncontrolledIds.Contains(fanId)) continue;
                            if (pinnedIds.Contains(fanId)) continue;
                            if (!presentIds.Contains(fanId) && s.Cooling.FanPinOverrides.TryGetValue(fanId, out var absentPin) && absentPin) continue;
                            var curve = s.Cooling.Curves.FirstOrDefault(c => c.Id == curveId && c.Preset is null);
                            if (curve is null) continue;
                            if (!curve.Outputs.Any(o => o.Id == fanId))
                            {
                                curve.Outputs.Add(new CurveOutputDocument { Id = fanId, Type = "Fan" });
                            }
                        }
                        // Restore the saved manual duties the same way; a curve
                        // attachment restored above wins over a manual entry.
                        // Gated on an actual transition INTO custom - re-applying
                        // custom while custom must not clobber live manual state
                        // with the stale exit snapshot. Unlike the assignment
                        // restore, absent channels keep their restored entry:
                        // the engine replays it when the channel appears. The
                        // explicit pin-override check covers pinned fans whose
                        // hub is disconnected right now (absent from pinnedIds).
                        if (!wasCustom)
                        {
                            var manualSnapshot = s.Cooling.CustomManualSpeeds ?? new Dictionary<string, int>();
                            foreach (var (fanId, duty) in manualSnapshot)
                            {
                                if (pinnedIds.Contains(fanId)) continue;
                                // Uncontrolled channels are absent from pinnedIds
                                // AND from fanIds, so the write is suppressed but
                                // the entry would persist - and replay onto
                                // hardware the moment control came back.
                                if (uncontrolledIds.Contains(fanId)) continue;
                                if (s.Cooling.FanPinOverrides.TryGetValue(fanId, out var pinnedOverride) && pinnedOverride) continue;
                                if (s.Cooling.Curves.Any(c => c.Outputs.Any(o => o.Id == fanId))) continue;
                                s.Cooling.ManualSpeeds[fanId] = duty;
                                (restoredManual ??= new()).Add((fanId, duty));
                            }
                        }
                        s.Cooling.ActivePreset = "custom";
                        break;
                    }
                case "off":
                default:
                    {
                        // Off releases every channel to BIOS, pinned or not:
                        // detach all fans from all curves, absent ones included so a
                        // late arrival is not driven by an old curve under an Off label.
                        foreach (var curve in s.Cooling.Curves)
                        {
                            curve.Outputs.RemoveAll(o => !uncontrolledIds.Contains(o.Id));
                        }
                        // The manual entries go with it: only the motherboard
                        // providers' ReleaseFan drops them, every hub provider
                        // leaves the entry, and a survivor reads back as a fan
                        // Nexus still drives. Absent channels included - their
                        // hub can reconnect and CurveEngine replays the duty
                        // into an off system. Uncontrolled ones keep theirs,
                        // like the detach above: Off does not reach into what
                        // the user handed back.
                        foreach (var id in s.Cooling.ManualSpeeds.Keys.ToList())
                        {
                            if (!uncontrolledIds.Contains(id))
                            {
                                s.Cooling.ManualSpeeds.Remove(id);
                            }
                        }
                        s.Cooling.ActivePreset = "off";
                        break;
                    }
            }
        });
        if (aborted)
        {
            return null;
        }

        // Off: also actively release fans at the hardware layer so any prior
        // manual override stops holding the duty.
        if (canonical == "off")
        {
            foreach (var ch in channels)
            {
                fans.ReleaseFan(ch.Id);
            }
        }

        // Custom: drive the restored manual duties onto present channels here.
        // CurveEngine's replay latch skips ids it already replayed this run,
        // so entries deleted while Off (and re-created above) would otherwise
        // never reach hardware. SetFanSpeed also re-records the entry via the
        // provider, which is idempotent for the value just restored.
        if (restoredManual is not null)
        {
            foreach (var (fanId, duty) in restoredManual)
            {
                if (fanIds.Contains(fanId))
                {
                    fans.SetFanSpeed(fanId, duty);
                }
            }
        }

        return canonical;
    }

    /// <summary>
    /// Recompute ActivePreset from the per-fan effective control state. Each
    /// fan resolves to one of: BIOS, Manual, or attached to a specific curve.
    /// Rules:
    ///   - Every fan BIOS (no curve attachment, no manual override) -> "off".
    ///     Pinned fans count for this check even though the preset checks below
    ///     skip them: one still driven by a curve or a manual duty means the
    ///     system is not off.
    ///   - Every fan attached to the same `preset-{name}` curve and no manual
    ///     overrides -> that preset.
    ///   - Anything else -> "custom".
    /// "Manual on at least one fan" never resolves to "off" or a preset; the
    /// user explicitly broke out of the shared regime. For the preset half that
    /// means an unpinned fan - a pinned one is off the preset's books either
    /// way, and only weighs on the "off" check above.
    /// An Unresponsive fan (no tach signal) is still driven, so it counts like
    /// any other fan.
    /// </summary>
    public static string DerivePresetFromCurves(IConfigStore store, IFanControlProvider fans)
    {
        var channels = fans.GetFanChannels();
        var derived = "custom";
        // Update mutators reshape Curves/Outputs under the store lock; reading the shared document outside it races them.
        store.Read(s => derived = DerivePresetFromCurves(s.Cooling, channels));
        return derived;
    }

    public static string DerivePresetFromCurves(CoolingSettings cooling, IReadOnlyList<FanChannel> channels)
    {
        // Pinned channels never join a preset curve (Apply excludes them), so
        // they must be excluded here too - otherwise their absence from the
        // preset curve would fail the "all fans on the preset" check and force
        // "custom".
        // Uncontrolled channels are excluded for the same reason as pinned
        // ones: Apply never attaches them, so counting them would fail the
        // "all fans on the preset" check and pin the bar to "custom" forever.
        var uncontrolled = cooling.UncontrolledFanChannels;
        var pinOverrides = cooling.FanPinOverrides;
        var fanIds = channels
            .Where(c => !IsPinned(c, pinOverrides)
                && !uncontrolled.Contains(c.Id))
            .Select(c => c.Id)
            .ToHashSet();
        if (fanIds.Count == 0) return "custom";

        var curves = cooling.Curves;
        var attachment = new Dictionary<string, string>(); // fanId -> curveId
        foreach (var curve in curves)
        {
            foreach (var o in curve.Outputs)
            {
                if (fanIds.Contains(o.Id) && !attachment.ContainsKey(o.Id))
                {
                    attachment[o.Id] = curve.Id;
                }
            }
        }
        // Manual overrides only count for fans NOT already driven by a curve.
        // CurveEngine writes through DriveFanSpeed (no ManualSpeeds touch), so
        // it can't pollute the dict. But a user can still set manual on a fan
        // and then attach it to a curve via the wire-DnD, leaving a stale
        // entry that's no longer in effect. Counting those would flip a
        // perfectly-driven preset to "custom" the next time curves are saved.
        var manualUnattached = cooling.ManualSpeeds.Keys
            .Where(id => fanIds.Contains(id) && !attachment.ContainsKey(id))
            .ToHashSet();

        // A pinned fan is out of `fanIds` but is still a fan Nexus drives, so
        // its curve attachment or manual duty has to be counted here: without
        // it, pinning every curve-driven fan leaves only BIOS fans in the set
        // and derives "off" while software still drives the pinned ones.
        // Uncontrolled fans stay out - the write gate keeps them inert whatever
        // a stale attachment says.
        var pinnedDriven = channels.Any(c => IsPinned(c, pinOverrides)
            && !uncontrolled.Contains(c.Id)
            && (cooling.ManualSpeeds.ContainsKey(c.Id)
                || curves.Any(cv => cv.Outputs.Any(o => o.Id == c.Id))));

        // All fans BIOS = no attachment AND no manual override.
        if (attachment.Count == 0 && manualUnattached.Count == 0 && !pinnedDriven) return "off";

        // All fans on the same preset curve, with no manual overrides.
        if (manualUnattached.Count == 0)
        {
            foreach (var presetName in new[] { "silent", "balanced", "turbo", "max" })
            {
                var presetId = $"preset-{presetName}";
                if (fanIds.All(id => attachment.TryGetValue(id, out var cid) && cid == presetId))
                {
                    return presetName;
                }
            }
        }

        return "custom";
    }

    /// <summary>
    /// Remove every curve attachment for this fan. Used by the Manual /
    /// BIOS-release routes so the user's explicit per-fan choice isn't
    /// re-overridden by CurveEngine on the next tick (it would otherwise see
    /// the fan still in a curve's Outputs and drive it again), and so the
    /// active-preset derivation correctly sees the fan as no longer on the
    /// shared preset.
    /// </summary>
    public static void DetachFanFromCurves(string fanId, IConfigStore store)
    {
        store.Update(s =>
        {
            var removed = false;
            foreach (var curve in s.Cooling.Curves)
            {
                removed |= curve.Outputs.RemoveAll(o => o.Id == fanId) > 0;
            }
            // Undo is only invalidated by an edit that actually changed the curves.
            if (removed)
            {
                s.Cooling.ClearHeal($"detach:{fanId}");
            }
        });
    }

    /// <summary>
    /// Seed the Silent / Balanced / Turbo / Max preset curves so all four exist
    /// the first time the cooling page is opened on a fresh install, after a
    /// cooling reset (which hands the profile a blank <see cref="CoolingSettings"/>),
    /// and on the first switch into a profile reset while inactive. Runs at
    /// most once per seeded state (tracked by
    /// <see cref="CoolingSettings.CurvesSeeded"/>) and only adds curves when the
    /// profile is empty, so neither an existing install nor a user who later
    /// deletes every curve gets the presets resurrected. Fan outputs are
    /// attached separately by <see cref="Apply"/> for the active preset only.
    /// Returns true when curves were seeded.
    /// </summary>
    public static bool SeedDefaultPresetCurves(IFanControlProvider fans, IConfigStore store)
    {
        MigratePriorPresetResponseTimes(store);
        if (store.Load().Cooling.CurvesSeeded) return false;
        var inputSensor = PreferredInput(fans.GetTemperatureSources());
        var seeded = false;
        store.Update(s =>
        {
            if (s.Cooling.CurvesSeeded) return;
            // Mark first-run seeding done unconditionally: an upgraded install
            // that already has curves must not be re-checked on later boots.
            s.Cooling.CurvesSeeded = true;
            if (s.Cooling.Curves.Count > 0) return;
            foreach (var name in new[] { "silent", "balanced", "turbo", "max" })
            {
                s.Cooling.Curves.Add(BuildPresetCurve(name, inputSensor));
            }
            seeded = true;
        });
        return seeded;
    }

    /// <summary>
    /// True when a preset curve's template still matches
    /// <see cref="PresetDefaults"/> - a Flat duty for Max, Type + Graph points
    /// for the rest. Used by /cooling/curves so the SPA can gate the
    /// Reset-to-defaults button without having to mirror the default values
    /// locally. Returns false for a curve without a Preset flag, or one whose
    /// type no longer matches its preset's template.
    /// </summary>
    public static bool IsPresetCurveAtDefaults(CurveDocument c)
    {
        if (c.Preset is null) return false;
        // A curve still on the prior template reads as default before the migration reaches it.
        return MatchesPresetTemplate(c, PresetDefaults.For(c.Preset)) || IsOnPriorPresetTemplate(c);
    }

    /// <summary>Response times silent and balanced shipped with before their current defaults.</summary>
    private static readonly Dictionary<string, double> PriorPresetResponseTimes = new()
    {
        ["silent"] = 3.0,
        ["balanced"] = 1.5,
    };

    /// <summary>Moves a preset curve still on its previously shipped template to the current response time; idempotent.</summary>
    internal static bool MigratePriorPresetResponseTimes(IConfigStore store)
    {
        if (!store.Load().Cooling.Curves.Any(IsOnPriorPresetTemplate)) return false;
        var changed = false;
        store.Update(s =>
        {
            foreach (var curve in s.Cooling.Curves.Where(IsOnPriorPresetTemplate))
            {
                var prior = PriorPresetResponseTimes[curve.Preset!];
                var current = PresetDefaults.For(curve.Preset!).ResponseTime;
                curve.Graph!.ResponseTime = current;
                // The Linear block is the seeded fallback for a type switch; it moves only if it still holds the prior value.
                if (curve.Linear is { } linear && linear.ResponseTime == prior) linear.ResponseTime = current;
                changed = true;
            }
        });
        return changed;
    }

    private static bool IsOnPriorPresetTemplate(CurveDocument? c)
    {
        if (c?.Preset is not { } name || !PriorPresetResponseTimes.TryGetValue(name, out var prior)) return false;
        var d = PresetDefaults.For(name);
        return d.ResponseTime != prior && MatchesPresetTemplate(c, d with { ResponseTime = prior });
    }

    private static bool MatchesPresetTemplate(CurveDocument c, PresetCurveDefaults d)
    {
        if (IsFlatPreset(c.Preset!))
        {
            // A different duty, or a switch to a temperature-driven type, is an edit.
            return c.Type == "Flat" && c.Flat is not null && c.Flat.Speed == FlatPresetSpeed(d);
        }
        if (c.Type != "Graph" || c.Graph is null) return false;
        // Float `==` is sound here: the default points are whole numbers and
        // the drag / JSON round-trip preserves the same canonical values.
        if (c.Graph.ResponseTime != d.ResponseTime) return false;
        // Default presets carry no global scaling; a changed SpeedModifier
        // (the engine multiplies every point by it) counts as an edit.
        if (c.Graph.SpeedModifier != 1.0) return false;
        var pts = DefaultPresetPoints(d);
        if (c.Graph.Points.Count != pts.Count) return false;
        for (int i = 0; i < pts.Count; i++)
        {
            if (c.Graph.Points[i].Temp != pts[i].Temp || c.Graph.Points[i].Speed != pts[i].Speed)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Restore a Silent / Balanced / Turbo / Max preset curve to its default
    /// Linear template. Fan attachments + list position are preserved so the
    /// active preset stays in effect; only the template resets. If the curve
    /// was previously deleted, recreate it at defaults via EnsurePresetCurve.
    /// </summary>
    public static void ResetPresetCurve(string presetName, IFanControlProvider fans, IConfigStore store)
    {
        var canonical = (presetName ?? "").ToLowerInvariant();
        if (canonical is not ("silent" or "balanced" or "turbo" or "max")) return;
        var inputSensor = PreferredInput(fans.GetTemperatureSources());
        var defaults = PresetDefaults.For(canonical);

        store.Update(s =>
        {
            s.Cooling.ClearHeal($"preset-reset:{canonical}");
            // EnsurePresetCurve returns the existing curve (normalizing the
            // Preset flag) or creates a fresh one at defaults. Either way we
            // then forcibly overwrite the template fields below; the redundant
            // write on the just-created path is harmless.
            var curve = EnsurePresetCurve(s.Cooling.Curves, canonical, inputSensor);
            curve.Name = DisplayName(canonical);
            // Only overwrite the input binding when we actually have a sensor
            // to bind to - a transient LHM read during reset shouldn't strip
            // a perfectly valid existing input.
            if (inputSensor is not null)
            {
                curve.Input = new CurveInputDocument { Id = inputSensor.Id, Type = "Temperature", Device = inputSensor.Category };
            }
            curve.Linear = new LinearCurveData
            {
                ResponseTime = defaults.ResponseTime,
                MinTemp = defaults.MinTemp, MaxTemp = defaults.MaxTemp,
                MinSpeed = defaults.MinSpeed, MaxSpeed = defaults.MaxSpeed,
            };
            // Max resets to a fixed duty; the rest to their multi-point Graph. The
            // Linear params above stay populated either way as a fallback if the
            // user switches the type.
            if (IsFlatPreset(canonical))
            {
                curve.Type = "Flat";
                curve.Flat = new FlatCurveData { Speed = FlatPresetSpeed(defaults) };
                curve.Graph = null;
            }
            else
            {
                curve.Type = "Graph";
                curve.Graph = new GraphCurveData
                {
                    ResponseTime = defaults.ResponseTime,
                    SpeedModifier = 1.0,
                    Points = DefaultPresetPoints(defaults),
                };
                curve.Flat = null;
            }
            curve.Mixed = null;
        });
    }

    /// <summary>
    /// Snapshot the current per-fan curve assignment. Only fans driven by a
    /// non-preset (user) curve are recorded; fans on BIOS Control or driven
    /// by a preset curve produce no entry.
    /// </summary>
    private static Dictionary<string, string> SnapshotMapping(List<CurveDocument> curves, HashSet<string>? exclude)
    {
        var map = new Dictionary<string, string>();
        foreach (var curve in curves)
        {
            if (curve.Preset is not null) continue;
            foreach (var o in curve.Outputs)
            {
                if (exclude is null || !exclude.Contains(o.Id))
                {
                    map[o.Id] = curve.Id;
                }
            }
        }
        return map;
    }

    /// <summary>Live fan-to-curve mapping, in <see cref="CoolingSettings.CustomFanCurveAssignments"/> format. Preset curves are excluded, so a machine sitting on Silent/Balanced/Turbo/Max captures an empty map.</summary>
    public static Dictionary<string, string> CaptureFanCurveMapping(CoolingSettings cooling)
        => SnapshotMapping(cooling.Curves, null);

    private static CurveDocument EnsurePresetCurve(List<CurveDocument> curves, string presetName, TemperatureSource? inputSensor)
    {
        var existing = curves.FirstOrDefault(c => c.Id == $"preset-{presetName}");
        if (existing is not null)
        {
            // Make sure the Preset flag is set; tolerate older settings written
            // before the field existed.
            if (existing.Preset != presetName) existing.Preset = presetName;
            return existing;
        }
        var doc = BuildPresetCurve(presetName, inputSensor);
        curves.Add(doc);
        return doc;
    }

    /// <summary>
    /// A fresh preset curve at its <see cref="PresetDefaults"/> template, with
    /// no fan outputs attached. Used both to create a preset lazily on first
    /// activation and to seed all four on a blank install.
    /// </summary>
    internal static CurveDocument BuildPresetCurve(string presetName, TemperatureSource? inputSensor)
    {
        var defaults = PresetDefaults.For(presetName);
        var flat = IsFlatPreset(presetName);
        return new CurveDocument
        {
            Id = $"preset-{presetName}",
            Name = DisplayName(presetName),
            Type = flat ? "Flat" : "Graph",
            Preset = presetName,
            Input = inputSensor is null
                ? new CurveInputDocument()
                : new CurveInputDocument { Id = inputSensor.Id, Type = "Temperature", Device = inputSensor.Category },
            Outputs = new List<CurveOutputDocument>(),
            Linear = new LinearCurveData
            {
                ResponseTime = defaults.ResponseTime,
                MinTemp = defaults.MinTemp,
                MaxTemp = defaults.MaxTemp,
                MinSpeed = defaults.MinSpeed,
                MaxSpeed = defaults.MaxSpeed,
            },
            Flat = flat ? new FlatCurveData { Speed = FlatPresetSpeed(defaults) } : null,
            Graph = flat ? null : new GraphCurveData
            {
                ResponseTime = defaults.ResponseTime,
                SpeedModifier = 1.0,
                Points = DefaultPresetPoints(defaults),
            },
        };
    }

    internal static TemperatureSource? PreferredInput(IReadOnlyList<TemperatureSource> temps)
    {
        return temps.FirstOrDefault(t => t.Category == "CPU" && t.Name.Contains("Package", System.StringComparison.OrdinalIgnoreCase))
            ?? temps.FirstOrDefault(t => t.Category == "CPU")
            ?? temps.FirstOrDefault();
    }

    private static string Canonicalize(string profileName)
    {
        return (profileName ?? "").ToLowerInvariant() switch
        {
            "off" or "auto" => "off",
            "silent" => "silent",
            "balanced" => "balanced",
            "turbo" => "turbo",
            "max" => "max",
            "custom" => "custom",
            _ => "custom",
        };
    }

    /// <summary>
    /// True for the preset whose default template is a Flat curve rather than a
    /// temperature-driven Graph. Max holds one duty at every temperature, so a
    /// curve shape would only invite it to be something other than maximum.
    /// </summary>
    private static bool IsFlatPreset(string presetName) => presetName == "max";

    /// <summary>The fixed duty a Flat preset holds: the preset's own MaxSpeed.</summary>
    private static int FlatPresetSpeed(PresetCurveDefaults d) => (int)d.MaxSpeed;

    private static string DisplayName(string presetName) => presetName switch
    {
        "silent" => "Silent",
        "balanced" => "Balanced",
        "turbo" => "Turbo",
        "max" => "Max",
        _ => presetName,
    };

    private const int DefaultPresetPointCount = 5;

    /// <summary>
    /// A preset's default multi-point curve: temps spaced evenly across the
    /// preset's band, with speed eased by smootherstep so the first and last
    /// segments ramp gently and the mid-band climbs steeper. Endpoints stay on
    /// the band's corners. Whole-number rounding keeps
    /// <see cref="IsPresetCurveAtDefaults"/>'s exact comparison valid.
    /// </summary>
    private static List<Persistence.GraphPoint> DefaultPresetPoints(PresetCurveDefaults d)
    {
        var pts = new List<Persistence.GraphPoint>(DefaultPresetPointCount);
        for (int i = 0; i < DefaultPresetPointCount; i++)
        {
            double f = i / (double)(DefaultPresetPointCount - 1);
            double eased = f * f * f * (f * (f * 6 - 15) + 10);
            pts.Add(new Persistence.GraphPoint
            {
                Temp = System.Math.Round(d.MinTemp + f * (d.MaxTemp - d.MinTemp)),
                Speed = System.Math.Round(d.MinSpeed + eased * (d.MaxSpeed - d.MinSpeed)),
            });
        }
        return pts;
    }

    /// <summary>
    /// Default Linear curve parameters per preset. Preset curves are
    /// recreated from these values when the user has deleted them.
    /// Values are sourced from data/install-defaults.json via
    /// <see cref="InstallDefaults"/>.
    /// </summary>
    public readonly record struct PresetCurveDefaults(double ResponseTime, double MinTemp, double MaxTemp, double MinSpeed, double MaxSpeed);

    public static class PresetDefaults
    {
        public static PresetCurveDefaults For(string presetName)
        {
            if (InstallDefaults.Cooling.Presets.TryGetValue(presetName, out var p))
                return new(p.ResponseTime, p.MinTemp, p.MaxTemp, p.MinSpeed, p.MaxSpeed);
            // Fallback for unknown preset names (canonical guards upstream prevent this in practice).
            return new(1.0, 30, 80, 30, 100);
        }
    }
}
