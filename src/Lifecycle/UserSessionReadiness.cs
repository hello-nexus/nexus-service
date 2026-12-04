using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace Nexus.Service.Lifecycle;

/// <summary>
/// Whether a user session can take a Task Scheduler launch yet. A session-logon
/// notification arrives before the user's shell exists, and a one-shot task run
/// that early is accepted by schtasks (exit 0) but starts no process; the same
/// run a moment later works. The shell appearing in the session is the signal.
/// </summary>
internal static class UserSessionReadiness
{
    internal static readonly TimeSpan ShellWait = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan ShellPoll = TimeSpan.FromMilliseconds(250);

    /// <summary>True when explorer.exe is running in <paramref name="sessionId"/>.</summary>
    internal static bool ShellRunning(int sessionId)
    {
        try
        {
            var found = false;
            foreach (var p in Process.GetProcessesByName("explorer"))
            {
                using (p)
                {
                    try { if (p.SessionId == sessionId) found = true; }
                    catch { /* exited while enumerating */ }
                }
            }
            return found;
        }
        catch { return false; }
    }

    /// <summary>
    /// Polls <paramref name="ready"/> until it is true or <paramref name="timeout"/> passes.
    /// False on timeout: a session with a replacement shell still gets its launch, only later.
    /// </summary>
    internal static async Task<bool> WaitUntilAsync(
        Func<bool> ready, TimeSpan timeout, TimeSpan poll, Func<TimeSpan, Task>? delay = null, Func<long>? monoMs = null)
    {
        delay ??= Task.Delay;
        monoMs ??= () => Environment.TickCount64;
        var deadline = monoMs() + (long)timeout.TotalMilliseconds;
        while (true)
        {
            if (ready()) return true;
            if (monoMs() >= deadline) return false;
            await delay(poll).ConfigureAwait(false);
        }
    }

    internal static Task<bool> WaitForShellAsync(int sessionId)
        => WaitUntilAsync(() => ShellRunning(sessionId), ShellWait, ShellPoll);
}
