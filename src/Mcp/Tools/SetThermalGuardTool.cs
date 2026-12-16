using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Cooling;
using Nexus.Service.Lifecycle;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Platform;
using Nexus.Service.Serialization;
using Nexus.Service.Wingman;

namespace Nexus.Service.Mcp.Tools;

/// <summary>Write tool: the Cooling page's thermal guard switch and CPU limit, through the same
/// <see cref="ThermalGuardController.SetConfig"/> as POST /cooling/guard/config (which also broadcasts the
/// cooling topic). Turning the guard off waits for the user's answer in the Nexus window. Wingman's scope
/// only, so no external MCP client sees it.</summary>
public sealed class SetThermalGuardTool : IWingmanOnlyTool
{
    private readonly ThermalGuardController _guard;
    private readonly FeatureGates _gates;
    private readonly WingmanConfirmGate _confirm;
    private readonly WingmanAuthoringGate _jobs;

    public SetThermalGuardTool(ThermalGuardController guard, FeatureGates gates, WingmanConfirmGate confirm, WingmanAuthoringGate jobs)
    {
        _guard = guard;
        _gates = gates;
        _confirm = confirm;
        _jobs = jobs;
    }

    public string Name => "set_thermal_guard";
    public string Title => "Set Thermal Guard";

    public string Description =>
        "Turns the CPU thermal guard on or off (enabled), sets its CPU limit in degrees C (limitC), or returns the " +
        "limit to automatic (autoLimit). Send at least one; limitC and autoLimit together are refused. Turning the " +
        "guard off asks the user to confirm in the Nexus window and they may decline. Turning it on and changing the " +
        "limit need no prompt. Call get_cooling_state to see the current guard state.";

    public McpCapability Capability => McpCapability.Cooling;
    public bool IsAllowed(Nexus.Service.Persistence.AiIntegrationSettings settings) => true;
    public bool ReadOnly => false;

    /// <summary>Over /mcp/wingman only the running job's token reaches it, so a client that merely holds the AI Integration token cannot.</summary>
    public bool AcceptsToken(string? jobToken) => _jobs.Accepts(jobToken);

    public string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{" +
        "\"enabled\":{\"type\":\"boolean\",\"description\":\"true turns the guard on; false turns it off after the user confirms.\"}," +
        "\"limitC\":{\"type\":\"number\",\"description\":\"CPU limit in degrees C. Clamped to a safe range.\"}," +
        "\"autoLimit\":{\"type\":\"boolean\",\"description\":\"true returns the limit to the detected automatic value. Not with limitC.\"}" +
        "},\"additionalProperties\":false}";

    public async Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        if (!_gates.Cooling)
        {
            return McpToolExecutionResult.Error("Cooling is disabled in Settings.");
        }

        var body = new SetThermalGuardConfigBody { LimitOverrideC = McpArgs.NumberArg(args, "limitC") };
        if (HasBool(args, "enabled", out var enabled))
        {
            body.Enabled = enabled;
        }
        if (HasBool(args, "autoLimit", out var auto))
        {
            body.ClearLimitOverride = auto;
        }
        if (body.Enabled is null && body.LimitOverrideC is null && body.ClearLimitOverride is null)
        {
            return McpToolExecutionResult.Error("Send at least one of 'enabled', 'limitC' or 'autoLimit'.");
        }
        if (body.LimitOverrideC is not null && body.ClearLimitOverride == true)
        {
            return McpToolExecutionResult.Error("Send either 'limitC' or 'autoLimit', not both.");
        }

        if (body.Enabled == false && _guard.GetState().Enabled)
        {
            var outcome = await _confirm.RequestAsync(new WingmanConfirmRequest
            {
                Kind = "thermal-guard-off",
                Tool = Name,
            }, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (outcome != WingmanConfirmOutcome.Approved)
            {
                var why = outcome == WingmanConfirmOutcome.TimedOut ? "did not answer in time, so it counts as declined" : "declined";
                ServiceLog.Info($"[thermal-guard] set_thermal_guard user {why} turning the guard off");
                return McpToolExecutionResult.Error($"The user {why} turning the thermal guard off. Nothing was changed; do not ask again unless they do.");
            }
        }

        var (result, error) = _guard.SetConfig(body);
        if (error is not null || result is null)
        {
            return McpToolExecutionResult.Error(error ?? "The thermal guard could not be changed.");
        }
        return McpToolExecutionResult.Ok(JsonSerializer.Serialize(result, AppJsonContext.Default.ThermalGuardResponse));
    }

    private static bool HasBool(JsonElement? args, string name, out bool value)
    {
        value = false;
        if (args is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty(name, out var v)
            && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False))
        {
            value = v.ValueKind == JsonValueKind.True;
            return true;
        }
        return false;
    }
}
