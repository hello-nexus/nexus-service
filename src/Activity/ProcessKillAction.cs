using System.Threading.Tasks;
using Nexus.Service.Platform;

namespace Nexus.Service.Activity;

public enum ProcessKillKind { NameRequired, Refused, NoSession, Done }

public readonly record struct ProcessKillOutcome(ProcessKillKind Kind, int Killed = 0, int Failed = 0);

/// <summary>The one End task implementation: the monitoring route and the Wingman end_process tool both
/// run it, so the denylist, the no-session refusal and the kill itself cannot drift apart.</summary>
public static class ProcessKillAction
{
    public static async Task<ProcessKillOutcome> RunAsync(string? name, IProcessActionsProvider actions)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return new(ProcessKillKind.NameRequired);
        }
        if (ProcessActionGuards.IsDenylisted(name))
        {
            return new(ProcessKillKind.Refused);
        }
        if (!actions.IsAvailable)
        {
            return new(ProcessKillKind.NoSession);
        }

        var (killed, failed) = await actions.KillAsync(name).ConfigureAwait(false);
        ServiceLog.Info($"[process-actions] kill requested name={name} killed={killed} failed={failed}");
        return new(ProcessKillKind.Done, killed, failed);
    }
}
