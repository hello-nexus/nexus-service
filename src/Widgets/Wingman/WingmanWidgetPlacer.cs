using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Models.Panel;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;

namespace Nexus.Service.Widgets.Wingman;

/// <summary>What a placement did. <see cref="Reason"/> is set exactly when nothing was placed.</summary>
public sealed record WingmanPlacementResult(bool Placed, string? Reason, string? Size, int Col, int Row, bool AlreadyPlaced, bool SizeChanged)
{
    public static WingmanPlacementResult Refused(string reason) => new(false, reason, null, 0, 0, false, false);
}

/// <summary>Writes a Wingman widget into the saved desktop dashboard layout and announces it on the prefs topic, so it lands with no dashboard open.</summary>
public sealed class WingmanWidgetPlacer
{
    /// <summary>Mirrors nexus-web DESKTOP_GRID_COLUMNS.</summary>
    public const int GridCols = 16;

    /// <summary>Mirrors nexus-web DESKTOP_GRID_ROWS; the grid grows past it only to the lowest widget.</summary>
    public const int MinGridRows = 8;

    /// <summary>A dashboard saves its whole layout after a debounce, so a save made before the placement can arrive after it; this long a placement survives such a save.</summary>
    internal static readonly TimeSpan ProtectWindow = TimeSpan.FromSeconds(3);

    private readonly IConfigStore _store;
    private readonly MultiplexHub _hub;
    private readonly Func<DateTime> _utcNow;
    private readonly object _recentGate = new();
    private readonly List<(DateTime At, PanelWidgetDto Widget)> _recent = new();

    public WingmanWidgetPlacer(IConfigStore store, MultiplexHub hub) : this(store, hub, () => DateTime.UtcNow)
    {
    }

    internal WingmanWidgetPlacer(IConfigStore store, MultiplexHub hub, Func<DateTime> utcNow)
    {
        _store = store;
        _hub = hub;
        _utcNow = utcNow;
    }

    /// <summary>Requested or default size first, then the widget's other sizes smallest first, as the dashboard's own add does. Never moves or removes a widget; one already on the dashboard is reported where it is.</summary>
    public WingmanPlacementResult Place(AppEntry entry, string? requestedSize)
    {
        var offered = entry.Manifest.Sizes.Where(WingmanWidgetValidator.AllowedSizes.Contains).Distinct().ToList();
        if (offered.Count == 0)
        {
            return WingmanPlacementResult.Refused($"Widget '{entry.Id}' offers none of the allowed sizes ({string.Join(", ", WingmanWidgetValidator.AllowedSizes)}). Call update_widget with sizes.");
        }
        if (requestedSize is not null && !offered.Contains(requestedSize))
        {
            return WingmanPlacementResult.Refused($"'{requestedSize}' is not a size of widget '{entry.Id}'. Its sizes: {string.Join(", ", offered)}.");
        }
        var preferred = requestedSize ?? (entry.Manifest.DefaultSize is { } def && offered.Contains(def) ? def : offered[0]);
        var order = new List<string> { preferred };
        order.AddRange(offered.Where(s => s != preferred).OrderBy(s => Area(s)));

        var type = WidgetSettingsService.AppTypePrefix + entry.Id;
        var result = WingmanPlacementResult.Refused("");
        var changed = false;
        _store.Update(s =>
        {
            var layout = s.Panel.DashboardLayout ??= PanelLayoutDefaults.ForSurface(PanelSurfaces.Desktop);
            (result, var added) = PlaceInto(layout, type, order, preferred);
            if (added is not null)
            {
                changed = true;
                lock (_recentGate)
                {
                    PruneRecent();
                    _recent.Add((_utcNow(), CloneWidget(added)));
                }
            }
        });
        if (changed)
        {
            PanelTopics.BroadcastPrefs(_hub);
        }
        return result;
    }

    /// <summary>Runs inside the settings lock of a layout save: restores a recent placement the saved layout lacks, at its cell if free, else the first free spot, else not at all.</summary>
    public void KeepRecent(PanelLayoutDto incoming)
    {
        List<PanelWidgetDto> missing;
        lock (_recentGate)
        {
            PruneRecent();
            if (_recent.Count == 0)
            {
                return;
            }
            var present = incoming.Pages.SelectMany(p => p.Widgets).Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
            missing = _recent.Where(r => !present.Contains(r.Widget.Id)).Select(r => CloneWidget(r.Widget)).ToList();
        }
        foreach (var widget in missing)
        {
            if (incoming.Pages.Count == 0)
            {
                incoming.Pages.Add(new PanelPageDto { Id = Guid.NewGuid().ToString() });
            }
            var page = incoming.Pages[0];
            var rows = GridRows(incoming);
            var (cols, span) = Span(widget.Size);
            if (!Overlaps(page.Widgets, widget.Col, widget.Row, cols, span) && widget.Col + cols <= GridCols && widget.Row + span <= rows)
            {
                page.Widgets.Add(widget);
            }
            else if (FirstFreeRect(page.Widgets, rows, cols, span) is { } slot)
            {
                widget.Col = slot.Col;
                widget.Row = slot.Row;
                page.Widgets.Add(widget);
            }
        }
    }

    private void PruneRecent()
    {
        var cutoff = _utcNow() - ProtectWindow;
        _recent.RemoveAll(r => r.At < cutoff);
    }

    /// <summary>Places into page 0 of <paramref name="layout"/>; the widget it added is null when nothing was added.</summary>
    internal static (WingmanPlacementResult Result, PanelWidgetDto? Added) PlaceInto(PanelLayoutDto layout, string type, IReadOnlyList<string> sizesInOrder, string preferred)
    {
        foreach (var existing in layout.Pages.SelectMany(p => p.Widgets))
        {
            if (string.Equals(existing.Type, type, StringComparison.Ordinal))
            {
                return (new WingmanPlacementResult(true, null, existing.Size, existing.Col, existing.Row, true, false), null);
            }
        }
        if (layout.Pages.Count == 0)
        {
            layout.Pages.Add(new PanelPageDto { Id = Guid.NewGuid().ToString() });
        }
        var page = layout.Pages[0];
        var rows = GridRows(layout);
        foreach (var size in sizesInOrder)
        {
            var (cols, span) = Span(size);
            if (FirstFreeRect(page.Widgets, rows, cols, span) is not { } slot)
            {
                continue;
            }
            var widget = new PanelWidgetDto { Id = Guid.NewGuid().ToString(), Type = type, Size = size, Col = slot.Col, Row = slot.Row };
            page.Widgets.Add(widget);
            return (new WingmanPlacementResult(true, null, size, slot.Col, slot.Row, false, size != preferred), widget);
        }
        return (WingmanPlacementResult.Refused($"The dashboard has no free space for this widget at any of its sizes ({string.Join(", ", sizesInOrder)}). The user has to make room first; nothing was moved or removed."), null);
    }

    private static (int Cols, int Rows) Span(string size)
    {
        var (cols, rows) = Y70LayoutPlacement.ParseSpan(size);
        return (Math.Min(Math.Max(1, cols), GridCols), Math.Max(1, rows));
    }

    private static int Area(string size)
    {
        var (cols, rows) = Span(size);
        return cols * rows;
    }

    /// <summary>The grid keeps its base rows and grows to the bottom edge of the lowest widget on any page.</summary>
    private static int GridRows(PanelLayoutDto layout)
    {
        var rows = MinGridRows;
        foreach (var w in layout.Pages.SelectMany(p => p.Widgets))
        {
            rows = Math.Max(rows, w.Row + Span(w.Size).Rows);
        }
        return rows;
    }

    private static (int Col, int Row)? FirstFreeRect(List<PanelWidgetDto> existing, int rows, int colSpan, int rowSpan)
    {
        for (var r = 0; r + rowSpan <= rows; r++)
        {
            for (var c = 0; c + colSpan <= GridCols; c++)
            {
                if (!Overlaps(existing, c, r, colSpan, rowSpan))
                {
                    return (c, r);
                }
            }
        }
        return null;
    }

    private static bool Overlaps(List<PanelWidgetDto> existing, int col, int row, int colSpan, int rowSpan)
    {
        foreach (var w in existing)
        {
            var (ws, hs) = Span(w.Size);
            if (col < w.Col + ws && w.Col < col + colSpan && row < w.Row + hs && w.Row < row + rowSpan)
            {
                return true;
            }
        }
        return false;
    }

    private static PanelWidgetDto CloneWidget(PanelWidgetDto w) => new()
    {
        Id = w.Id,
        Type = w.Type,
        Size = w.Size,
        Col = w.Col,
        Row = w.Row,
        Config = w.Config is null ? null : new Dictionary<string, JsonElement>(w.Config),
    };
}
