using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.CustomEffects;
using Nexus.Service.Lighting.Engine.Gpu;
using Nexus.Service.Models.Lighting;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using static Nexus.Service.Widgets.AppActions.AppActionHelpers;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>
/// Host actions for lighting effects and saved lighting presets. Starting an effect goes
/// through the saved-look path the Stream Deck rgbEffect action and the MCP scenario tool use,
/// and applying a preset goes through the layout-preset activation the lighting page and the
/// Deck lightingPreset action use, so an app and a key press land on the same state.
/// </summary>
public static class LightingEffectActions
{
    /// <summary>Effect values that map to dedicated fields of a start; every other name is a shader uniform.</summary>
    private static readonly Dictionary<string, string> BaseFields = new(StringComparer.Ordinal)
    {
        ["speed"] = "u_speed",
        ["hue"] = "u_hue",
        ["colorize"] = "u_colorize",
        ["saturation"] = "u_saturation",
        ["contrast"] = "u_contrast",
    };

    public static void RegisterAll(AppActionRegistry registry)
    {
        registry.Register("lighting.effects", (services, args, _) =>
        {
            var custom = services.GetService<CustomEffectStore>();
            var key = Str(args, "key");
            var all = ListEffects(custom);
            if (!string.IsNullOrEmpty(key))
            {
                var wanted = NormalizeKey(key!);
                all = all.Where(e => string.Equals(e.Key, wanted, StringComparison.Ordinal)).ToList();
                if (all.Count == 0)
                {
                    return Task.FromResult<JsonElement?>(Ack(false, "unknown effect"));
                }
            }
            var json = JsonSerializer.Serialize(new AppLightingEffectsDto { Effects = all }, AppJsonContext.Default.AppLightingEffectsDto);
            using var doc = JsonDocument.Parse(json);
            return Task.FromResult<JsonElement?>(doc.RootElement.Clone());
        }, AppActionTier.Phone);

        registry.Register("lighting.setEffect", (services, args, _) =>
        {
            var followGlobal = Bool(args, "followGlobal") == true;
            var raw = Str(args, "key");
            if (!followGlobal && string.IsNullOrEmpty(raw))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "missing key"));
            }
            var gates = services.GetService<Nexus.Service.Lifecycle.FeatureGates>();
            if (gates is not null && !gates.Lighting)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "lighting disabled"));
            }
            if (LightingDeviceActions.ResolveTargets(services, args, out var targets) is { } targetError)
            {
                return Task.FromResult<JsonElement?>(targetError);
            }
            if (followGlobal)
            {
                if (targets is null)
                {
                    return Task.FromResult<JsonElement?>(Ack(false, "followGlobal needs devices"));
                }
                if (!string.IsNullOrEmpty(raw) || args!.ContainsKey("params"))
                {
                    return Task.FromResult<JsonElement?>(Ack(false, "followGlobal takes no key or params"));
                }
                return Task.FromResult<JsonElement?>(LightingDeviceActions.ApplyPin(services, targets, null, "global"));
            }
            var key = NormalizeKey(raw!);
            if (!ShaderLibrary.IsKnownKey(key))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "unknown effect"));
            }
            IReadOnlyDictionary<string, ShaderParamSpec> specs;
            try
            {
                specs = ShaderLibrary.Params(key);
            }
            catch (System.IO.FileNotFoundException)
            {
                // A custom effect deleted between the check and here is unknown.
                return Task.FromResult<JsonElement?>(Ack(false, "unknown effect"));
            }
            var values = ReadValues(args, specs, key, out var problem, Str(args, "__appId") == Nexus.Service.Mcp.Tools.NexusActionTool.CallerId);
            if (problem is not null)
            {
                return Task.FromResult<JsonElement?>(Ack(false, problem));
            }

            var store = services.GetRequiredService<IConfigStore>();
            if (targets is not null)
            {
                return Task.FromResult<JsonElement?>(PinEffect(services, store, targets, key, values));
            }

            StartGlobalEffect(store, services.GetRequiredService<ILightingProvider>(), key, values);
            BroadcastLighting(services);
            return Task.FromResult<JsonElement?>(Ack(true, applied: key));
        }, AppActionTier.Phone);

        registry.Register("lighting.presets", (services, _, _) =>
        {
            var lighting = services.GetRequiredService<IConfigStore>().Load().Lighting;
            var dto = new AppLightingPresetsDto
            {
                Presets = lighting.LayoutPresets.Select(p => new AppLightingPresetDto { Id = p.Id, Name = p.Name }).ToList(),
                ActiveId = lighting.ActiveLayoutPresetId,
            };
            var json = JsonSerializer.Serialize(dto, AppJsonContext.Default.AppLightingPresetsDto);
            using var doc = JsonDocument.Parse(json);
            return Task.FromResult<JsonElement?>(doc.RootElement.Clone());
        }, AppActionTier.Phone);

        registry.Register("lighting.applyPreset", (services, args, _) =>
        {
            var id = Str(args, "id");
            if (string.IsNullOrEmpty(id))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "missing id"));
            }
            var gates = services.GetService<Nexus.Service.Lifecycle.FeatureGates>();
            if (gates is not null && !gates.Lighting)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "lighting disabled"));
            }
            var store = services.GetRequiredService<IConfigStore>();
            if (!store.Load().Lighting.LayoutPresets.Exists(p => p.Id == id))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "unknown preset"));
            }
            // The same activation the lighting page's route and the Deck lightingPreset action run;
            // it broadcasts the lighting change itself.
            var activated = Nexus.Service.Routes.DevicesRoutes.ActivateLayoutPreset(
                id!,
                store,
                services.GetRequiredService<Nexus.Service.Sockets.MultiplexHub>(),
                services.GetRequiredService<Nexus.Service.Devices.ILightingDeviceProvider>(),
                services.GetRequiredService<ILightingProvider>(),
                services.GetService<Nexus.Service.Lighting.Rgb.RgbBridge>(),
                services.GetRequiredService<Nexus.Service.Lighting.Smart.SmartLightProvider>(),
                services.GetRequiredService<Nexus.Service.Lighting.Engine.LightingEngine>());
            return Task.FromResult<JsonElement?>(activated ? Ack(true, applied: id) : Ack(false, "unknown preset"));
        }, AppActionTier.Phone);
    }

    /// <summary>
    /// A targeted effect: the Lighting page's per-device pin, so the named devices stop following the global mode and nothing else changes.
    /// A Static-catalog effect pins as the page's staticLookPin does, from the effect's saved slot look with the caller's values over it;
    /// an Animate effect pins as its saved look, so values are refused.
    /// </summary>
    private static JsonElement PinEffect(IServiceProvider services, IConfigStore store, List<string> targets, string key, List<KeyValuePair<string, float>> values)
    {
        if (!StaticEffectCatalog.Contains(key))
        {
            if (values.Count > 0)
            {
                return Ack(false, "params are not supported for a device target on this effect");
            }
            return LightingDeviceActions.ApplyPin(services, targets, new Nexus.Service.Persistence.DevicePin { Kind = Nexus.Service.Persistence.DevicePinKinds.Animate, Effect = key }, key);
        }
        var lighting = store.Load().Lighting;
        var look = AnimateTemplateDefaults.SavedStart(lighting, key);
        var pin = new Nexus.Service.Persistence.DevicePin
        {
            Kind = Nexus.Service.Persistence.DevicePinKinds.Static,
            Effect = key,
            Intensity = look.Intensity,
            Hue = Math.Clamp(look.Hue, 0f, 1f),
            Colorize = look.Colorize,
            Saturation = Math.Clamp(look.Saturation, 0f, 1f),
            Contrast = look.Contrast,
            Params = look.Params.ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal),
            Slot = lighting.Animate.Templates is { } t && t.TryGetValue(key, out var bundle) && bundle is not null ? bundle.Selected : 0,
        };
        foreach (var (name, value) in values)
        {
            switch (name)
            {
                case "intensity": pin.Intensity = value; break;
                case "hue": pin.Hue = value; break;
                case "colorize": pin.Colorize = value; break;
                case "saturation": pin.Saturation = value; break;
                case "contrast": pin.Contrast = value; break;
                default: pin.Params!["u_" + name] = value; break;
            }
        }
        return LightingDeviceActions.ApplyPin(services, targets, pin, key);
    }

    /// <summary>Starts the effect across every synced device: its saved look, then the caller's values over it,
    /// so an app that sets only the hue keeps the user's own tuning for everything else.</summary>
    internal static void StartGlobalEffect(IConfigStore store, ILightingProvider l, string key, List<KeyValuePair<string, float>> values)
    {
        var start = BuildGlobalStart(store.Load().Lighting, key, values);
        start.Persist = true;
        l.StartAnimate(start);
    }

    /// <summary>The effect's saved look with the caller's values over it, ready to start.</summary>
    internal static Nexus.Service.Models.Lighting.AnimateHeadlessStart BuildGlobalStart(
        LightingSettings lighting, string key, List<KeyValuePair<string, float>> values)
    {
        var start = AnimateTemplateDefaults.SavedStart(lighting, key);
        foreach (var (name, value) in values)
        {
            if (BaseFields.ContainsKey(name))
            {
                switch (name)
                {
                    case "speed": start.Speed = (int)MathF.Round(value * 50f); break;
                    case "hue": start.Hue = value; break;
                    case "colorize": start.Colorize = value; break;
                    case "saturation": start.Saturation = value; break;
                    default: start.Contrast = value; break;
                }
                continue;
            }
            var glsl = "u_" + name;
            start.Params.RemoveAll(p => p.Name == glsl);
            start.Params.Add(new ShaderParam { Name = glsl, Value = value });
        }
        return start;
    }

    /// <summary>Built-in effect keys are lowercase; a custom key matches exactly as stored. Same
    /// resolution the Deck rgbEffect action applies, plus the retired-key aliases.</summary>
    internal static string NormalizeKey(string raw)
    {
        var key = SimplePatternMigration.Normalize(raw.Trim());
        return ShaderLibrary.IsCustomKey(key) ? key : key.ToLowerInvariant();
    }

    internal static List<AppLightingEffectDto> ListEffects(CustomEffectStore? custom)
    {
        var list = new List<AppLightingEffectDto>();
        foreach (var key in ShaderLibrary.AllEffectKeys)
        {
            list.Add(Describe(key, LightingEffectNames.Get(key) ?? key));
        }
        if (custom is not null)
        {
            foreach (var entry in custom.List())
            {
                var key = ShaderLibrary.CustomPrefix + entry.Id;
                if (ShaderLibrary.IsKnownKey(key))
                {
                    list.Add(Describe(key, entry.Name));
                }
            }
        }
        return list;
    }

    private static AppLightingEffectDto Describe(string key, string name)
    {
        var dto = new AppLightingEffectDto
        {
            Key = key,
            Name = name,
            Kind = ShaderLibrary.IsCustomKey(key) ? "custom" : StaticEffectCatalog.Contains(key) ? "static" : "animate",
            Audio = ShaderLibrary.IsAudioEffect(key),
            Look = EffectLooks.For(key),
        };
        var colorSlots = 0;
        try
        {
            foreach (var (glsl, spec) in ShaderLibrary.Params(key))
            {
                if (!spec.Declared || (glsl == "u_speed" && StaticEffectCatalog.Contains(key)))
                {
                    continue;
                }
                if (glsl.Length == 6 && glsl[0] == 'u' && glsl[1] == '_' && glsl[2] is >= 'a' and <= 'd' && glsl.EndsWith("Hue", StringComparison.Ordinal))
                {
                    colorSlots++;
                }
                dto.Params.Add(new AppEffectParamDto
                {
                    Name = glsl.StartsWith("u_", StringComparison.Ordinal) ? glsl[2..] : glsl,
                    Min = spec.Min,
                    Max = spec.Max,
                    Step = spec.Step,
                    Default = spec.Default,
                });
            }
        }
        catch (System.IO.FileNotFoundException)
        {
            // A custom effect deleted while listing: it lists with no parameters.
        }
        dto.Colors = colorSlots > 1 ? colorSlots : null;
        return dto;
    }

    /// <summary>The caller's <c>params</c> object as app-side name to value, clamped into the effect's
    /// declared range. A name the effect does not declare, or a value that is not a finite number, is a problem.</summary>
    internal static List<KeyValuePair<string, float>> ReadValues(
        Dictionary<string, JsonElement>? args, IReadOnlyDictionary<string, ShaderParamSpec> specs, string key, out string? problem, bool modelCaller = false)
    {
        problem = null;
        var result = new List<KeyValuePair<string, float>>();
        if (args is null || !args.TryGetValue("params", out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return result;
        }
        if (el.ValueKind != JsonValueKind.Object)
        {
            problem = "params must be an object of numbers";
            return result;
        }
        foreach (var prop in el.EnumerateObject())
        {
            var name = prop.Name.StartsWith("u_", StringComparison.Ordinal) ? prop.Name[2..] : prop.Name;
            var glsl = BaseFields.TryGetValue(name, out var baseGlsl) ? baseGlsl : "u_" + name;
            if (!specs.TryGetValue(glsl, out var spec) || !spec.Declared)
            {
                problem = $"effect '{key}' has no parameter '{name}'";
                return result;
            }
            if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetDouble(out var number) || !double.IsFinite(number))
            {
                problem = string.Create(CultureInfo.InvariantCulture, $"'{name}' must be a number");
                return result;
            }
            if (name == "speed" && StaticEffectCatalog.Contains(key))
            {
                if (!modelCaller)
                {
                    // An app that sends speed with a still effect keeps the old outcome: applied, speed ignored.
                    continue;
                }
                problem = $"effect '{key}' is a still pattern: it never moves, so speed does nothing. Pick an effect whose kind is animate (for example clockfill or breathing) to get motion.";
                return result;
            }
            // Clamped in double: a value past the float range would cast to infinity and fall back to the default.
            result.Add(new KeyValuePair<string, float>(name, (float)Math.Clamp(number, spec.Min, spec.Max)));
        }
        return result;
    }

    public static IReadOnlyList<string> AllActions => new[] { "lighting.effects", "lighting.setEffect", "lighting.presets", "lighting.applyPreset" };
}
