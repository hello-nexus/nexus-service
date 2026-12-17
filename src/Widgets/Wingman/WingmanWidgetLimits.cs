using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;

namespace Nexus.Service.Widgets.Wingman;

/// <summary>
/// Limits and the component list the Wingman validator enforces, read from the embedded
/// wingman-widget-limits.json that nexus-web generates next to the authoring guide.
/// </summary>
public sealed class WingmanWidgetLimits
{
    public const string GuideResource = "wingman-widget-guide.md";
    public const string LimitsResource = "wingman-widget-limits.json";
    public const string SectionsResource = "wingman-widget-guide-sections.json";

    private static readonly Lazy<WingmanWidgetLimits> Loaded = new(() => Parse(ReadResource(LimitsResource)));
    private static readonly Lazy<string> GuideText = new(() => ReadResource(GuideResource));
    private static readonly Lazy<IReadOnlyList<WingmanGuideSection>> SectionList = new(() => ParseSections(ReadResource(SectionsResource)));

    public static WingmanWidgetLimits Current => Loaded.Value;

    /// <summary>The authoring guide text the get_widget_authoring_guide tool returns.</summary>
    public static string Guide => GuideText.Value;

    /// <summary>
    /// The on-demand parts of the guide (shapes, icons, dispatch actions), each fetched with the tool's
    /// section parameter. The default guide is a compact core so it fits the MCP result cap of the claude CLI.
    /// </summary>
    public static IReadOnlyList<WingmanGuideSection> GuideSections => SectionList.Value;

    public static WingmanGuideSection? FindSection(string name) =>
        GuideSections.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal));

    public int GuideCoreMaxBytes { get; private init; }
    public int GuideSectionMaxBytes { get; private init; }

    public int MaxCodeBytes { get; private init; }
    public int MaxNameChars { get; private init; }
    public int MaxDescriptionChars { get; private init; }
    public int MaxListEntries { get; private init; }
    public int MaxSettings { get; private init; }
    public int MaxSelectOptions { get; private init; }
    public int MaxSettingLabelChars { get; private init; }
    public string IdPrefix { get; private init; } = "";
    public IReadOnlyList<string> Sizes { get; private init; } = Array.Empty<string>();
    public IReadOnlyList<string> SensorFamilies { get; private init; } = Array.Empty<string>();
    public IReadOnlyList<string> SettingTypes { get; private init; } = Array.Empty<string>();
    public IReadOnlyList<string> DispatchAllowed { get; private init; } = Array.Empty<string>();
    /// <summary>The actions in <see cref="DispatchAllowed"/> that only read state, so a widget calls them for their result.</summary>
    public IReadOnlyList<string> DispatchReads { get; private init; } = Array.Empty<string>();
    public IReadOnlyList<string> Components { get; private init; } = Array.Empty<string>();
    public WingmanRenderLimits Render { get; private init; } = null!;

    internal static WingmanWidgetLimits Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        static string[] List(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().Select(x => x.GetString()!).ToArray();
        return new WingmanWidgetLimits
        {
            MaxCodeBytes = r.GetProperty("maxCodeBytes").GetInt32(),
            MaxNameChars = r.GetProperty("maxNameChars").GetInt32(),
            MaxDescriptionChars = r.GetProperty("maxDescriptionChars").GetInt32(),
            MaxListEntries = r.GetProperty("maxListEntries").GetInt32(),
            MaxSettings = r.GetProperty("maxSettings").GetInt32(),
            MaxSelectOptions = r.GetProperty("maxSelectOptions").GetInt32(),
            MaxSettingLabelChars = r.GetProperty("maxSettingLabelChars").GetInt32(),
            IdPrefix = r.GetProperty("idPrefix").GetString()!,
            Sizes = List(r, "sizes"),
            SensorFamilies = List(r, "sensorFamilies"),
            SettingTypes = List(r, "settingTypes"),
            DispatchAllowed = List(r, "dispatchAllowed"),
            DispatchReads = List(r, "dispatchReads"),
            Components = List(r, "components"),
            Render = WingmanRenderLimits.Parse(r.GetProperty("render")),
            GuideCoreMaxBytes = r.GetProperty("guide").GetProperty("coreMaxBytes").GetInt32(),
            GuideSectionMaxBytes = r.GetProperty("guide").GetProperty("sectionMaxBytes").GetInt32(),
        };
    }

    internal static IReadOnlyList<WingmanGuideSection> ParseSections(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("sections").EnumerateArray()
            .Select(x => new WingmanGuideSection(x.GetProperty("name").GetString()!, x.GetProperty("summary").GetString()!, x.GetProperty("text").GetString()!))
            .ToArray();
    }

    private static string ReadResource(string name)
    {
        using var stream = typeof(WingmanWidgetLimits).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

/// <summary>One on-demand part of the authoring guide.</summary>
public sealed record WingmanGuideSection(string Name, string Summary, string Text);

/// <summary>What the render_widget tool may spend, read from the generated limits next to the guide.</summary>
public sealed record WingmanRenderLimits
{
    public required double CellPx { get; init; }
    public required double GapPx { get; init; }
    public required int ViewportMarginPx { get; init; }
    /// <summary>CSS pixels of the repaint marker the render page paints in the bottom right corner; no returned image may contain them.</summary>
    public required int PaintMarkerPx { get; init; }
    public required double Dpr { get; init; }
    public required int MaxRendersPerJob { get; init; }
    public required int BindTimeoutSeconds { get; init; }
    public required int FrameTimeoutSeconds { get; init; }
    public required int MountTimeoutSeconds { get; init; }
    public required int TotalTimeoutSeconds { get; init; }
    public required int MaxCallSeconds { get; init; }
    public required int QuietMs { get; init; }
    public required int MaxSettleMs { get; init; }
    public required int MaxImageBytes { get; init; }
    /// <summary>The read-only host actions a widget may run during a render; every other action is answered with a preview.</summary>
    public required IReadOnlySet<string> LiveActions { get; init; }
    /// <summary>Sample answers for reads that carry personal data, which a widget gets instead during a render.</summary>
    public required IReadOnlyDictionary<string, JsonElement> StandIns { get; init; }

    internal static WingmanRenderLimits Parse(JsonElement e) => new()
    {
        CellPx = e.GetProperty("cellPx").GetDouble(),
        GapPx = e.GetProperty("gapPx").GetDouble(),
        ViewportMarginPx = e.GetProperty("viewportMarginPx").GetInt32(),
        PaintMarkerPx = e.GetProperty("paintMarkerPx").GetInt32(),
        Dpr = e.GetProperty("dpr").GetDouble(),
        MaxRendersPerJob = e.GetProperty("maxRendersPerJob").GetInt32(),
        BindTimeoutSeconds = e.GetProperty("bindTimeoutSeconds").GetInt32(),
        FrameTimeoutSeconds = e.GetProperty("frameTimeoutSeconds").GetInt32(),
        MountTimeoutSeconds = e.GetProperty("mountTimeoutSeconds").GetInt32(),
        TotalTimeoutSeconds = e.GetProperty("totalTimeoutSeconds").GetInt32(),
        MaxCallSeconds = e.GetProperty("maxCallSeconds").GetInt32(),
        QuietMs = e.GetProperty("quietMs").GetInt32(),
        MaxSettleMs = e.GetProperty("maxSettleMs").GetInt32(),
        MaxImageBytes = e.GetProperty("maxImageBytes").GetInt32(),
        LiveActions = e.GetProperty("liveActions").EnumerateArray().Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal),
        StandIns = e.GetProperty("standIns").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal),
    };
}
