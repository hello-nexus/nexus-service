using System.Runtime.CompilerServices;
using Nexus.Service.Peripherals.BulkPanels;

namespace Nexus.Service.Tests.BulkPanels;

internal static class HydroShift2TestSwitches
{
    /// <summary>Keeps every test off the machine's real switch file; tests that want a switch set it explicitly.</summary>
    [ModuleInitializer]
    internal static void KeepOffTheMachinesFile() => HydroShift2Switches.Current = default;
}
