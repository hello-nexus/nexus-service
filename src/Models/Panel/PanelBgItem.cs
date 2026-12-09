using System.Collections.Generic;

namespace Nexus.Service.Models.Panel;

/// <summary>
/// One imported panel-background asset. Stored under
/// panel-backgrounds/&lt;deviceId&gt;/&lt;id&gt;/ as media.mp4 or media.jpg
/// (already cropped and scaled to the device's native resolution), plus
/// thumb.jpg and meta.json. Source file is not retained.
/// An asset that kept its transparency uses media.png / media.gif and thumb.png
/// instead; <see cref="Alpha"/> selects between the two sets.
/// </summary>
public sealed class PanelBgItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = ""; // "static" | "animated"
    public int Width { get; set; }
    public int Height { get; set; }
    public long ImportedAtUnixMs { get; set; }
    public double DurationSec { get; set; }

    /// <summary>Media is png (static) or gif (animated) and the thumbnail png. False for assets imported before transparency support.</summary>
    public bool Alpha { get; set; }

    /// <summary>Extension of a media file copied in unconverted (".webm", ".mov"...); null for a baked asset.</summary>
    public string? MediaExt { get; set; }
}

public sealed class PanelBgListResponse
{
    public List<PanelBgItem> Items { get; set; } = new();
    public bool Error { get; set; }
    public string Msg { get; set; } = "Ok";
}

public sealed class PanelBgImportResponse
{
    public PanelBgItem? Item { get; set; }
    public bool Error { get; set; }
    public string Msg { get; set; } = "Ok";
}

public sealed class PanelBgResponse
{
    public bool Error { get; set; }
    public string Msg { get; set; } = "Ok";
}

/// <summary>Background a Q-series panel keeps to show without the service; a null <see cref="MediaId"/> makes it drop its copy.</summary>
public sealed class PanelOfflineBackgroundResponse
{
    public string? MediaId { get; set; }

    /// <summary>One of <see cref="Nexus.Service.Media.MediaKinds"/>.</summary>
    public string? MediaKind { get; set; }

    /// <summary>Lowercase hex SHA-256: the panel's cache key and download check.</summary>
    public string? Sha256 { get; set; }

    public long Size { get; set; }

    public string? Url { get; set; }

    /// <summary>The user's time format; "system" follows the host user's own time pattern, null when it cannot be read and the panel uses its locale.</summary>
    public bool? Hour12 { get; set; }

    /// <summary>Host UTC offset now, in minutes east of UTC; the panel trusts its own zone only while it matches.</summary>
    public int? UtcOffsetMinutes { get; set; }

    public bool Error { get; set; }
    public string Msg { get; set; } = "Ok";
}

public sealed class PanelBgStageResponse
{
    public string? StageId { get; set; }
    /// <summary>video | gif | image: which element the cropper renders the source with.</summary>
    public string? MediaKind { get; set; }

    /// <summary>The staged source carries real transparency, so the cropper has a "keep transparency" choice to offer.</summary>
    public bool Alpha { get; set; }

    public bool Error { get; set; }
    public string Msg { get; set; } = "Ok";
}
