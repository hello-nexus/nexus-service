using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.Hyte.Np50;

/// <summary>Logs a heartbeat's skip or reconnect-failure reason once per change, so a quiet tick is still diagnosable without a per-tick line.</summary>
internal sealed class HubSkipLog(string tag)
{
    private string? _last;
    private bool _everPresent;

    /// <summary>Pass null when the tick proceeds normally.</summary>
    public void Note(string? reason)
    {
        if (reason == _last) return;
        _last = reason;
        if (reason is not null) ServiceLog.Info($"[{tag}] heartbeat idle: {reason}");
        else ServiceLog.Info($"[{tag}] heartbeat active");
    }

    /// <summary>Logs the device-absent reason only once the device has been seen, so installs that never had the hub stay silent.</summary>
    public void NoteAbsent(string reason)
    {
        if (_everPresent) Note(reason);
    }

    public void MarkPresent() => _everPresent = true;
}
