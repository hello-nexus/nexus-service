using System.Collections.Generic;

namespace Nexus.Service.Models.Widgets;

/// <summary>Hosts and actions of one capability bucket.</summary>
public sealed class WingmanWidgetCapabilityList
{
    public List<string> Hosts { get; set; } = new();
    public List<string> Actions { get; set; } = new();
}

/// <summary>What still waits on the user. Only internet hosts do: the actions a widget may run need no approval, and one
/// outside the ceiling can never be approved, so neither is reported as waiting.</summary>
public sealed class WingmanWidgetPendingList
{
    public List<string> Hosts { get; set; } = new();
}

/// <summary>One Wingman-authored widget as the web lists it.</summary>
public sealed class WingmanWidgetDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string? Revision { get; set; }
    public bool CanUndo { get; set; }
    public List<string> Sizes { get; set; } = new();
    public string? DefaultSize { get; set; }
    public List<string> SensorsRead { get; set; } = new();
    public bool AppData { get; set; }
    /// <summary>What the manifest declares.</summary>
    public WingmanWidgetCapabilityList Requested { get; set; } = new();
    /// <summary>The user-approved subset of <see cref="Requested"/>; only these are honored.</summary>
    public WingmanWidgetCapabilityList Approved { get; set; } = new();
    /// <summary>Requested minus approved: inert until the user approves.</summary>
    public WingmanWidgetPendingList Pending { get; set; } = new();
    /// <summary>The widget can read the PC's serial number and Windows product key, so an approved internet host could receive them.</summary>
    public bool ReadsPcIdentity { get; set; }
    /// <summary>Errors held for the model to read (load and runtime), newest last.</summary>
    public int ErrorCount { get; set; }
    /// <summary>When the widget was last written (create, edit or rename), in Unix milliseconds.</summary>
    public long ModifiedAt { get; set; }
}

/// <summary>Body for POST /wingman/widgets/{id}/rename.</summary>
public sealed class WingmanWidgetRenameRequest
{
    public string Name { get; set; } = "";
}

/// <summary>Values for <see cref="WingmanWidgetUse.Surface"/>.</summary>
public static class WingmanWidgetUseSurfaces
{
    public const string Dashboard = "dashboard";
    public const string Panel = "panel";
}

/// <summary>One screen a Wingman widget is placed on.</summary>
public sealed class WingmanWidgetUse
{
    public string Surface { get; set; } = "";
    /// <summary>The panel device's name; empty for the dashboard.</summary>
    public string Name { get; set; } = "";
    /// <summary>Not on the screen now, only in one of its saved presets.</summary>
    public bool PresetOnly { get; set; }
}

public sealed class WingmanWidgetUsageResponse
{
    public List<WingmanWidgetUse> Uses { get; set; } = new();
}

public sealed record WingmanDeletedWidget(string Id, string Name, string Revision);

public sealed class WingmanWidgetListResponse
{
    public WingmanDeletedWidget? LastDeleted { get; set; }
    public List<WingmanWidgetDto> Widgets { get; set; } = new();
}

/// <summary>Body for POST /wingman/widgets/{id}/approve and /revoke. <c>All</c> covers every pending (approve) or approved (revoke) entry.</summary>
public sealed class WingmanWidgetCapabilityRequest
{
    public List<string>? Hosts { get; set; }
    public bool All { get; set; }
}

/// <summary>Body the web host posts when a Wingman widget fails to boot or throws.</summary>
public sealed class WingmanWidgetErrorReport
{
    /// <summary>boot-error, worker-error, unhandled-rejection, callback-error, log-error or contract-issue.</summary>
    public string Kind { get; set; } = "";
    public string Message { get; set; } = "";
    public int? Line { get; set; }
    public int? Column { get; set; }
    /// <summary>The widget version that failed, so an error from a stale bundle can be told apart.</summary>
    public string? Version { get; set; }
    /// <summary>Set by a widget render page: the capture this error belongs to.</summary>
    public string? CaptureId { get; set; }
}

public sealed class WingmanWidgetErrorEntry
{
    public string Kind { get; set; } = "";
    public string Message { get; set; } = "";
    public int? Line { get; set; }
    public int? Column { get; set; }
    public string? Version { get; set; }
    public string At { get; set; } = "";
}

public sealed class WingmanWidgetErrorsResponse
{
    public string Id { get; set; } = "";
    public List<WingmanWidgetErrorEntry> Errors { get; set; } = new();
}

/// <summary>Frame on the <c>wingman/widgets</c> topic. Subscribers refetch GET /wingman/widgets (and /apps-api/installed on created, updated, deleted).</summary>
public sealed class WingmanWidgetsChangedFrame
{
    public long Revision { get; set; }
    /// <summary>created, updated, deleted, approval or error.</summary>
    public string Kind { get; set; } = "";
    public string AppId { get; set; } = "";
}

/// <summary>What a widget render page reports once the widget mounted (or failed to), with the tile's rectangle in CSS pixels.</summary>
public sealed class WidgetRenderReadyRequest
{
    /// <summary>ready, mount-error or not-found.</summary>
    public string State { get; set; } = "";
    public string? Detail { get; set; }
    public double? TileX { get; set; }
    public double? TileY { get; set; }
    public double? TileWidth { get; set; }
    public double? TileHeight { get; set; }
    /// <summary>Contract findings the page withheld before posting them (its caps and report budget).</summary>
    public int? ContractDropped { get; set; }
}

/// <summary>Why a render host cannot render a capture session.</summary>
public sealed class WidgetRenderFaultRequest
{
    public string Reason { get; set; } = "";
}
