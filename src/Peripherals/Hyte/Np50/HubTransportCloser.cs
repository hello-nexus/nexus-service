using System;
using System.Threading.Tasks;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.Hyte.Np50;

/// <summary>Closes a serial transport off the caller's thread so a blocked tty close cannot hold a hub lock.</summary>
internal static class HubTransportCloser
{
    public const int CloseTimeoutMs = 2000;

    /// <summary>Disposes on a pool thread and waits at most <paramref name="timeoutMs"/>; a close that outlives it is abandoned to finish on its own.</summary>
    public static void Close(INp50Transport? transport, string tag, int timeoutMs = CloseTimeoutMs)
    {
        if (transport is null) return;
        var close = Task.Run(() =>
        {
            try { transport.Dispose(); } catch { /* best effort */ }
        });
        try
        {
            if (!close.Wait(timeoutMs))
                ServiceLog.Warn($"[{tag}] transport close still blocked after {timeoutMs} ms; continuing without it");
        }
        catch { /* close task swallows its own exceptions */ }
    }
}
