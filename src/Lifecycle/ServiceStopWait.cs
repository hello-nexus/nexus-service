using System;
using System.Diagnostics;
using System.Threading;

namespace Nexus.Service.Lifecycle;

/// <summary>Waits for a service that was asked to stop to leave the live states.</summary>
public static class ServiceStopWait
{
    /// <summary>True once the service is not live (at once when it already is not);
    /// false when it is still live after the bound, the only case that may be killed.</summary>
    public static bool WaitUntilStopped(Func<bool> isLive, TimeSpan bound, TimeSpan poll)
    {
        var clock = Stopwatch.StartNew();
        while (isLive())
        {
            if (clock.Elapsed >= bound)
            {
                return false;
            }
            Thread.Sleep(poll);
        }

        return true;
    }
}
