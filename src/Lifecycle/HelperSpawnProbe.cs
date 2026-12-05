namespace Nexus.Service.Lifecycle;

/// <summary>Decides what a helper launch that has not connected yet means.</summary>
internal static class HelperSpawnProbe
{
    /// <summary>
    /// True only when the task run started nothing: no Nexus.exe was in the session before it and none appeared.
    /// Any that exists may be a helper in reconnect backoff (a duplicate then exits on the per-session mutex, which
    /// still counts as appeared), so it is waited for, not relaunched. Never on the last attempt: there is no next
    /// run to retry into, and giving up early would delete a task the scheduler may still have queued.
    /// </summary>
    internal static bool ShouldFastRetry(bool processExistedBefore, bool processAppeared, bool lastAttempt)
        => !lastAttempt && !processExistedBefore && !processAppeared;
}
