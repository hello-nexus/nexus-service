using System;
using Nexus.Service.Models.Lighting;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;

namespace Nexus.Service.Lighting;

/// <summary>
/// The one read and write of the master brightness slider, shared by
/// <c>/lighting/global-brightness</c> and the widget actions so both land the
/// same settings change, preset capture and broadcast.
/// </summary>
public static class MasterBrightnessSettings
{
    public static GlobalBrightnessBody Read(NexusSettings settings) =>
        new() { Value = settings.Lighting.GlobalBrightness, MasterScalesDevices = settings.MasterScalesDevices };

    /// <summary>
    /// Writes the slider (0..1) and/or the scales-devices switch, folds the new level into the
    /// active preset, and broadcasts. A null level or switch leaves that setting unchanged. A
    /// non-finite level is treated as no change: Math.Clamp(NaN, ...) is NaN, which would
    /// propagate through RgbBridge.OnFrame and zero every LED.
    /// </summary>
    public static void Apply(IConfigStore store, MultiplexHub? hub, float? value, bool? masterScalesDevices)
    {
        float? clamped = value is { } v && float.IsFinite(v) ? Math.Clamp(v, 0f, 1f) : null;
        store.Update(s =>
        {
            if (masterScalesDevices is { } on)
            {
                s.MasterScalesDevices = on;
            }
            if (clamped is { } level)
            {
                s.Lighting.GlobalBrightness = level;
                LightingPresetLooks.CaptureIntoActive(s);
            }
        });
        if (hub is not null)
        {
            PanelTopics.BroadcastLighting(hub);
        }
    }
}
