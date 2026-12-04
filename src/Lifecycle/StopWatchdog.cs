using System;
using System.Threading;

namespace Nexus.Service.Lifecycle;

/// <summary>
/// Backstop for the teardown that follows a stop: the synchronous steps ahead of
/// the capped parallel set can wedge, and nothing else would end the process. Armed
/// once any flash wait is over, so it can never fire while a flash holds the gate
/// within its budget; the SCM then sees the service gone promptly.
/// </summary>
public static class StopWatchdog
{
    /// <summary>Headroom past the teardown cap for the steps that bound themselves.</summary>
    public static readonly TimeSpan Slack = TimeSpan.FromSeconds(10);

    /// <summary>Time the teardown of this kind may take. Counted from when the flash wait
    /// ended, so the wait's own length never eats into it.</summary>
    public static TimeSpan Deadline(bool osShutdown) =>
        (osShutdown ? HostShutdown.OsShutdownTeardownBudget : HostShutdown.FastTeardownBudget) + Slack;

    /// <summary>Runs <paramref name="expire"/> on its own thread once the deadline passes,
    /// unless the returned handle is disposed first.</summary>
    public static IDisposable Arm(TimeSpan deadline, Action expire)
    {
        var cancel = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            if (!cancel.Wait(deadline))
            {
                expire();
            }
        })
        {
            IsBackground = true,
            Name = "stop-watchdog",
        };
        thread.Start();
        return new Handle(cancel);
    }

    private sealed class Handle(ManualResetEventSlim cancel) : IDisposable
    {
        public void Dispose() => cancel.Set();
    }
}
