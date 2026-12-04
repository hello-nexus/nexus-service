namespace Nexus.Service.Lifecycle;

/// <summary>What one installer probe of the service's flash flag saw.</summary>
public enum FlashProbe
{
    /// <summary>Nothing answered (refused, or the service is gone).</summary>
    Unreachable,
    Idle,
    Active,
    TimedOut,
}

/// <summary>
/// The installer's rule for reading probes while it holds back a service stop. The
/// installer script mirrors it. A timeout only means "busy" once an earlier probe
/// saw a flash; with none seen, a wedged service must not stall the install.
/// </summary>
public static class FlashProbeRule
{
    public static bool KeepWaiting(FlashProbe probe, ref bool sawActive)
    {
        switch (probe)
        {
            case FlashProbe.Active:
                sawActive = true;
                return true;
            case FlashProbe.TimedOut:
                return sawActive;
            default:
                return false;
        }
    }
}
