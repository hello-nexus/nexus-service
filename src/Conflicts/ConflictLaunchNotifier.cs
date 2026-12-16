using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Models.Conflicts;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Conflicts;

/// <summary>Raises <see cref="AppLaunched"/> when a catalog conflict app starts while the service runs, gated on <c>Ui.NotifyConflictLaunches</c>. Apps already running at the first scan are the baseline, not launches, and apps in <c>Ui.ConflictAutoKillExclusions</c> are never announced: the user keeps those running on purpose.</summary>
public sealed class ConflictLaunchNotifier : BackgroundService
{
    /// <summary>Above the watcher's own threshold so every tick scans rather than reading the cache.</summary>
    private static readonly TimeSpan PollInterval = ConflictWatcher.PollInterval + TimeSpan.FromSeconds(1);

    private readonly IConflictDetector _detector;
    private readonly IConfigStore _store;
    private readonly ConflictStartupShutdown? _startupShutdown;
    private readonly ConflictLaunchTracker _tracker = new();
    // Unfiltered running ids at the previous tick: an app in this set was running all along, so the filter revealing it is not a launch.
    private HashSet<string> _previousRunning = new(StringComparer.OrdinalIgnoreCase);

    public ConflictLaunchNotifier(IConflictDetector detector, IConfigStore store, ConflictStartupShutdown? startupShutdown = null)
    {
        _detector = detector;
        _store = store;
        _startupShutdown = startupShutdown;
    }

    /// <summary>Raised on the poll thread, once per launch that clears the per-app cooldown.</summary>
    public event Action<DetectedConflict>? AppLaunched;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try { Tick(Environment.TickCount64); }
                catch (Exception ex) { Console.Error.WriteLine($"[conflicts] launch notifier tick failed: {ex.Message}"); }
            }
        }
        catch (OperationCanceledException) { }
    }

    internal void Tick(long nowMs)
    {
        // Off: no scan at all, and the next enable re-seeds the baseline instead
        // of announcing every app that is already running.
        if (!_store.Load().Ui.NotifyConflictLaunches)
        {
            _tracker.Reset();
            return;
        }

        // The unfiltered ids are read first: an app that starts between the two reads then shows up in the list as new, not as running all along.
        // Background-service-only matches are excluded: TrayBootstrap only announces window apps (IsAppRunning), and a service running at boot must not suppress the notice when the user opens the window app.
        var runningIds = new HashSet<string>(_detector.RunningIds, StringComparer.OrdinalIgnoreCase);
        var running = _detector.GetConflicts().Where(a => !a.ServiceProcessOnly).ToList();
        // Loaded after the scan, which can take a while: a whitelist change landing during it must silence the notice.
        var ui = _store.Load().Ui;
        _tracker.Seed(running.Where(a => _previousRunning.Contains(a.Id)).Select(a => a.Id));
        _previousRunning = runningIds;

        // Inside the kill window the startup shutdown ends the app and says so in its own notice.
        var killWindow = _startupShutdown?.InLaunchKillWindow == true;
        var windowOpen = _startupShutdown?.LaunchWindowOpen == true;
        bool Silent(DetectedConflict app)
        {
            var def = ConflictWatcher.FindById(app.Id);
            return (killWindow && (def is null || _detector.CanAutoEnd(def)))
                || (windowOpen && def?.AlwaysEnded == true)
                || ui.ConflictAutoKillExclusions.Exists(id => string.Equals(id, app.Id, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var app in _tracker.Observe(running, nowMs, Silent))
        {
            ServiceLog.Info($"[conflicts] {app.DisplayName} {(app.IsSetting ? "turned on" : "opened")} while Nexus is running; notifying");
            try { AppLaunched?.Invoke(app); }
            catch (Exception ex) { ServiceLog.Warn($"[conflicts] launch notice failed for {app.DisplayName}: {ex.Message}"); }
        }
    }
}

/// <summary>Decides, one scan at a time, which conflict apps just started. Pure: the caller supplies the clock.</summary>
internal sealed class ConflictLaunchTracker
{
    /// <summary>Floor between two notices for one app, so an updater relaunch or a crash loop raises one notice rather than a stream.</summary>
    internal static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(5);

    private HashSet<string>? _present;
    private readonly Dictionary<string, long> _lastNotified = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Drops the baseline; the next scan re-seeds it without reporting launches.</summary>
    public void Reset() => _present = null;

    /// <summary>Marks apps as already present, so their first appearance in a scan is not a launch. No effect before the baseline is seeded.</summary>
    public void Seed(IEnumerable<string> ids)
    {
        if (_present is null) return;
        foreach (var id in ids) _present.Add(id);
    }

    /// <summary>A <paramref name="silent"/> launch is tracked as present but neither returned nor counted against the cooldown, so the app's next launch is still announced.</summary>
    public List<DetectedConflict> Observe(IReadOnlyList<DetectedConflict> running, long nowMs, Func<DetectedConflict, bool>? silent = null)
    {
        var launched = new List<DetectedConflict>();
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in running)
        {
            if (!present.Add(app.Id)) continue;
            if (_present is null || _present.Contains(app.Id)) continue;
            if (silent?.Invoke(app) == true) continue;
            if (_lastNotified.TryGetValue(app.Id, out var at) && nowMs - at < (long)Cooldown.TotalMilliseconds) continue;
            _lastNotified[app.Id] = nowMs;
            launched.Add(app);
        }
        _present = present;
        return launched;
    }
}
