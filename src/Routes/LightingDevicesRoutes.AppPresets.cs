using System;
using System.Collections.Generic;
using Nexus.Service.Models.Devices;

namespace Nexus.Service.Routes;

public static partial class DevicesRoutes
{
    /// <summary>Most layout presets a user can hold.</summary>
    internal const int MaxLayoutPresets = 10;

    /// <summary>Captures the live look into a new layout preset and adds it to the store. Null when the
    /// preset cap is reached. <paramref name="fresh"/> is whether the preset starts from a reset look: the
    /// caller then has to activate it, and the live selection stays on the old active id until it does.
    /// Otherwise the new preset becomes active at once, unless <paramref name="makeActive"/> is false.
    /// <paramref name="look"/> replaces the captured live look, and <paramref name="apps"/> binds apps in the same write.</summary>
    internal static Nexus.Service.Persistence.LayoutPreset? CreateLayoutPreset(
        Nexus.Service.Persistence.IConfigStore store,
        string name,
        bool wantFresh,
        out bool fresh,
        Nexus.Service.Persistence.LightingPresetLook? look = null,
        List<Nexus.Service.Persistence.PresetAppBinding>? apps = null,
        bool makeActive = true)
    {
        var wasFresh = false;
        Nexus.Service.Persistence.LayoutPreset? created = null;
        store.Update(s =>
        {
            created = AddLayoutPreset(s, name, wantFresh, out wasFresh, look, apps, makeActive);
        });
        fresh = wasFresh;
        return created;
    }

    /// <summary>The body of <see cref="CreateLayoutPreset"/> for a caller already inside a store update.</summary>
    internal static Nexus.Service.Persistence.LayoutPreset? AddLayoutPreset(
        Nexus.Service.Persistence.NexusSettings s,
        string name,
        bool wantFresh,
        out bool wasFresh,
        Nexus.Service.Persistence.LightingPresetLook? look = null,
        List<Nexus.Service.Persistence.PresetAppBinding>? apps = null,
        bool makeActive = true)
    {
        wasFresh = false;
        if (s.Lighting.LayoutPresets.Count >= MaxLayoutPresets)
        {
            return null;
        }
        // With no preset active, fresh would discard the only copy of the live look.
        wasFresh = wantFresh && s.Lighting.LayoutPresets.Exists(p => p.Id == s.Lighting.ActiveLayoutPresetId);
        var id = Guid.NewGuid().ToString("n");
        var created = new Nexus.Service.Persistence.LayoutPreset
        {
            Id = id,
            Name = name,
            Layouts = DeepCopyLayouts(s.Lighting.DeviceLayouts),
            Look = look ?? Nexus.Service.Lighting.LightingPresetLooks.Capture(
                wasFresh ? new Nexus.Service.Persistence.LightingSettings() : s.Lighting),
            SceneView = CopySceneView(s.Lighting.SceneView),
            Apps = apps,
        };
        CaptureDeviceSlices(s, created);
        if (wasFresh)
        {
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
        }
        s.Lighting.LayoutPresets.Add(created);
        // Fresh keeps the old active id until ActivateLayoutPreset sets it with the look, so no live mirror lands in between.
        if (!wasFresh && makeActive)
        {
            s.Lighting.ActiveLayoutPresetId = id;
        }
        return created;
    }

    /// <summary>Resolves picked apps to bindings. Resolution is a helper round trip on Windows, so it runs
    /// before the store's update lock is taken.</summary>
    internal static List<Nexus.Service.Persistence.PresetAppBinding> ResolveBindings(
        Nexus.Service.Persistence.IConfigStore store,
        Nexus.Service.Activity.IShortcutsProvider shortcuts,
        IEnumerable<PresetAppDto> apps)
    {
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
        foreach (var app in apps)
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
        return resolved;
    }

    /// <summary>The first binding in <paramref name="resolved"/> that another preset already owns. An app
    /// triggers exactly one preset, so a request that would take one off another preset is refused rather
    /// than silently moved. Matched on the resolved process name as well as the id: the same app can be
    /// picked off the running list (proc:&lt;name&gt;) or the installed list (a shortcut id).</summary>
    internal static (Nexus.Service.Persistence.PresetAppBinding App, Nexus.Service.Persistence.LayoutPreset Owner)? FindAppConflict(
        List<Nexus.Service.Persistence.LayoutPreset> existing,
        string? presetId,
        List<Nexus.Service.Persistence.PresetAppBinding> resolved)
    {
        foreach (var other in existing)
        {
            if (other.Id == presetId || other.Apps is null)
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
                    return (clash, other);
                }
            }
        }
        return null;
    }

    internal static void SetPresetApps(
        Nexus.Service.Persistence.IConfigStore store,
        string id,
        List<Nexus.Service.Persistence.PresetAppBinding> resolved)
    {
        store.Update(s =>
        {
            var preset = s.Lighting.LayoutPresets.Find(p => p.Id == id);
            if (preset is null)
            {
                return;
            }
            preset.Apps = resolved;
        });
    }
}
