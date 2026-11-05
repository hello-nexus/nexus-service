using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting.CustomEffects;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Serialization;

namespace Nexus.Service.Mcp.Tools;

/// <summary>
/// Write tool: saves a Studio recipe as a custom effect the Shader Studio lists and edits, and can
/// run it. Needs an open dashboard, which compiles the recipe.
/// </summary>
public sealed class CreateStudioEffectTool : IMcpTool
{
    private readonly StudioEffectAuthor _author;
    private readonly FeatureGates _gates;

    public CreateStudioEffectTool(StudioEffectAuthor author, FeatureGates? gates = null)
    {
        _author = author;
        _gates = gates ?? FeatureGates.AllEnabled;
    }

    public string Name => "create_studio_effect";
    public string Title => "Create Studio Effect";

    public string Description =>
        "Creates (or updates) a custom lighting effect from a Shader Studio recipe and saves it to the user's Studio, " +
        "optionally applying it to their lights. Call get_studio_authoring_guide first for the recipe format and block " +
        "catalog. Colors must come from the color wheel: include exactly one 'wheelcolor' block and set the recipe's " +
        "hue and colorize to choose the wheel range. On failure nothing is saved and the errors say what to fix. " +
        "Requires the Nexus dashboard to be open.";

    public McpCapability Capability => McpCapability.Lighting;
    public bool ReadOnly => false;

    public string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{" +
        "\"name\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":" + CustomEffectStore.MaxNameLength + ",\"description\":\"Display name in the Studio.\"}," +
        "\"recipe\":{\"type\":\"object\",\"description\":\"Studio recipe: {blocks:[{type,params?,mods?}],speed?,hue?,saturation?,contrast?,colorize?,knobs?}. See get_studio_authoring_guide.\"}," +
        "\"apply\":{\"type\":\"boolean\",\"description\":\"Also run the effect on the user's lights now. Default false.\"}," +
        "\"effectId\":{\"type\":\"string\",\"description\":\"Id returned by an earlier create_studio_effect call, to replace that effect instead of making a new one.\"}" +
        "},\"required\":[\"name\",\"recipe\"],\"additionalProperties\":false}";

    public async Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        if (!_gates.Lighting)
        {
            return McpToolExecutionResult.Error("Lighting is disabled in Settings.");
        }
        string? recipe = null;
        if (args is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty("recipe", out var r))
        {
            recipe = r.ValueKind switch
            {
                JsonValueKind.Object => r.GetRawText(),
                // A model may pass the recipe as a JSON string.
                JsonValueKind.String => r.GetString(),
                _ => null,
            };
        }
        var apply = McpArgs.BoolArg(args, "apply");
        var result = await _author.SaveAsync(McpArgs.StringArg(args, "name"), recipe, McpArgs.StringArg(args, "effectId"), apply, ct).ConfigureAwait(false);
        if (!result.Ok)
        {
            return McpToolExecutionResult.Error("Nothing was saved. " + string.Join("\n", result.Errors));
        }
        var payload = new McpCreateStudioEffectResult
        {
            Id = result.Id!,
            Name = result.Name!,
            Applied = result.Applied,
            Message = "Saved. It is listed in the Shader Studio and can be edited there." + (result.Applied ? " It is now running on the lights." : "") + (result.Note is null ? "" : " " + result.Note),
        };
        return McpToolExecutionResult.Ok(JsonSerializer.Serialize(payload, AppJsonContext.Default.McpCreateStudioEffectResult));
    }
}
