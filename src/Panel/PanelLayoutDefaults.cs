using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nexus.Service.Defaults;
using Nexus.Service.Models.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Platform.Displays;

namespace Nexus.Service.Panel;

/// <summary>
/// Starter layout for a freshly registered panel device. Per-surface
/// definitions live in data/install-defaults.json under panel.layouts.
/// Shown until the user's first edit, which is persisted on the device
/// record and used in place of this default thereafter.
/// </summary>
public static class PanelLayoutDefaults
{
    public static PanelLayoutDto Default() => ForSurface("y70");

    public static PanelLayoutDto ForSurface(string surface)
    {
        // Layouts is nullable on the shared PanelSettings POCO (live profiles
        // leave it null); install-defaults always populates it.
        var layouts = InstallDefaults.Panel.Layouts ?? new PanelLayoutsDefaults();
        var src = surface switch
        {
            "desktop" => layouts.Desktop,
            // Promoted-monitor panels seed from the desktop layout: same
            // landscape, large-canvas shape; no dedicated JSON entry needed.
            Models.Panel.PanelSurfaces.Monitor => layouts.Desktop,
            "phone" => layouts.Phone,
            "q60" => layouts.Q60,
            _ => layouts.Y70,
        };
        return Build(src, surface);
    }

    /// <summary>
    /// Rewrites every page and widget id from <paramref name="seed"/> and its position. Ids must
    /// be stable across reads because clients key open widgets on them.
    /// </summary>
    public static PanelLayoutDto WithStableIds(PanelLayoutDto layout, string seed)
    {
        for (var p = 0; p < layout.Pages.Count; p++)
        {
            var page = layout.Pages[p];
            page.Id = StableId(seed, $"page{p}");
            for (var w = 0; w < page.Widgets.Count; w++)
                page.Widgets[w].Id = StableId(seed, $"page{p}/widget{w}");
        }
        layout.Docked?.Id = StableId(seed, "docked");
        return layout;
    }

    private static string StableId(string seed, string path) =>
        new Guid(MD5.HashData(Encoding.UTF8.GetBytes($"{seed}/{path}"))).ToString();

    /// <summary>Starter page for a panel on a 4:1 strip, where the surface's own seed would fill a quarter of the glass.</summary>
    public static PanelLayoutDto ForStrip(string surface) =>
        Build((InstallDefaults.Panel.Layouts ?? new PanelLayoutsDefaults()).Strip, surface);

    /// <summary>A monitor-surface panel at least three times as long as it is wide.</summary>
    public static bool IsStrip(string? surface, int width, int height) =>
        surface == Models.Panel.PanelSurfaces.Monitor
        && Math.Min(width, height) > 0
        && Math.Max(width, height) >= 3 * Math.Min(width, height);

    private static JsonElement Json(string raw)
    {
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.Clone();
    }

    private static PanelWidgetDto Widget(string type, string size, int col, int row, Dictionary<string, JsonElement>? config = null) =>
        new() { Id = Guid.NewGuid().ToString(), Type = type, Size = size, Col = col, Row = row, Config = config };

    /// <summary>Portrait starter stack of the Horizon panel on its grid; keep in step with the web's family default widgets.</summary>
    private static PanelLayoutDto HorizonSeed(string surface) =>
        BarSeed(surface, calendar: (0, 4), monitoring: (0, 6), weather: (2, 6), media: (0, 8), deck: (0, 15));

    /// <summary>The same widgets side by side, for the landscape Meridian; keep in step with the web's family default widgets.</summary>
    private static PanelLayoutDto MeridianSeed(string surface) =>
        BarSeed(surface, calendar: (4, 0), monitoring: (4, 2), weather: (6, 2), media: (8, 0), deck: (12, 3));

    private static PanelLayoutDto BarSeed(
        string surface, (int Col, int Row) calendar, (int Col, int Row) monitoring, (int Col, int Row) weather, (int Col, int Row) media, (int Col, int Row) deck) => new()
    {
        LayoutSchemaVersion = 2,
        Surface = surface,
        Pages = new List<PanelPageDto>
        {
            new()
            {
                Id = Guid.NewGuid().ToString(),
                Widgets = new List<PanelWidgetDto>
                {
                    Widget("clock", "4x4", 0, 0, new() { ["design"] = Json("\"digital\""), ["layout"] = Json("\"stacked\""), ["showDate"] = Json("true") }),
                    Widget("calendar", "4x2", calendar.Col, calendar.Row),
                    Widget("monitoring", "2x2", monitoring.Col, monitoring.Row, new()
                    {
                        ["slotCount"] = Json("1"), ["slot0_device"] = Json("\"quick\""),
                        ["slot0_sensor"] = Json("\"summary/cpu-usage\""), ["slot0_design"] = Json("\"sparkline\""),
                    }),
                    Widget("weather", "2x2", weather.Col, weather.Row),
                    Widget("media", "4x4", media.Col, media.Row),
                    Widget("deck", "4x1", deck.Col, deck.Row),
                },
            },
        },
    };

    /// <summary>Both Meridian starters: a stored one stays when the panel is turned.</summary>
    public static IEnumerable<PanelLayoutDto> MeridianSeeds(string surface) => new[] { MeridianSeed(surface), HorizonSeed(surface) };

    /// <summary>
    /// The starter layout a record gets in place of its surface default: the Horizon
    /// portrait stack, the same widgets in a row for a Meridian unless it is turned to portrait, else
    /// the strip seed for a streamed strip panel. Other display-bound monitors (a Xeneon Edge) keep the desktop seed.
    /// </summary>
    public static PanelLayoutDto? StripSeedFor(PanelDeviceRecord record) =>
        record.Capabilities is { Family: KnownPanelDisplays.HorizonFamily, Surface: { } horizonSurface }
            ? HorizonSeed(horizonSurface)
        : record.Capabilities is { Family: KnownPanelDisplays.MeridianFamily, Surface: { } meridianSurface } meridian
            ? meridian.CssHeight > meridian.CssWidth ? HorizonSeed(meridianSurface) : MeridianSeed(meridianSurface)
        : string.IsNullOrEmpty(record.DisplayId)
        && record.Capabilities is { } caps
        && IsStrip(caps.Surface, caps.CssWidth ?? 0, caps.CssHeight ?? 0)
            ? ForStrip(caps.Surface!)
            : null;

    private static PanelLayoutDto Build(PanelLayoutDefault src, string surface)
    {
        return new PanelLayoutDto
        {
            LayoutSchemaVersion = src.LayoutSchemaVersion,
            // Caller's surface argument wins regardless of what the JSON
            // entry's surface field says - guards against a hand-edit mistake
            // that would otherwise tag a `phone` layout as `y70`.
            Surface = surface,
            Pages = new List<PanelPageDto>
            {
                new()
                {
                    Id = Guid.NewGuid().ToString(),
                    Widgets = src.Widgets.Select(w => new PanelWidgetDto
                    {
                        Id = Guid.NewGuid().ToString(),
                        Type = w.Type,
                        Size = w.Size,
                        Col = w.Col,
                        Row = w.Row,
                        // Carry the seed's Config through so install-defaults
                        // can pre-populate per-widget settings (e.g. monitoring
                        // sensors, clock design). Null means "use the widget's
                        // own component-default behavior".
                        Config = w.Config,
                    }).ToList(),
                },
            },
        };
    }
}
