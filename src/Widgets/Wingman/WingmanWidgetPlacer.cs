using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Models.Panel;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;
using Nexus.Service.Telemetry;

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

    /// <summary>Mirrors nexus-web DESKTOP_GRID_ROWS.</summary>
    public const int MinGridRows = 8;

    private const int MaxRecent = 32;

    private readonly IConfigStore _store;
    private readonly MultiplexHub _hub;
    private readonly DashboardLayoutRevision _revision;
    private readonly ITelemetry? _telemetry;
    private readonly object _recentGate = new();
    private readonly List<(long Revision, string PageId, PanelWidgetDto Widget)> _recent = new();
    private readonly DeletedWidgetTypes _deleted;

    public WingmanWidgetPlacer(IConfigStore store, MultiplexHub hub, DashboardLayoutRevision? revision = null, ITelemetry? telemetry = null, DeletedWidgetTypes? deleted = null)
    {
        _deleted = deleted ?? new DeletedWidgetTypes();
        _store = store;
        _hub = hub;
        _revision = revision ?? new DashboardLayoutRevision();
        _telemetry = telemetry;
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
        PanelLayoutDto? before = null;
        PanelLayoutDto? after = null;
        _store.Update(s =>
        {
            before = s.Panel.DashboardLayout;
            var next = before is null ? PanelLayoutDefaults.ForSurface(PanelSurfaces.Desktop) : PanelPresets.CloneLayout(before)!;
            (result, var added) = PlaceInto(next, type, order, preferred);
            if (added is null)
            {
                return;
            }
            s.Panel.DashboardLayout = next;
            after = next;
            var revision = _revision.Bump();
            lock (_recentGate)
            {
                _recent.Add((revision, next.Pages[0].Id, CloneWidget(added)));
                if (_recent.Count > MaxRecent)
                {
                    _recent.RemoveAt(0);
                }
            }
        });
        if (after is not null)
        {
            if (_telemetry is not null)
            {
                AppLifecycleTelemetry.LayoutChanged(_telemetry, before, after, PanelSurfaces.Desktop);
            }
            PanelTopics.BroadcastPrefs(_hub);
        }
        return result;
    }

    internal List<WingmanWidgetPlacement> Capture(string type)
    {
        var saved = new List<WingmanWidgetPlacement>();
        _store.Read(s =>
        {
            foreach (var slot in WingmanWidgetPlacement.Slots(s))
            {
                if (slot.Layout is { } layout && WingmanWidgetPlacement.Contains(layout, type))
                    saved.Add(WingmanWidgetPlacement.Capture(slot, type));
            }
        });
        return saved;
    }

    public void RemoveEverywhere(string type)
    {
        _deleted.Add(type);
        Restore(type, null);
    }

    internal void Restore(string type, List<WingmanWidgetPlacement>? saved)
    {
        PanelLayoutDto? before = null;
        PanelLayoutDto? after = null;
        var devices = new HashSet<string>();
        var changed = _store.TryUpdate(s =>
        {
            before = s.Panel.DashboardLayout;
            var any = false;
            foreach (var slot in WingmanWidgetPlacement.Slots(s))
            {
                if (slot.Layout is not { } layout) continue;
                var prior = saved?.Find(p => p.Device == slot.Device && p.Preset == slot.Preset && p.Portrait == slot.Portrait);
                if (saved is null ? !WingmanWidgetPlacement.Contains(layout, type) : prior is null) continue;
                var next = PanelPresets.CloneLayout(layout)!;
                if (prior is null)
                {
                    PanelDeviceRegistry.RemoveFromLayout(next, type);
                    next.SingleWidgetConfigs?.Remove(type);
                }
                else
                {
                    prior.Restore(next, type);
                }
                slot.Set(next);
                if (slot.Device is { } device) devices.Add(device);
                any = true;
            }
            after = s.Panel.DashboardLayout;
            if (any)
            {
                var revision = _revision.Bump();
                lock (_recentGate)
                {
                    _recent.RemoveAll(r => r.Widget.Type == type);
                    foreach (var page in after?.Pages ?? [])
                    {
                        foreach (var tile in page.Widgets.Where(w => w.Type == type))
                            _recent.Add((revision, page.Id, CloneWidget(tile)));
                    }
                    if (_recent.Count > MaxRecent) _recent.RemoveRange(0, _recent.Count - MaxRecent);
                }
            }
            return any;
        });
        if (!changed) return;
        if (_telemetry is not null && after is not null && before != after)
            AppLifecycleTelemetry.LayoutChanged(_telemetry, before, after, PanelSurfaces.Desktop);
        PanelTopics.BroadcastPrefs(_hub);
        foreach (var device in devices) PanelTopics.BroadcastPanelDevice(_hub, device);
    }

    /// <summary>
    /// Runs inside the settings lock of a layout save. A placement newer than the revision the save was based on, still in
    /// the stored layout and missing from the saved one, is put back (at its cell if free, else the first free spot): the
    /// save was made without seeing it. A save based on a revision that already included it may remove it. A deleted
    /// widget is dropped from any save.
    /// </summary>
    public void KeepRecent(PanelLayoutDto incoming, long? baseRevision, PanelLayoutDto? stored)
    {
        _deleted.DropFrom(incoming);
        if (baseRevision is not { } seen || stored is null)
        {
            return;
        }
        var inStored = stored.Pages.SelectMany(p => p.Widgets).Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
        var inIncoming = incoming.Pages.SelectMany(p => p.Widgets).Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
        List<(string PageId, PanelWidgetDto Widget)> missing;
        lock (_recentGate)
        {
            missing = _recent
                .Where(r => r.Revision > seen && inStored.Contains(r.Widget.Id) && !inIncoming.Contains(r.Widget.Id))
                .Select(r => (r.PageId, CloneWidget(r.Widget)))
                .ToList();
        }
        foreach (var (pageId, widget) in missing)
        {
            if (incoming.Pages.Count == 0)
            {
                incoming.Pages.Add(new PanelPageDto { Id = Guid.NewGuid().ToString() });
            }
            var page = incoming.Pages.Find(p => p.Id == pageId) ?? incoming.Pages[0];
            var (cols, span) = Span(widget.Size);
            if (widget.Col + cols <= GridCols && !Overlaps(page.Widgets, widget.Col, widget.Row, cols, span))
            {
                page.Widgets.Add(widget);
            }
            else if (FirstFreeRect(page.Widgets, GridRows(page) + span, cols, span) is { } slot)
            {
                widget.Col = slot.Col;
                widget.Row = slot.Row;
                page.Widgets.Add(widget);
            }
        }
    }

    /// <summary>Places into page 0 of <paramref name="layout"/>; the widget it added is null when nothing was added. The grid always has room below the last widget, as the store's install placement allows.</summary>
    internal static (WingmanPlacementResult Result, PanelWidgetDto? Added) PlaceInto(PanelLayoutDto layout, string type, IReadOnlyList<string> sizesInOrder, string preferred)
    {
        if (layout.Pages.Count == 0)
        {
            layout.Pages.Add(new PanelPageDto { Id = Guid.NewGuid().ToString() });
        }
        var page = layout.Pages[0];
        var existing = page.Widgets.FirstOrDefault(w => string.Equals(w.Type, type, StringComparison.Ordinal));
        if (existing is not null)
        {
            return (new WingmanPlacementResult(true, null, existing.Size, existing.Col, existing.Row, true, false), null);
        }
        var baseRows = GridRows(page);
        foreach (var size in sizesInOrder)
        {
            var (cols, span) = Span(size);
            if (FirstFreeRect(page.Widgets, baseRows + span, cols, span) is not { } slot)
            {
                continue;
            }
            var widget = new PanelWidgetDto { Id = Guid.NewGuid().ToString(), Type = type, Size = size, Col = slot.Col, Row = slot.Row };
            page.Widgets.Add(widget);
            return (new WingmanPlacementResult(true, null, size, slot.Col, slot.Row, false, size != preferred), widget);
        }
        return (WingmanPlacementResult.Refused($"No free position was found at any of the widget's sizes ({string.Join(", ", sizesInOrder)}); nothing was changed."), null);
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

    /// <summary>Base rows, or the bottom edge of the lowest widget when that is lower.</summary>
    private static int GridRows(PanelPageDto page)
    {
        var rows = MinGridRows;
        foreach (var w in page.Widgets)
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
