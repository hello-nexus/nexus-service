using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine.Gpu;
using Nexus.Service.Models.Lighting;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Nexus.Service.Sockets;

namespace Nexus.Service.Mcp.Tools;

/// <summary>Write tool: starts a shipped shader effect across every synced lighting device.</summary>
public sealed class ApplyLightingScenarioTool : IMcpTool
{
    // Built once from the real shader registry, not a hand-copied list, so the
    // schema enum and validation never drift from what actually ships.
    private static readonly string[] ScenarioKeys = ShaderLibrary.AllEffectKeys.ToArray();

    private static readonly string SchemaJson =
        "{\"type\":\"object\",\"properties\":{" +
        "\"scenario\":{\"type\":\"string\",\"enum\":[" +
        string.Join(",", ScenarioKeys.Select(k => "\"" + k + "\"")) +
        "]}},\"required\":[\"scenario\"],\"additionalProperties\":false}";

    private readonly ILightingProvider _lighting;
    private readonly IConfigStore _store;
    private readonly MultiplexHub _hub;
    private readonly FeatureGates _gates;

    public ApplyLightingScenarioTool(ILightingProvider lighting, IConfigStore store, MultiplexHub hub, FeatureGates? gates = null)
    {
        _lighting = lighting;
        _store = store;
        _hub = hub;
        _gates = gates ?? FeatureGates.AllEnabled;
    }

    public string Name => "apply_lighting_scenario";
    public string Title => "Apply Lighting Scenario";

    public string Description =>
        "Starts a shipped lighting animation effect (e.g. rainbow, fire, aurora, plasma) across every " +
        "synced RGB device. Use when the user asks for a lighting mood, theme, or names a specific " +
        "effect. For a single flat color use set_static_color instead. For app- or game-specific lighting use create_app_lighting_preset.";

    public McpCapability Capability => McpCapability.Lighting;
    public bool ReadOnly => false;
    public string InputSchemaJson => SchemaJson;

    public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        if (!_gates.Lighting)
        {
            return Task.FromResult(McpToolExecutionResult.Error("Lighting is disabled in Settings."));
        }
        var scenario = McpArgs.StringArg(args, "scenario");
        if (string.IsNullOrEmpty(scenario) || !ScenarioKeys.Contains(scenario))
        {
            var known = string.Join(", ", ScenarioKeys);
            return Task.FromResult(McpToolExecutionResult.Error($"Unknown scenario '{scenario}'. Expected one of: {known}."));
        }

        // Same resolution as the restore paths. Starting from defaults with Persist would overwrite the user's tuning.
        var start = AnimateTemplateDefaults.SavedStart(_store.Load().Lighting, scenario);
        start.Persist = true;
        _lighting.StartAnimate(start);
        PanelTopics.BroadcastLighting(_hub);

        var result = new McpApplyLightingScenarioResult { Scenario = scenario };
        var json = JsonSerializer.Serialize(result, AppJsonContext.Default.McpApplyLightingScenarioResult);
        return Task.FromResult(McpToolExecutionResult.Ok(json));
    }
}
