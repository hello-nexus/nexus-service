using System;
using System.Collections.Generic;
using Nexus.Service.Devices;

namespace Nexus.Service.Sockets;

/// <summary>
/// Default-deny WebSocket topic allowlist for Remote Assist support sessions.
/// Every entry is View-safe hardware, sensor, diagnostics, cooling, lighting,
/// display, device, or profile/preference state. Composite "monitoring",
/// process lists, network per-PID, screentime, audio/media, pairing, hotkeys,
/// deck, apps, cloud, and user-file topics are excluded by default.
/// </summary>
public static class SupportTopicAllowlist
{
    private static readonly HashSet<string> AllowedTopics = new(StringComparer.OrdinalIgnoreCase)
    {
        // Hardware sensor streams (excludes composite "monitoring" which carries processes and network)
        "summary",
        "cpu",
        "gpu",
        "memory",
        "storage",
        "motherboard",
        "extras",

        // Cooling state, curves, realtime RPM/duty, thermal guard warnings, layout
        "cooling-curves",
        "cooling-realtime",
        PanelTopics.Cooling,
        PanelTopics.CoolingWarnings,
        PanelTopics.CoolingLayout,

        // Lighting state and LED mapping revisions (excludes binary /lighting/output and screen capture)
        PanelTopics.Lighting,
        PanelTopics.MappingApplied,

        // Hardware devices, keyboard settings revision, displays, panel device status
        DeviceBroadcaster.Topic,
        PanelTopics.Keeb,
        PanelTopics.Displays,
        PanelTopics.PanelDevice,

        // System hardware setup, case, accent, preferences revision
        PanelTopics.SystemSetup,
        PanelTopics.SystemCase,
        PanelTopics.SystemAccent,
        PanelTopics.Prefs,

        // Diagnostics alerts, SMART poll state, 1 Hz sensor history tail
        PanelTopics.SensorAlerts,
        PanelTopics.SmartPoll,
        PanelTopics.MonitoringHistoryTail,
    };

    public static IReadOnlySet<string> Allowed => AllowedTopics;

    // Every Nexus topic is readable by the rep except pairing, cloud accounts and the assist session itself.
    private static readonly string[] DeniedTopicPrefixes = { "panel/phone", "pair", "cloud", "account", "assist" };

    public static bool IsAllowed(string? topic)
    {
        if (string.IsNullOrWhiteSpace(topic))
            return false;
        if (AllowedTopics.Contains(topic))
            return true;
        foreach (var prefix in DeniedTopicPrefixes)
        {
            if (topic.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }
}
