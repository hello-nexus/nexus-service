using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Models.Panel;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;

namespace Nexus.Service.Widgets.Wingman;

/// <summary>
/// Where a Wingman widget is placed: the desktop dashboard, each panel device, and the saved presets of both. Read before
/// a delete, so the confirmation can name every screen the widget disappears from.
/// </summary>
public static class WingmanWidgetUsage
{
    public static List<WingmanWidgetUse> Find(NexusSettings s, string widgetId)
    {
        var type = WidgetSettingsService.AppTypePrefix + widgetId;
        var uses = new List<WingmanWidgetUse>();

        // The active preset's stored copy is stale; the live layout stands in for it.
        Add(uses, WingmanWidgetUseSurfaces.Dashboard, "", Count(s.Panel.DashboardLayout, type),
            s.Panel.DashboardPresets?.Any(p => p.Id != s.Panel.DashboardActivePresetId && Count(p.Layout, type) > 0) ?? false);
        foreach (var device in s.PanelDevices.Values.OrderBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            Add(uses, WingmanWidgetUseSurfaces.Panel, device.DisplayName, PanelLayoutSlots.All(device).Sum(layout => Count(layout, type)),
                device.Presets?.Any(p => p.Id != device.ActivePresetId && Count(p.Layout, type) + Count(p.PortraitLayout, type) > 0) ?? false);
        }
        return uses;
    }

    private static void Add(List<WingmanWidgetUse> uses, string surface, string name, int placed, bool inPreset)
    {
        if (placed > 0 || inPreset)
        {
            uses.Add(new WingmanWidgetUse { Surface = surface, Name = name, PresetOnly = placed == 0 });
        }
    }

    /// <summary>Tiles of the widget, plus its turn in a playlist that is on.</summary>
    private static int Count(PanelLayoutDto? layout, string type) => layout is null
        ? 0
        : layout.Pages.Sum(p => p.Widgets.Count(w => string.Equals(w.Type, type, StringComparison.Ordinal)))
            + (layout.WidgetPlaylist is { Enabled: true } playlist && playlist.Types.Contains(type) ? 1 : 0);
}
