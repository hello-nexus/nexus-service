using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Activity;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Platform;
using Nexus.Service.Serialization;
using Nexus.Service.Wingman;

namespace Nexus.Service.Mcp.Tools;

/// <summary>Write tool: the Monitoring page's End task (<see cref="ProcessKillAction"/>), behind a
/// confirm prompt the user answers every single time. Wingman's scope only: the prompt is the
/// permission there, so no AI Integration toggle gates it, and no external MCP client sees it.</summary>
public sealed class EndProcessTool : IWingmanOnlyTool
{
    private readonly ProcessMonitor _processes;
    private readonly IProcessActionsProvider _actions;
    private readonly IProcessDetailProvider _detail;
    private readonly WingmanConfirmGate _confirm;
    private readonly WingmanAuthoringGate _jobs;

    public EndProcessTool(ProcessMonitor processes, IProcessActionsProvider actions, IProcessDetailProvider detail, WingmanConfirmGate confirm, WingmanAuthoringGate jobs)
    {
        _processes = processes;
        _actions = actions;
        _detail = detail;
        _confirm = confirm;
        _jobs = jobs;
    }

    public string Name => "end_process";
    public string Title => "End Process";

    public string Description =>
        "Ends every instance of a running app by exact process name, like End task on the Monitoring page. " +
        "The user is asked to approve each call and may decline. Call get_top_apps or get_process_info first " +
        "for the exact name. Protected system processes and Nexus itself are refused.";

    public McpCapability Capability => McpCapability.Telemetry;
    public bool IsAllowed(Nexus.Service.Persistence.AiIntegrationSettings settings) => true;
    public bool ReadOnly => false;

    /// <summary>Over /mcp/wingman only the running job's token reaches it, so a client that merely holds the AI Integration token cannot.</summary>
    public bool AcceptsToken(string? jobToken) => _jobs.Accepts(jobToken);

    public string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{" +
        "\"name\":{\"type\":\"string\",\"description\":\"Exact process name from get_top_apps.\"}" +
        "},\"required\":[\"name\"],\"additionalProperties\":false}";

    public async Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        var name = McpArgs.StringArg(args, "name")?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return McpToolExecutionResult.Error("'name' is required. Call get_top_apps first to get the exact process name.");
        }
        if (ProcessActionGuards.ShouldRefuseKill(name))
        {
            return McpToolExecutionResult.Error($"Refusing to end '{name}': it is a protected system process or part of Nexus.");
        }
        if (!_actions.IsAvailable)
        {
            return McpToolExecutionResult.Error("No active user session to end an app in.");
        }

        var live = _processes.GetProcesses().Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (live.Count == 0)
        {
            return McpToolExecutionResult.Error($"No running process named '{name}'. Call get_top_apps first to get the exact process name.");
        }

        var outcome = await _confirm.RequestAsync(new WingmanConfirmRequest
        {
            Kind = "end-process",
            Tool = Name,
            Name = live[0].Name,
            DisplayName = DisplayNameFor(live[0].Name),
            Instances = live.Count,
            MemoryMb = Math.Round(live.Sum(p => p.MemoryMb), 1),
            CpuPercent = Math.Round(live.Sum(p => p.CpuPercent), 1),
        }, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (outcome != WingmanConfirmOutcome.Approved)
        {
            var why = outcome == WingmanConfirmOutcome.TimedOut ? "did not answer in time, so it counts as declined" : "declined";
            ServiceLog.Info($"[process-actions] end_process name={name} user {why}");
            return McpToolExecutionResult.Error($"The user {why} ending '{name}'. Nothing was ended; do not ask again unless they do.");
        }

        var kill = await ProcessKillAction.RunAsync(name, _actions).ConfigureAwait(false);
        switch (kill.Kind)
        {
            case ProcessKillKind.Refused:
                return McpToolExecutionResult.Error($"Refusing to end '{name}': it is a protected system process or part of Nexus.");
            case ProcessKillKind.NoSession:
                return McpToolExecutionResult.Error("No active user session to end an app in.");
            case ProcessKillKind.Done:
                var json = JsonSerializer.Serialize(
                    new McpEndProcessResult { Name = name, Ended = kill.Killed, Failed = kill.Failed },
                    AppJsonContext.Default.McpEndProcessResult);
                return kill.Killed == 0 && kill.Failed == 0
                    ? McpToolExecutionResult.Error($"'{name}' was no longer running.")
                    : McpToolExecutionResult.Ok(json);
            default:
                return McpToolExecutionResult.Error("'name' is required.");
        }
    }

    private string DisplayNameFor(string processName)
    {
        try
        {
            var path = _processes.ResolveExecutablePath(processName);
            var description = path is null ? null : _detail.GetFileDetail(path).Description;
            return string.IsNullOrWhiteSpace(description) ? processName : description.Trim();
        }
        catch (Exception)
        {
            return processName;
        }
    }
}
