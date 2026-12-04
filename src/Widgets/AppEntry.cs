using Nexus.Service.Models.Widgets;

namespace Nexus.Service.Widgets;

/// <summary>Why an app is trusted to load. Bundled, Marketplace, BundledCopy and Legacy are first party.</summary>
public enum AppOrigin
{
    Bundled,
    /// <summary>A store install whose signed release record verifies against the pinned key.</summary>
    Marketplace,
    /// <summary>A user-root copy of a bundled app, written by the service.</summary>
    BundledCopy,
    /// <summary>In the user root before provenance was tracked; keeps loading until the store classifies it.</summary>
    Legacy,
    /// <summary>In the user root with no provenance, loaded only while Developer mode is on.</summary>
    Unverified,
    /// <summary>Side-loaded from the local root, loaded only while Developer mode is on.</summary>
    Local,
    /// <summary>Authored by Wingman in the wingman root. The user's own widget, not a side-load: Developer mode does not gate it and its capabilities are approved per widget.</summary>
    Wingman,
}

/// <summary>
/// Resolved view of one installed widget. The <see cref="RootPath"/> is the
/// directory under which <c>manifest.json</c> and <c>index.html</c> live.
/// </summary>
public sealed class AppEntry
{
    private AppOrigin? _origin;

    public required string Id { get; init; }
    public required string RootPath { get; init; }
    public required AppManifest Manifest { get; init; }
    public required AppInstallPaths.Source Source { get; init; }

    public AppOrigin Origin
    {
        get => _origin ?? Source switch
        {
            AppInstallPaths.Source.Bundled => AppOrigin.Bundled,
            AppInstallPaths.Source.Local => AppOrigin.Local,
            AppInstallPaths.Source.Wingman => AppOrigin.Wingman,
            _ => AppOrigin.Legacy,
        };
        init => _origin = value;
    }

    /// <summary>Hash of the app's code files; set for apps that hot reload, so a rebuild changes it without a version bump.</summary>
    public string? ContentHash { get; init; }

    /// <summary>An app from outside the Marketplace and the bundle that the user approves through the side-load consent.</summary>
    public bool SideLoaded => Origin is AppOrigin.Local or AppOrigin.Unverified;

    /// <summary>Nexus cloud hosts are reachable only by first-party apps; side-loaded and Wingman apps never are.</summary>
    public bool FirstParty => !SideLoaded && Origin != AppOrigin.Wingman;
}

/// <summary>An app on disk the registry knows but does not load.</summary>
public sealed class AppOffEntry
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Version { get; init; }
    public required AppInstallPaths.Source Source { get; init; }
    public required string Reason { get; init; }
}

public static class AppOffReasons
{
    public const string DeveloperModeOff = "developer_mode_off";
    public const string IdCollision = "id_collision";
    public const string Unverified = "unverified";
}
