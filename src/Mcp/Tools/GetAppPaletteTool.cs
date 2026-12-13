using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Activity;
using Nexus.Service.Games;
using Nexus.Service.Lighting;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Serialization;

namespace Nexus.Service.Mcp.Tools;

/// <summary>Read tool: the dominant colors of an app's or game's icon, with ready-to-use gradient looks
/// for create_app_lighting_preset.</summary>
public sealed class GetAppPaletteTool : IMcpTool
{
    private const string Linear = "gradientlinear";
    private const string Triad = "gradienttri";

    private readonly AppTargetResolver _targets;
    private readonly IGameArtResolver _art;
    private readonly IProcessIconProvider _icons;

    public GetAppPaletteTool(AppTargetResolver targets, IGameArtResolver art, IProcessIconProvider icons)
    {
        _targets = targets;
        _art = art;
        _icons = icons;
    }

    public string Name => "get_app_palette";
    public string Title => "App Palette";

    public string Description =>
        "Dominant colors of a game's or app's icon (hex plus hue, saturation and value on the 0 to 1 color wheel) and 2 to 3 ready " +
        "gradient looks built from them, each an effect with params for create_app_lighting_preset. Pass 'game' (a gameKey from " +
        "get_game_sessions) or 'process' (an exact name from get_top_apps). Use it for lighting tied to an app or game, then offer the looks to the user as choices.";

    public McpCapability Capability => McpCapability.Lighting;
    public bool ReadOnly => true;

    public string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{" +
        "\"game\":{\"type\":\"string\",\"description\":\"gameKey from get_game_sessions.\"}," +
        "\"process\":{\"type\":\"string\",\"description\":\"Exact process name from get_top_apps.\"}" +
        "},\"additionalProperties\":false}";

    public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        var app = McpArgs.StringArg(args, "game");
        if (string.IsNullOrWhiteSpace(app))
        {
            app = McpArgs.StringArg(args, "process");
        }
        var resolved = _targets.Resolve(app);
        if (resolved.Target is not { } target)
        {
            return Task.FromResult(McpToolExecutionResult.Error(resolved.Problem ?? "Unknown app."));
        }

        var icon = target.GameKey is { } key ? _art.ResolveIcon(key).Bytes : Array.Empty<byte>();
        if (icon.Length == 0 && target.ExePath is { } path)
        {
            icon = _icons.GetIcon(path) ?? Array.Empty<byte>();
        }
        if (icon.Length == 0)
        {
            return Task.FromResult(McpToolExecutionResult.Error(
                $"No icon found for {target.DisplayName}. Start the app, or pick another one."));
        }

        var colors = AppPalette.Extract(icon);
        if (colors is null || colors.Count == 0)
        {
            return Task.FromResult(McpToolExecutionResult.Error($"The icon of {target.DisplayName} could not be read."));
        }

        var result = new McpAppPaletteResult
        {
            App = target.DisplayName,
            ProcessName = target.ProcessName,
            Colors = colors.Select(c => new McpPaletteColor
            {
                Hex = c.Hex,
                Hue = Round(c.H),
                Saturation = Round(c.S),
                Value = Round(c.V),
                Share = Round(c.Share),
            }).ToList(),
            Looks = BuildLooks(colors),
        };
        return Task.FromResult(McpToolExecutionResult.Ok(
            JsonSerializer.Serialize(result, AppJsonContext.Default.McpAppPaletteResult)));
    }

    internal static List<McpPaletteLook> BuildLooks(IReadOnlyList<PaletteColor> colors)
    {
        var first = colors[0];
        // One color has no partner, so the second stop is the same hue, dimmed.
        var second = colors.Count > 1 ? colors[1] : first with { V = first.V * 0.55f };
        var looks = new List<McpPaletteLook>
        {
            new() { Name = "Blend", Effect = Linear, Params = Stops(first, second) },
        };
        if (colors.Count > 2)
        {
            looks.Add(new() { Name = "Three-way", Effect = Triad, Params = Stops(first, second, colors[2]) });
        }
        else if (colors.Count > 1)
        {
            var reversed = Stops(second, first);
            reversed["angle"] = 90f;
            looks.Add(new() { Name = "Top to bottom", Effect = Linear, Params = reversed });
        }
        looks.Add(new() { Name = "Solid", Effect = Linear, Params = Stops(first, first) });
        return looks;
    }

    private static Dictionary<string, float> Stops(params PaletteColor[] colors)
    {
        var values = new Dictionary<string, float>(StringComparer.Ordinal);
        for (var i = 0; i < colors.Length; i++)
        {
            var prefix = ((char)('a' + i)).ToString();
            values[prefix + "Hue"] = Round(colors[i].H);
            values[prefix + "Sat"] = Round(colors[i].S);
            values[prefix + "Val"] = Round(colors[i].V);
        }
        return values;
    }

    private static float Round(float value) => MathF.Round(Math.Clamp(value, 0f, 1f), 2);
}
