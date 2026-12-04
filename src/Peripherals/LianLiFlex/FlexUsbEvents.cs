using System;

namespace Nexus.Service.Peripherals.LianLiFlex;

/// <summary>Bus-level USB interface arrivals and removals, raised by the platform notifier with the device's symbolic link.</summary>
internal static class FlexUsbEvents
{
    public static event Action<string>? InterfaceChanged;

    public static void Raise(string symbolicLink) => InterfaceChanged?.Invoke(symbolicLink);
}
