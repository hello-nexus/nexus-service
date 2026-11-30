using System.Runtime.InteropServices;

namespace Nexus.Service.Lifecycle;

/// <summary>
/// Where the PawnIO kernel driver can exist at all. The driver ships x64 only,
/// so a Windows-on-ARM64 PC never loads it, even though the shipped x64 service
/// runs there under emulation. The OS architecture decides, never the process
/// architecture (the emulated process reports x64).
/// </summary>
public static class PawnIoPlatform
{
    public static bool IsApplicable(bool isWindows, Architecture osArchitecture) =>
        isWindows && osArchitecture != Architecture.Arm64;

    public static bool IsApplicableHere() =>
        IsApplicable(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), RuntimeInformation.OSArchitecture);
}
