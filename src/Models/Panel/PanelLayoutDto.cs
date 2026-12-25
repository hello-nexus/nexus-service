using System.Collections.Generic;
using System.Text.Json;

namespace Nexus.Service.Models.Panel;

/// <summary>
/// Layout for the panel widget engine. Kiosk layouts live on panel device
/// records; the desktop dashboard layout is profile-scoped under
/// <c>UiSettings.DashboardLayout</c>.
/// </summary>
public sealed class PanelLayoutDto
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Schema version. v2 stores explicit (Col, Row) per
    /// widget instead of a flat Position index. No client migrates v1
    /// coordinates: the web ignores Position and repacks v1 widgets in
    /// list order on load. Default is 1 so JSON records missing the
    /// field deserialize as legacy; new records explicitly set 2 in
    /// PanelLayoutDefaults.</summary>
    public int LayoutSchemaVersion { get; set; } = 1;

    public string Surface { get; set; } = "y70";

    public List<PanelPageDto> Pages { get; set; } = new();

    /// <summary>The one Deck shown on every page, flush with the top (row 0) or bottom edge; its full rows are reserved on every page. Null when none.</summary>
    public PanelWidgetDto? Docked { get; set; }

    public string? ActivePageId { get; set; }

    /// <summary>
    /// Single-widget surfaces (Q-series) show one widget at a time. Swapping
    /// which widget is shown would otherwise discard the outgoing widget's
    /// config; this remembers each widget type's last config so switching back
    /// restores it. Keyed by widget type ("clock", "media", ...). Null on
    /// multi-widget surfaces, where each widget's config lives on its own
    /// PanelWidgetDto in Pages. Values are raw JSON, same shape as
    /// PanelWidgetDto.Config.
    /// </summary>
    public Dictionary<string, Dictionary<string, JsonElement>>? SingleWidgetConfigs { get; set; }

    /// <summary>
    /// Single-widget surfaces: widget types the panel rotates through, each
    /// rendered with its <see cref="SingleWidgetConfigs"/> entry. Null when never set.
    /// </summary>
    public PanelWidgetPlaylistDto? WidgetPlaylist { get; set; }

    /// <summary>
    /// Id of the widget the panel opens straight into immersive view on load,
    /// skipping the dashboard. At most one per layout, and it must live on the
    /// FIRST page or be the docked one - the web client clears this when the id
    /// names no widget there. Null (the default) means the panel opens on the dashboard.
    /// </summary>
    public string? ImmersiveOnLoadWidgetId { get; set; }

    /// <summary>Every widget on the layout: each page's, then the docked one.</summary>
    public IEnumerable<PanelWidgetDto> AllWidgets()
    {
        foreach (var page in Pages)
        {
            foreach (var widget in page.Widgets)
            {
                yield return widget;
            }
        }
        if (Docked is not null)
        {
            yield return Docked;
        }
    }
}

public sealed class PanelWidgetPlaylistDto
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public bool Enabled { get; set; }

    /// <summary>Seconds each widget holds.</summary>
    public int Interval { get; set; } = 15;

    public bool Shuffle { get; set; }

    /// <summary>Enabled widget kind keys in play order; each appears at most once.</summary>
    public List<string> Types { get; set; } = new();

    /// <summary>Every arranged widget kind, enabled or not, in the editor's library order.</summary>
    public List<string> Order { get; set; } = new();

    /// <summary>Last manual jump from the editor; renderers show its type and restart the interval.</summary>
    public PanelWidgetPlaylistCursorDto? Cursor { get; set; }
}

public sealed class PanelWidgetPlaylistCursorDto
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Type { get; set; } = "";

    /// <summary>Unix ms; a new value re-fires a jump to the same type.</summary>
    public long At { get; set; }
}

public sealed class PanelPageDto
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Id { get; set; } = "";
    public string? Label { get; set; }
    /// <summary>Optional icon shown for this page in a Page-switcher Deck.</summary>
    public Nexus.Service.Deck.DeckIcon? Icon { get; set; }
    public List<PanelWidgetDto> Widgets { get; set; } = new();
}

public sealed class PanelWidgetDto
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Id { get; set; } = "";

    /// <summary>Widget kind key ("clock", "performance", "media", ...). String so older
    /// services don't reject a newer widget type - unknown types are preserved verbatim.</summary>
    public string Type { get; set; } = "";

    /// <summary>Widget size as "{cols}x{rows}" grid spans, or a named variant such as "2x2round".</summary>
    public string Size { get; set; } = "2x2";

    /// <summary>Top-left column on the page grid (0-indexed).
    /// Schema v2 canonical placement; gaps between widgets are
    /// allowed and never auto-filled.</summary>
    public int Col { get; set; }

    /// <summary>Top-left row on the page grid (0-indexed).</summary>
    public int Row { get; set; }

    /// <summary>Schema v1 flat position. Kept for round-tripping
    /// old layouts the web client has not migrated yet; ignored
    /// when Col/Row are populated.</summary>
    public int Position { get; set; }

    /// <summary>Schema v1 landscape flat position. Same back-compat
    /// note as Position.</summary>
    public int PositionHorizontal { get; set; }

    public bool IsImmersive { get; set; }

    /// <summary>Per-widget lock: the surface blocks drag and resize until unlocked. Null = unlocked.</summary>
    public bool? Locked { get; set; }

    /// <summary>
    /// Per-instance widget config. Values are raw JSON - widget code reads
    /// scalars directly (string / number / bool) or structured shapes (arrays,
    /// objects) declared by the widget itself. Same wire shape native panel
    /// widgets and marketplace widgets both write to.
    /// </summary>
    public Dictionary<string, JsonElement>? Config { get; set; }
}
