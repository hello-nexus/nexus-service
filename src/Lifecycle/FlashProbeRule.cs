namespace Nexus.Service.Lifecycle;

/// <summary>What one installer probe of the service's flash flag saw.</summary>
public enum FlashProbe
{
    /// <summary>The probe got no answer: refused, or timed out. The caller only
    /// probes while the service is live, so the two read the same.</summary>
    NoAnswer,
    Idle,
    Active,
}

/// <summary>
/// The installer's rule for reading probes while it holds back a service stop. The
/// installer script mirrors it. No answer only means "busy" once an earlier probe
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
            case FlashProbe.NoAnswer:
                return sawActive;
            default:
                return false;
        }
    }
}
