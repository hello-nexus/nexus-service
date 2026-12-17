using System.Collections.Generic;

namespace Nexus.Service.Models.Widgets;

/// <summary>
/// Listing payload returned by <c>GET /apps-api/installed</c>. Describes an
/// installed app: its capabilities, settings schema, and sizes. The widget
/// facet renders from the bundle's <c>widget.mjs</c>; there is no view tree.
/// </summary>
public sealed class AppInstalledListing
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string? Description { get; set; }
    public string? Category { get; set; } // "device" -> listed under Devices
    public string? IconUrl { get; set; }
    public List<string> Surfaces { get; set; } = new();
    public string? Runtime { get; set; } // "sdk"
    public bool Page { get; set; }       // app declares an expanded page surface
    public AppManifestCapabilities Capabilities { get; set; } = new();
    public AppManifestViewport? Viewport { get; set; }
    public List<AppManifestSettingEntry> Settings { get; set; } = new();
    public List<string> Sizes { get; set; } = new();
    public string? DefaultSize { get; set; }
    public List<string>? GridSizes { get; set; } // sizes offered on panels that hold several widgets; null offers all
    public string Source { get; set; } = ""; // "user" | "bundled" | "local"
    /// <summary>"bundled" | "marketplace" | "bundledCopy" | "legacy" | "unverified" | "local"; first party unless unverified or local.</summary>
    public string Origin { get; set; } = "";
    /// <summary>Hash of the code files for apps that hot reload; a change means re-fetch the bundle even at the same version. Null otherwise.</summary>
    public string? ContentHash { get; set; }
    /// <summary>The app asks for grants the user has not approved; it does not run until approved.</summary>
    public bool ConsentRequired { get; set; }
    public List<string> RequestedCapabilities { get; set; } = new();
    public List<string> MissingCapabilities { get; set; } = new();
    /// <summary>The user chose "always allow" for this local app's key presses and typed text. Never true for a Marketplace app.</summary>
    public bool InputGranted { get; set; }
    public bool Preinstalled { get; set; }   // OEM bake-in: active at first boot, no user install
    public bool Immersive { get; set; }      // widget opts into the panel's fullscreen view
    public bool ImmersiveDoubleSwipe { get; set; } // immersive view requires a second swipe to close
    public bool SingleInstance { get; set; } // only one instance per panel
    public bool Freeform { get; set; }       // widget resizes freely on panels
    /// <summary>Wingman widgets only: the source draws sample data for the catalog preview. Null for every other app.</summary>
    public bool? SamplePreview { get; set; }
}

public sealed class AppInstalledListingResponse
{
    public List<AppInstalledListing> Apps { get; set; } = new();
    /// <summary>Apps on disk that are not loaded; absent from <see cref="Apps"/>.</summary>
    public List<AppOffListing> Off { get; set; } = new();
    /// <summary>Side-loaded copies refused with reason "id_collision"; their id belongs to a loaded app and is never in <see cref="Off"/>.</summary>
    public List<AppOffListing> Refused { get; set; } = new();
    /// <summary>Apps the source migration moved to the side-load root, each by name, so the user can find them (turn on Developer mode).</summary>
    public List<Nexus.Service.Widgets.AppMovedStatus> Moved { get; set; } = new();
}

/// <summary>Marketplace catalogue entry: an app that could be installed
/// (or already is) into the user apps dir.</summary>
public sealed class AppCatalogEntry
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string? Description { get; set; }
    public string? IconUrl { get; set; }
    public List<string> Surfaces { get; set; } = new();
    public AppManifestCapabilities Capabilities { get; set; } = new();
    public string Source { get; set; } = ""; // "bundled" | "user"
    public bool Installed { get; set; }      // true if a copy exists under user widgets
    public bool Preinstalled { get; set; }   // OEM bake-in: active at first boot, no user install
}

public sealed class AppCatalogResponse
{
    public List<AppCatalogEntry> Entries { get; set; } = new();
}

public sealed class AppInstallRequest
{
    public string Id { get; set; } = "";
}

public sealed class AppInstallResponse
{
    public bool Installed { get; set; }
    public string Id { get; set; } = "";
    public string? Error { get; set; }
}

/// <summary>
/// Result of <c>POST /apps-api/installed/{id}/code-session</c>. The session
/// id is a short-lived URL-path token; the worker's module imports inherit it
/// automatically, so the host doesn't need to embed Bearer auth in module
/// import URLs.
/// </summary>
public sealed class AppCodeSessionResponse
{
    public string SessionId { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public int ExpiresInSeconds { get; set; }
    public string? Error { get; set; }
}
