using System;
using System.Collections.Generic;
using Nexus.Service.Auth;
using Nexus.Service.Devices;
using Nexus.Service.Lifecycle;
using Nexus.Service.Models;
using Nexus.Service.Models.Devices;

namespace Nexus.Service.Routes;

public static partial class DevicesRoutes
{
    // Mirrors a layouts map into the live engine frames. Devices absent from the
    // map fall back to provider-computed defaults (same behavior as DELETE /layouts).
    private static void MirrorLayoutsToEngine(
        Dictionary<string, Nexus.Service.Persistence.DeviceLayout> layouts,
        ILightingDeviceProvider lightingProvider,
        Nexus.Service.Lighting.Engine.LightingEngine engine)
    {
        var fresh = lightingProvider.GetAll();
        foreach (var frame in engine.Devices)
        {
            if (layouts.TryGetValue(frame.Id, out var layout))
            {
                frame.X = layout.X;
                frame.Y = layout.Y;
                frame.W = layout.W;
                frame.H = layout.H;
                frame.Rotation = layout.Rotation;
            }
            else
            {
                foreach (var freshDev in fresh.Devices)
                {
                    if (freshDev.Id == frame.Id)
                    {
                        frame.X = freshDev.CanvasX;
                        frame.Y = freshDev.CanvasY;
                        frame.W = freshDev.CanvasW;
                        frame.H = freshDev.CanvasH;
                        frame.Rotation = freshDev.CanvasRotation;
                        break;
                    }
                }
            }
        }
    }

    // LiveEngineSync covers every mode a profile switch can restore; a preset
    // can additionally carry Off, which it has no arm for.
    private static void EngageLook(
        Nexus.Service.Persistence.LightingPresetLook look,
        Nexus.Service.Persistence.IConfigStore store,
        Nexus.Service.Lighting.ILightingProvider lighting)
    {
        // Runs for every mode, including the Off arm below that never reaches
        // LiveEngineSync, so a later switch to Mirror or Media picks up this
        // preset's filter rather than the outgoing one.
        Nexus.Service.Lifecycle.LiveEngineSync.ApplyPostProcess(store, lighting);

        var sync = (look.Sync ?? "").ToLowerInvariant();
        if (sync.Length == 0)
        {
            // Matches LiveEngineSync: only "none" means off, a blank mode is inert.
            return;
        }
        if (sync == "none")
        {
            lighting.StopAll();
            return;
        }
        Nexus.Service.Lifecycle.LiveEngineSync.ApplyLighting(store, lighting);
    }

    // Mirror the live per-device power + ignore state into the active preset so
    // a toggle from any surface lands in the preset the user is sitting on.
    /// <summary>
    /// Card ids whose Nexus Control state moves together with this one: every
    /// port of a SmartHub, every link of a chained port, otherwise the card.
    /// </summary>
    private static List<string> ControlGroup(string cardId,
        Nexus.Service.Lighting.Zones.ZoneTopology topology,
        Nexus.Service.Persistence.NexusSettings settings)
    {
        var found = topology.FindZone(cardId, settings);
        if (found is null) return [cardId];
        var (structure, _) = found.Value;
        var group = new List<string>();
        // The SmartHub's firmware animation is all-or-nothing, so one controlled
        // port keeps the hub streaming and a port beside it can only go black.
        var hubId = Nexus.Service.Lighting.SmartHubLightingDeviceProvider.HubIdOf(structure.DeviceId);
        if (hubId is not null)
        {
            foreach (var s in topology.AllStructures())
            {
                if (Nexus.Service.Lighting.SmartHubLightingDeviceProvider.HubIdOf(s.DeviceId) != hubId) continue;
                foreach (var zone in topology.ZonesFor(s, settings)) group.Add(zone.Id);
            }
            return group.Count > 0 ? group : [cardId];
        }
        if (Nexus.Service.Lighting.Zones.ZoneResolution.ChainOwnedSegments(structure, settings).Count == 0)
            return [cardId];
        foreach (var zone in topology.ZonesFor(structure, settings)) group.Add(zone.Id);
        return group.Count > 0 ? group : [cardId];
    }

    internal static void CaptureDeviceStateIntoActive(Nexus.Service.Persistence.IConfigStore store)
    {
        store.Update(s =>
        {
            var id = s.Lighting.ActiveLayoutPresetId;
            if (string.IsNullOrEmpty(id))
            {
                return;
            }
            var preset = s.Lighting.LayoutPresets.Find(p => p.Id == id);
            if (preset is null)
            {
                return;
            }
            // Only on an actual change: undo/redo replays every device's power
            // before switching preset, which would otherwise rewrite the
            // outgoing preset's state on the way past.
            if (!SameIds(preset.DisabledDevices, s.Devices.DisabledLightingDevices))
            {
                preset.DisabledDevices = new List<string>(s.Devices.DisabledLightingDevices);
            }
            if (!SameIds(preset.UncontrolledDevices, s.Devices.UncontrolledLightingDevices))
            {
                preset.UncontrolledDevices = new List<string>(s.Devices.UncontrolledLightingDevices);
            }
            // Assignments and scales have no cheap equality, and unlike the id
            // lists above they are not replayed on undo/redo, so a straight
            // copy cannot rewrite the outgoing preset on the way past.
            preset.DevicePins = DeepCopyPins(s.Lighting.DevicePins);
            preset.DevicePrefs = DeepCopyDevicePrefs(s.Devices.LightingDevicePrefs);
            RecordKeebBrightness(preset.DevicePrefs, s);
        });
    }

    private static string? StillRefusal(string id, Nexus.Service.Persistence.IConfigStore store, Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdHub galleon)
    {
        if (galleon.Attached?.DeviceId != id) return "not-connected";
        return store.Load().Devices.SaveToDeviceLightingDevices.Contains(id) ? null : "saving-off";
    }

    private static IResult StillJson(GalleonStillResponse response) =>
        Results.Json(response, Nexus.Service.Serialization.AppJsonContext.Default.GalleonStillResponse);

    private static bool SameIds(List<string>? stored, List<string> live)
    {
        if (stored is null || stored.Count != live.Count)
        {
            return false;
        }
        for (var i = 0; i < live.Count; i++)
        {
            if (stored[i] != live[i])
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Copies the preset list before reading it outside the store's
    /// update lock, which another thread can be inside.</summary>
    private static List<Nexus.Service.Persistence.LayoutPreset> SnapshotPresets(
        Nexus.Service.Persistence.NexusSettings settings)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new List<Nexus.Service.Persistence.LayoutPreset>(settings.Lighting.LayoutPresets);
            }
            catch (InvalidOperationException) when (attempt < 2)
            {
            }
        }
    }

    // A pick off the running-apps list already carries the process name; a
    // Start-menu pick carries a display name the focus signal never reports.
    internal static string ResolveBindingProcessName(string appId, Nexus.Service.Activity.IShortcutsProvider shortcuts)
    {
        const string RunningPrefix = "proc:";
        if (appId.StartsWith(RunningPrefix, StringComparison.Ordinal))
        {
            return Nexus.Service.Lighting.AppPresetMatching.ProcessKey(appId[RunningPrefix.Length..]);
        }
        try
        {
            return Nexus.Service.Lighting.AppPresetMatching.ProcessKey(shortcuts.ResolveProcessName(appId));
        }
        catch
        {
            return "";
        }
    }

    private static LayoutPresetDto ToDto(Nexus.Service.Persistence.LayoutPreset p) =>
        new()
        {
            Id = p.Id,
            Name = p.Name,
            Layouts = p.Layouts,
            Apps = p.Apps is null
                ? new List<PresetAppDto>()
                : p.Apps.ConvertAll(a => new PresetAppDto
                {
                    Id = a.Id,
                    Name = a.Name,
                    ProcessName = a.ProcessName,
                }),
        };

    private static Dictionary<string, Nexus.Service.Persistence.DevicePin> DeepCopyPins(
        Dictionary<string, Nexus.Service.Persistence.DevicePin> source)
    {
        var copy = new Dictionary<string, Nexus.Service.Persistence.DevicePin>(source.Count);
        foreach (var kv in source)
        {
            if (kv.Value is not null)
            {
                copy[kv.Key] = kv.Value.Copy();
            }
        }
        return copy;
    }

    private const int LayoutPresetCap = 10;

    private static bool WouldLoadNeighbor(List<Nexus.Service.Persistence.LayoutPreset> presets, string? activeId, string id) =>
        activeId == id && presets.Count > 1 && presets.Exists(p => p.Id == id);

    /// <summary>Room for one more preset, plus the live setup's own when no preset is active.</summary>
    private static bool LayoutPresetsFit(Nexus.Service.Persistence.NexusSettings s) =>
        Nexus.Service.Profiles.PresetListRules.Fits(
            s.Lighting.LayoutPresets.Count,
            s.Lighting.LayoutPresets.Exists(p => p.Id == s.Lighting.ActiveLayoutPresetId),
            LayoutPresetCap);

    /// <summary>Saves the live lighting setup as a new preset and makes it active; runs inside IConfigStore.Update.</summary>
    internal static Nexus.Service.Persistence.LayoutPreset SaveLiveLayoutPreset(Nexus.Service.Persistence.NexusSettings s, string name)
    {
        var preset = new Nexus.Service.Persistence.LayoutPreset
        {
            Id = Guid.NewGuid().ToString("n"),
            Name = name,
            Layouts = DeepCopyLayouts(s.Lighting.DeviceLayouts),
            Look = Nexus.Service.Lighting.LightingPresetLooks.Capture(s.Lighting),
            SceneView = CopySceneView(s.Lighting.SceneView),
        };
        CaptureDeviceSlices(s, preset);
        s.Lighting.LayoutPresets.Add(preset);
        s.Lighting.ActiveLayoutPresetId = preset.Id;
        return preset;
    }

    // Every per-device slice a preset carries beyond its layouts, captured
    // together so create / save-current / the live mirror cannot drift apart.
    private static void CaptureDeviceSlices(
        Nexus.Service.Persistence.NexusSettings settings,
        Nexus.Service.Persistence.LayoutPreset preset,
        bool includeLooks = true)
    {
        preset.DisabledDevices = new List<string>(settings.Devices.DisabledLightingDevices);
        preset.UncontrolledDevices = new List<string>(settings.Devices.UncontrolledLightingDevices);
        if (!includeLooks)
        {
            return;
        }
        preset.DevicePins = DeepCopyPins(settings.Lighting.DevicePins);
        preset.DevicePrefs = DeepCopyDevicePrefs(settings.Devices.LightingDevicePrefs);
        RecordKeebBrightness(preset.DevicePrefs, settings);
    }

    /// <summary>The keeb has one brightness, so a preset records it as every keeb zone's level.</summary>
    private static void RecordKeebBrightness(
        Dictionary<string, Nexus.Service.Persistence.LightingDevicePreference> prefs,
        Nexus.Service.Persistence.NexusSettings settings)
    {
        var shared = Nexus.Service.Persistence.KeebSharedBrightness.Percent(settings);
        foreach (var kv in prefs)
        {
            if (Nexus.Service.Persistence.KeebSharedBrightness.IsKeebZoneId(kv.Key))
            {
                kv.Value.Brightness = shared;
            }
        }
    }

    private static Dictionary<string, Nexus.Service.Persistence.LightingDevicePreference> DeepCopyDevicePrefs(
        Dictionary<string, Nexus.Service.Persistence.LightingDevicePreference> source)
    {
        var copy = new Dictionary<string, Nexus.Service.Persistence.LightingDevicePreference>(source.Count);
        foreach (var kv in source)
        {
            if (kv.Value is null)
            {
                continue;
            }
            copy[kv.Key] = new Nexus.Service.Persistence.LightingDevicePreference
            {
                Brightness = kv.Value.Brightness,
                Hue = kv.Value.Hue,
                Saturation = kv.Value.Saturation,
                AdjustRed = kv.Value.AdjustRed,
                AdjustGreen = kv.Value.AdjustGreen,
                AdjustBlue = kv.Value.AdjustBlue,
                AdjustTemperature = kv.Value.AdjustTemperature,
                AdjustSaturation = kv.Value.AdjustSaturation,
                ColorOrder = kv.Value.ColorOrder,
            };
        }
        return copy;
    }

    // Null-safe: a shared or hand-edited profile can carry a null view or camera arrays.
    internal static Nexus.Service.Persistence.SceneView CopySceneView(Nexus.Service.Persistence.SceneView? view) => new()
    {
        Enabled = view?.Enabled ?? false,
        // A camera missing either point is dropped rather than guessed at.
        Camera = view?.Camera is { Position: not null, Target: not null } c
            ? new Nexus.Service.Persistence.SceneCamera { Position = (float[])c.Position.Clone(), Target = (float[])c.Target.Clone(), Fov = c.Fov }
            : null,
    };

    private static Dictionary<string, Nexus.Service.Persistence.DeviceLayout> DeepCopyLayouts(
        Dictionary<string, Nexus.Service.Persistence.DeviceLayout> source)
    {
        var copy = new Dictionary<string, Nexus.Service.Persistence.DeviceLayout>(source.Count);
        foreach (var kv in source)
        {
            copy[kv.Key] = new Nexus.Service.Persistence.DeviceLayout
            {
                X = kv.Value.X,
                Y = kv.Value.Y,
                W = kv.Value.W,
                H = kv.Value.H,
                Rotation = kv.Value.Rotation,
            };
        }
        return copy;
    }

    /// <summary>
    /// Builds the list and stamps it with the active profile it was read under. ActiveProfileId
    /// takes the manager's lock, which SwitchProfile holds from the store swap to the id change,
    /// so equal reads on both sides of a build mean everything it read belongs to that profile.
    /// A straddled build is redone; null when none held still.
    /// </summary>
    internal static GetLightingDevicesResponse? ReadUnderStableProfile(Func<string> activeProfileId, Func<GetLightingDevicesResponse> build)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var before = activeProfileId();
            var all = build();
            if (before == activeProfileId())
            {
                all.ActiveProfileId = before;
                return all;
            }
        }
        return null;
    }

    private static void MapLightingDevicesEndpoints(WebApplication app)
    {
        // Renames are layered on here, not inside the provider, so only what the
        // SPA renders picks them up - mapping publishes and telemetry keep the
        // hardware name. Same split the cooling page's fan renames use.
        app.MapGet("/devices/lighting-devices/all", (ILightingDeviceProvider ld, Nexus.Service.Persistence.IConfigStore store,
            [Microsoft.AspNetCore.Mvc.FromServices] Nexus.Service.Lighting.LedColorLockTracker locks,
            Nexus.Service.Lighting.Engine.LightingEngine engine,
            Nexus.Service.Lighting.LightingWriteHealth writeHealth,
            Nexus.Service.Persistence.ProfileManager profiles) =>
        {
            var all = ReadUnderStableProfile(() => profiles.ActiveProfileId, () =>
            {
                var all = ld.GetAll();
                Dictionary<string, string> names = new();
                store.Read(s => names = Nexus.Service.Lighting.LightingDeviceNames.Merge(s.Lighting.DeviceNames, s.Cooling.FanNames));
                var lighting = store.Load().Lighting;
                Nexus.Service.Lighting.LightingDeviceNames.Apply(all.Devices, names);
                Nexus.Service.Lighting.Engine.DeviceFrameIndex.Apply(all.Devices, engine.Devices);
                writeHealth.Apply(all.Devices);
                foreach (var device in all.Devices)
                {
                    device.LedColors = null;
                    device.LedColorStrip = null;
                    if (!locks.TryGet(device.Id, out var leds)) continue;
                    device.LedColors = new List<LedColorEntry>(leds.Length);
                    foreach (var led in leds)
                        device.LedColors.Add(new LedColorEntry { Index = led.Index, Color = $"#{led.R:x2}{led.G:x2}{led.B:x2}" });
                    Nexus.Service.Lighting.Engine.DeviceFrame? frame = null;
                    foreach (var f in engine.Devices)
                    {
                        if (f.Id == device.Id) { frame = f; break; }
                    }
                    device.LedColorStrip = Nexus.Service.Lighting.LedColorStrip.Build(
                        leds, frame?.LedCount ?? device.LedCount, frame?.LedU, frame?.LedV, frame?.LedDisabled);
                }
                all.Groups = lighting.DeviceGroups;
                // Sanitized on the way out too, so a layout word another build
                // stored reads as the default rather than reaching the page.
                all.Stacks = Nexus.Service.Common.DeviceGroupList.SanitizeStacks(lighting.DeviceStacks);
                return all;
            });
            // A list that never held still across a switch is refused rather than stamped with either profile.
            return all is null ? Results.StatusCode(503) : Results.Ok(all);
        }).AllowPanel();

        // Whole-list replace: the page owns group order and membership, so a
        // create, rename, delete or drag all arrive as one PUT.
        app.MapPut("/devices/lighting-devices/groups", (
            SetDeviceGroupsBody body,
            Nexus.Service.Persistence.IConfigStore store,
            Nexus.Service.Sockets.MultiplexHub hub) =>
        {
            var groups = Nexus.Service.Common.DeviceGroupList.Sanitize(body.Groups);
            store.Update(s => s.Lighting.DeviceGroups = groups);
            Nexus.Service.Sockets.PanelTopics.BroadcastLighting(hub);
            return Results.Ok(new SetDeviceGroupsBody { Groups = groups });
        });

        app.MapPut("/devices/lighting-devices/stacks", (
            SetDeviceStacksBody body,
            Nexus.Service.Persistence.IConfigStore store,
            Nexus.Service.Sockets.MultiplexHub hub,
            Nexus.Service.Lighting.Engine.LightingEngine engine) =>
        {
            var stacks = Nexus.Service.Common.DeviceGroupList.SanitizeStacks(body.Stacks);
            store.Update(s => s.Lighting.DeviceStacks = stacks);
            engine.SetStackSlots(stacks);
            Nexus.Service.Sockets.PanelTopics.BroadcastLighting(hub);
            return Results.Ok(new SetDeviceStacksBody { Stacks = stacks });
        });

        // No existence check: the id is whatever card the list handed the UI, and
        // GetAll() walks every provider, so re-enumerating the hardware to
        // validate a string write would be the expensive half of the request.
        // Matches the sibling layout route.
        app.MapPost("/devices/lighting-devices/name", (
            SetLightingDeviceNameBody body,
            Nexus.Service.Persistence.IConfigStore store,
            Nexus.Service.Sockets.MultiplexHub hub) =>
        {
            var chain = false;
            store.Update(s => chain = Nexus.Service.Lighting.LightingDeviceNames.SetName(s, body.Id, body.Name));
            if (chain)
            {
                Nexus.Service.Sockets.PanelTopics.BroadcastCooling(hub);
            }
            Nexus.Service.Sockets.PanelTopics.BroadcastLighting(hub);
            return Results.Ok(ApiResponse.Ok());
        });

        app.MapPost("/devices/lighting-devices/layout", (SaveDeviceLayoutBody body, Nexus.Service.Persistence.IConfigStore store, Nexus.Service.Lighting.Engine.LightingEngine engine) =>
        {
            store.Update(s =>
            {
                s.Lighting.DeviceLayouts[body.Id] = new Nexus.Service.Persistence.DeviceLayout
                { X = body.X, Y = body.Y, W = body.W, H = body.H, Rotation = body.Rotation };
            });
            foreach (var dev in engine.Devices)
            {
                if (dev.Id == body.Id)
                { dev.X = body.X; dev.Y = body.Y; dev.W = body.W; dev.H = body.H; dev.Rotation = body.Rotation; break; }
            }
            return ApiResponse.Ok();
        });

        // Reset every device frame's persisted layout back to provider-computed
        // defaults. Does NOT clear ActiveLayoutPresetId so the toolbar keeps
        // showing the selected preset name after a reset.
        app.MapDelete("/devices/lighting-devices/layouts", (
            Nexus.Service.Persistence.IConfigStore store,
            Nexus.Service.Sockets.MultiplexHub hub,
            ILightingDeviceProvider lightingProvider,
            Nexus.Service.Lighting.Engine.LightingEngine engine) =>
        {
            store.Update(s =>
            {
                s.Lighting.DeviceLayouts.Clear();
            });
            MirrorLayoutsToEngine(new Dictionary<string, Nexus.Service.Persistence.DeviceLayout>(), lightingProvider, engine);
            Nexus.Service.Sockets.PanelTopics.BroadcastLighting(hub);
            return ApiResponse.Ok();
        });

        // Batch-replace DeviceLayouts and mirror to engine. Used by undo/redo and preset load.
        app.MapPost("/devices/lighting-devices/layouts", (
            BatchApplyLayoutsBody body,
            Nexus.Service.Persistence.IConfigStore store,
            Nexus.Service.Sockets.MultiplexHub hub,
            ILightingDeviceProvider lightingProvider,
            Nexus.Service.Lighting.Engine.LightingEngine engine) =>
        {
            store.Update(s =>
            {
                s.Lighting.DeviceLayouts.Clear();
                foreach (var kv in body.Layouts)
                {
                    s.Lighting.DeviceLayouts[kv.Key] = kv.Value;
                }
            });
            MirrorLayoutsToEngine(body.Layouts, lightingProvider, engine);
            Nexus.Service.Sockets.PanelTopics.BroadcastLighting(hub);
            return ApiResponse.Ok();
        });

        app.MapGet("/devices/lighting-devices/pins", (
            [Microsoft.AspNetCore.Mvc.FromServices] Nexus.Service.Lighting.DevicePinTracker pins) =>
        {
            return Results.Json(
                new DevicePinsResponse { Pins = DeepCopyPins(pins.Snapshot()) },
                Nexus.Service.Serialization.AppJsonContext.Default.DevicePinsResponse);
        }).AllowPanel();

        // Bulk pin: every id gets the same pin, replacing any it held; a null pin
        // clears them. A pin is the per-device assignment, so there is no lock.
        app.MapPost("/devices/lighting-devices/pins", (
            SetDevicePinsBody body,
            Nexus.Service.Persistence.IConfigStore store,
            [Microsoft.AspNetCore.Mvc.FromServices] Nexus.Service.Lighting.DevicePinTracker pins,
            FeatureGates gates,
            Nexus.Service.Sockets.MultiplexHub hub) =>
        {
            if (!gates.Lighting)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Lighting });
            }
            if (body.Pin is { Kind: Nexus.Service.Persistence.DevicePinKinds.Animate })
            {
                body.Pin.Effect = Nexus.Service.Lighting.SimplePatternMigration.Normalize(body.Pin.Effect);
            }
            if (body.Pin is not null && Nexus.Service.Lighting.DevicePinTracker.Validate(body.Pin) is { } why)
            {
                return Results.Json(
                    ApiResponse.Fail(why),
                    Nexus.Service.Serialization.AppJsonContext.Default.ApiResponse,
                    statusCode: 400);
            }
            pins.SetMany(body.Ids ?? new List<string>(), body.Pin);
            CaptureDeviceStateIntoActive(store);
            Nexus.Service.Sockets.PanelTopics.BroadcastLighting(hub);
            return Results.Ok(ApiResponse.Ok());
        }).AllowPanel();

        app.MapGet("/devices/lighting-devices/layout-presets", (
            Nexus.Service.Persistence.IConfigStore store) =>
        {
            var s = store.Load();
            return Results.Json(
                new LayoutPresetsResponse
                {
                    Presets = s.Lighting.LayoutPresets.ConvertAll(ToDto),
                    ActiveId = s.Lighting.ActiveLayoutPresetId,
                },
                Nexus.Service.Serialization.AppJsonContext.Default.LayoutPresetsResponse);
        }).AllowPanel();

        app.MapPost("/devices/lighting-devices/layout-presets", (
            CreateLayoutPresetBody body,
            Nexus.Service.Persistence.IConfigStore store,
            Nexus.Service.Sockets.MultiplexHub hub,
            ILightingDeviceProvider lightingProvider,
            Nexus.Service.Lighting.ILightingProvider lighting,
            Nexus.Service.Lighting.Rgb.RgbBridge? bridge,
            Nexus.Service.Lighting.Smart.SmartLightProvider smart,
            Nexus.Service.Lighting.Engine.LightingEngine engine,
            FeatureGates gates) =>
        {
            if (body.Fresh && !gates.Lighting)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Lighting });
            }
            bool capped = false;
            bool fresh = false;
            Nexus.Service.Persistence.LayoutPreset? created = null;
            store.Update(s =>
            {
                if (s.Lighting.LayoutPresets.Count >= LayoutPresetCap)
                {
                    capped = true;
                    return;
                }
                fresh = Nexus.Service.Profiles.PresetListRules.StartsFresh(
                    body.Fresh, s.Lighting.LayoutPresets.Exists(p => p.Id == s.Lighting.ActiveLayoutPresetId));
                if (!fresh)
                {
                    created = SaveLiveLayoutPreset(s, body.Name);
                    return;
                }
                var id = Guid.NewGuid().ToString("n");
                created = new Nexus.Service.Persistence.LayoutPreset
                {
                    Id = id,
                    Name = body.Name,
                    Layouts = DeepCopyLayouts(s.Lighting.DeviceLayouts),
                    Look = Nexus.Service.Lighting.LightingPresetLooks.Capture(new Nexus.Service.Persistence.LightingSettings()),
                    SceneView = CopySceneView(s.Lighting.SceneView),
                };
                CaptureDeviceSlices(s, created);
                // Unsaved pins and prefs live only in the settings, so the outgoing preset takes them before the reset.
                CaptureDeviceSlices(s, s.Lighting.LayoutPresets.Find(p => p.Id == s.Lighting.ActiveLayoutPresetId)!);
                // A fresh LightingSettings has no template bundles, which captures slot -1 and would keep the user's selected slot.
                created.Look!.AnimateSlot = 0;
                created.Look.StaticSlot = 0;
                created.DevicePins = new();
                // Color order is a wiring correction, so it survives the reset.
                created.DevicePrefs = new();
                foreach (var kv in s.Devices.LightingDevicePrefs)
                {
                    if (kv.Value?.ColorOrder is { } order)
                    {
                        created.DevicePrefs[kv.Key] = new Nexus.Service.Persistence.LightingDevicePreference { ColorOrder = order };
                    }
                }
                // Fresh keeps the old active id until ActivateLayoutPreset sets it with the look, so no live mirror lands in between.
                s.Lighting.LayoutPresets.Add(created);
            });
            if (capped)
            {
                return Results.Json(
                    ApiResponse.Fail("Layout preset cap of 10 reached"),
                    Nexus.Service.Serialization.AppJsonContext.Default.ApiResponse,
                    statusCode: 400);
            }
            if (fresh)
            {
                if (!ActivateLayoutPreset(created!.Id, store, hub, lightingProvider, lighting, bridge, smart, engine))
                {
                    return Results.Json(
                        ApiResponse.Fail("Layout preset not found"),
                        Nexus.Service.Serialization.AppJsonContext.Default.ApiResponse,
                        statusCode: 404);
                }
            }
            return Results.Json(
                new CreateLayoutPresetResponse { Preset = ToDto(created!), ActiveId = created!.Id },
                Nexus.Service.Serialization.AppJsonContext.Default.CreateLayoutPresetResponse);
        });

        app.MapPut("/devices/lighting-devices/layout-presets/active", (
            SetActivePresetBody body,
            Nexus.Service.Persistence.IConfigStore store) =>
        {
            store.Update(s =>
            {
                s.Lighting.ActiveLayoutPresetId = body.Id;
            });
            return ApiResponse.Ok();
        });

        app.MapPut("/devices/lighting-devices/layout-presets/{id}", (
            string id,
            UpdateLayoutPresetBody body,
            Nexus.Service.Persistence.IConfigStore store) =>
        {
            var s = store.Load();
            var preset = s.Lighting.LayoutPresets.Find(p => p.Id == id);
            if (preset is null)
            {
                return Results.Json(
                    ApiResponse.Fail("Layout preset not found"),
                    Nexus.Service.Serialization.AppJsonContext.Default.ApiResponse,
                    statusCode: 404);
            }

            store.Update(settings =>
            {
                var p = settings.Lighting.LayoutPresets.Find(x => x.Id == id);
                if (p is null)
                {
                    return;
                }
                if (!string.IsNullOrEmpty(body.Name))
                {
                    p.Name = body.Name;
                }
                if (body.SaveCurrent)
                {
                    p.Layouts = DeepCopyLayouts(settings.Lighting.DeviceLayouts);
                    p.Look = Nexus.Service.Lighting.LightingPresetLooks.Capture(settings.Lighting);
                    p.SceneView = CopySceneView(settings.Lighting.SceneView);
                    CaptureDeviceSlices(settings, p, body.SaveDeviceLooks);
                }
            });
            return Results.Json(ApiResponse.Ok(), Nexus.Service.Serialization.AppJsonContext.Default.ApiResponse);
        });

        // Apps that auto-activate this preset when they take focus. An app
        // drives exactly one preset, so assigning it here unbinds it elsewhere.
        app.MapPut("/devices/lighting-devices/layout-presets/{id}/apps", (
            string id,
            SetPresetAppsBody body,
            Nexus.Service.Persistence.IConfigStore store,
            Nexus.Service.Activity.IShortcutsProvider shortcuts) =>
        {
            // Resolution is a helper round trip on Windows; run it before
            // taking the store's update lock.
            // Previously resolved names, to fall back on. Resolution can fail
            // transiently (a helper RPC timeout) and the Windows provider caches
            // an empty result, so a re-save must not downgrade a good name.
            var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var preset in SnapshotPresets(store.Load()))
            {
                if (preset.Apps is null) continue;
                foreach (var b in preset.Apps)
                {
                    if (b.ProcessName.Length > 0) known[b.Id] = b.ProcessName;
                }
            }

            var resolved = new List<Nexus.Service.Persistence.PresetAppBinding>();
            foreach (var app in body.Apps)
            {
                if (string.IsNullOrWhiteSpace(app.Id)
                    || resolved.Exists(r => string.Equals(r.Id, app.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                var processName = ResolveBindingProcessName(app.Id, shortcuts);
                if (processName.Length == 0 && known.TryGetValue(app.Id, out var previous))
                {
                    processName = previous;
                }
                resolved.Add(new Nexus.Service.Persistence.PresetAppBinding
                {
                    Id = app.Id,
                    Name = app.Name,
                    ProcessName = processName,
                });
            }

            var existing = SnapshotPresets(store.Load());
            if (existing.Find(p => p.Id == id) is null)
            {
                return Results.Json(
                    ApiResponse.Fail("Layout preset not found"),
                    Nexus.Service.Serialization.AppJsonContext.Default.ApiResponse,
                    statusCode: 404);
            }

            // An app triggers exactly one preset, so a request that would take
            // one off another preset is refused rather than silently moved -
            // the client turns this into a message naming the owning preset.
            // Matched on the resolved process name as well as the id: the same
            // app can be picked off the running list (proc:<name>) or the
            // installed list (a shortcut id).
            foreach (var other in existing)
            {
                if (other.Id == id || other.Apps is null)
                {
                    continue;
                }
                foreach (var taken in other.Apps)
                {
                    var clash = resolved.Find(r =>
                        string.Equals(r.Id, taken.Id, StringComparison.OrdinalIgnoreCase)
                        || (r.ProcessName.Length > 0
                            && string.Equals(r.ProcessName, taken.ProcessName, StringComparison.Ordinal)));
                    if (clash is not null)
                    {
                        return Results.Json(
                            new PresetAppConflictResponse
                            {
                                Error = true,
                                Msg = "app_already_bound",
                                AppName = clash.Name,
                                PresetName = other.Name,
                            },
                            Nexus.Service.Serialization.AppJsonContext.Default.PresetAppConflictResponse,
                            statusCode: 409);
                    }
                }
            }

            store.Update(s =>
            {
                var preset = s.Lighting.LayoutPresets.Find(p => p.Id == id);
                if (preset is null)
                {
                    return;
                }
                preset.Apps = resolved;
            });
            return Results.Json(ApiResponse.Ok(), Nexus.Service.Serialization.AppJsonContext.Default.ApiResponse);
        });

        app.MapDelete("/devices/lighting-devices/layout-presets/{id}", (
            string id,
            Nexus.Service.Persistence.IConfigStore store,
            Nexus.Service.Sockets.MultiplexHub hub,
            ILightingDeviceProvider lightingProvider,
            Nexus.Service.Lighting.ILightingProvider lighting,
            Nexus.Service.Lighting.Rgb.RgbBridge? bridge,
            Nexus.Service.Lighting.Smart.SmartLightProvider smart,
            Nexus.Service.Lighting.Engine.LightingEngine engine,
            FeatureGates gates) =>
        {
            // Lighting off cannot apply the neighbor, and leaving the deleted look live and unowned would resurrect it on the next save.
            var current = store.Load().Lighting;
            if (!gates.Lighting && WouldLoadNeighbor(current.LayoutPresets, current.ActiveLayoutPresetId, id))
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Lighting });
            }
            string? next = null;
            store.Update(s =>
            {
                var presets = s.Lighting.LayoutPresets;
                var index = presets.FindIndex(p => p.Id == id);
                if (index < 0)
                {
                    return;
                }
                presets.RemoveAt(index);
                if (s.Lighting.ActiveLayoutPresetId != id)
                {
                    return;
                }
                s.Lighting.ActiveLayoutPresetId = null;
                var nextIndex = Nexus.Service.Profiles.PresetListRules.NextAfterDelete(index, presets.Count);
                next = nextIndex >= 0 ? presets[nextIndex].Id : null;
            });
            // Re-read: lighting can be turned off between the check above and here.
            if (next is not null && gates.Lighting)
            {
                ActivateLayoutPreset(next, store, hub, lightingProvider, lighting, bridge, smart, engine);
            }
            var activeId = store.Load().Lighting.ActiveLayoutPresetId;
            return Results.Json(
                new DeletePresetResponse { ActiveId = activeId },
                Nexus.Service.Serialization.AppJsonContext.Default.DeletePresetResponse);
        });

        // Panel-reachable (with the list above) so a Deck widget key bound to a
        // lighting preset fires from a panel too, matching what
        // /cooling/presets/{id}/activate already allows.
        app.MapPost("/devices/lighting-devices/layout-presets/{id}/activate", (
            string id,
            Nexus.Service.Persistence.IConfigStore store,
            Nexus.Service.Sockets.MultiplexHub hub,
            ILightingDeviceProvider lightingProvider,
            Nexus.Service.Lighting.ILightingProvider lighting,
            Nexus.Service.Lighting.Rgb.RgbBridge? bridge,
            Nexus.Service.Lighting.Smart.SmartLightProvider smart,
            Nexus.Service.Lighting.Engine.LightingEngine engine,
            FeatureGates gates) =>
        {
            if (!gates.Lighting)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Lighting });
            }
            if (!ActivateLayoutPreset(id, store, hub, lightingProvider, lighting, bridge, smart, engine))
            {
                return Results.Json(
                    ApiResponse.Fail("Layout preset not found"),
                    Nexus.Service.Serialization.AppJsonContext.Default.ApiResponse,
                    statusCode: 404);
            }
            return Results.Json(ApiResponse.Ok(), Nexus.Service.Serialization.AppJsonContext.Default.ApiResponse);
        }).AllowPanel();

        app.MapGet("/devices/lighting-devices/layout-presets/{id}/export", (
            string id,
            Nexus.Service.Persistence.IConfigStore store,
            Nexus.Service.Media.MediaLibrary mediaLibrary) =>
        {
            var s = store.Load();
            var preset = s.Lighting.LayoutPresets.Find(p => p.Id == id);
            if (preset is null)
            {
                return Results.NotFound(ApiResponse.Fail("Layout preset not found"));
            }
            var snapshot = preset;
            if (s.Lighting.ActiveLayoutPresetId == id)
            {
                snapshot = new Nexus.Service.Persistence.LayoutPreset
                {
                    Id = preset.Id,
                    Name = preset.Name,
                    Layouts = DeepCopyLayouts(s.Lighting.DeviceLayouts),
                    Look = Nexus.Service.Lighting.LightingPresetLooks.Capture(s.Lighting),
                    SceneView = CopySceneView(s.Lighting.SceneView),
                };
                CaptureDeviceSlices(s, snapshot);
            }
            var bytes = Nexus.Service.Profiles.PresetPackage.WriteLighting(snapshot, mediaLibrary);
            var fileName = Nexus.Service.Profiles.PresetPackage.SafeExportFileName(snapshot.Name) + ".nexus-preset";
            return Results.File(bytes, "application/zip", fileName);
        }).LocalhostOnly();

        app.MapPost("/devices/lighting-devices/layout-presets/import", async (
            HttpContext ctx,
            Nexus.Service.Persistence.IConfigStore store,
            Nexus.Service.Media.MediaLibrary mediaLibrary,
            Nexus.Service.Sockets.MultiplexHub hub,
            ILightingDeviceProvider lightingProvider,
            Nexus.Service.Lighting.ILightingProvider lighting,
            Nexus.Service.Lighting.Rgb.RgbBridge? bridge,
            Nexus.Service.Lighting.Smart.SmartLightProvider smart,
            Nexus.Service.Lighting.Engine.LightingEngine engine,
            FeatureGates gates) =>
        {
            if (!LayoutPresetsFit(store.Load()))
            {
                return Results.BadRequest(ApiResponse.Fail(Nexus.Service.Profiles.PresetPackageError.CapReached));
            }
            var liveName = ctx.Request.Query["liveName"].ToString();
            using var body = await Nexus.Service.Profiles.PresetPackage.ReadRequestBodyAsync(ctx);
            if (body is null)
            {
                return Results.BadRequest(ApiResponse.Fail(Nexus.Service.Profiles.PresetPackageError.InvalidFile));
            }
            var read = Nexus.Service.Profiles.PresetPackage.Read(body, Nexus.Service.Profiles.PresetPackageKind.Lighting);
            if (!read.Ok)
            {
                return Results.BadRequest(ApiResponse.Fail(read.ErrorCode!));
            }
            if (Nexus.Service.Profiles.PresetPackage.RestoreLightingMediaAssets(mediaLibrary, read.LightingMediaAssets, read.Manifest!.Lighting!))
            {
                Nexus.Service.Sockets.PanelTopics.BroadcastMediaLibrary(hub);
            }

            var capped = false;
            Nexus.Service.Persistence.LayoutPreset? created = null;
            store.Update(s =>
            {
                if (!LayoutPresetsFit(s))
                {
                    capped = true;
                    return;
                }
                if (s.Lighting.LayoutPresets.Find(p => p.Id == s.Lighting.ActiveLayoutPresetId) is { } outgoing)
                {
                    CaptureDeviceSlices(s, outgoing);
                }
                else
                {
                    Nexus.Service.Profiles.PresetListRules.SaveLiveIfNone(
                        false, liveName, s.Lighting.LayoutPresets.ConvertAll(p => p.Name), name => SaveLiveLayoutPreset(s, name));
                }
                var uniqueName = Nexus.Service.Profiles.PresetPackage.DedupeName(
                    read.Manifest!.Name,
                    s.Lighting.LayoutPresets.Select(p => p.Name),
                    maxLength: 20);
                var incoming = read.Manifest.Lighting!;
                incoming.Id = Guid.NewGuid().ToString("n");
                incoming.Name = uniqueName;
                incoming.Apps = null;
                created = incoming;
                s.Lighting.LayoutPresets.Add(created);
            });
            if (capped || created is null)
            {
                return Results.BadRequest(ApiResponse.Fail(Nexus.Service.Profiles.PresetPackageError.CapReached));
            }
            if (gates.Lighting)
            {
                ActivateLayoutPreset(created.Id, store, hub, lightingProvider, lighting, bridge, smart, engine);
            }
            return Results.Json(
                new CreateLayoutPresetResponse { Preset = ToDto(created), ActiveId = store.Load().Lighting.ActiveLayoutPresetId ?? created.Id },
                Nexus.Service.Serialization.AppJsonContext.Default.CreateLayoutPresetResponse);
        }).LocalhostOnly();

        app.MapPost("/devices/lighting-devices/power", (
            SetLightingDevicePowerBody body,
            ILightingDeviceProvider ld,
            Nexus.Service.Persistence.IConfigStore store,
            FeatureGates gates) =>
        {
            if (!gates.Lighting)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Lighting });
            }
            ld.SetPower(body.Id, body.On);
            CaptureDeviceStateIntoActive(store);
            return Results.Ok(ApiResponse.Ok());
        }).AllowPanel();
        // Uncontrolled ids are pure persisted state - no provider owns a "not
        // controlled" action, so this writes the shared store directly rather
        // than dispatching through ILightingDeviceProvider. The refresh nudge
        // runs in both directions: on re-enable RgbBridge reclaims direct mode
        // immediately rather than waiting for its poll cadence, and on disable
        // its reconcile pass excludes a fully un-controlled OpenRGB device
        // from the daemon's detection so vendor software can own it. Smart
        // lights additionally re-push their static color on re-enable: while
        // no effect runs nothing else re-pushes it (effect mode recovers on
        // its own writer tick once the id drops out of the uncontrolled list).
        app.MapPost("/devices/lighting-devices/controlled", (
            SetLightingDeviceControlledBody body,
            Nexus.Service.Persistence.IConfigStore store,
            Nexus.Service.Lighting.Zones.ZoneTopology topology,
            Nexus.Service.Lighting.Rgb.RgbBridge? bridge,
            Nexus.Service.Lighting.Smart.SmartLightProvider smart,
            FeatureGates gates) =>
        {
            if (!gates.Lighting)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Lighting });
            }
            if (body.Controlled && !body.VolumeDialNoticeShown
                && Nexus.Service.Lighting.Rgb.OpenRgbGamepadDefaults.IsHeldOffKeyboardCard(store.Load(), bridge?.Devices, body.Id))
            {
                return Results.BadRequest(ApiResponse.Fail("Lighting control stops this keyboard's volume dial; turn it on from its own card in an up-to-date dashboard."));
            }
            // A chained port is controlled as a whole: the links share one
            // wire, so handing the port to a vendor app while Nexus still
            // drives one link means neither owns it.
            var group = ControlGroup(body.Id, topology, store.Load());
            // An excluded device is undetected as a whole, so re-enabling any of
            // its cards lifts the exclusion, which keys on the base id.
            if (body.Controlled && Nexus.Service.Lighting.Rgb.OpenRgbDetectorExclusions.ExcludedBaseOf(body.Id, store.Load()) is { } excludedBase)
            {
                group.Add(excludedBase);
                // Only this click allows a held-off controller: a preset switch also drops the key from the uncontrolled list.
                store.Update(s => Nexus.Service.Lighting.Rgb.OpenRgbGamepadDefaults.AllowFor(s, excludedBase));
            }
            foreach (var id in group)
            {
                Nexus.Service.Lighting.LightingControlledState.SetControlled(id, body.Controlled, store);
                if (body.Controlled)
                {
                    smart.RestoreStatic(id);
                }
            }
            if (bridge?.Devices is { } live)
            {
                store.Update(s =>
                {
                    if (body.Controlled)
                    {
                        Nexus.Service.Lighting.Rgb.OpenRgbGamepadDefaults.AllowLive(s, live, body.Id);
                    }
                    else
                    {
                        Nexus.Service.Lighting.Rgb.OpenRgbGamepadDefaults.HoldOffAgain(s, live, body.Id);
                    }
                });
            }
            CaptureDeviceStateIntoActive(store);
            bridge?.RequestTopologyRefresh();
            return Results.Ok(ApiResponse.Ok());
        }).AllowPanel();
        // Per-device "Save colors to the keyboard" (Galleon 100 SD keyboard only). On keeps the board in
        // hardware mode with no live frames; off returns to the live software-mode stream on the next
        // writer tick. Keyed by the owning device id; broadcasts `lighting` so the card refetches.
        app.MapPost("/devices/lighting-devices/save-to-device", (
            SetLightingDeviceSaveToDeviceBody body,
            Nexus.Service.Persistence.IConfigStore store,
            FeatureGates gates,
            Nexus.Service.Sockets.MultiplexHub hub) =>
        {
            if (!gates.Lighting)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Lighting });
            }
            if (!Nexus.Service.Lighting.GalleonSdLightingDeviceProvider.IsKeyboardId(body.Id))
            {
                return Results.BadRequest(ApiResponse.Fail("Device does not support saving colors."));
            }
            store.Update(s =>
            {
                var next = new List<string>(s.Devices.SaveToDeviceLightingDevices);
                next.RemoveAll(x => x == body.Id);
                if (body.Enabled)
                {
                    next.Add(body.Id);
                }
                s.Devices.SaveToDeviceLightingDevices = next;
            });
            Nexus.Service.Sockets.PanelTopics.BroadcastLighting(hub);
            return Results.Ok(ApiResponse.Ok());
        });
        // Galleon "Save still to keyboard": save writes exactly the previewed capture, once. Errors are codes in the body.
        app.MapPost("/devices/lighting-devices/still/preview", (
            GalleonStillBody body,
            Nexus.Service.Persistence.IConfigStore store,
            FeatureGates gates,
            Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdHub galleon,
            Nexus.Service.Lighting.Engine.LightingEngine engine) =>
        {
            if (!gates.Lighting)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Lighting });
            }
            if (!Nexus.Service.Lighting.GalleonSdLightingDeviceProvider.IsKeyboardId(body.Id))
            {
                return Results.BadRequest(ApiResponse.Fail("Device does not support saving a still."));
            }
            var refusal = StillRefusal(body.Id, store, galleon);
            if (refusal is null && engine.Blackout) refusal = "blackout";
            if (refusal is not null) return StillJson(new GalleonStillResponse { Error = refusal });
            var capture = galleon.CaptureStill(out var error);
            if (capture is null)
            {
                return StillJson(new GalleonStillResponse
                {
                    Error = error switch
                    {
                        Nexus.Service.Peripherals.Corsair.Galleon.GalleonStillCaptureError.AllOff => "all-off",
                        Nexus.Service.Peripherals.Corsair.Galleon.GalleonStillCaptureError.NotConnected => "not-connected",
                        _ => "not-live",
                    },
                });
            }
            return StillJson(Nexus.Service.Lighting.GalleonSdLightingDeviceProvider.BuildStillPreview(capture));
        });
        app.MapPost("/devices/lighting-devices/still/save", (
            GalleonStillBody body,
            Nexus.Service.Persistence.IConfigStore store,
            FeatureGates gates,
            Nexus.Service.Peripherals.Corsair.Galleon.GalleonSdHub galleon) =>
        {
            if (!gates.Lighting)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Lighting });
            }
            if (!Nexus.Service.Lighting.GalleonSdLightingDeviceProvider.IsKeyboardId(body.Id))
            {
                return Results.BadRequest(ApiResponse.Fail("Device does not support saving a still."));
            }
            var refusal = StillRefusal(body.Id, store, galleon);
            if (refusal is not null) return StillJson(new GalleonStillResponse { Error = refusal });
            var result = galleon.SaveStill(body.Token);
            return StillJson(result switch
            {
                Nexus.Service.Peripherals.Corsair.Galleon.GalleonStillSaveResult.Saved => new GalleonStillResponse(),
                Nexus.Service.Peripherals.Corsair.Galleon.GalleonStillSaveResult.Unchanged => new GalleonStillResponse { Unchanged = true },
                Nexus.Service.Peripherals.Corsair.Galleon.GalleonStillSaveResult.Busy => new GalleonStillResponse { Error = "busy" },
                Nexus.Service.Peripherals.Corsair.Galleon.GalleonStillSaveResult.NotConnected => new GalleonStillResponse { Error = "not-connected" },
                Nexus.Service.Peripherals.Corsair.Galleon.GalleonStillSaveResult.Expired => new GalleonStillResponse { Error = "expired" },
                Nexus.Service.Peripherals.Corsair.Galleon.GalleonStillSaveResult.NotLive => new GalleonStillResponse { Error = "not-live" },
                Nexus.Service.Peripherals.Corsair.Galleon.GalleonStillSaveResult.ForeignHost => new GalleonStillResponse { Error = "foreign-host" },
                Nexus.Service.Peripherals.Corsair.Galleon.GalleonStillSaveResult.WriteCap => new GalleonStillResponse { Error = "write-cap" },
                _ => new GalleonStillResponse { Error = "write-failed" },
            });
        });
        app.MapPost("/devices/lighting-devices/brightness", (SetLightingDeviceBrightness body, ILightingDeviceProvider ld, FeatureGates gates) =>
        {
            if (!gates.Lighting)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Lighting });
            }
            ld.SetBrightness(body.Id, body.Brightness);
            return Results.Ok(ApiResponse.Ok());
        }).AllowPanel();
        // Colour tuning: per-device channel / temperature / saturation trims,
        // applied by the frame writers on the way to the hardware. Read as a
        // sparse map - only cards the user actually trimmed appear, so a fresh
        // install answers with an empty object.
        app.MapGet("/devices/lighting-devices/color-adjust", (
            Nexus.Service.Persistence.IConfigStore store) =>
        {
            var dto = new LightingColorAdjustResponse();
            // Deliberately not store.Update: that marks settings dirty and
            // fires OnChanged, so a read would schedule a settings.json flush
            // and a cloud profile re-upload. The preference dictionary is
            // mutated in place, so a concurrent insert can throw mid-iteration;
            // retry once and answer with what resolved, same guard shape the
            // frame writers use.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                dto.Adjustments.Clear();
                try
                {
                    foreach (var (id, pref) in store.Load().Devices.LightingDevicePrefs)
                    {
                        if (pref is null
                            || (pref.AdjustRed == 1f && pref.AdjustGreen == 1f && pref.AdjustBlue == 1f
                                && pref.AdjustTemperature == 0f && pref.AdjustSaturation == 1f
                                && (Nexus.Service.Lighting.DeviceColorAdjust.NormalizeOrder(pref.ColorOrder) ?? "RGB") == "RGB"))
                        {
                            continue;
                        }
                        dto.Adjustments[id] = new LightingColorAdjustDto
                        {
                            Red = pref.AdjustRed,
                            Green = pref.AdjustGreen,
                            Blue = pref.AdjustBlue,
                            Temperature = pref.AdjustTemperature,
                            Saturation = pref.AdjustSaturation,
                            ColorOrder = Nexus.Service.Lighting.DeviceColorAdjust.NormalizeOrder(pref.ColorOrder) ?? "RGB",
                        };
                    }
                    break;
                }
                catch (InvalidOperationException)
                {
                    // Fall through to the retry; a second failure answers with
                    // whatever the partial pass collected.
                }
            }
            return Results.Json(
                dto,
                Nexus.Service.Serialization.AppJsonContext.Default.LightingColorAdjustResponse);
        }).AllowPanel();

        app.MapPost("/devices/lighting-devices/color-adjust", (
            SetLightingColorAdjustBody body,
            ILightingDeviceProvider ld,
            Nexus.Service.Persistence.IConfigStore store,
            FeatureGates gates) =>
        {
            if (!gates.Lighting)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Lighting });
            }
            string? colorOrder = null;
            if (body.ColorOrder is not null)
            {
                colorOrder = Nexus.Service.Lighting.DeviceColorAdjust.NormalizeOrder(body.ColorOrder);
                if (string.IsNullOrEmpty(body.ColorOrder) || colorOrder is null)
                {
                    return Results.Json(
                        ApiResponse.Fail("Invalid colorOrder"),
                        Nexus.Service.Serialization.AppJsonContext.Default.ApiResponse,
                        statusCode: 400);
                }
            }
            // Clamped here as well as in DeviceColorAdjust: the stored value is
            // what the UI reads back, so a client sending an out-of-range trim
            // must not come back as one.
            static float? Channel(float? v) => v is null
                ? null
                : Math.Clamp(v.Value, Nexus.Service.Lighting.DeviceColorAdjust.MinChannel, Nexus.Service.Lighting.DeviceColorAdjust.MaxChannel);
            var red = Channel(body.Red);
            var green = Channel(body.Green);
            var blue = Channel(body.Blue);
            var temperature = body.Temperature is null ? (float?)null : Math.Clamp(body.Temperature.Value, -1f, 1f);
            var saturation = body.Saturation is null
                ? (float?)null
                : Math.Clamp(body.Saturation.Value, Nexus.Service.Lighting.DeviceColorAdjust.MinSaturation, Nexus.Service.Lighting.DeviceColorAdjust.MaxSaturation);
            store.Update(s =>
            {
                foreach (var id in body.Ids)
                {
                    if (string.IsNullOrEmpty(id))
                    {
                        continue;
                    }
                    if (!s.Devices.LightingDevicePrefs.TryGetValue(id, out var pref) || pref is null)
                    {
                        pref = new Nexus.Service.Persistence.LightingDevicePreference();
                        s.Devices.LightingDevicePrefs[id] = pref;
                    }
                    // Absent means "leave alone", not "reset": one slider drag
                    // must not flatten the other four across a mixed scope.
                    if (red is not null) pref.AdjustRed = red.Value;
                    if (green is not null) pref.AdjustGreen = green.Value;
                    if (blue is not null) pref.AdjustBlue = blue.Value;
                    if (temperature is not null) pref.AdjustTemperature = temperature.Value;
                    if (saturation is not null) pref.AdjustSaturation = saturation.Value;
                    if (colorOrder is not null) pref.ColorOrder = colorOrder == "RGB" ? null : colorOrder;
                }
            });
            // Brightness keeps going through the provider, which is what the
            // dedicated brightness route does; carrying it here only saves the
            // client one HTTP call per device per drag.
            if (body.Brightness is not null)
            {
                foreach (var id in body.Ids)
                {
                    if (!string.IsNullOrEmpty(id))
                    {
                        ld.SetBrightness(id, body.Brightness.Value);
                    }
                }
            }
            CaptureDeviceStateIntoActive(store);
            return Results.Ok(ApiResponse.Ok());
        }).AllowPanel();

        // Per-device cap on frame pushes. Applied by the device's writer (RgbBridge, the iBUYPOWER writer) on its next frame.
        app.MapPost("/devices/lighting-devices/max-rate", (
            SetLightingDeviceMaxRateBody body,
            ILightingDeviceProvider ld,
            Nexus.Service.Persistence.IConfigStore store,
            FeatureGates gates) =>
        {
            if (!gates.Lighting)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Lighting });
            }
            if (string.IsNullOrEmpty(body.Id) || !Nexus.Service.Lighting.DeviceRateCap.IsValid(body.MaxRateHz))
            {
                return Results.BadRequest(ApiResponse.Fail("Invalid id or maxRateHz."));
            }
            var target = ld.GetAll().Devices.FirstOrDefault(c => c.Id == body.Id);
            if (target is not { RateCapSupported: true })
            {
                return Results.BadRequest(ApiResponse.Fail("Device does not support a rate cap."));
            }
            // Keyed by the owning device so every zone card of it shares one cap
            // and the cap survives the user re-drawing zones.
            var key = string.IsNullOrEmpty(target.ParentDeviceId) ? target.Id : target.ParentDeviceId;
            store.Update(s =>
            {
                var rates = new Dictionary<string, int>(s.Devices.LightingMaxRates);
                if (body.MaxRateHz is int hz)
                {
                    rates[key] = target.MaxRateCeilingHz is int ceiling ? Math.Min(hz, ceiling) : hz;
                }
                else
                {
                    rates.Remove(key);
                }
                s.Devices.LightingMaxRates = rates;
            });
            return Results.Ok(ApiResponse.Ok());
        }).AllowPanel();

        // Sampling mode: "led" reads a small spot per LED; "nearest", "rows" and "columns" read the mean of the LED's cell.
        // Broadcasts `lighting` so the card's sampling/areaCells refetch without a reload.
        app.MapPost("/devices/lighting-devices/sampling", (
            SetLightingDeviceSamplingBody body,
            ILightingDeviceProvider ld,
            Nexus.Service.Persistence.IConfigStore store,
            Nexus.Service.Lighting.Engine.LightingEngine engine,
            FeatureGates gates,
            Nexus.Service.Sockets.MultiplexHub hub) =>
        {
            if (!gates.Lighting)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Lighting });
            }
            if (!Nexus.Service.Lighting.Engine.SamplingModes.TryParse(body.Mode, out var mode))
            {
                return Results.BadRequest(ApiResponse.Fail("Invalid mode."));
            }
            // Back to "led" needs no listed card, so a stale id of an unplugged device can still be cleared.
            if (string.IsNullOrEmpty(body.Id) || (mode != Nexus.Service.Lighting.Engine.SamplingMode.Led && !ld.GetAll().Devices.Any(c => c.Id == body.Id)))
            {
                return Results.BadRequest(ApiResponse.Fail("Invalid id."));
            }
            store.Update(s =>
            {
                var modes = new Dictionary<string, string>(s.Devices.SamplingModes);
                if (mode == Nexus.Service.Lighting.Engine.SamplingMode.Led)
                {
                    modes.Remove(body.Id);
                }
                else
                {
                    modes[body.Id] = body.Mode;
                }
                s.Devices.SamplingModes = modes;
            });
            engine.SetSamplingModes(store.Load().Devices.SamplingModes);
            Nexus.Service.Sockets.PanelTopics.BroadcastLighting(hub);
            return Results.Ok(ApiResponse.Ok());
        }).AllowPanel();

        // How a card's LED combines the canvas pixels it reads. Broadcasts `lighting` so the card refetches.
        app.MapPost("/devices/lighting-devices/color-sampling", (
            SetLightingDeviceColorSamplingBody body,
            ILightingDeviceProvider ld,
            Nexus.Service.Persistence.IConfigStore store,
            Nexus.Service.Lighting.Engine.LightingEngine engine,
            FeatureGates gates,
            Nexus.Service.Sockets.MultiplexHub hub) =>
        {
            if (!gates.Lighting)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Lighting });
            }
            if (!Nexus.Service.Lighting.Engine.ColorSamplings.TryParse(body.Mode, out var mode))
            {
                return Results.BadRequest(ApiResponse.Fail("Invalid mode."));
            }
            // Back to "standard" needs no listed card, so a stale id of an unplugged device can still be cleared.
            if (string.IsNullOrEmpty(body.Id) || (mode != Nexus.Service.Lighting.Engine.ColorSampling.Standard && !ld.GetAll().Devices.Any(c => c.Id == body.Id)))
            {
                return Results.BadRequest(ApiResponse.Fail("Invalid id."));
            }
            store.Update(s =>
            {
                var modes = new Dictionary<string, string>(s.Devices.ColorSamplingModes);
                if (mode == Nexus.Service.Lighting.Engine.ColorSampling.Standard)
                {
                    modes.Remove(body.Id);
                }
                else
                {
                    modes[body.Id] = body.Mode;
                }
                s.Devices.ColorSamplingModes = modes;
            });
            engine.SetColorSamplingModes(store.Load().Devices.ColorSamplingModes);
            Nexus.Service.Sockets.PanelTopics.BroadcastLighting(hub);
            return Results.Ok(ApiResponse.Ok());
        }).AllowPanel();

        // Hue and saturation of a color-capable device (smart lights), as
        // device metadata the UI reads back. Not a pin: what a device shows on
        // its own goes through POST /devices/lighting-devices/pins.
        app.MapPost("/devices/lighting-devices/color", (
            SetLightingDeviceColor body,
            ILightingDeviceProvider ld,
            Nexus.Service.Persistence.IConfigStore store,
            FeatureGates gates) =>
        {
            if (!gates.Lighting)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Lighting });
            }
            ld.SetHue(body.Id, body.Hue);
            ld.SetSaturation(body.Id, body.Saturation);
            CaptureDeviceStateIntoActive(store);
            return Results.Ok(ApiResponse.Ok());
        }).AllowPanel();

        // Motherboard ARGB zone LED count - persists and applies via OpenRGB RESIZEZONE.
        // Broadcasts `lighting` so the device list (and its cards' LED counts)
        // refetches without waiting for an unrelated mutation.
        app.MapPost("/devices/lighting-devices/zone-size", (SetZoneLedCountBody body, ILightingDeviceProvider ld, FeatureGates gates, Nexus.Service.Sockets.MultiplexHub hub) =>
        {
            if (!gates.Lighting)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Lighting });
            }
            ld.SetZoneLedCount(body.Id, body.Count);
            Nexus.Service.Sockets.PanelTopics.BroadcastLighting(hub);
            return Results.Ok(ApiResponse.Ok());
        });

        // Identify a strip / zone with a unique colour pulse
        app.MapPost("/devices/lighting-devices/identify", (IdentifyLightingDeviceBody body, ILightingDeviceProvider ld, FeatureGates gates) =>
        {
            if (!gates.Lighting)
            {
                return Results.Conflict(new FeatureDisabledResponse { Feature = FeatureNames.Lighting });
            }
            ld.Identify(body.Id, body.DurationMs);
            return Results.Ok(ApiResponse.Ok());
        }).AllowPanel();

        // Force-rescan: restart OpenRGB subprocess (only for plugins that scan once at boot)
        // Broadcasts a `lighting` topic frame so the SPA's useRgbStatus hook
        // refetches /lighting/status immediately and observes `scanning=true`
        // without waiting for an unrelated mutation. The hook's poll-while-
        // scanning loop then tracks the rescan to completion on its own.
        app.MapPost("/devices/lighting-devices/rescan", (Nexus.Service.Lighting.Rgb.RgbBridge? bridge, Nexus.Service.Sockets.MultiplexHub hub) =>
        {
            bridge?.ForceRescan();
            Nexus.Service.Sockets.PanelTopics.BroadcastLighting(hub);
            return ApiResponse.Ok();
        });

        // LED map: get resolved positions (defaults -> applied mapping ->
        // custom overrides) for ANY lighting device. Partition-backed cards
        // (keeb / OpenRGB zones) resolve through the zone topology; other
        // contributor cards (NP50, hubs, smart lights) resolve via their
        // engine frame seeded with provider defaults.
        app.MapGet("/devices/lighting-devices/{id}/led-map", (string id, bool? defaults,
            Nexus.Service.Lighting.Zones.ZoneTopology topology,
            Nexus.Service.Lighting.Mappings.MappingApplyService mappings,
            Nexus.Service.Persistence.IConfigStore store) =>
        {
            var settings = store.Load();
            // defaults=true previews the factory layout: keep persisted LED
            // counts, the partition, and port chains (they describe the
            // hardware as wired and the card shape) but drop mapping +
            // override + group layers.
            var effective = defaults == true
                ? new Nexus.Service.Persistence.NexusSettings
                {
                    Devices = new Nexus.Service.Persistence.DevicesSettings
                    {
                        PortChains = settings.Devices.PortChains,
                        ZoneLedCounts = settings.Devices.ZoneLedCounts,
                        ZonePartitions = settings.Devices.ZonePartitions,
                        DeviceAspectRatios = settings.Devices.DeviceAspectRatios,
                    },
                }
                : settings;

            var resolution = topology.ResolveCard(id, effective);
            if (resolution is null)
                return Results.Json(new LedMapResponse { Id = id }, Nexus.Service.Serialization.AppJsonContext.Default.LedMapResponse);
            var resolved = resolution.Layout;
            var device = resolution.Device;
            var globalOffset = resolved.GlobalOffset;

            if (defaults != true)
            {
                topology.ApplyToEngine(id, resolution);
            }

            var leds = new List<LedMapEntry>(resolved.LedCount);
            for (int i = 0; i < resolved.LedCount; i++)
            {
                var globalIdx = globalOffset + i;
                leds.Add(new LedMapEntry
                {
                    Index = i,
                    U = i < resolved.U.Length ? resolved.U[i] : 0f,
                    V = i < resolved.V.Length ? resolved.V[i] : 0f,
                    Name = device is not null && globalIdx < device.LedNames.Count
                        ? device.LedNames[globalIdx]
                        : $"LED {i}",
                    ZoneType = i < resolved.ZoneTypes.Length ? resolved.ZoneTypes[i] : "unknown",
                    IsCustom = resolved.CustomLeds.Contains(i),
                    Disabled = resolved.Disabled is { } flags && i < flags.Length && flags[i],
                });
            }

            var card = mappings.FindCard(id);
            return Results.Json(new LedMapResponse
            {
                Id = id,
                LedCount = resolved.LedCount,
                Leds = leds,
                HasCustomOverrides = resolved.HasUserOverrides,
                AspectRatio = resolved.AspectRatio,
                Groups = resolved.Groups,
                Applied = resolved.Applied is { } applied
                    ? new AppliedMappingSummary
                    {
                        MappingId = applied.MappingId,
                        Name = applied.Name,
                        Source = applied.Source,
                        ContentHash = applied.ContentHash,
                        AutoApplied = applied.AutoApplied,
                        AppliedAtMs = applied.AppliedAt.ToUnixTimeMilliseconds(),
                    }
                    : null,
                DeviceKey = card?.DeviceKey ?? "",
            }, Nexus.Service.Serialization.AppJsonContext.Default.LedMapResponse);
        }).AllowPanel();

        // LED map: save custom overrides (+ optional group replacement). The
        // body carries zone-local indices; they re-key through the card's
        // slices into the device's segment-local store, replacing only the
        // entries this zone covers.
        app.MapPost("/devices/lighting-devices/{id}/led-map", (string id, SaveLedMapBody body,
            Nexus.Service.Persistence.IConfigStore store,
            Nexus.Service.Lighting.Zones.ZoneTopology topology) =>
        {
            var ctx = topology.ContextFor(id, store.Load());
            store.Update(s =>
            {
                var next = CollectOverridesOutsideZone(s, ctx);
                foreach (var o in body.Overrides)
                {
                    if (ctx.TryMapToSegment(o.LedIndex, out var segment, out var local))
                    {
                        next.Add(new Nexus.Service.Persistence.SegmentLedOverride
                        { Segment = segment, LedIndex = local, U = o.U, V = o.V, Disabled = o.Disabled });
                    }
                }
                s.Devices.DeviceLedOverrides[ctx.DeviceId] = next;
                if (body.AspectRatio > 0)
                    s.Devices.DeviceAspectRatios[ctx.DeviceId] = body.AspectRatio;
                if (body.Groups is not null)
                    s.Devices.LedGroups[id] = body.Groups;
            });
            topology.RefreshCardFrame(id);
            return ApiResponse.Ok();
        });

        // LED map: reset user deltas (overrides, groups) for this card's
        // zone. The canvas aspect ratio is device-wide and shared by sibling
        // zone cards, so it stays; the device-map DELETE owns device-level
        // reset. An applied community mapping survives; reverting that is
        // the mapping DELETE.
        app.MapDelete("/devices/lighting-devices/{id}/led-map", (string id,
            Nexus.Service.Persistence.IConfigStore store,
            Nexus.Service.Lighting.Zones.ZoneTopology topology) =>
        {
            var ctx = topology.ContextFor(id, store.Load());
            store.Update(s =>
            {
                var remaining = CollectOverridesOutsideZone(s, ctx);
                if (remaining.Count > 0)
                    s.Devices.DeviceLedOverrides[ctx.DeviceId] = remaining;
                else
                    s.Devices.DeviceLedOverrides.Remove(ctx.DeviceId);
                s.Devices.LedGroups.Remove(id);
            });
            topology.RefreshCardFrame(id);
            return ApiResponse.Ok();
        });

        // LED map editor: highlight specific LEDs (white, rest dark)
        app.MapPost("/devices/lighting-devices/{id}/led-highlight", (string id, LedHighlightBody body,
            Nexus.Service.Lighting.Engine.LightingEngine engine) =>
        {
            foreach (var frame in engine.Devices)
            {
                if (frame.Id == id)
                {
                    frame.HighlightLeds = body.Indices.Count > 0 ? new HashSet<int>(body.Indices) : null;
                    break;
                }
            }
            engine.InvalidateLook();
            return ApiResponse.Ok();
        });

        // LED map editor: per-LED colour locks. A locked LED wears its colour
        // in every mode, over the effect and any Static look, until cleared.
        app.MapGet("/devices/lighting-devices/{id}/led-colors", (string id,
            [Microsoft.AspNetCore.Mvc.FromServices] Nexus.Service.Lighting.LedColorLockTracker locks) =>
        {
            var response = new LedColorsResponse();
            if (locks.TryGet(id, out var leds))
            {
                foreach (var led in leds)
                    response.Leds.Add(new LedColorEntry { Index = led.Index, Color = $"#{led.R:x2}{led.G:x2}{led.B:x2}" });
            }
            return Results.Json(response, Nexus.Service.Serialization.AppJsonContext.Default.LedColorsResponse);
        });

        app.MapPost("/devices/lighting-devices/{id}/led-colors", (string id, SetLedColorsBody body,
            [Microsoft.AspNetCore.Mvc.FromServices] Nexus.Service.Lighting.LedColorLockTracker locks) =>
        {
            if (!locks.Set(id, body.Indices ?? [], body.Color))
            {
                return Results.BadRequest(ApiResponse.Fail("color must be #rrggbb or empty"));
            }
            return Results.Ok(ApiResponse.Ok());
        });

        app.MapDelete("/devices/lighting-devices/{id}/led-colors", (string id,
            [Microsoft.AspNetCore.Mvc.FromServices] Nexus.Service.Lighting.LedColorLockTracker locks) =>
        {
            locks.ClearDevice(id);
            return Results.Ok(ApiResponse.Ok());
        });

        // LED map editor: directional test pattern
        app.MapPost("/devices/lighting-devices/{id}/led-test-pattern", (string id, LedTestPatternBody body,
            Nexus.Service.Lighting.Engine.LightingEngine engine) =>
        {
            foreach (var frame in engine.Devices)
            {
                if (frame.Id == id)
                {
                    frame.TestPattern = body.Pattern == "animation" ? null : body.Pattern;
                    frame.TestPatternStartMs = frame.TestPattern is not null ? Environment.TickCount64 : 0;
                    break;
                }
            }
            engine.InvalidateLook();
            return ApiResponse.Ok();
        });

        // LED map editor: transient preview layout (draft LED count + positions, not persisted)
        app.MapPost("/devices/lighting-devices/{id}/led-preview-layout", (string id, LedPreviewLayoutBody body,
            Nexus.Service.Lighting.Engine.LightingEngine engine) =>
        {
            Nexus.Service.Lighting.Engine.DeviceFrame? found = null;
            foreach (var frame in engine.Devices)
            {
                if (frame.Id == id)
                {
                    found = frame;
                    frame.PreviewLedCount = body.LedCount > 0 ? body.LedCount : null;
                    if (body.Leds.Count > 0)
                    {
                        var positions = new Nexus.Service.Lighting.Engine.PreviewLedPosition[body.Leds.Count];
                        for (int i = 0; i < body.Leds.Count; i++)
                        {
                            var src = body.Leds[i];
                            positions[i] = new Nexus.Service.Lighting.Engine.PreviewLedPosition
                            {
                                Index = src.Index,
                                U = src.U,
                                V = src.V,
                                Disabled = src.Disabled,
                            };
                        }
                        frame.PreviewLayout = positions;
                    }
                    else
                    {
                        frame.PreviewLayout = null;
                    }
                    break;
                }
            }
            engine.InvalidateLook();
            var cells = engine.AreaCellsForCard(found, found?.LedCount ?? 0);
            return Results.Json(new LedPreviewLayoutResponse { AreaCells = cells }, Nexus.Service.Serialization.AppJsonContext.Default.LedPreviewLayoutResponse);
        });


        // LED map editor: clear all overlays
        app.MapDelete("/devices/lighting-devices/{id}/led-editor", (string id,
            Nexus.Service.Lighting.Engine.LightingEngine engine) =>
        {
            foreach (var frame in engine.Devices)
            {
                if (frame.Id == id)
                {
                    frame.HighlightLeds = null;
                    frame.TestPattern = null;
                    frame.PreviewLedCount = null;
                    frame.PreviewLayout = null;
                    break;
                }
            }
            engine.InvalidateLook();
            return ApiResponse.Ok();
        });
    }
}
