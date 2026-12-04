using System;
using System.Threading;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.LianLiFlex;

/// <summary>Bus-level USB interface arrivals and removals, raised by the platform notifier with the device's symbolic link.</summary>
internal static class FlexUsbEvents
{
    public static event Action<string>? InterfaceChanged;

    // Subscribers can wait on locks held across radio I/O, and the notifier calls from a native PnP callback that must return quickly and never throw.
    public static void Raise(string symbolicLink)
    {
        if (InterfaceChanged is null)
        {
            return;
        }
        ThreadPool.QueueUserWorkItem(_ => Dispatch(symbolicLink));
    }

    internal static void Dispatch(string symbolicLink)
    {
        foreach (var handler in InterfaceChanged?.GetInvocationList() ?? Array.Empty<Delegate>())
        {
            try
            {
                ((Action<string>)handler)(symbolicLink);
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[lianli-flex] USB interface event handler failed: {ex.Message}");
            }
        }
    }
}
