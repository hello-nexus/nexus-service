using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Persistence;
using Nexus.Service.Update;

namespace Nexus.Service.Devices;

/// <summary>Schema v34: Lian Li left the beta-only lock. An install upgrading from a stable build ran every Lian Li device locked off, so they all stay off and it is told once; one upgrading from a prerelease or dev build keeps what it ran.</summary>
public static class LianLiStableMigration
{
    public const int SchemaVersion = 34;

    /// <summary>Every Lian Li Nexus Control handler; the default-on ones need an explicit off. Hub slots past the first follow the first hub.</summary>
    internal static readonly string[] Handlers =
    {
        "lianli", "lianli-tl", "lianli-wireless", "lianli-flex", "lianli-aio",
        "lianli-hydroshift-lcd", "lianli-galahad2-lcd", "lianli-screen88", "lianli-hydroshift2",
        "lianli-hydroshift2-curve", "lianli-edge-hub-adv",
    };

    public static void Apply(NexusSettings doc)
    {
        doc.Devices ??= new DevicesSettings();
        doc.Update ??= new UpdateSettings();
        if (!UpgradesFromStableBuild(doc.Update)) return;
        var devices = doc.Devices;
        devices.NexusControlEnabled = devices.NexusControlEnabled.Where(h => !IsLianLi(h)).ToList();
        var disabled = new List<string>(devices.NexusControlDisabled);
        foreach (var handler in Handlers)
        {
            if (DeviceControlPolicy.DefaultOn(handler) && !disabled.Contains(handler, StringComparer.OrdinalIgnoreCase))
            {
                disabled.Add(handler);
            }
        }
        devices.NexusControlDisabled = disabled;
        devices.LianLiAvailableNotice = true;
    }

    /// <summary>Reads the build the install last ran, else its stored channel. 99.x is a local dev build, which never locked Lian Li.</summary>
    internal static bool UpgradesFromStableBuild(UpdateSettings update)
    {
        if (VersionCompare.TryParseSemver(update.LastRunVersion, out var v))
        {
            return v.Major != 99 && !VersionCompare.IsPrerelease(update.LastRunVersion);
        }
        return !string.Equals(update.UpdateChannel, "beta", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLianLi(string handlerId) => handlerId.StartsWith("lianli", StringComparison.OrdinalIgnoreCase);
}
