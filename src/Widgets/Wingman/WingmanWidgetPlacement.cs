using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;

namespace Nexus.Service.Widgets.Wingman;

public sealed record WingmanTile(string PageId, int Index, PanelWidgetDto Widget);

/// <summary>Only this widget's instances and playlist positions are private to its undo point.</summary>
public sealed record WingmanWidgetPlacement(
    string? Device, string? Preset, bool Portrait, List<WingmanTile> Tiles,
    Dictionary<string, JsonElement>? Config, int PlayIndex, int OrderIndex, long? Cursor, string? ImmersiveId)
{
    internal sealed record Slot(string? Device, string? Preset, bool Portrait, PanelLayoutDto? Layout, Action<PanelLayoutDto> Set);

    internal static IEnumerable<Slot> Slots(NexusSettings settings)
    {
        yield return new(null, null, false, settings.Panel.DashboardLayout, l => settings.Panel.DashboardLayout = l);
        foreach (var p in settings.Panel.DashboardPresets ?? [])
            yield return new(null, p.Id, false, p.Layout, l => p.Layout = l);
        foreach (var d in settings.PanelDevices.Values)
        {
            yield return new(d.Id, null, false, d.Layout, l => d.Layout = l);
            yield return new(d.Id, null, true, d.PortraitLayout, l => d.PortraitLayout = l);
            foreach (var p in d.Presets ?? [])
            {
                yield return new(d.Id, p.Id, false, p.Layout, l => p.Layout = l);
                yield return new(d.Id, p.Id, true, p.PortraitLayout, l => p.PortraitLayout = l);
            }
        }
    }

    internal static bool Contains(PanelLayoutDto layout, string type) =>
        PanelDeviceRegistry.HasWidgetType(layout, type) || layout.SingleWidgetConfigs?.ContainsKey(type) == true;

    internal static WingmanWidgetPlacement Capture(Slot slot, string type)
    {
        var layout = PanelPresets.CloneLayout(slot.Layout)!;
        var tiles = layout.Pages.SelectMany(p => p.Widgets.Select((w, i) => new WingmanTile(p.Id, i, w)))
            .Where(t => t.Widget.Type == type).ToList();
        var list = layout.WidgetPlaylist;
        return new(slot.Device, slot.Preset, slot.Portrait, tiles, layout.SingleWidgetConfigs?.GetValueOrDefault(type),
            list?.Types.IndexOf(type) ?? -1, list?.Order.IndexOf(type) ?? -1, list?.Cursor?.Type == type ? list.Cursor.At : null,
            tiles.Any(t => t.Widget.Id == layout.ImmersiveOnLoadWidgetId) ? layout.ImmersiveOnLoadWidgetId : null);
    }

    internal void Restore(PanelLayoutDto layout, string type)
    {
        foreach (var tile in Tiles)
        {
            var page = layout.Pages.Find(p => p.Id == tile.PageId);
            if (page is null || tile.Widget.Type != type) continue;
            // A tile added since the edit is independent of the instances in the recovery point.
            foreach (var other in layout.Pages)
            {
                other.Widgets.RemoveAll(w => w.Type == type && w.Id == tile.Widget.Id);
            }
            page.Widgets.Insert(Math.Clamp(tile.Index, 0, page.Widgets.Count), tile.Widget);
            if (tile.Widget.Id == ImmersiveId) layout.ImmersiveOnLoadWidgetId = ImmersiveId;
        }
        if (Config is not null) (layout.SingleWidgetConfigs ??= new())[type] = Config;
        if (layout.WidgetPlaylist is not { } list) return;
        if (PlayIndex >= 0)
        {
            list.Types.RemoveAll(t => t == type);
            list.Types.Insert(Math.Min(PlayIndex, list.Types.Count), type);
        }
        if (OrderIndex >= 0)
        {
            list.Order.RemoveAll(t => t == type);
            list.Order.Insert(Math.Min(OrderIndex, list.Order.Count), type);
        }
        if (Cursor is { } at) list.Cursor = new PanelWidgetPlaylistCursorDto { Type = type, At = at };
    }
}
