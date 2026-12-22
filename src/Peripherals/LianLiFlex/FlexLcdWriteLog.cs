using System;
using System.Collections.Generic;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.LianLiFlex;

/// <summary>One failed bulk write; <paramref name="Error"/> is the Win32 code, 0 for a short write that reported success.</summary>
internal readonly record struct FlexLcdWriteFailure(string Command, byte Pipe, int Error, uint Sent, int Requested, long ElapsedMs, bool WaitExpired);

/// <summary>
/// Picks which screen writes are logged, keyed by serial so the limit survives a transport reopen.
/// A recovery line only follows a logged failure, so a screen that fails and succeeds by turns stays within one pair per interval.
/// </summary>
internal sealed class FlexLcdWriteLog
{
    private readonly object _lock = new();
    private readonly LogGate _gate;
    private readonly Dictionary<string, int> _failedSinceLogged = new(StringComparer.Ordinal);

    public FlexLcdWriteLog(Func<long>? nowMs = null) => _gate = new LogGate(TimeSpan.FromSeconds(60), nowMs);

    /// <summary>The line to write for a failed write, or null when it is withheld.</summary>
    public string? Failed(string serial, in FlexLcdWriteFailure f)
    {
        int suppressed;
        lock (_lock)
        {
            var emit = _gate.Check(serial, "", out suppressed);
            if (emit || _failedSinceLogged.ContainsKey(serial))
            {
                _failedSinceLogged[serial] = _failedSinceLogged.GetValueOrDefault(serial) + 1;
            }
            if (!emit)
            {
                return null;
            }
        }
        return $"[lianli-flex] screen {serial} write failed: cmd={f.Command} pipe=0x{f.Pipe:X2} win32={f.Error} "
            + $"sent={f.Sent}/{f.Requested} elapsed={f.ElapsedMs}ms wait_expired={(f.WaitExpired ? "yes" : "no")}{LogGate.Suffix(suppressed)}";
    }

    /// <summary>The line to write when a successful write ends a logged run of failures, else null.</summary>
    public string? Succeeded(string serial)
    {
        int failed;
        lock (_lock)
        {
            if (!_failedSinceLogged.Remove(serial, out failed))
            {
                return null;
            }
        }
        return $"[lianli-flex] screen {serial} writes succeed again after {failed} failed";
    }
}
