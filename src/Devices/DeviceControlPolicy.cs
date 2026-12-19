using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Devices.Handlers;

namespace Nexus.Service.Devices;

/// <summary>
/// Brand policy for the Nexus Control gate. A hub in ConflictAppByHandler
/// defaults off because its vendor app also drives it, and stays off whether or
/// not that app runs until the user turns Nexus Control on. A device whose
/// competing app starts whitelisted
/// (<see cref="Conflicts.ConflictAppDefinition.DefaultWhitelisted"/>) defaults
/// off: that app keeps the device until the user turns Nexus Control on.
/// Hyte/iBUYPOWER hardware, streamed panels (which have no on/off row to
/// re-enable), and shared buses (whose monitoring nothing else provides)
/// default on, as does any handler in neither ConflictAppByHandler nor
/// UnverifiedHandlers. One source of truth for both facts. A device the user
/// has on waits while its app runs only when that app is whitelisted, or when
/// the device is in YieldsWhileAppRuns (<see cref="VendorAppControlPause"/>).
/// </summary>
public static class DeviceControlPolicy
{
    private static readonly Dictionary<string, string> ConflictAppByHandler = new(StringComparer.OrdinalIgnoreCase)
    {
        ["lianli"] = "lian-li-l-connect",
        ["lianli2"] = "lian-li-l-connect",
        ["lianli3"] = "lian-li-l-connect",
        ["lianli4"] = "lian-li-l-connect",
        ["lianli-tl"] = "lian-li-l-connect",
        ["lianli-wireless"] = "lian-li-l-connect",
        ["lianli-flex"] = "lian-li-l-connect",
        ["lianli-aio"] = "lian-li-l-connect",
        ["lianli-hydroshift-lcd"] = "lian-li-l-connect",
        ["strimer"] = "lian-li-l-connect",
        ["lianli-screen88"] = "lian-li-l-connect",
        ["lianli-hydroshift2"] = "lian-li-l-connect",
        ["lianli-hydroshift2-curve"] = "lian-li-l-connect",
        ["lianli-galahad2-lcd"] = "lian-li-l-connect",
        ["corsair"] = "icue",
        ["corsair-link-lcd"] = "icue",
        ["steelseries-apex-oled"] = "steelseries-gg",
    };

    // Lian Li (incl. Strimer) and Corsair handlers drive the hardware whose
    // support is experimental (surfaced with a badge in the UI); no other is.
    private static readonly string[] ExperimentalHandlerPrefixes = { "lianli", "strimer", "corsair" };

    // Read-only sensor hubs under those prefixes: Nexus only reads them, so they ship on stable builds.
    private static readonly HashSet<string> StableHandlers = new(StringComparer.OrdinalIgnoreCase)
    {
        Peripherals.LianLiEdgeHubAdv.LianLiEdgeHubAdvProtocol.DeviceId,
    };

    /// <summary>
    /// Handlers that default off for a reason other than a competing app: hardware whose
    /// protocol we transcribed but have never run against a unit. A wrong guess here drives
    /// someone's cooler, so these wait for an explicit opt-in even though nothing else is
    /// holding the device.
    /// </summary>
    private static readonly HashSet<string> UnverifiedHandlers = new(StringComparer.OrdinalIgnoreCase)
    {
        "lianli-galahad2-lcd",
        "corsair-xc7-lcd", "corsair-capellix-lcd", "corsair-nautilus-lcd", "idcooling-fx-lcd",
        "asrock-lcd", "asus-slc4-lcd", "corsair-link-lcd",
        "thermalright-lcd", "thermalright-trofeo-vision", "asus-ryujin-lcd", "asus-ryujin-extreme", "lianli-screen88", "asus-glacial-lcd",
        "deepcool-mystique", "steelseries-apex-oled",
    };

    /// <summary>Feeds <see cref="ConflictAppFor"/> alone: names a competing app for the UI hint; the handler defaults on unless that app starts whitelisted.</summary>
    private static readonly Dictionary<string, string> HintOnlyConflictAppByHandler = new(StringComparer.OrdinalIgnoreCase)
    {
        ["tryx"] = "tryx-kanali",
        ["nzxt-kraken"] = "nzxt-cam",
        ["nzxt-fan-controller"] = "nzxt-cam",
        ["zmatrices-lcd"] = "zmatrices",
        ["zmatrices-max-e87"] = "zmatrices",
        ["streamdeck"] = StreamDeckHandler.ElgatoConflictAppId,
        ["asiahorse-umbra"] = "asiahorse-umbra",
        ["deepcool-mystique"] = "deepcool",
        [Peripherals.Corsair.Galleon.GalleonSdProtocol.HandlerId] = "icue",
    };

    /// <summary>Waits while its app runs, whitelisted or not: the LINK hub shares its file handles across hosts, so Nexus frames land in iCUE's open profile files and are stored (fw 4.1.656).</summary>
    private static readonly HashSet<string> YieldsWhileAppRuns = new(StringComparer.OrdinalIgnoreCase)
    {
        "corsair",
    };

    private static readonly Dictionary<string, string> BusByHandler = new(StringComparer.OrdinalIgnoreCase)
    {
        [SmbusDramHandler.HandlerId] = "smbus",
    };

    /// <summary>Prerelease and dev-tools builds may control experimental hardware; a stable release lists it locked off. Settable for tests only.</summary>
    internal static bool ExperimentalUnlocked { get; set; } =
#if DEV_TOOLS
        true;
#else
        Update.VersionCompare.IsPrerelease(BuildInfo.Version);
#endif

    /// <summary>True for experimental hardware on a stable build: Nexus never controls it and the conflict system ignores it.</summary>
    public static bool RequiresBeta(string handlerId) => !ExperimentalUnlocked && IsExperimental(handlerId);

    public static bool DefaultOn(string handlerId) =>
        !ConflictAppByHandler.ContainsKey(handlerId)
        && !UnverifiedHandlers.Contains(handlerId)
        && !(HintOnlyConflictAppByHandler.TryGetValue(handlerId, out var app)
            && Conflicts.ConflictWatcher.FindById(app)?.DefaultWhitelisted == true);

    /// <summary>Every handler with a competing app, from both maps.</summary>
    public static IEnumerable<string> HandlersWithConflictApp()
    {
        foreach (var handler in ConflictAppByHandler.Keys)
        {
            if (!RequiresBeta(handler)) yield return handler;
        }
        foreach (var handler in HintOnlyConflictAppByHandler.Keys)
        {
            if (!RequiresBeta(handler)) yield return handler;
        }
    }

    public static bool YieldsToRunningApp(string handlerId) => YieldsWhileAppRuns.Contains(handlerId);

    public static string? ConflictAppFor(string handlerId)
        => RequiresBeta(handlerId) ? null
            : ConflictAppByHandler.TryGetValue(handlerId, out var id) ? id
            : HintOnlyConflictAppByHandler.TryGetValue(handlerId, out var hintApp) ? hintApp
            : null;

    /// <summary>Every handler that competes with <paramref name="appId"/>, from both maps.</summary>
    public static List<string> HandlersFor(string appId)
    {
        var handlers = new List<string>();
        foreach (var handler in HandlersWithConflictApp())
        {
            if (string.Equals(ConflictAppFor(handler), appId, StringComparison.OrdinalIgnoreCase)) handlers.Add(handler);
        }
        return handlers;
    }

    /// <summary>Each conflict app's handlers from both maps, locked or not.</summary>
    internal static IEnumerable<IGrouping<string, string>> AllHandlersByApp() =>
        ConflictAppByHandler.Concat(HintOnlyConflictAppByHandler)
            .GroupBy(kv => kv.Value, kv => kv.Key, StringComparer.OrdinalIgnoreCase);

    /// <summary>"usb" for every USB handler, "smbus" for the chipset-bus pseudo-device.</summary>
    public static string BusFor(string handlerId)
        => BusByHandler.TryGetValue(handlerId, out var bus) ? bus : "usb";

    /// <summary>
    /// True for Lian Li and Corsair handlers, whose support is experimental, except the read-only ones in StableHandlers.
    /// Drives the "Experimental" badge in the UI.
    /// </summary>
    public static bool IsExperimental(string handlerId) =>
        !StableHandlers.Contains(handlerId)
        && ExperimentalHandlerPrefixes.Any(p => handlerId.StartsWith(p, StringComparison.OrdinalIgnoreCase));
}
