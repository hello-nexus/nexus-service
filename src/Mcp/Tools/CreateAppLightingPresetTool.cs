using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Lighting;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Serialization;

namespace Nexus.Service.Mcp.Tools;

/// <summary>Write tool: a lighting preset that switches on while one app has focus and reverts after.
/// The user's current look is left as it is.</summary>
public sealed class CreateAppLightingPresetTool : IMcpTool
{
    private readonly AppLightingPresetService _presets;
    private readonly AppTargetResolver _targets;

    public CreateAppLightingPresetTool(AppLightingPresetService presets, AppTargetResolver targets)
    {
        _presets = presets;
        _targets = targets;
    }

    public string Name => "create_app_lighting_preset";
    public string Title => "Create App Lighting Preset";

    public string Description =>
        "Creates a lighting preset that turns on while one game or app has focus and reverts to the current look after. " +
        "Does not change the current lighting. Pass 'app' (a gameKey from get_game_sessions or an exact process name from " +
        "get_top_apps) plus an 'effect' and its 'params' (use a look from get_app_palette). Fails if the app already has a preset " +
        "or the preset limit is reached. This is the way to do app or game lighting: never change the global look (set_static_color, apply_lighting_scenario) for such requests.";

    public McpCapability Capability => McpCapability.Lighting;
    public bool ReadOnly => false;

    public string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{" +
        "\"app\":{\"type\":\"string\",\"description\":\"gameKey or exact process name.\"}," +
        "\"effect\":{\"type\":\"string\",\"description\":\"Effect key, e.g. gradientlinear or gradienttri.\"}," +
        "\"params\":{\"type\":\"object\",\"description\":\"Effect parameters by name (e.g. aHue, aSat, aVal, bHue), as in get_app_palette looks.\"}," +
        "\"name\":{\"type\":\"string\",\"description\":\"Preset name. Defaults to the app's name.\"}" +
        "},\"required\":[\"app\",\"effect\"],\"additionalProperties\":false}";

    public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        var resolved = _targets.Resolve(McpArgs.StringArg(args, "app"));
        if (resolved.Target is not { } target)
        {
            return Task.FromResult(McpToolExecutionResult.Error(resolved.Problem ?? "Unknown app."));
        }
        var effect = McpArgs.StringArg(args, "effect");
        if (string.IsNullOrWhiteSpace(effect))
        {
            return Task.FromResult(McpToolExecutionResult.Error("'effect' is required, e.g. gradientlinear."));
        }

        JsonElement? parameters = args is { } a && a.ValueKind == JsonValueKind.Object
            && a.TryGetProperty("params", out var p) ? p : null;
        var outcome = _presets.Create(target, effect, parameters, McpArgs.StringArg(args, "name"));
        if (outcome.Problem is not null)
        {
            return Task.FromResult(McpToolExecutionResult.Error(outcome.Problem));
        }

        var result = new McpCreateAppLightingPresetResult
        {
            PresetId = outcome.Preset!.Id,
            Preset = outcome.Preset.Name,
            App = target.DisplayName,
            ProcessName = target.ProcessName,
            Effect = effect.Trim(),
            PreviousPreset = outcome.PreviousPresetName,
            SavedDefault = outcome.SavedDefault,
        };
        return Task.FromResult(McpToolExecutionResult.Ok(
            JsonSerializer.Serialize(result, AppJsonContext.Default.McpCreateAppLightingPresetResult)));
    }
}
