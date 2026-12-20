using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.Hyte.Np50;

/// <summary>Closes a serial transport off the caller's thread so a blocked tty close cannot hold a hub lock, and reports a close still in flight so the same tty is not reopened under it.</summary>
internal sealed class HubTransportCloser(string tag, int boundMs = HubTransportCloser.DefaultBoundMs)
{
    public const int DefaultBoundMs = 2000;

    /// <summary>Grace for callers that may hold an exchange lock: long enough for a healthy close to finish, short enough that a stuck one barely delays them.</summary>
    public const int LockedCallerGraceMs = 20;

    private readonly object _gate = new();
    private int _inFlight;
    private long _deadlineTimestamp;

    /// <summary>True while a reserved close is unfinished and inside its bound; a stuck close stops blocking reopen once the bound elapses.</summary>
    public bool IsPending
    {
        get
        {
            lock (_gate)
            {
                return _inFlight > 0 && Stopwatch.GetTimestamp() < _deadlineTimestamp;
            }
        }
    }

    /// <summary>Call under the hub lock in the same step that swaps the transport out, so a concurrent reopen cannot slip in before <see cref="Close"/> starts; every reservation must be followed by one <see cref="Close"/>.</summary>
    public void Reserve()
    {
        lock (_gate)
        {
            _inFlight++;
            _deadlineTimestamp = Stopwatch.GetTimestamp() + (long)(boundMs / 1000.0 * Stopwatch.Frequency);
        }
    }

    /// <summary>Starts the dispose on a pool thread. With <paramref name="wait"/> the caller blocks at most the bound; without it only for <see cref="LockedCallerGraceMs"/> (for callers inside an exchange lock).</summary>
    public void Close(INp50Transport? transport, bool wait)
    {
        if (transport is null) return;
        var close = Task.Run(() =>
        {
            try { transport.Dispose(); }
            catch { /* best effort */ }
            finally
            {
                lock (_gate) _inFlight--;
            }
        });
        var waitMs = wait ? boundMs : Math.Min(boundMs, LockedCallerGraceMs);
        try
        {
            if (!close.Wait(waitMs) && wait)
                ServiceLog.Warn($"[{tag}] transport close still blocked after {boundMs} ms; continuing without it");
        }
        catch { /* close task swallows its own exceptions */ }
    }
}
