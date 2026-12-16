using System;
using Nexus.Service.Activity;
using Nexus.Service.Lighting;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;

namespace Nexus.Service.Settings;

/// <summary>The single write behind each simple setting, shared by its route and Wingman's settings tool so both land the same stored state, side effects and broadcasts.</summary>
public static class AppSettingOps
{
    public static void SetOutputVolume(IVolumeProvider volume, MultiplexHub hub, double level)
    {
        volume.SetVolume(level);
        PanelTopics.BroadcastVolume(hub);
    }

    public static void SetMicVolume(IVolumeProvider volume, double level) => volume.SetCaptureVolume(level);

    public static void SetLightingPaused(ILightingProvider lighting, MultiplexHub hub, bool paused)
    {
        lighting.SetPaused(paused);
        PanelTopics.BroadcastLighting(hub);
    }

    public static void SetMusicReactive(ILightingProvider lighting, MultiplexHub hub, bool enabled)
    {
        lighting.SetMusicReactive(enabled);
        PanelTopics.BroadcastLighting(hub);
    }

    /// <summary>Null on success; otherwise the refusal text.</summary>
    public static string? SetAudioOutput(IConfigStore store, MultiplexHub hub, string? deviceId, string? deviceName, string? direction)
    {
        var dir = string.IsNullOrEmpty(direction) ? "output" : direction;
        if (dir != "output" && dir != "input")
        {
            return "direction must be output or input";
        }
        store.Update(s =>
        {
            s.Lighting.AudioOutputDeviceId = deviceId ?? "";
            s.Lighting.AudioOutputDeviceName = deviceName ?? "";
            s.Lighting.AudioOutputDeviceDirection = dir;
        });
        PanelTopics.BroadcastLighting(hub);
        return null;
    }

    public static void SetSleepBlackout(IConfigStore store, SleepBlackoutCoordinator blackout, bool enabled)
    {
        store.Update(s => s.Lighting.SleepBlackout = enabled);
        if (!enabled)
        {
            blackout.OnResumed();
        }
    }

    public static void SetLockBlackout(IConfigStore store, SleepBlackoutCoordinator blackout, bool enabled)
    {
        store.Update(s => s.Lighting.LockBlackout = enabled);
        if (!enabled)
        {
            blackout.OnSessionUnlocked();
        }
    }

    /// <summary>Null on success; otherwise the refusal text. The settings object is replaced, never mutated: the controller reads a snapshot.</summary>
    public static string? SetIdleDim(IConfigStore store, MultiplexHub hub, bool enabled, int timeoutSeconds, int level)
    {
        var min = Lighting.IdleDim.IdleDimController.MinTimeoutSeconds;
        var max = Lighting.IdleDim.IdleDimController.MaxTimeoutSeconds;
        if (timeoutSeconds != 0 && (timeoutSeconds < min || timeoutSeconds > max))
        {
            return $"timeoutSeconds must be 0 or {min}..{max}";
        }
        var clamped = Math.Clamp(level, 0, 100);
        store.Update(s => s.Lighting.IdleDim = new() { Enabled = enabled, TimeoutSeconds = timeoutSeconds, Level = clamped });
        PanelTopics.BroadcastLighting(hub);
        return null;
    }

    public static void SetFpsTracking(IConfigStore store, bool enabled) => store.Update(s =>
    {
        s.Fps ??= new FpsSettings();
        s.Fps.TrackingEnabled = enabled;
    });

    public static void SetFpsReports(IConfigStore store, bool enabled) => store.Update(s =>
    {
        s.Fps ??= new FpsSettings();
        s.Fps.SessionReportsEnabled = enabled;
    });

    public static void SetScreenTimeTracking(IConfigStore store, bool enabled) => store.Update(s =>
    {
        s.ScreenTime ??= new ScreenTimeSettings();
        s.ScreenTime.TrackingEnabled = enabled;
    });

    /// <summary>An empty or blank name clears the custom name. A wireless chain's name is shared with the lighting list.</summary>
    public static void SetFanName(IConfigStore store, MultiplexHub hub, string id, string? name)
    {
        var chain = LightingDeviceNames.IsWirelessChainId(id);
        store.Update(s =>
        {
            if (chain)
            {
                LightingDeviceNames.SetName(s, id, name);
            }
            else if (string.IsNullOrWhiteSpace(name))
            {
                s.Cooling.FanNames.Remove(id);
            }
            else
            {
                s.Cooling.FanNames[id] = name.Trim();
            }
        });
        if (chain)
        {
            PanelTopics.BroadcastLighting(hub);
        }
        PanelTopics.BroadcastCooling(hub);
    }
}
