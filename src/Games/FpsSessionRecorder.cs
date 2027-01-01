using System.Text;
using Microsoft.Extensions.Hosting;
using Nexus.Service.Activity;
using Nexus.Service.Fps;
using Nexus.Service.Models.Displays;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Platform.Displays;
using Nexus.Service.Sensors;

namespace Nexus.Service.Games;

/// <summary>
/// One session per game process run, the same run boundary GameReportRecorder
/// uses (FocusModeState.Games): its poll loop opens a session when nothing
/// is open and the current focus resolves to a catalog game (start = now), and
/// closes it when that game process is gone or the focused display mode
/// changes. Losing focus (alt-tab) only pauses it: no fps is sampled and no
/// focused time accrues while the game is not the foreground window, so the
/// stats come from focused time alone. Windows-only (the fps provider is), so
/// its registration is #if WINDOWS in NexusServiceCollectionExtensions.
/// </summary>
public sealed class FpsSessionRecorder : IHostedService, IDisposable
{
    // Caps the focused time one tick adds, so a suspended box does not count its sleep.
    private const long MaxTickGapMs = 5000;
    private const long TickMs = 1000;

    // Re-checks the focus monitor's display mode this often (in poll ticks),
    // not every tick - Enumerate() round-trips to the helper on Windows.
    private const int ModeCheckEveryTicks = 5;

    private readonly IFpsProvider _fps;
    private readonly IFocusDetailsProvider _focusDetails;
    private readonly GameCatalog _catalog;
    private readonly IConfigStore _config;
    private readonly BinaryFpsSessionStore _store;
    private readonly IDisplayTopologyProvider _displays;
    private readonly ISensorProvider _sensors;
    private readonly Nexus.Service.FocusModes.FocusModeState _focus;

    // Caps the once-per-process set; a full set clears, so one may log again.
    private const int MaxNotedPids = 256;

    private readonly object _lock = new();
    private TrackedSession? _open;
    private readonly HashSet<(int Pid, string Exe)> _notedUnresolved = new();
    // Set by this tick and by the one before; a process logs only when both match.
    private (int Pid, string Exe)? _pendingUnresolved;
    private (int Pid, string Exe)? _previousPendingUnresolved;
    private int _modeCheckCounter;
    private CancellationTokenSource? _cts;
    private Task? _pollTask;

    public FpsSessionRecorder(
        IFpsProvider fps, IFocusDetailsProvider focusDetails,
        GameCatalog catalog, IConfigStore config, BinaryFpsSessionStore store,
        IDisplayTopologyProvider displays, ISensorProvider sensors,
        Nexus.Service.FocusModes.FocusModeState focus)
    {
        _fps = fps;
        _focusDetails = focusDetails;
        _catalog = catalog;
        _config = config;
        _store = store;
        _displays = displays;
        _sensors = sensors;
        _focus = focus;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = new CancellationTokenSource();
        _pollTask = Task.Run(() => PollLoopAsync(_cts.Token), _cts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _cts?.Cancel();
        if (_pollTask is not null)
        {
            try { await _pollTask.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false); }
            catch { }
        }

        TrackedSession? open;
        lock (_lock) { open = _open; _open = null; }
        if (open is not null)
        {
            FinalizeAndPersist(open, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "service stopping");
        }
    }

    /// <summary>The session in progress as a record ending now, or null when nothing is being recorded; its Id is the one the finished session persists under.</summary>
    public FpsSessionRecord? SnapshotOpenSession()
    {
        lock (_lock)
        {
            var open = _open;
            if (open is null || open.ValidSec < 1)
            {
                return null;
            }

            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var focusedSec = (int)(open.FocusedMs / 1000);
            // Hist is cloned because it escapes the lock; the tick thread keeps
            // writing into the live session's array.
            return new FpsSessionRecord(
                open.Id, open.GameKey, open.GameName, open.Store,
                open.StartedUtcMs, nowMs, focusedSec, open.ValidSec, open.Frames,
                open.MinFps == int.MaxValue ? 0 : open.MinFps, open.MaxFps, (uint[])open.Hist.Clone(),
                open.DispW, open.DispH, open.RefreshHz, open.WinW, open.WinH,
                open.WinW > 0 && open.WinH > 0 && open.WinW == open.DispW && open.WinH == open.DispH,
                false, 0, open.HardwareHash, FpsUploadState.Pending);
        }
    }

    public void Dispose() => _cts?.Dispose();

    private async Task PollLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(TickMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try { Tick(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); }
                catch (Exception ex) { ServiceLog.Warn($"[fps-session] tick failed: {ex.Message}"); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    internal void Tick(long nowMs)
    {
        _previousPendingUnresolved = _pendingUnresolved;
        _pendingUnresolved = null;

        if (!IsTrackingEnabled())
        {
            TrackedSession? dropped;
            lock (_lock) { dropped = _open; _open = null; }
            if (dropped is not null)
            {
                ServiceLog.Info($"[fps-session] discarded {Describe(dropped)}: tracking turned off");
            }
            return;
        }

        TrackedSession? open;
        lock (_lock) { open = _open; }

        // The run ends with the game process, not with focus: an alt-tab only pauses it.
        if (open is not null && !_focus.IsGameTracked(open.Pid))
        {
            lock (_lock)
            {
                if (ReferenceEquals(_open, open))
                {
                    _open = null;
                }
            }
            FinalizeAndPersist(open, nowMs, "game exited");
            return;
        }

        var details = _focusDetails.GetCurrentFocusDetails();
        if (open is null)
        {
            TryOpenIfFocusedOnAGame(details, nowMs);
            return;
        }

        // Another catalog process took focus (a launcher that stays resident,
        // or a second game): its run gets its own session instead of being lost.
        if (details is { ExePath: { Length: > 0 } otherExe } && details.Pid != open.Pid
            && _catalog.TryResolve(otherExe, out var otherIdentity))
        {
            lock (_lock)
            {
                if (ReferenceEquals(_open, open))
                {
                    _open = null;
                }
            }
            FinalizeAndPersist(open, nowMs, "another game focused");
            OpenSession(details, otherIdentity, nowMs);
            return;
        }

        var focused = details is not null && details.Pid == open.Pid;
        lock (_lock)
        {
            var gap = Math.Clamp(nowMs - open.LastTickMs, 0, MaxTickGapMs);
            open.LastTickMs = nowMs;
            if (!focused)
            {
                open.WasFocused = false;
                return;
            }
            if (open.WasFocused)
            {
                open.FocusedMs += gap;
            }
            else
            {
                // Back from an alt-tab: the gap was unfocused time, and a
                // fullscreen game may still be switching display modes.
                open.WasFocused = true;
                open.FocusedMs += TickMs;
                _modeCheckCounter = 0;
            }
        }

        AccumulateFpsForOpenSession(open);

        if (++_modeCheckCounter >= ModeCheckEveryTicks)
        {
            _modeCheckCounter = 0;
            CheckForModeChange(open, nowMs);
        }
    }

    // Samples the same rolling-window fps TryReadCurrentFps exposes for the
    // fps/current sensor, once per tick, instead of counting presents into
    // wall-clock-second buckets - DxgKrnl delivers presents in delayed,
    // batched ETW flushes, so a bucket that already advanced past a second
    // loses any frame arriving in a later batch for it.
    private void AccumulateFpsForOpenSession(TrackedSession open)
    {
        var read = _fps.TryReadCurrentFps(out var currentFps);
        var fps = read ? (int)Math.Round(Math.Max(0, currentFps)) : 0;
        var valid = read && FpsSessionRules.IsValidFrameCount(fps);

        lock (_lock)
        {
            if (!ReferenceEquals(_open, open))
            {
                return;
            }
            if (!valid)
            {
                if (read) open.OutOfRangeSec++;
                else open.NoReadingSec++;
                return;
            }
            open.ValidSec++;
            open.Frames += fps;
            FpsHistogram.AddSample(open.Hist, fps);
            ExactFpsCounts.Add(open.ExactCounts, fps);
            open.MinFps = Math.Min(open.MinFps, fps);
            open.MaxFps = Math.Max(open.MaxFps, fps);
        }
    }

    private void TryOpenIfFocusedOnAGame(FocusDetails? details, long nowMs)
    {
        if (details is null)
        {
            return;
        }

        if (string.IsNullOrEmpty(details.ExePath))
        {
            NoteUnresolvedIfPresenting(details.Pid, null);
            _catalog.NotifyUnknownExe();
            return;
        }

        if (!_catalog.TryResolve(details.ExePath, out var identity))
        {
            NoteUnresolvedIfPresenting(details.Pid, details.ExePath);
            _catalog.NotifyUnknownExe();
            return;
        }

        OpenSession(details, identity, nowMs);
    }

    // Once per process: a focused process with live fps that Frames cannot
    // record. Needs two ticks in a row: the fps provider retargets the new
    // foreground pid on its own scan, so the first tick after a focus switch
    // can still read the previous process's fps.
    private void NoteUnresolvedIfPresenting(int pid, string? exePath)
    {
        var key = (pid, exePath is null ? "" : ExeFileName(exePath));
        if (_notedUnresolved.Contains(key))
        {
            return;
        }
        if (!_fps.TryReadCurrentFps(out var fps)
            || !FpsSessionRules.IsValidFrameCount((int)Math.Round(Math.Max(0, fps))))
        {
            return;
        }
        if (_previousPendingUnresolved != key)
        {
            _pendingUnresolved = key;
            return;
        }

        if (_notedUnresolved.Count >= MaxNotedPids)
        {
            _notedUnresolved.Clear();
        }
        _notedUnresolved.Add(key);

        ServiceLog.Info(exePath is null
            ? $"[fps-session] focused pid {pid} presents frames but has no exe path; not recorded"
            : $"[fps-session] focused {ServiceLog.Redactable("process", key.Item2)} (pid {pid}) presents frames but is in no installed game folder; not recorded");
    }

    // Windows paths: Path.GetFileName splits on the host separator only.
    internal static string ExeFileName(string path) => path[(path.LastIndexOfAny(['\\', '/']) + 1)..];

    private static string Describe(TrackedSession s) =>
        $"{ServiceLog.Redactable("game", s.GameName)} (pid {s.Pid})";

    private void OpenSession(FocusDetails details, GameIdentity identity, long nowMs)
    {
        var (dispW, dispH, refreshHz) = ResolveDisplayMode(details.MonitorDevice);

        var open = new TrackedSession
        {
            Pid = details.Pid,
            GameKey = identity.GameKey,
            GameName = identity.Name,
            Store = identity.Store,
            StartedUtcMs = nowMs,
            LastTickMs = nowMs,
            MonitorDevice = details.MonitorDevice,
            DispW = dispW,
            DispH = dispH,
            RefreshHz = refreshHz,
            WinW = details.WinW,
            WinH = details.WinH,
            HardwareHash = ComputeHardwareHash(),
        };

        lock (_lock)
        {
            _open = open;
            _modeCheckCounter = 0;
        }

        ServiceLog.Info($"[fps-session] opened {ServiceLog.Redactable("game", open.GameName)} (pid {open.Pid}, {identity.Store})");

        // Registers the process so the session lives until it exits, and so
        // the focus game trigger follows the process too.
        _focus.NoteGameStarted(identity.GameKey, identity.Name, details.Pid);
    }

    // Resolution/Hz are part of the signature, so a mode change mid-session
    // closes and reopens rather than folding two resolutions into one row.
    // Only checked while focused: an alt-tab out of exclusive fullscreen
    // switches the monitor to the desktop mode and must not split the run.
    private void CheckForModeChange(TrackedSession open, long nowMs)
    {
        var (dispW, dispH, refreshHz) = ResolveDisplayMode(open.MonitorDevice);
        if (dispW == 0 && dispH == 0)
        {
            return;
        }
        if (dispW == open.DispW && dispH == open.DispH && refreshHz == open.RefreshHz)
        {
            return;
        }

        TrackedSession? closed;
        lock (_lock)
        {
            if (!ReferenceEquals(_open, open))
            {
                return;
            }
            closed = _open;
            _open = null;
        }
        FinalizeAndPersist(closed, nowMs, "display mode changed");

        TryOpenIfFocusedOnAGame(_focusDetails.GetCurrentFocusDetails(), nowMs);
    }

    private void FinalizeAndPersist(TrackedSession open, long endedUtcMs, string why)
    {
        var focusedSec = (int)(open.FocusedMs / 1000);
        // Length gates the upload (MinFocusedSecToUpload), never the local row;
        // a session with no valid second measured no fps at all.
        if (open.ValidSec < 1)
        {
            ServiceLog.Info($"[fps-session] discarded {Describe(open)}, {why}: 0 s with fps of {focusedSec} s focused "
                + $"(no fps reading {open.NoReadingSec} s, out of range {open.OutOfRangeSec} s)");
            return;
        }

        // Capped detection needs exact fps values: the persisted hist's
        // ~11%-wide log buckets can straddle a v-sync target (e.g. 60 Hz
        // spanning bucket edges 54/60), which flattens p90-p10 into "capped"
        // false negatives.
        var p10 = ExactFpsCounts.Percentile(open.ExactCounts, 10);
        var p50 = ExactFpsCounts.Percentile(open.ExactCounts, 50);
        var p90 = ExactFpsCounts.Percentile(open.ExactCounts, 90);
        var capped = open.ValidSec > 0 && p90 - p10 <= FpsSessionRules.CappedSpreadFps;

        var fullscreen = open.WinW > 0 && open.WinH > 0 && open.WinW == open.DispW && open.WinH == open.DispH;

        var record = new FpsSessionRecord(
            open.Id, open.GameKey, open.GameName, open.Store,
            open.StartedUtcMs, endedUtcMs, focusedSec, open.ValidSec, open.Frames,
            open.MinFps == int.MaxValue ? 0 : open.MinFps, open.MaxFps, open.Hist,
            open.DispW, open.DispH, open.RefreshHz, open.WinW, open.WinH,
            fullscreen, capped, capped ? p50 : 0, open.HardwareHash, FpsUploadState.Pending);

        try
        {
            _store.Append(record);
            ServiceLog.Info($"[fps-session] saved {Describe(open)}, {why}: {open.ValidSec} s with fps of {focusedSec} s focused");
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[fps-session] persist failed: {ex.Message}");
        }
    }

    private (int Width, int Height, int RefreshHz) ResolveDisplayMode(string? monitorDevice)
    {
        if (string.IsNullOrEmpty(monitorDevice))
        {
            return (0, 0, 0);
        }
        try
        {
            var displays = _displays.Enumerate();
            if (displays is null)
            {
                return (0, 0, 0);
            }
            foreach (var d in displays)
            {
                if (string.Equals(d.Id, monitorDevice, StringComparison.Ordinal))
                {
                    return (d.ResolutionWidth, d.ResolutionHeight, d.RefreshHz);
                }
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[fps-session] display topology query failed: {ex.Message}");
        }
        return (0, 0, 0);
    }

    private ulong ComputeHardwareHash()
    {
        try
        {
            var cpu = _sensors.GetCpuModel() ?? "";
            var gpu = Nexus.Service.Benchmarks.BenchmarkRunner.SelectReportedGpus(_sensors.GetGpus()).FirstOrDefault() ?? "";
            var mobo = _sensors.GetMotherboardModel() ?? "";
            var ramBytes = Nexus.Service.Benchmarks.BenchmarkRunner.ParseRamBytes(_sensors.GetMemoryTotalFormatted());
            return HardwareHash.Compute(cpu, gpu, mobo, ramBytes);
        }
        catch
        {
            return 0;
        }
    }

    private bool IsTrackingEnabled()
    {
        try { return _config.Load().Fps?.TrackingEnabled ?? true; }
        catch { return true; }
    }

    private sealed class TrackedSession
    {
        public Guid Id { get; } = Guid.NewGuid();
        public required int Pid { get; init; }
        public required string GameKey { get; init; }
        public required string GameName { get; init; }
        public required string Store { get; init; }
        public required long StartedUtcMs { get; init; }
        public string? MonitorDevice { get; init; }
        public int DispW { get; init; }
        public int DispH { get; init; }
        public int RefreshHz { get; init; }
        public int WinW { get; init; }
        public int WinH { get; init; }
        public ulong HardwareHash { get; init; }
        // Accrues only while the game is the foreground window.
        public long FocusedMs;
        public long LastTickMs;
        public bool WasFocused = true;
        public int ValidSec;
        // Focused seconds with no fresh fps reading, or one out of range.
        public int NoReadingSec;
        public int OutOfRangeSec;
        // Sum of once-per-second sampled fps values, not a present count -
        // see FpsSessionRecord.Frames.
        public long Frames;
        public uint[] Hist { get; } = new uint[FpsHistogram.BucketCount];
        public uint[] ExactCounts { get; } = new uint[ExactFpsCounts.MaxFps + 1];
        public int MinFps = int.MaxValue;
        public int MaxFps;
    }
}

/// <summary>Deterministic 64-bit hash of a rig's stable identity fields
/// (cpu, primary gpu, motherboard, ram capacity), not a benchmark score.
/// Plain FNV-1a: fast and stable across runs and platforms.</summary>
public static class HardwareHash
{
    public static ulong Compute(string cpu, string gpu, string motherboard, long ramBytes)
    {
        var text = $"{cpu}|{gpu}|{motherboard}|{ramBytes}";
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offset;
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            hash ^= b;
            hash *= prime;
        }
        return hash;
    }
}
