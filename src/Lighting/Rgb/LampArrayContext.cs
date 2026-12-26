using System;
using System.Collections.Generic;
using System.Diagnostics;
using Nexus.Service.Conflicts;
using Nexus.Service.Models.Conflicts;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>What else could drive a HID LampArray board, logged once per daemon next to the daemon's own LampArray lines.</summary>
internal static class LampArrayContext
{
    /// <summary>Prefix of the LampArray lines in nexus-rgb/openrgb-headless.</summary>
    internal const string DaemonTag = "[HID LampArray]";

    internal static string Describe()
    {
        var lighting = WindowsDynamicLighting.IsSupported() ? WindowsDynamicLighting.ReadEnabled() : new WindowsDynamicLightingState();
        return Format(lighting, RunningProcessNames());
    }

    internal static string Format(WindowsDynamicLightingState lighting, IEnumerable<string> processNames)
    {
        // iGame Center runs as iGameCenter and iGameCenter.Service.
        var vendor = new List<string>();
        foreach (var name in processNames)
        {
            if (name.StartsWith("iGame", StringComparison.OrdinalIgnoreCase))
            {
                vendor.Add(name);
            }
        }
        return $"LampArray context: windows dynamic lighting available={lighting.Available} enabled={lighting.Enabled}, "
            + $"iGame Center {(vendor.Count == 0 ? "not running" : "running (" + string.Join(", ", vendor) + ")")}";
    }

    private static List<string> RunningProcessNames()
    {
        var names = new List<string>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                { names.Add(process.ProcessName); }
                catch (InvalidOperationException) { }
            }
        }
        return names;
    }
}
