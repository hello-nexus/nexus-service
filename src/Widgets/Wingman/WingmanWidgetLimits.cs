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

    private static readonly Lazy<WingmanWidgetLimits> Loaded = new(() => Parse(ReadResource(LimitsResource)));
    private static readonly Lazy<string> GuideText = new(() => ReadResource(GuideResource));

    public static WingmanWidgetLimits Current => Loaded.Value;

    /// <summary>The authoring guide text the get_widget_authoring_guide tool returns.</summary>
    public static string Guide => GuideText.Value;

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
    public IReadOnlyList<string> Components { get; private init; } = Array.Empty<string>();
    public WingmanRenderLimits Render { get; private init; } = new();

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
            Components = List(r, "components"),
            Render = WingmanRenderLimits.Parse(r.GetProperty("render")),
        };
    }

    private static string ReadResource(string name)
    {
        using var stream = typeof(WingmanWidgetLimits).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

/// <summary>What the render_widget tool may spend, read from the generated limits next to the guide.</summary>
public sealed class WingmanRenderLimits
{
    public double CellPx { get; init; } = 90;
    public double GapPx { get; init; } = 8.1;
    public double Dpr { get; init; } = 2;
    public int MaxRendersPerJob { get; init; } = 12;
    public int TimeoutSeconds { get; init; } = 60;
    public int QuietMs { get; init; } = 800;
    public int MaxSettleMs { get; init; } = 6000;
    public int MaxImageBytes { get; init; } = 1_048_576;

    internal static WingmanRenderLimits Parse(JsonElement e) => new()
    {
        CellPx = e.GetProperty("cellPx").GetDouble(),
        GapPx = e.GetProperty("gapPx").GetDouble(),
        Dpr = e.GetProperty("dpr").GetDouble(),
        MaxRendersPerJob = e.GetProperty("maxRendersPerJob").GetInt32(),
        TimeoutSeconds = e.GetProperty("timeoutSeconds").GetInt32(),
        QuietMs = e.GetProperty("quietMs").GetInt32(),
        MaxSettleMs = e.GetProperty("maxSettleMs").GetInt32(),
        MaxImageBytes = e.GetProperty("maxImageBytes").GetInt32(),
    };
}
