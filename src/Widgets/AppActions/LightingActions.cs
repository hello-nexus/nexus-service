using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Lighting;
using Nexus.Service.Models.Lighting;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Serialization;
using static Nexus.Service.Widgets.AppActions.AppActionHelpers;

namespace Nexus.Service.Widgets.AppActions;

/// <summary>Host actions for lighting: read the current sync mode, set it
/// (none/static/music/screen/media or a shader effect key). Gated through the manifest's
/// capabilities.dispatch allowlist.</summary>
public static class LightingActions
{
    public static void RegisterAll(AppActionRegistry registry)
    {
        registry.Register("lighting.state", (services, _, _) =>
        {
            var l = services.GetRequiredService<ILightingProvider>();
            var dto = new CurrentSyncResponse { Sync = l.GetSync() };
            var json = JsonSerializer.Serialize(dto, AppJsonContext.Default.CurrentSyncResponse);
            using var doc = JsonDocument.Parse(json);
            return Task.FromResult<JsonElement?>(doc.RootElement.Clone());
        }, AppActionTier.Phone);

        // Master brightness, 0..100 like displays.setBrightness. The slider only: the time-of-day
        // schedule and idle dim cap it further at the frame writers, and are not reported here.
        registry.Register("lighting.brightness", (services, _, _) =>
        {
            var store = services.GetRequiredService<Nexus.Service.Persistence.IConfigStore>();
            var body = MasterBrightnessSettings.Read(store.Load());
            var dto = new AppLightingBrightnessDto
            {
                Value = (int)Math.Round(Math.Clamp(body.Value ?? 1f, 0f, 1f) * 100f),
                MasterScalesDevices = body.MasterScalesDevices ?? false,
            };
            var json = JsonSerializer.Serialize(dto, AppJsonContext.Default.AppLightingBrightnessDto);
            using var doc = JsonDocument.Parse(json);
            return Task.FromResult<JsonElement?>(doc.RootElement.Clone());
        }, AppActionTier.Phone);

        registry.Register("lighting.setBrightness", (services, args, _) =>
        {
            if (args is null || !args.TryGetValue("value", out var valueEl) || valueEl.ValueKind != JsonValueKind.Number
                || !valueEl.TryGetDouble(out var percent) || !double.IsFinite(percent))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "value must be a number from 0 to 100"));
            }
            if (percent < 0 || percent > 100)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "value must be between 0 and 100"));
            }
            var gates = services.GetService<Nexus.Service.Lifecycle.FeatureGates>();
            if (gates is not null && !gates.Lighting)
                return Task.FromResult<JsonElement?>(Ack(false, "lighting disabled"));
            var store = services.GetRequiredService<Nexus.Service.Persistence.IConfigStore>();
            // The route's own write: same settings change, preset capture and broadcast.
            MasterBrightnessSettings.Apply(store, services.GetService<Nexus.Service.Sockets.MultiplexHub>(), (float)(percent / 100.0), null);
            return Task.FromResult<JsonElement?>(Ack(true, applied: Math.Round(percent).ToString(CultureInfo.InvariantCulture)));
        }, AppActionTier.Phone);

        registry.Register("lighting.setMode", (services, args, _) =>
        {
            var mode = Str(args, "mode") ?? Str(args, "sync");
            if (string.IsNullOrEmpty(mode))
                return Task.FromResult<JsonElement?>(Ack(false, "missing mode"));
            var gates = services.GetService<Nexus.Service.Lifecycle.FeatureGates>();
            if (gates is not null && !gates.Lighting)
                return Task.FromResult<JsonElement?>(Ack(false, "lighting disabled"));
            var l = services.GetRequiredService<ILightingProvider>();
            if (mode is "none" or "off")
            {
                l.StopAll();
            }
            else
            {
                mode = Nexus.Service.Lighting.SimplePatternMigration.Normalize(Nexus.Service.Lighting.RemovedSyncModes.Normalize(mode));
                // Built-in modes and keys are lowercase; custom shader keys match exactly as stored.
                if (!Nexus.Service.Lighting.Engine.Gpu.ShaderLibrary.IsCustomKey(mode))
                    mode = mode.ToLowerInvariant();
                var store = services.GetRequiredService<Nexus.Service.Persistence.IConfigStore>();
                if (mode == "gif")
                    return Task.FromResult<JsonElement?>(Ack(false, "gif mode cannot be started from an app"));
                if (mode == "media" && string.IsNullOrEmpty(store.Load().Lighting.LastMediaId))
                    return Task.FromResult<JsonElement?>(Ack(false, "no media selected"));
                var known = mode is "static" or "music" or "screen" or "media"
                    || Nexus.Service.Lighting.StaticEffectCatalog.Contains(mode)
                    || Nexus.Service.Lighting.Engine.Gpu.ShaderLibrary.IsKnownKey(mode);
                if (!known)
                    return Task.FromResult<JsonElement?>(Ack(false, "unknown mode"));
                var previous = store.Load().Lighting.Sync;
                l.SetSync(mode);
                try
                {
                    // SetSync only stores the mode. Start it through the same path a
                    // profile switch uses so the running engine follows the setting.
                    Nexus.Service.Lifecycle.LiveEngineSync.ApplyLightingOrThrow(store, l);
                }
                catch (Exception ex)
                {
                    l.SetSync(previous ?? "none");
                    return Task.FromResult<JsonElement?>(Ack(false, "could not start mode: " + ex.Message));
                }
            }
            var hub = services.GetService<Nexus.Service.Sockets.MultiplexHub>();
            if (hub is not null)
            {
                Nexus.Service.Sockets.PanelTopics.BroadcastLighting(hub);
            }
            return Task.FromResult<JsonElement?>(Ack(true, applied: mode));
        }, AppActionTier.Phone);

        // Exact flat color through the same start the static headless route and the MCP set_static_color tool use.
        registry.Register("lighting.setColor", (services, args, _) =>
        {
            var hex = Str(args, "hex") ?? Str(args, "color");
            if (string.IsNullOrEmpty(hex))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "missing hex"));
            }
            if (!Nexus.Service.Lighting.StaticColorHex.TryParse(hex, out var r, out var g, out var b))
            {
                return Task.FromResult<JsonElement?>(Ack(false, "hex must be #RRGGBB"));
            }
            var gates = services.GetService<Nexus.Service.Lifecycle.FeatureGates>();
            if (gates is not null && !gates.Lighting)
            {
                return Task.FromResult<JsonElement?>(Ack(false, "lighting disabled"));
            }
            var applied = $"#{r:x2}{g:x2}{b:x2}";
            // A target pins just those devices, the Lighting page's per-device color; no target is the global start below.
            if (LightingDeviceActions.ResolveTargets(services, args, out var targets) is { } targetError)
            {
                return Task.FromResult<JsonElement?>(targetError);
            }
            if (targets is not null)
            {
                return Task.FromResult<JsonElement?>(LightingDeviceActions.ApplyPin(
                    services, targets, FlatColorPin(applied, r, g, b), applied));
            }
            services.GetRequiredService<ILightingProvider>().StartStatic(new StaticHeadlessStart { Color = applied, Persist = true });
            BroadcastLighting(services);
            return Task.FromResult<JsonElement?>(Ack(true, applied: applied));
        }, AppActionTier.Phone);
    }

    /// <summary>The page's colorPin: a flat static fill carrying the hue and saturation of the color.</summary>
    private static Nexus.Service.Persistence.DevicePin FlatColorPin(string hex, byte r, byte g, byte b)
    {
        float rf = r / 255f, gf = g / 255f, bf = b / 255f;
        var max = Math.Max(rf, Math.Max(gf, bf));
        var delta = max - Math.Min(rf, Math.Min(gf, bf));
        float hue = 0f;
        if (delta > 0f)
        {
            hue = max == rf ? ((gf - bf) / delta + (gf < bf ? 6f : 0f)) : max == gf ? (bf - rf) / delta + 2f : (rf - gf) / delta + 4f;
            hue /= 6f;
        }
        return new Nexus.Service.Persistence.DevicePin
        {
            Kind = Nexus.Service.Persistence.DevicePinKinds.Static,
            Effect = Nexus.Service.Routes.LightingRoutes.FlatEffect,
            Color = hex,
            Intensity = 1f,
            Hue = hue,
            Colorize = 0f,
            Saturation = max <= 0f ? 0f : delta / max,
            Contrast = 1f,
            Params = new Dictionary<string, float>(),
            Slot = 0,
        };
    }

    public static IReadOnlyList<string> AllActions => new[] { "lighting.state", "lighting.brightness", "lighting.setBrightness", "lighting.setMode", "lighting.setColor" };
}
