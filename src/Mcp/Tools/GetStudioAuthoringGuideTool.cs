using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting.CustomEffects;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Serialization;

namespace Nexus.Service.Mcp.Tools;

/// <summary>
/// Read tool: the authoring guide for create_studio_effect. The block catalog comes from the open
/// dashboard, which builds it from the table the Studio compiles from, so it cannot drift.
/// Gated as Lighting so one consent covers reading the guide and writing effects.
/// </summary>
public sealed class GetStudioAuthoringGuideTool : IMcpTool
{
    internal const string Guide =
        "A Studio effect is a recipe: a JSON list of blocks that the Shader Studio compiles into a shader. " +
        "You do not write GLSL. Recipe: {\"blocks\":[{\"type\":\"plasma\",\"params\":{\"scale\":2}}, ...],\"speed\":50,\"hue\":0.6,\"colorize\":0.3,\"saturation\":1,\"contrast\":1}. " +
        "Blocks run in stage order: space (warps coordinates), pattern (makes the brightness field; later patterns combine with the earlier via blend and mix), tone (reshapes brightness), color (exactly one), finish (post effects). " +
        "The catalog lists every block type with its stage, cost and params (min, max, step, default; option params take the option index). " +
        "Respect catalog.stageLimits and catalog.costBudget. Omit params you do not need: defaults fill in, and values are clamped to range. uid and knobs are optional. " +
        "COLOR RULE: every color comes from the user's color wheel. Use exactly one 'wheelcolor' block as the color stage; there are no palette or fixed color blocks, and a recipe with one is refused. " +
        "Choose the look with the recipe's hue (0 to 1, the middle of the wheel arc) and colorize (0 to 1, the arc narrows as it rises: low is a wide rainbow, high is one tone). The user can move the wheel afterwards. " +
        "speed is 50 for normal pace (range -100 to 100). Optional mods drive a param from audio or a wave: {\"params key\":{\"source\":\"sine\",\"amount\":0.3,\"rate\":0.5}}; sources are in catalog.modSources. " +
        "Workflow: call create_studio_effect with name and recipe. If it returns errors, fix the recipe and call again; nothing is saved on failure. " +
        "Pass apply true to also run it, and pass the returned id as effectId to replace an effect you made earlier. " +
        "The Nexus dashboard must be open, because it compiles the recipe.";

    private const string ExampleJson =
        "{\"blocks\":[{\"type\":\"plasma\",\"params\":{\"scale\":2.5,\"speed\":0.8}},{\"type\":\"wheelcolor\",\"params\":{\"low\":0.1}},{\"type\":\"glow\",\"params\":{\"amount\":0.5}}]," +
        "\"speed\":50,\"hue\":0.6,\"colorize\":0.3,\"saturation\":1,\"contrast\":1}";

    private readonly StudioCompileBroker _broker;
    private readonly CustomEffectStore _store;
    private readonly FeatureGates _gates;

    public GetStudioAuthoringGuideTool(StudioCompileBroker broker, CustomEffectStore store, FeatureGates? gates = null)
    {
        _broker = broker;
        _store = store;
        _gates = gates ?? FeatureGates.AllEnabled;
    }

    public string Name => "get_studio_authoring_guide";
    public string Title => "Studio Authoring Guide";

    public string Description =>
        "Returns what is needed to write a custom lighting effect for create_studio_effect: the recipe format, the full block catalog " +
        "with parameter ranges, the color wheel rule, a worked example recipe, and the user's existing custom effects as references. " +
        "Read it before calling create_studio_effect. Pass effectId to also get that effect's recipe. Requires the Nexus dashboard to be open.";

    public McpCapability Capability => McpCapability.Lighting;
    public bool ReadOnly => true;

    public string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{" +
        "\"effectId\":{\"type\":\"string\",\"description\":\"Optional id of an existing custom effect whose recipe to return.\"}" +
        "},\"additionalProperties\":false}";

    public async Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        if (!_gates.Lighting)
        {
            return McpToolExecutionResult.Error("Lighting is disabled in Settings.");
        }
        var (reply, error) = await _broker.RequestAsync(StudioCompileBroker.KindCatalog, null, ct).ConfigureAwait(false);
        if (reply?.Catalog is null)
        {
            return McpToolExecutionResult.Error(error ?? "The dashboard returned no catalog.");
        }
        var result = new McpStudioGuideResult
        {
            Guide = Guide,
            Example = ParseClone(ExampleJson),
            Catalog = reply.Catalog,
            Effects = _store.List()
                .Select(e => new McpStudioEffectRef { Id = e.Id, Name = e.Name, Updatable = e.Id.StartsWith(StudioEffectAuthor.IdPrefix, System.StringComparison.Ordinal) })
                .ToList(),
        };
        var wanted = McpArgs.StringArg(args, "effectId");
        if (wanted is not null)
        {
            var entry = _store.Get(wanted);
            if (entry is null)
            {
                return McpToolExecutionResult.Error($"No custom effect with id '{wanted}'.");
            }
            try
            {
                result.Recipe = ParseClone(entry.Recipe);
            }
            catch (JsonException)
            {
                return McpToolExecutionResult.Error($"Effect '{wanted}' has no readable recipe.");
            }
        }
        return McpToolExecutionResult.Ok(JsonSerializer.Serialize(result, AppJsonContext.Default.McpStudioGuideResult));
    }

    private static JsonElement ParseClone(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}
