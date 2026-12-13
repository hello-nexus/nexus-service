using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Activity;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting.Engine.Gpu;
using Nexus.Service.Models.Devices;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;
using Nexus.Service.Widgets.AppActions;

namespace Nexus.Service.Lighting;

/// <summary>What <see cref="AppLightingPresetService.Create"/> did, or why it did nothing.</summary>
public sealed record AppLightingPresetOutcome(
    string? Problem,
    LayoutPreset? Preset = null,
    string? PreviousPresetName = null,
    bool SavedDefault = false);

/// <summary>
/// Creates a lighting preset that a single app triggers. The look is built from the effect and the current
/// settings and stored in the new preset without being started, so the live look, the active preset and the
/// user's saved effect state stay as they are. When no preset is active the current look is first saved as
/// "Default": the app switcher only restores a preset that was active, so that is what the look reverts to.
/// </summary>
public sealed class AppLightingPresetService
{
    internal const string DefaultPresetName = "Default";
    private const int MaxNameLength = 60;

    private readonly IConfigStore _store;
    private readonly IShortcutsProvider _shortcuts;
    private readonly FeatureGates _gates;
    // Reads and writes of the preset list must not interleave between two creations.
    private readonly object _gate = new();

    public AppLightingPresetService(IConfigStore store, IShortcutsProvider shortcuts, FeatureGates? gates = null)
    {
        _store = store;
        _shortcuts = shortcuts;
        _gates = gates ?? FeatureGates.AllEnabled;
    }

    /// <param name="effect">A shader effect key, as the lighting effect actions take it.</param>
    /// <param name="parameters">The effect's parameters as an object of numbers, or null for its saved look.</param>
    public AppLightingPresetOutcome Create(AppTarget target, string effect, JsonElement? parameters, string? name)
    {
        if (!_gates.Lighting)
        {
            return new("Lighting is disabled in Settings.");
        }
        var key = LightingEffectActions.NormalizeKey(effect ?? "");
        if (key.Length == 0 || !ShaderLibrary.IsKnownKey(key))
        {
            return new($"Unknown effect '{effect}'. Use a gradient effect from get_app_palette.");
        }
        IReadOnlyDictionary<string, ShaderParamSpec> specs;
        try
        {
            specs = ShaderLibrary.Params(key);
        }
        catch (System.IO.FileNotFoundException)
        {
            return new($"Unknown effect '{effect}'. Use a gradient effect from get_app_palette.");
        }
        var args = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (parameters is { } p)
        {
            args["params"] = p;
        }
        var values = LightingEffectActions.ReadValues(args, specs, key, out var problem);
        if (problem is not null)
        {
            return new(problem);
        }

        var presetName = string.IsNullOrWhiteSpace(name) ? target.DisplayName : name.Trim();
        if (presetName.Length > MaxNameLength)
        {
            // Not through the middle of a surrogate pair.
            var cut = char.IsHighSurrogate(presetName[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength;
            presetName = presetName[..cut];
        }

        lock (_gate)
        {
            return CreateLocked(target, key, values, presetName);
        }
    }

    private AppLightingPresetOutcome CreateLocked(
        AppTarget target, string key, List<KeyValuePair<string, float>> values, string presetName)
    {
        var settings = _store.Load();
        var presets = new List<LayoutPreset>(settings.Lighting.LayoutPresets);
        var resolved = DevicesRoutes.ResolveBindings(_store, _shortcuts, new[]
        {
            new PresetAppDto { Id = "proc:" + target.ProcessName, Name = target.DisplayName },
        });
        if (DevicesRoutes.FindAppConflict(presets, null, resolved) is { } conflict)
        {
            return new($"{target.DisplayName} already switches the lighting preset '{conflict.Owner.Name}'. Change or remove that preset in Lighting first.");
        }

        var active = presets.Find(x => x.Id == settings.Lighting.ActiveLayoutPresetId);
        var needed = active is null ? 2 : 1;
        if (presets.Count + needed > DevicesRoutes.MaxLayoutPresets)
        {
            return new($"Lighting presets are full ({DevicesRoutes.MaxLayoutPresets} of {DevicesRoutes.MaxLayoutPresets}). Delete one in Lighting first"
                + (active is null ? ", and leave room for a Default preset that holds the current look." : "."));
        }

        var savedDefault = false;
        string? previousName = active?.Name;
        if (active is null)
        {
            // Made active by the capture, so it is what the switcher restores after the app loses focus.
            var fallback = DevicesRoutes.CreateLayoutPreset(_store, UniqueName(presets, DefaultPresetName), false, out _);
            if (fallback is null)
            {
                return new("Lighting presets are full. Delete one in Lighting first.");
            }
            previousName = fallback.Name;
            savedDefault = true;
        }

        var start = LightingEffectActions.BuildGlobalStart(_store.Load().Lighting, key, values);
        var look = LightingPresetLooks.ForStart(_store.Load().Lighting, start);
        var created = DevicesRoutes.CreateLayoutPreset(_store, presetName, false, out _, look, resolved, makeActive: false);
        return created is null
            ? new("Lighting presets are full. Delete one in Lighting first.")
            : new(null, created, previousName, savedDefault);
    }

    private static string UniqueName(List<LayoutPreset> presets, string name)
    {
        var candidate = name;
        for (var n = 2; presets.Exists(p => string.Equals(p.Name, candidate, StringComparison.OrdinalIgnoreCase)); n++)
        {
            candidate = $"{name} {n}";
        }
        return candidate;
    }
}
