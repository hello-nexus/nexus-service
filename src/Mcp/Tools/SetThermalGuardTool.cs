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
        "limit need no prompt, but raising the limit asks the user to confirm too. endFullSpeed ends full-speed cooling after a guard trip (the user confirms in the Nexus window), " +
        "acknowledgeTrip dismisses an ended trip's notice; each is sent alone. Call get_cooling_state to see the current guard state.";

    public McpCapability Capability => McpCapability.Cooling;
    public bool ReadOnly => false;

    /// <summary>Over /mcp/wingman only the running job's token reaches it, so a client that merely holds the AI Integration token cannot.</summary>
    public bool AcceptsToken(string? jobToken) => _jobs.Accepts(jobToken);

    public string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{" +
        "\"enabled\":{\"type\":\"boolean\",\"description\":\"true turns the guard on; false turns it off after the user confirms.\"}," +
        "\"limitC\":{\"type\":\"number\",\"description\":\"CPU limit in degrees C. Clamped to a safe range.\"}," +
        "\"autoLimit\":{\"type\":\"boolean\",\"description\":\"true returns the limit to the detected automatic value. Not with limitC.\"}," +
        "\"endFullSpeed\":{\"type\":\"boolean\",\"description\":\"true ends full-speed cooling mode (a trip, escalation or watchdog latch) and gives the fans back to their curves.\"}," +
        "\"acknowledgeTrip\":{\"type\":\"boolean\",\"description\":\"true marks an ended thermal trip as seen.\"}" +
        "},\"additionalProperties\":false}";

    public async Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        if (!_gates.Cooling)
        {
            return McpToolExecutionResult.Error("Cooling is disabled in Settings.");
        }

        foreach (var name in new[] { "enabled", "autoLimit", "endFullSpeed", "acknowledgeTrip" })
        {
            if (McpArgs.CheckBool(args, name) is { } wrongBool)
            {
                return McpToolExecutionResult.Error(wrongBool);
            }
        }
        if (McpArgs.CheckNumber(args, "limitC") is { } wrongLimit)
        {
            return McpToolExecutionResult.Error(wrongLimit);
        }

        var limitC = McpArgs.NumberArg(args, "limitC");
        bool? enabled = HasBool(args, "enabled", out var e) ? e : null;
        var auto = HasBool(args, "autoLimit", out var a) && a;
        var endFullSpeed = HasBool(args, "endFullSpeed", out var f) && f;
        var acknowledge = HasBool(args, "acknowledgeTrip", out var k) && k;
        if (endFullSpeed || acknowledge)
        {
            if (enabled is not null || limitC is not null || auto || (endFullSpeed && acknowledge))
            {
                return McpToolExecutionResult.Error("Send 'endFullSpeed' or 'acknowledgeTrip' alone, without the other guard arguments.");
            }
            if (endFullSpeed)
            {
                if (!_guard.GetState().RestoreAvailable)
                {
                    return McpToolExecutionResult.Error("Nothing to restore.");
                }
                var declined = await WingmanActionCodes.AskAsync(_confirm, Name, WingmanActionCodes.GuardEndFullSpeed, null, "ending full-speed cooling", ct).ConfigureAwait(false);
                if (declined is not null)
                {
                    ServiceLog.Info($"[thermal-guard] set_thermal_guard endFullSpeed not applied: {declined}");
                    return McpToolExecutionResult.Error(declined);
                }
            }
            var (state, problem) = endFullSpeed ? _guard.RestoreCurves() : _guard.AcknowledgeTrip();
            return problem is not null || state is null
                ? McpToolExecutionResult.Error(problem ?? "The thermal guard could not be changed.")
                : Done(state);
        }
        if (enabled is null && limitC is null && !auto)
        {
            return McpToolExecutionResult.Error("Send at least one of 'enabled', 'limitC', 'autoLimit', 'endFullSpeed' or 'acknowledgeTrip'.");
        }
        if (limitC is not null && auto)
        {
            return McpToolExecutionResult.Error("Send either 'limitC' or 'autoLimit', not both.");
        }
        if (enabled == false && (limitC is not null || auto))
        {
            return McpToolExecutionResult.Error("Turn the guard off or change the limit, one at a time.");
        }

        if (enabled == false)
        {
            if (!_guard.GetState().Enabled)
            {
                return Done(_guard.GetState());
            }
            var off = await AskAsync(new WingmanConfirmRequest { Kind = "thermal-guard-off", Tool = Name }, "turning the thermal guard off", ct).ConfigureAwait(false);
            if (off is { } declinedOff)
            {
                return declinedOff;
            }
            if (!_guard.GetState().Enabled)
            {
                return Done(_guard.GetState());
            }
            return Apply(new SetThermalGuardConfigBody { Enabled = false });
        }

        var body = new SetThermalGuardConfigBody { Enabled = enabled };
        if (limitC is not null || auto)
        {
            var (from, to, error) = _guard.PreviewLimitChange(limitC, auto);
            if (error is not null)
            {
                return McpToolExecutionResult.Error(error);
            }
            if (to > from)
            {
                var raise = await AskAsync(
                    new WingmanConfirmRequest { Kind = "thermal-guard-limit", Tool = Name, FromC = from, ToC = to },
                    "raising the thermal guard limit", ct).ConfigureAwait(false);
                if (raise is { } declinedRaise)
                {
                    return declinedRaise;
                }
            }
            if (auto)
            {
                body.ClearLimitOverride = true;
            }
            else
            {
                body.LimitOverrideC = to;
            }
        }
        return Apply(body);
    }

    /// <summary>Null when approved; otherwise the declined or timed-out result.</summary>
    private async Task<McpToolExecutionResult?> AskAsync(WingmanConfirmRequest request, string what, CancellationToken ct)
    {
        var outcome = await _confirm.RequestAsync(request, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (outcome == WingmanConfirmOutcome.Approved)
        {
            return null;
        }
        var why = outcome == WingmanConfirmOutcome.TimedOut ? "did not answer in time, so it counts as declined" : "declined";
        ServiceLog.Info($"[thermal-guard] set_thermal_guard user {why} {what}");
        return McpToolExecutionResult.Error($"The user {why} {what}. Nothing was changed; do not ask again unless they do.");
    }

    private McpToolExecutionResult Apply(SetThermalGuardConfigBody body)
    {
        var (result, error) = _guard.SetConfig(body);
        return error is not null || result is null
            ? McpToolExecutionResult.Error(error ?? "The thermal guard could not be changed.")
            : Done(result);
    }

    private static McpToolExecutionResult Done(ThermalGuardResponse state) =>
        McpToolExecutionResult.Ok(JsonSerializer.Serialize(state, AppJsonContext.Default.ThermalGuardResponse));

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
