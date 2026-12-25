using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Lifecycle;

/// <summary>
/// Whether a user session can take a Task Scheduler launch yet. A session-logon
/// notification arrives before the user's shell exists, and a one-shot task run
/// that early is accepted by schtasks (exit 0) but starts no process; the same
/// run a moment later works. Only a session that logged on moments ago is waited for.
/// </summary>
internal static partial class UserSessionReadiness
{
    /// <summary>A session older than this is past its logon: a missing shell is a custom shell or a crash, not a wait.</summary>
    internal static readonly TimeSpan RecentLogon = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan ShellWait = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan ShellPoll = TimeSpan.FromMilliseconds(250);
    private const string DefaultShell = "explorer";

    /// <summary>Time since logon from the two WTS clocks (FILETIME ticks); null when either is unset.</summary>
    internal static TimeSpan? LogonAge(long logonTime, long currentTime)
        => logonTime <= 0 || currentTime < logonTime ? null : TimeSpan.FromTicks(currentTime - logonTime);

    /// <summary>
    /// An unknown age (the clock field unfilled or unreadable) is waited for only when the caller knows a logon is in
    /// progress, such as the WTS logon event itself; otherwise a session of unknown age is left alone.
    /// </summary>
    internal static bool ShouldWait(TimeSpan? logonAge, TimeSpan recent, bool assumeRecentWhenUnknown = false)
        => logonAge is { } age ? age < recent : assumeRecentWhenUnknown;

    /// <summary>
    /// Process name of the configured shell from the Winlogon Shell value (the value is a command line, possibly
    /// quoted, possibly a full path). Empty or unreadable means the default shell.
    /// </summary>
    internal static string ShellProcessName(string? shellValue)
    {
        var v = shellValue?.Trim() ?? "";
        if (v.Length == 0) return DefaultShell;
        string first;
        if (v[0] == '"')
        {
            var end = v.IndexOf('"', 1);
            first = end > 1 ? v.Substring(1, end - 1) : v.Substring(1);
        }
        else
        {
            var space = v.IndexOf(' ');
            first = space > 0 ? v.Substring(0, space) : v;
        }
        var name = Path.GetFileNameWithoutExtension(first.Replace('\\', '/'));
        return string.IsNullOrWhiteSpace(name) ? DefaultShell : name;
    }

    /// <summary>
    /// The shell is up when it runs, or when userinit (which starts it) was seen and has exited. Userinit
    /// absent alone does not count: before it has started it is absent too.
    /// </summary>
    internal static bool ShellReady(bool shellRunning, bool userinitRunning, ref bool userinitSeen)
    {
        userinitSeen |= userinitRunning;
        return shellRunning || (userinitSeen && !userinitRunning);
    }

    internal static bool ProcessInSession(string name, int sessionId)
    {
        try
        {
            var found = false;
            foreach (var p in Process.GetProcessesByName(name))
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
    /// Polls <paramref name="ready"/> until it is true, <paramref name="timeout"/> passes or
    /// <paramref name="ct"/> fires. False on timeout or cancellation: the caller re-checks its own stop state.
    /// </summary>
    internal static async Task<bool> WaitUntilAsync(
        Func<bool> ready, TimeSpan timeout, TimeSpan poll, CancellationToken ct = default,
        Func<TimeSpan, CancellationToken, Task>? delay = null, Func<long>? monoMs = null)
    {
        delay ??= Task.Delay;
        monoMs ??= () => Environment.TickCount64;
        var deadline = monoMs() + (long)timeout.TotalMilliseconds;
        while (true)
        {
            if (ready()) return true;
            if (ct.IsCancellationRequested || monoMs() >= deadline) return false;
            try { await delay(poll, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
        }
    }
}
