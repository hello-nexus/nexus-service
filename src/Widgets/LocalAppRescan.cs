using System;
using System.Threading;

namespace Nexus.Service.Widgets;

/// <summary>Coalesces bursts of file events under the side-load root into one registry rescan.</summary>
public sealed class LocalAppRescan : IDisposable
{
    private readonly Func<bool> _rescan;
    private readonly Action _announce;
    private readonly TimeSpan _quiet;
    private readonly object _gate = new();
    private Timer? _timer;
    private bool _disposed;

    /// <param name="rescan">Refreshes the registry; true when something visible changed.</param>
    public LocalAppRescan(Func<bool> rescan, Action announce, TimeSpan quiet)
    {
        _rescan = rescan;
        _announce = announce;
        _quiet = quiet;
    }

    /// <summary>Each call restarts the quiet period; the rescan runs once the events stop.</summary>
    public void Notify()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _timer ??= new Timer(_ => Run(), null, Timeout.Infinite, Timeout.Infinite);
            _timer.Change(_quiet, Timeout.InfiniteTimeSpan);
        }
    }

    private void Run()
    {
        try
        {
            if (_rescan()) _announce();
        }
        catch (Exception ex)
        {
            // An exception escaping a timer callback ends the process.
            Nexus.Service.Platform.ServiceLog.Warn($"[apps] side-load rescan failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
    }
}
