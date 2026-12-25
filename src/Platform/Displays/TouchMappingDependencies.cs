using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Displays;

namespace Nexus.Service.Platform.Displays;

/// <summary>
/// Reports the current digitizer/display association: from the user-session
/// helper on Windows (raw input and EnumDisplayMonitors are user-session APIs),
/// through xinput on Linux X11. Null means the platform or connection can't
/// answer (the guard reads that as "no helper", not "nothing to repair").
/// </summary>
public interface ITouchMapSnapshotSource
{
    Task<TouchMapSnapshot?> GetSnapshotAsync(CancellationToken ct = default);
}

/// <summary>Fallback for platforms with no touch-mapping mechanism.</summary>
public sealed class StubTouchMapSnapshotSource : ITouchMapSnapshotSource
{
    public Task<TouchMapSnapshot?> GetSnapshotAsync(CancellationToken ct = default) =>
        Task.FromResult<TouchMapSnapshot?>(null);
}

/// <summary>
/// Writes the Windows digitizer-to-monitor association
/// (HKLM\SOFTWARE\Microsoft\Wisp\Pen\Digimon). See DigimonRegistryFormat for
/// the value name/data shape. On Linux X11, LinuxX11TouchMap applies the same
/// association through xinput.
/// </summary>
public interface IDigimonRegistryWriter
{
    void Write(string digitizerInterfacePath, string monitorInterfacePath);
}

/// <summary>Never invoked: registered only alongside the stub snapshot source, which
/// always returns null, so TouchMappingGuard never reaches a repair step.</summary>
public sealed class NullDigimonRegistryWriter : IDigimonRegistryWriter
{
    public void Write(string digitizerInterfacePath, string monitorInterfacePath) { }
}

/// <summary>
/// Restarts a digitizer's HID devnode so Windows re-reads the Digimon
/// mapping - a registry write alone is not picked up live. Returns false
/// when the restart could not be issued. On Linux X11 nothing restarts;
/// LinuxX11TouchMap returns whether its last write took.
/// </summary>
public interface ITouchDigitizerDevnodeRestarter
{
    bool Restart(string digitizerInterfacePath);
}

/// <summary>Never invoked: see NullDigimonRegistryWriter.</summary>
public sealed class NullTouchDigitizerDevnodeRestarter : ITouchDigitizerDevnodeRestarter
{
    public bool Restart(string digitizerInterfacePath) => false;
}
