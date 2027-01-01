using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Auth;
using Nexus.Service.Cooling;
using Nexus.Service.Lifecycle;
using Nexus.Service.Models;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Persistence;
using Nexus.Service.Profiles;
using Nexus.Service.Sockets;

namespace Nexus.Service.Routes;

public static class CoolingRoutes
{
    // Rail block id the cooling page renames the board's own fan headers under;
    // kept in step with nexus-web's page/deviceGroupName.ts.
    private const string MotherboardBlockId = "motherboard";

    public static void MapCoolingEndpoints(this WebApplication app)
    {
        // Curves
        app.MapGet("/cooling/curves", (Nexus.Service.Persistence.IConfigStore store) =>
        {
            var response = new GetCurvesResponse();
            store.Read(settings =>
            {
                response.GlobalSpeedModifier = settings.Cooling.GlobalSpeedModifier;
                response.Curves = settings.Cooling.Curves.Select(d =>
                {
                    var wire = CurveWireMapper.ToWire(d);
                    wire.IsDefault = d.Preset is null ? null : FanProfiles.IsPresetCurveAtDefaults(d);
                    return wire;
                }).ToList();
            });
            return response;
        }).AllowPanel();

        app.MapPost("/cooling/curves/set", (SetCurvesBody body, ICurveProvider c, IFanControlProvider f, IConfigStore store, MultiplexHub hub, FeatureGates gates) =>
        {
            if (!gates.Cooling)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Cooling });
            }
            // A Mixed curve reading its own output (directly or through a Sync
            // hop) has no defined value and would chase itself every tick.
            var cyclic = CurveOrdering.FindCycleMembers(body.Curves.ConvertAll(CurveWireMapper.ToDocument));
            if (cyclic.Count > 0)
            {
                return Results.Ok(ApiResponse.Fail($"Curve dependency cycle: {string.Join(", ", cyclic)}"));
            }

            // Clamp every stored speed to [0,100] (and the global boost) so a
            // malformed curve can't persist out-of-range values; the write
            // chokepoint clamps the physical output independently.
            c.SetCurves(CoolingSafety.Sanitize(body));
            // Recompute the active preset from the saved curve outputs so the
            // profile bar stays in sync after a manual edit in the curve list.
            var derived = FanProfiles.DerivePresetFromCurves(store, f);
            store.Update(s => s.Cooling.ActivePreset = derived);
            PanelTopics.BroadcastCooling(hub);
            return Results.Ok(ApiResponse.Ok());
        });

        // Thermal guard + auto-heal. Lint is advisory and never blocks a save.
        app.MapGet("/cooling/guard", (ThermalGuardController guard) =>
        {
            var state = guard.GetState();
#if DEV_TOOLS
            Nexus.Service.Dev.DevSimEvents.Current?.ApplyGuard(state);
#endif
            return state;
        }).AllowPanel();

        app.MapPost("/cooling/guard/config", (SetThermalGuardConfigBody body, ThermalGuardController guard, FeatureGates gates) =>
        {
            if (!gates.Cooling)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Cooling });
            }
            var (result, error) = guard.SetConfig(body);
#if DEV_TOOLS
            if (result is not null)
            {
                Nexus.Service.Dev.DevSimEvents.Current?.ApplyGuard(result);
            }
#endif
            return error is not null ? Results.Ok(ApiResponse.Fail(error)) : Results.Ok(result);
        });

        app.MapPost("/cooling/guard/trip/acknowledge", (ThermalGuardController guard, FeatureGates gates) =>
        {
            if (!gates.Cooling)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Cooling });
            }
#if DEV_TOOLS
            // A simulated ended trip is acknowledged by ending the sim only: the real trip, if any, is not touched.
            if (Nexus.Service.Dev.DevSimEvents.Current is { } sim && sim.IsActive(Nexus.Service.Dev.DevSimEvents.GuardEndedTrip))
            {
                sim.Stop(Nexus.Service.Dev.DevSimEvents.GuardEndedTrip);
                var current = guard.GetState();
                sim.ApplyGuard(current);
                return Results.Ok(current);
            }
#endif
            var (result, error) = guard.AcknowledgeTrip();
#if DEV_TOOLS
            if (result is not null)
            {
                Nexus.Service.Dev.DevSimEvents.Current?.ApplyGuard(result);
            }
#endif
            return error is not null ? Results.Ok(ApiResponse.Fail(error)) : Results.Ok(result);
        });

        // Ends full-speed cooling mode (watchdog latch, trip or escalation). 200 with Error set and no state when nothing is active.
        app.MapPost("/cooling/guard/restore", (ThermalGuardController guard, FeatureGates gates) =>
        {
            if (!gates.Cooling)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Cooling });
            }
            var (result, error) = guard.RestoreCurves();
            return error is not null ? Results.Ok(ApiResponse.Fail(error)) : Results.Ok(result);
        });

        app.MapPost("/cooling/curves/lint", (SetCurvesBody body, ThermalGuardController guard) =>
            guard.Lint(body));

        app.MapPost("/cooling/heal", (ThermalGuardController guard, FeatureGates gates) =>
        {
            if (!gates.Cooling)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Cooling });
            }
            return Results.Ok(guard.HealNow(automatic: false));
        });

        app.MapPost("/cooling/heal/keep", (ThermalGuardController guard, FeatureGates gates) =>
        {
            if (!gates.Cooling)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Cooling });
            }
#if DEV_TOOLS
            // Keep or Undo on a simulated pending heal ends the sim only: a real pending heal is not touched.
            if (Nexus.Service.Dev.DevSimEvents.Current is { } sim && sim.IsActive(Nexus.Service.Dev.DevSimEvents.GuardPendingHeal))
            {
                sim.Stop(Nexus.Service.Dev.DevSimEvents.GuardPendingHeal);
                return Results.Ok(guard.GetState().Heal);
            }
#endif
            return Results.Ok(guard.Keep());
        });

        app.MapPost("/cooling/heal/undo", (ThermalGuardController guard, FeatureGates gates) =>
        {
            if (!gates.Cooling)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Cooling });
            }
#if DEV_TOOLS
            if (Nexus.Service.Dev.DevSimEvents.Current is { } sim && sim.IsActive(Nexus.Service.Dev.DevSimEvents.GuardPendingHeal))
            {
                sim.Stop(Nexus.Service.Dev.DevSimEvents.GuardPendingHeal);
                return Results.Ok(guard.GetState().Heal);
            }
#endif
            return Results.Ok(guard.Undo());
        });

        // Fan control
        app.MapGet("/cooling/fans", (IFanControlProvider f, IConfigStore store) =>
        {
            var channels = new List<FanChannel>(f.GetFanChannels());
            var cooling = store.Load().Cooling;
            var names = cooling.FanNames;
            foreach (var ch in channels)
            {
                if (names.TryGetValue(ch.Id, out var custom))
                {
                    ch.OriginalName = ch.Name;
                    ch.Name = custom;
                }
                // A hub group header has no channel of its own, so its rename is
                // stored under the device id and surfaces as the group name every
                // channel on that device carries.
                if (ch.DeviceId is { } devId && names.TryGetValue(devId, out var deviceCustom))
                {
                    ch.OriginalDeviceName = ch.DeviceName;
                    ch.DeviceName = deviceCustom;
                }
                // The board's headers carry no device, so the page groups them under
                // a synthetic block it names from system specs; a rename of that
                // block is stored under the block id and has nothing to fall back to.
                else if (ch.DeviceId is null && names.TryGetValue(MotherboardBlockId, out var blockCustom))
                {
                    ch.DeviceName = blockCustom;
                }
                ch.Pinned = FanProfiles.IsPinned(ch, cooling.FanPinOverrides);
                ch.Controlled = cooling.UncontrolledFanChannels.Count == 0
                    || !cooling.UncontrolledFanChannels.Contains(ch.Id);
                // An explicit user assignment wins; otherwise a GPU fan reports its
                // role from the hardware. Derived per read, never persisted, so
                // re-detection on new hardware just re-derives it.
                ch.Role = cooling.FanRoles.TryGetValue(ch.Id, out var role) ? role
                    : ch.IsGpu ? FanRoleKind.Gpu
                    : FanRoleKind.None;
                ch.Offset = cooling.FanOffsets.TryGetValue(ch.Id, out var offset) ? offset : 0;
                ch.SeriesId = Nexus.Service.Monitoring.History.MetricsHistory.SanitizeId(ch.Id);
            }
            return new GetFanChannelsResponse { Channels = channels, Groups = cooling.FanGroups };
        }).AllowPanel();

        // Whole-list replace, mirroring /devices/lighting-devices/groups: the
        // page owns group order and membership.
        app.MapPut("/cooling/fan-groups", (
            Nexus.Service.Models.Devices.SetDeviceGroupsBody body,
            IConfigStore store,
            MultiplexHub hub) =>
        {
            var groups = Nexus.Service.Common.DeviceGroupList.Sanitize(body.Groups);
            store.Update(s => s.Cooling.FanGroups = groups);
            PanelTopics.BroadcastCooling(hub);
            return Results.Ok(new Nexus.Service.Models.Devices.SetDeviceGroupsBody { Groups = groups });
        });

        app.MapGet("/cooling/sources", (IFanControlProvider f) =>
            new GetTemperatureSourcesResponse { Sources = new(f.GetTemperatureSources()) }).AllowPanel();

        app.MapPost("/cooling/fan/{id}/speed", (string id, SetFanSpeedBody body, IFanControlProvider f, Nexus.Service.Persistence.IConfigStore store, MultiplexHub hub, Nexus.Service.Telemetry.ITelemetry telemetry, FeatureGates gates) =>
        {
            if (!gates.Cooling)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Cooling });
            }
            id = Uri.UnescapeDataString(id);
            // A channel the user marked not controlled takes no write, so
            // recording a Manual intent for it would be a lie the UI reads back
            // as a mode - and CurveEngine would replay that duty the moment
            // control came back. Report what is actually true instead.
            if (!FanControlledState.IsControlled(id, store.Load()))
            {
                return Results.Ok(new SetFanSpeedResponse { ChannelId = id, Speed = 0, Mode = Nexus.Service.Models.Cooling.FanModes.Auto });
            }
            // Detach from any curve first. Otherwise CurveEngine would
            // re-drive the fan on the next tick (silent overriding the user's
            // manual choice) and the active-preset derivation would still
            // count this fan as on the shared preset, leaving the chip lit.
            FanProfiles.DetachFanFromCurves(id, store);
            var actual = f.SetFanSpeed(id, body.Speed);
            store.Update(s => s.Cooling.ManualSpeeds[id] = actual);
            var derivedAfterSpeed = FanProfiles.DerivePresetFromCurves(store, f);
            store.Update(s => s.Cooling.ActivePreset = derivedAfterSpeed);
            PanelTopics.BroadcastCooling(hub);
            CaptureFanWrite(telemetry, body, actual);
            return Results.Ok(new SetFanSpeedResponse { ChannelId = id, Speed = actual, Mode = Nexus.Service.Models.Cooling.FanModes.Manual });
        });

        app.MapPost("/cooling/fan/{id}/auto", (string id, IFanControlProvider f, Nexus.Service.Persistence.IConfigStore store, MultiplexHub hub, FeatureGates gates) =>
        {
            if (!gates.Cooling)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Cooling });
            }
            id = Uri.UnescapeDataString(id);
            // Same rationale as /speed: drop any curve attachment so the BIOS
            // release actually persists past the next CurveEngine tick, and so
            // derivation sees this fan as truly off-preset.
            FanProfiles.DetachFanFromCurves(id, store);
            f.ReleaseFan(id);
            store.Update(s => s.Cooling.ManualSpeeds.Remove(id));
            var derivedAfterAuto = FanProfiles.DerivePresetFromCurves(store, f);
            store.Update(s => s.Cooling.ActivePreset = derivedAfterAuto);
            PanelTopics.BroadcastCooling(hub);
            return Results.Ok(ApiResponse.Ok());
        });

        app.MapPost("/cooling/fan/{id}/controlled", (string id, SetFanControlledBody body, IFanControlProvider f, Nexus.Service.Persistence.IConfigStore store, MultiplexHub hub, FeatureGates gates, Nexus.Service.Diagnostics.Alerts.SensorAlertEngine? alerts = null, Nexus.Service.Diagnostics.Cooling.CoolingStallDetector? stalls = null) =>
        {
            if (!gates.Cooling)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Cooling });
            }
            id = Uri.UnescapeDataString(id);
            // Same guard as /pin: nothing prunes this list, so an id that was
            // never a channel would sit in it with no UI affordance to clear it.
            var channel = f.GetFanChannels().FirstOrDefault(c => c.Id == id);
            if (channel is null)
            {
                return Results.BadRequest(new ApiResponse { Error = true, Msg = "Unknown fan channel" });
            }
            var wasControlled = FanControlledState.IsControlled(id, store.Load());
            FanControlledState.Apply(id, body.Controlled, f, store);
            if (!string.Equals(channel.Kind, FanKinds.Pump, StringComparison.Ordinal))
            {
                if (body.Controlled)
                {
                    // Only a real off-to-on flip (or the watchlist's own switch) unmutes, so a no-op "controlled" from a
                    // group action never unmutes fans that were already controlled. The legacy per-fan mute would otherwise keep the watchlist entry off.
                    if (!wasControlled || body.Unmute)
                    {
                        var muted = Nexus.Service.Diagnostics.Alerts.BuiltInSensorRules.FanComponentPrefix + id;
                        store.Update(s => s.Diagnostics.IgnoredComponents?.RemoveAll(x => x == muted));
                    }
                }
                else
                {
                    // Without waiting for the feeder's next pass, so a held stall leaves the health read at once.
                    stalls?.Forget(id);
                }
            }
            // The watchlist's fan entry reads its on/off from this flag, so its topic refires.
            alerts?.Reconcile();
            PanelTopics.BroadcastCooling(hub);
            return Results.Ok(ApiResponse.Ok());
        });

        app.MapPost("/cooling/fan/{id}/name", (string id, SetFanNameBody body, IConfigStore store, MultiplexHub hub) =>
        {
            // No existence check: the id is either a channel the list handed the
            // UI or the device id of one of its group headers, and re-enumerating
            // the hardware to validate a string write buys nothing.
            id = Uri.UnescapeDataString(id);
            // A wireless chain's name is shared with the lighting list, whose own
            // older entry for it is dropped so the new name is the one it shows.
            var chain = Nexus.Service.Lighting.LightingDeviceNames.IsWirelessChainId(id);
            store.Update(s =>
            {
                if (chain)
                {
                    Nexus.Service.Lighting.LightingDeviceNames.SetName(s, id, body.Name);
                }
                else if (string.IsNullOrWhiteSpace(body.Name))
                {
                    s.Cooling.FanNames.Remove(id);
                }
                else
                {
                    s.Cooling.FanNames[id] = body.Name.Trim();
                }
            });
            if (chain)
            {
                PanelTopics.BroadcastLighting(hub);
            }
            PanelTopics.BroadcastCooling(hub);
            return Results.Ok(ApiResponse.Ok());
        });

        app.MapPost("/cooling/fan/{id}/pin", (string id, SetFanPinBody body, IFanControlProvider f, IConfigStore store, MultiplexHub hub) =>
        {
            id = Uri.UnescapeDataString(id);
            var ch = f.GetFanChannels().FirstOrDefault(c => c.Id == id);
            if (ch is null)
            {
                return Results.BadRequest(new ApiResponse { Error = true, Msg = "Unknown fan channel" });
            }

            FanProfiles.SetPinOverride(ch, body.Pinned, store);

            // Pinning/unpinning never moves a fan; only re-derive the active
            // preset label so it stays truthful for future applies.
            var derived = FanProfiles.DerivePresetFromCurves(store, f);
            store.Update(s => s.Cooling.ActivePreset = derived);
            PanelTopics.BroadcastCooling(hub);
            return Results.Ok(ApiResponse.Ok());
        }).AllowPanel();

        app.MapPost("/cooling/fan/{id}/offset", (string id, SetFanOffsetBody body, IFanControlProvider f, IConfigStore store, MultiplexHub hub, FeatureGates gates) =>
        {
            if (!gates.Cooling)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Cooling });
            }
            id = Uri.UnescapeDataString(id);
            if (!f.GetFanChannels().Any(c => c.Id == id))
            {
                return Results.BadRequest(new ApiResponse { Error = true, Msg = "Unknown fan channel" });
            }

            var offset = Math.Clamp(body.Offset, -CoolingSafety.MaxDuty, CoolingSafety.MaxDuty);
            store.Update(s =>
            {
                // No entry rather than a zero, so the dictionary only holds
                // real deviations.
                if (offset == 0)
                {
                    s.Cooling.FanOffsets.Remove(id);
                }
                else
                {
                    s.Cooling.FanOffsets[id] = offset;
                }
            });
            PanelTopics.BroadcastCooling(hub);
            return Results.Ok(ApiResponse.Ok());
        }).AllowPanel();

        app.MapPost("/cooling/fan/{id}/role", (string id, SetFanRoleBody body, IFanControlProvider f, IConfigStore store, MultiplexHub hub) =>
        {
            id = Uri.UnescapeDataString(id);
            var ch = f.GetFanChannels().FirstOrDefault(c => c.Id == id);
            if (ch is null)
            {
                return Results.BadRequest(new ApiResponse { Error = true, Msg = "Unknown fan channel" });
            }

            var role = body.Role?.ToLowerInvariant() ?? FanRoleKind.None;
            if (!FanRoleKind.Valid.Contains(role))
            {
                return Results.BadRequest(new ApiResponse { Error = true, Msg = "Invalid fan role" });
            }

            FanProfiles.SetFanRole(ch, role, store);
            PanelTopics.BroadcastCooling(hub);
            return Results.Ok(ApiResponse.Ok());
        }).AllowPanel();

        // Profiles
        app.MapGet("/cooling/profiles", (IConfigStore store) =>
            new GetProfilesResponse
            {
                Profiles = FanProfiles.GetBuiltInProfiles(),
                Active = store.Load().Cooling.ActivePreset,
            }).AllowPanel();

        app.MapPost("/cooling/profile/{name}", (string name, string? source, IFanControlProvider f, Nexus.Service.Persistence.IConfigStore store, MultiplexHub hub, Nexus.Service.Telemetry.ITelemetry telemetry, FeatureGates gates) =>
        {
            if (!gates.Cooling)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Cooling });
            }
            var profile = FanProfiles.GetBuiltInProfiles()
                .Find(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            // "auto" is accepted as a synonym for "off" via FanProfiles.Apply itself.
            var isAutoSynonym = string.Equals(name, "auto", StringComparison.OrdinalIgnoreCase);
            if (profile is null && !isAutoSynonym)
            {
                return Results.BadRequest(new ApplyProfileResponse { Error = true, Msg = $"Unknown profile: {name}" });
            }
            var requested = isAutoSynonym ? "off" : profile!.Name;
            var applied = FanProfiles.Apply(requested, f, store);
            PanelTopics.BroadcastCooling(hub);
            if (ShouldCapturePreset(source))
            {
                telemetry.Capture(Nexus.Service.Telemetry.TelemetryEvents.FanCurveApplied, ("preset", requested));
            }
            return Results.Ok(new ApplyProfileResponse { Applied = applied });
        }).AllowPanel();

        // Reset a Silent / Balanced / Turbo / Max preset curve to its default
        // type + Linear parameters. Fan attachments stay intact so the active
        // preset doesn't flip to "custom" as a side effect of the reset.
        app.MapPost("/cooling/profile/{name}/reset", (string name, IFanControlProvider f, IConfigStore store, MultiplexHub hub, FeatureGates gates) =>
        {
            if (!gates.Cooling)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Cooling });
            }
            var canonical = (name ?? "").ToLowerInvariant();
            if (canonical is not ("silent" or "balanced" or "turbo" or "max"))
            {
                return Results.BadRequest(new ApiResponse { Error = true, Msg = $"Cannot reset preset: {name}" });
            }
            FanProfiles.ResetPresetCurve(canonical, f, store);
            PanelTopics.BroadcastCooling(hub);
            return Results.Ok(ApiResponse.Ok());
        }).AllowPanel();

        // User-saved presets. Distinct from the built-in modes above: a preset
        // stores fan-to-curve assignments plus which mode was active, and
        // activating one replays that through FanProfiles.Apply.
        app.MapGet("/cooling/presets", (IConfigStore store) =>
        {
            var cooling = store.Load().Cooling;
            return new CoolingPresetsResponse
            {
                Presets = cooling.Presets.ConvertAll(ToPresetDto),
                ActiveId = cooling.ActivePresetId,
            };
        }).AllowPanel();

        app.MapPost("/cooling/presets", (CreateCoolingPresetBody body, IFanControlProvider f, IConfigStore store, MultiplexHub hub, FeatureGates gates) =>
        {
            var name = (body.Name ?? "").Trim();
            if (name.Length == 0)
            {
                return Results.BadRequest(new CreateCoolingPresetResponse { Error = true, Msg = "Preset name required" });
            }
            if (body.Fresh && !gates.Cooling)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Cooling });
            }
            var cooling = store.Load().Cooling;
            if (cooling.Presets.Count >= CoolingPresets.Cap)
            {
                return Results.BadRequest(new CreateCoolingPresetResponse { Error = true, Msg = $"Preset cap of {CoolingPresets.Cap} reached" });
            }
            var fresh = PresetListRules.StartsFresh(body.Fresh, cooling.Presets.Exists(p => p.Id == cooling.ActivePresetId));
            Nexus.Service.Persistence.CoolingPreset created = null!;
            store.Update(s =>
            {
                if (!fresh)
                {
                    created = CoolingPresets.SaveLive(s.Cooling, name);
                    return;
                }
                created = CoolingPresets.CreateFresh(Guid.NewGuid().ToString("n"), name);
                if (s.Cooling.Presets.Find(p => p.Id == s.Cooling.ActivePresetId) is { } outgoing)
                {
                    CoolingPresets.CaptureInto(outgoing, s.Cooling);
                }
                // Fresh leaves the active id to Activate, which sets it once the defaults are applied.
                s.Cooling.Presets.Add(created);
            });
            if (fresh)
            {
                // The live fans still follow the old configuration; replay the defaults so the active preset matches them.
                if (!CoolingPresets.Activate(created.Id, store, f))
                {
                    return Results.NotFound(new ApiResponse { Error = true, Msg = "Preset not found" });
                }
                PanelTopics.BroadcastCooling(hub);
            }
            return Results.Ok(new CreateCoolingPresetResponse { Preset = ToPresetDto(created), ActiveId = created.Id });
        }).AllowPanel();

        app.MapPut("/cooling/presets/active", (SetActiveCoolingPresetBody body, IConfigStore store) =>
        {
            store.Update(s => s.Cooling.ActivePresetId = body.Id);
            return Results.Ok(ApiResponse.Ok());
        }).AllowPanel();

        app.MapPut("/cooling/presets/{id}", (string id, UpdateCoolingPresetBody body, IConfigStore store) =>
        {
            if (store.Load().Cooling.Presets.Find(p => p.Id == id) is null)
            {
                return Results.NotFound(new ApiResponse { Error = true, Msg = "Preset not found" });
            }
            store.Update(s =>
            {
                var preset = s.Cooling.Presets.Find(p => p.Id == id);
                if (preset is null) return;
                var name = (body.Name ?? "").Trim();
                if (name.Length > 0) preset.Name = name;
                if (body.SaveCurrent) CoolingPresets.CaptureInto(preset, s.Cooling);
            });
            return Results.Ok(ApiResponse.Ok());
        }).AllowPanel();

        app.MapDelete("/cooling/presets/{id}", (string id, IFanControlProvider f, IConfigStore store, MultiplexHub hub, FeatureGates gates) =>
        {
            // Cooling off cannot drive the neighbor, and leaving the deleted configuration live and unowned would resurrect it on the next save.
            var current = store.Load().Cooling;
            if (!gates.Cooling && current.ActivePresetId == id && current.Presets.Count > 1 && current.Presets.Exists(p => p.Id == id))
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Cooling });
            }
            string? next = null;
            store.Update(s =>
            {
                var index = s.Cooling.Presets.FindIndex(p => p.Id == id);
                if (index < 0) return;
                s.Cooling.Presets.RemoveAt(index);
                if (s.Cooling.ActivePresetId != id) return;
                s.Cooling.ActivePresetId = null;
                var nextIndex = PresetListRules.NextAfterDelete(index, s.Cooling.Presets.Count);
                next = nextIndex >= 0 ? s.Cooling.Presets[nextIndex].Id : null;
            });
            // Re-read: cooling can be turned off between the check above and here.
            if (next is not null && gates.Cooling && CoolingPresets.Activate(next, store, f))
            {
                PanelTopics.BroadcastCooling(hub);
            }
            return Results.Ok(new DeleteCoolingPresetResponse { ActiveId = store.Load().Cooling.ActivePresetId });
        }).AllowPanel();

        app.MapPost("/cooling/presets/{id}/activate", (string id, IFanControlProvider f, IConfigStore store, MultiplexHub hub, FeatureGates gates) =>
        {
            if (!gates.Cooling)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Cooling });
            }
            if (!CoolingPresets.Activate(id, store, f))
            {
                return Results.NotFound(new ApiResponse { Error = true, Msg = "Preset not found" });
            }
            PanelTopics.BroadcastCooling(hub);
            return Results.Ok(ApiResponse.Ok());
        }).AllowPanel();

        app.MapGet("/cooling/presets/{id}/export", (string id, IConfigStore store) =>
        {
            var cooling = store.Load().Cooling;
            var preset = cooling.Presets.Find(p => p.Id == id);
            if (preset is null)
            {
                return Results.NotFound(ApiResponse.Fail("Preset not found"));
            }
            var snapshot = preset;
            if (cooling.ActivePresetId == id)
            {
                snapshot = new Nexus.Service.Persistence.CoolingPreset { Id = preset.Id, Name = preset.Name };
                CoolingPresets.CaptureInto(snapshot, cooling);
            }
            var bytes = Nexus.Service.Profiles.PresetPackage.WriteCooling(snapshot, cooling.Curves);
            var fileName = Nexus.Service.Profiles.PresetPackage.SafeExportFileName(snapshot.Name) + ".nexus-preset";
            return Results.File(bytes, "application/zip", fileName);
        }).LocalhostOnly();

        app.MapPost("/cooling/presets/import", async (HttpContext ctx, IFanControlProvider f, IConfigStore store, MultiplexHub hub, FeatureGates gates) =>
        {
            if (!CoolingPresetsFit(store.Load().Cooling))
            {
                return Results.BadRequest(ApiResponse.Fail(Nexus.Service.Profiles.PresetPackageError.CapReached));
            }
            var liveName = ctx.Request.Query["liveName"].ToString();
            using var body = await Nexus.Service.Profiles.PresetPackage.ReadRequestBodyAsync(ctx);
            if (body is null)
            {
                return Results.BadRequest(ApiResponse.Fail(Nexus.Service.Profiles.PresetPackageError.InvalidFile));
            }
            var read = Nexus.Service.Profiles.PresetPackage.Read(body, Nexus.Service.Profiles.PresetPackageKind.Cooling);
            if (!read.Ok)
            {
                return Results.BadRequest(ApiResponse.Fail(read.ErrorCode!));
            }

            var capped = false;
            Nexus.Service.Persistence.CoolingPreset? created = null;
            // Read outside the store update: a sensor read can wait on hardware.
            var sources = ImportedCurveInputs.ReadSources(f);
            store.Update(s =>
            {
                if (!CoolingPresetsFit(s.Cooling))
                {
                    capped = true;
                    return;
                }
                if (s.Cooling.Presets.Find(p => p.Id == s.Cooling.ActivePresetId) is { } outgoing)
                {
                    CoolingPresets.CaptureInto(outgoing, s.Cooling);
                }
                else
                {
                    PresetListRules.SaveLiveIfNone(false, liveName, s.Cooling.Presets.ConvertAll(p => p.Name), name => CoolingPresets.SaveLive(s.Cooling, name));
                }
                if (read.Manifest!.CoolingCurves is not null)
                {
                    var existingIds = new HashSet<string>(s.Cooling.Curves.Select(c => c.Id), StringComparer.Ordinal);
                    var added = new List<Nexus.Service.Persistence.CurveDocument>();
                    foreach (var curve in read.Manifest.CoolingCurves)
                    {
                        if (!string.IsNullOrWhiteSpace(curve.Id) && existingIds.Add(curve.Id))
                        {
                            added.Add(curve);
                        }
                    }
                    Nexus.Service.Cooling.ImportedCurveInputs.RebindAndLog(added, sources);
                    s.Cooling.Curves.AddRange(added);
                }
                var uniqueName = Nexus.Service.Profiles.PresetPackage.DedupeName(
                    read.Manifest.Name,
                    s.Cooling.Presets.Select(p => p.Name),
                    maxLength: 20);
                var incoming = read.Manifest.Cooling!;
                incoming.Id = Guid.NewGuid().ToString("n");
                incoming.Name = uniqueName;
                created = incoming;
                s.Cooling.Presets.Add(created);
            });
            if (capped || created is null)
            {
                return Results.BadRequest(ApiResponse.Fail(Nexus.Service.Profiles.PresetPackageError.CapReached));
            }
            if (gates.Cooling)
            {
                CoolingPresets.Activate(created.Id, store, f);
                PanelTopics.BroadcastCooling(hub);
            }
            return Results.Ok(new CreateCoolingPresetResponse { Preset = ToPresetDto(created), ActiveId = store.Load().Cooling.ActivePresetId ?? created.Id });
        }).LocalhostOnly();

        // Calibration - fire-and-forget, poll status
        app.MapPost("/cooling/calibrate", (StartCalibrationBody body, IFanControlProvider f, CalibrationRunner runner, FeatureGates gates) =>
        {
            if (!gates.Cooling)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Cooling });
            }
            var started = runner.Start(f, body.FanIds);
            return Results.Ok(new CalibrationStartResponse { SessionId = started ? "active" : "", Error = !started, Msg = started ? "Ok" : "Calibration already running" });
        });

        // The last run's results, not every calibration ever stored: a fan whose
        // chip has since stopped enumerating is not part of "calibration
        // complete", and the panel rendered those stale keys as raw LHM ids.
        // Each live fan's stored calibration ships on its channel in /cooling/fans.
        app.MapGet("/cooling/calibration/results", (CalibrationRunner runner) =>
            new GetCalibrationsResponse { Calibrations = runner.Results.ToList() }).AllowPanel();

        // Status summary
        app.MapGet("/cooling/status", (IFanControlProvider f, CalibrationRunner runner, Nexus.Service.Persistence.IConfigStore store) =>
        {
            var channels = f.GetFanChannels();
            var curveCount = 0;
            store.Read(settings => curveCount = settings.Cooling.Curves.Count);
            return new CoolingStatusResponse
            {
                Calibrating = runner.State == CalibrationState.Running,
                CalibrationState = runner.State.ToString().ToLowerInvariant(),
                ActiveCurves = curveCount,
                FanCount = channels.Count,
                ManualFans = channels.Count(c => c.Mode == Nexus.Service.Models.Cooling.FanModes.Manual),
                ActiveCurveFanCount = channels.Count(c => c.Mode == Nexus.Service.Models.Cooling.FanModes.Curve),
            };
        }).AllowPanel();
    }

    /// <summary>Room for one more preset, plus the live configuration's own when no preset is active.</summary>
    private static bool CoolingPresetsFit(CoolingSettings cooling) =>
        PresetListRules.Fits(cooling.Presets.Count, cooling.Presets.Exists(p => p.Id == cooling.ActivePresetId), CoolingPresets.Cap);

    private static CoolingPresetDto ToPresetDto(Nexus.Service.Persistence.CoolingPreset p) => new()
    {
        Id = p.Id,
        Name = p.Name,
        Mode = p.Mode,
    };

    // A missing or unrecognized source is a deliberate user pick, so an old
    // client keeps reporting. Only the named automatic sources change the decision.
    internal static void CaptureFanWrite(Nexus.Service.Telemetry.ITelemetry telemetry, SetFanSpeedBody body, int actual)
    {
        if (CoolingIntentSources.Is(body.Source, CoolingIntentSources.Undo))
        {
            return;
        }
        if (CoolingIntentSources.Is(body.Source, CoolingIntentSources.Seed))
        {
            telemetry.Capture(Nexus.Service.Telemetry.TelemetryEvents.FanControlTaken,
                ("target", CoolingIntentSources.SafeTarget(body.Target)));
            return;
        }
        telemetry.Capture(Nexus.Service.Telemetry.TelemetryEvents.FanSpeedSet, ("speed", actual));
    }

    internal static bool ShouldCapturePreset(string? source) =>
        !CoolingIntentSources.Is(source, CoolingIntentSources.ExitOff)
        && !CoolingIntentSources.Is(source, CoolingIntentSources.Undo);
}
