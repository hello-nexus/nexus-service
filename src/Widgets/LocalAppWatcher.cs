using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Sockets;

namespace Nexus.Service.Widgets;

/// <summary>Watches the side-load root while Developer mode is on, so a rebuilt app reloads without a restart.</summary>
public sealed class LocalAppWatcher : BackgroundService
{
    internal static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(400);
    internal static readonly TimeSpan HealthInterval = TimeSpan.FromSeconds(15);

    // Lives inside the watched folder; its absence means the folder was deleted and recreated under the same path.
    internal const string MarkerName = ".nexus-watch";

    private readonly IConfigStore _store;
    private readonly Func<string?> _localRoot;
    private readonly LocalAppRescan _rescan;
    private readonly object _gate = new();
    private FileSystemWatcher? _watcher;

    public LocalAppWatcher(IConfigStore store, AppRegistry registry, MultiplexHub hub)
        : this(store, registry.Refresh, () => PanelTopics.BroadcastAppsChanged(hub), AppInstallPaths.LocalRoot, QuietPeriod)
    {
    }

    internal LocalAppWatcher(IConfigStore store, Func<bool> refresh, Action announce, Func<string?> localRoot, TimeSpan quiet)
    {
        _store = store;
        _localRoot = localRoot;
        // Each rescan first makes sure the watch survived the folder being deleted and recreated.
        _rescan = new LocalAppRescan(() => { Restart(); return refresh(); }, announce, quiet);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        _store.OnChanged += Apply;
        Apply();
        try
        {
            using var timer = new PeriodicTimer(HealthInterval);
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false)) CheckHealth();
        }
        catch (OperationCanceledException)
        { /* shutting down */ }
        _store.OnChanged -= Apply;
        Stop();
        _rescan.Dispose();
    }

    /// <summary>Starts or stops the watch to match the setting; a no-op when it already does.</summary>
    internal void Apply()
    {
        lock (_gate)
        {
            if (!_store.Load().DeveloperMode)
            {
                Stop();
                return;
            }
            if (_watcher is not null) return;
            var root = _localRoot();
            if (string.IsNullOrEmpty(root)) return;
            try
            {
                AppInstallPaths.SecureUserRoots();
                Directory.CreateDirectory(root);
                File.WriteAllBytes(Path.Combine(root, MarkerName), Array.Empty<byte>());
                var watcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                };
                watcher.Created += (_, _) => _rescan.Notify();
                watcher.Changed += (_, _) => _rescan.Notify();
                watcher.Deleted += (_, e) => OnDeleted(watcher, root, e.FullPath);
                watcher.Renamed += (_, _) => _rescan.Notify();
                watcher.Error += (_, _) => DropWatch(watcher);
                watcher.EnableRaisingEvents = true;
                _watcher = watcher;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                ServiceLog.Warn($"[apps] side-load watch not started: {ex.Message}");
            }
        }
    }

    private void OnDeleted(FileSystemWatcher source, string root, string path)
    {
        if (string.Equals(Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal))
        {
            DropWatch(source);
            return;
        }
        _rescan.Notify();
    }

    // The watch is bound to the folder instance; once it is gone or errored, the next rescan builds a new one.
    // Events arrive late on a thread-pool thread: a watcher that was already replaced must not take down its successor.
    private void DropWatch(FileSystemWatcher source)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_watcher, source))
            {
                _watcher = null;
            }
        }
        source.Dispose();
        _rescan.Notify();
    }

    private void Restart() => CheckHealth();

    /// <summary>Re-arms the watch when the watched folder is gone or was recreated (its marker is missing); a no-op while it is healthy.</summary>
    internal void CheckHealth()
    {
        var root = _localRoot();
        FileSystemWatcher? before;
        lock (_gate) { before = _watcher; }
        if (before is not null && (string.IsNullOrEmpty(root) || !File.Exists(Path.Combine(root, MarkerName))))
        {
            Stop();
        }
        Apply();
        // Anything dropped in while no watch was armed is picked up by one catch-up rescan.
        bool rearmed;
        lock (_gate) { rearmed = _watcher is not null && !ReferenceEquals(before, _watcher); }
        if (rearmed) _rescan.Notify();
    }

    private void Stop()
    {
        lock (_gate)
        {
            _watcher?.Dispose();
            _watcher = null;
        }
    }
}
