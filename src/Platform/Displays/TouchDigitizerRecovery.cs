using System;
using System.Collections.Generic;
using System.IO;
using Nexus.Service.Models.Displays;
using Nexus.Service.Peripherals.Hid;

namespace Nexus.Service.Platform.Displays;

public enum DigitizerHealth
{
    /// <summary>Cannot judge (query error, no panel, no HID collection, ambiguous panel). Never acted on.</summary>
    Unknown,
    /// <summary>Windows exposes a touch pointer device for the panel, or the guard has its own repair to run.</summary>
    Healthy,
    /// <summary>HID touch collection present, pointer query succeeded and lists no touch device for it.</summary>
    Absent,
}

public enum TouchRecoveryStep
{
    Idle,
    FirstObserved,
    Waiting,
    Restart,
    Recovered,
    GaveUp,
}

/// <summary>
/// Pure gate: decides whether a snapshot shows a catalog panel whose HID
/// touch collection exists while Windows has no pointer device for it.
/// Anything short of that is Unknown or Healthy, so a working system can
/// never reach the restart.
/// </summary>
public static class TouchDigitizerRecoveryGate
{
    internal const int TouchPageUsagePage = 0x0D;
    internal const int TouchScreenUsage = 0x04;

    /// <summary>Allow-list of devnode problem codes a restart may act on: started cleanly, or CM_PROB_FAILED_START.</summary>
    private const int ProblemNone = 0;
    private const int ProblemFailedStart = 10;

    /// <summary>
    /// The decision outcome judged over everything except the panels the catalog marks
    /// IgnoredByRecovery, so a healthy one cannot mask a missing Y70 digitizer. The given
    /// outcome is kept when the snapshot carries no such display or digitizer.
    /// </summary>
    private static TouchMappingOutcome OutcomeWithoutIgnoredPanels(TouchMapSnapshot snapshot, TouchMappingOutcome outcome)
    {
        var scoped = new TouchMapSnapshot
        {
            PointerQueryOk = snapshot.PointerQueryOk,
            TouchInputEnabled = snapshot.TouchInputEnabled,
            UnnamedTouchPointers = snapshot.UnnamedTouchPointers,
        };
        var dropped = false;
        var unconfirmed = false;
        foreach (var display in snapshot.Displays)
        {
            var entry = TouchPanelCatalog.MatchDisplay(display.MonitorInterfacePath, display.Width, display.Height);
            if (entry is { IgnoredByRecovery: true })
            {
                dropped = true;
                unconfirmed |= entry.DigitizerUnconfirmed;
                continue;
            }
            scoped.Displays.Add(display);
        }
        foreach (var digitizer in snapshot.Digitizers)
        {
            if (TouchPanelCatalog.IsIgnoredByRecovery(digitizer.InterfacePath)
                || (unconfirmed && !TouchPanelCatalog.IsKnownDigitizer(digitizer.InterfacePath)))
            {
                dropped = true;
                continue;
            }
            scoped.Digitizers.Add(digitizer);
        }
        return dropped ? TouchMappingDecision.Decide(scoped).Outcome : outcome;
    }

    public static (DigitizerHealth Health, string? HidPath) Assess(
        TouchMapSnapshot snapshot,
        TouchMappingOutcome outcome,
        Func<int, int, IReadOnlyList<HidDeviceInfo>> findHid,
        Func<string, int?> readProblemCode)
    {
        outcome = OutcomeWithoutIgnoredPanels(snapshot, outcome);
        if (outcome is TouchMappingOutcome.AlreadyCorrect or TouchMappingOutcome.NeedsRepair)
            return (DigitizerHealth.Healthy, null);
        if (outcome != TouchMappingOutcome.NoDigitizer) return (DigitizerHealth.Unknown, null);
        if (!snapshot.PointerQueryOk || snapshot.UnnamedTouchPointers > 0) return (DigitizerHealth.Unknown, null);
        // Touch switched off by the user (or unreadable): never override it.
        if (!snapshot.TouchInputEnabled) return (DigitizerHealth.Unknown, null);

        TouchPanelCatalogEntry? y70 = null;
        foreach (var display in snapshot.Displays)
        {
            var entry = TouchPanelCatalog.MatchDisplay(display.MonitorInterfacePath, display.Width, display.Height);
            if (entry is null) continue;
            // A companion-scoped panel (VID/PID shared with the Y70) makes the
            // HID collection ambiguous: leave every such box alone.
            if (entry.IsCompanionScoped) return (DigitizerHealth.Unknown, null);
            // Only the Y70 digitizer has a vetted restart; any other catalog panel is left alone.
            if (entry.Family != "y70") continue;
            y70 = entry;
        }
        if (y70 is null) return (DigitizerHealth.Unknown, null);

        // Any pointer device carrying the Y70 VID/PID means Windows does have
        // one, even when Decide handed it to a companion-scoped panel.
        foreach (var digitizer in snapshot.Digitizers)
        {
            if (TouchPanelCatalog.MatchesDigitizer(y70, digitizer.InterfacePath)) return (DigitizerHealth.Unknown, null);
        }
        // A companion endpoint (an Edge's control interface) on the bus means
        // the VID/PID collection may belong to that panel, not the Y70.
        foreach (var id in TouchPanelCatalog.CompanionUsbIds())
        {
            if (findHid(id.VendorId, id.ProductId).Count > 0) return (DigitizerHealth.Unknown, null);
        }

        string? found = null;
        foreach (var id in y70.DigitizerIds)
        {
            foreach (var hid in findHid(id.VendorId, id.ProductId))
            {
                if (hid.VendorId != id.VendorId || hid.ProductId != id.ProductId) continue;
                if (hid.UsagePage != TouchPageUsagePage || hid.Usage != TouchScreenUsage || string.IsNullOrEmpty(hid.Path)) continue;
                // Two touch collections (two panels): ambiguous, never pick one.
                if (found is not null) return (DigitizerHealth.Unknown, null);
                found = hid.Path;
            }
        }
        if (found is null) return (DigitizerHealth.Unknown, null);

        var instanceId = InstanceIdFromInterfacePath(found);
        if (instanceId is null) return (DigitizerHealth.Unknown, null);
        var problem = readProblemCode(instanceId);
        if (problem is not (ProblemNone or ProblemFailedStart)) return (DigitizerHealth.Unknown, null);
        return (DigitizerHealth.Absent, found);
    }

    /// <summary>\\?\hid#vid_..&pid_..&col01#inst#{guid} to HID\VID_..&PID_..&COL01\INST; null when malformed.</summary>
    public static string? InstanceIdFromInterfacePath(string interfacePath)
    {
        const string prefix = @"\\?\";
        if (!interfacePath.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var parts = interfacePath[prefix.Length..].Split('#');
        if (parts.Length < 3 || parts[0].Length == 0 || parts[1].Length == 0 || parts[2].Length == 0) return null;
        return $@"{parts[0]}\{parts[1]}\{parts[2]}".ToUpperInvariant();
    }
}

/// <summary>
/// Pure state machine over successive health observations. At most one
/// restart per HID path per service run; any non-Absent observation resets
/// the pending window.
/// </summary>
public sealed class TouchRecoveryTracker
{
    private readonly TimeSpan _settle;
    private readonly TimeSpan _postRestartDelay;
    private readonly HashSet<string> _restarted = new(StringComparer.OrdinalIgnoreCase);
    private string? _hidPath;
    private DateTime? _hidFirstSeen;
    private DateTime? _firstAbsent;
    private int _absentCount;
    private DateTime? _restartAt;

    public TouchRecoveryTracker(TimeSpan settle, TimeSpan postRestartDelay)
    {
        _settle = settle;
        _postRestartDelay = postRestartDelay;
    }

    /// <summary>True while a follow-up check is worth scheduling (pending window or post-restart verify).</summary>
    public bool NeedsFollowUp => _restartAt is not null || (_firstAbsent is not null && _hidPath is not null && !_restarted.Contains(_hidPath));

    public void RestartFailed() => _restartAt = null;

    public TouchRecoveryStep Observe(DateTime nowUtc, DigitizerHealth health, string? hidPath, bool capBlocked)
    {
        if (health != DigitizerHealth.Absent || string.IsNullOrEmpty(hidPath))
        {
            var recovered = health == DigitizerHealth.Healthy && _restartAt is not null;
            _restartAt = null;
            _firstAbsent = null;
            _absentCount = 0;
            _hidFirstSeen = null;
            _hidPath = null;
            return recovered ? TouchRecoveryStep.Recovered : TouchRecoveryStep.Idle;
        }

        if (!string.Equals(_hidPath, hidPath, StringComparison.OrdinalIgnoreCase))
        {
            _hidPath = hidPath;
            _hidFirstSeen = nowUtc;
            _firstAbsent = null;
            _absentCount = 0;
        }
        _hidFirstSeen ??= nowUtc;

        if (_restarted.Contains(hidPath))
        {
            if (_restartAt is { } at && nowUtc - at >= _postRestartDelay)
            {
                _restartAt = null;
                return TouchRecoveryStep.GaveUp;
            }
            return TouchRecoveryStep.Idle;
        }

        var first = _firstAbsent is null;
        _firstAbsent ??= nowUtc;
        _absentCount++;
        if (first) return TouchRecoveryStep.FirstObserved;

        if (_absentCount >= 2
            && nowUtc - _firstAbsent.Value >= _settle
            && nowUtc - _hidFirstSeen.Value >= _settle
            && !capBlocked)
        {
            _restarted.Add(hidPath);
            _restartAt = nowUtc;
            return TouchRecoveryStep.Restart;
        }
        return TouchRecoveryStep.Waiting;
    }
}

/// <summary>Persists the last automatic restart so a service restart loop cannot repeat it.</summary>
public interface ITouchRecoveryStampStore
{
    DateTime? LastRestartUtc();
    /// <summary>False when the stamp could not be persisted; the caller must then not restart.</summary>
    bool Record(DateTime utc);
}

public sealed class FileTouchRecoveryStampStore : ITouchRecoveryStampStore
{
    private static string StampPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Nexus", "touch-digitizer-recovery");

    public DateTime? LastRestartUtc()
    {
        try
        {
            if (!File.Exists(StampPath)) return null;
            return long.TryParse(File.ReadAllText(StampPath).Trim(), out var ticks) && ticks > 0
                ? new DateTime(ticks, DateTimeKind.Utc)
                : null;
        }
        catch { return DateTime.UtcNow; }
    }

    public bool Record(DateTime utc)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StampPath)!);
            File.WriteAllText(StampPath, utc.Ticks.ToString());
            return true;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// Restarts the Y70 touch HID devnode when its HID collection exists but
/// Windows never exposed a pointer device (a boot-time race that only a
/// manual disable/enable cleared). Reuses the existing devnode restarter.
/// </summary>
public sealed class TouchDigitizerRecovery
{
    internal static readonly TimeSpan Settle = TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan PostRestartDelay = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan FollowUpInterval = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan PersistedCap = TimeSpan.FromHours(2);

    private readonly Func<int, int, IReadOnlyList<HidDeviceInfo>> _findHid;
    private readonly Func<string, int?> _readProblemCode;
    private readonly ITouchDigitizerDevnodeRestarter _restarter;
    private readonly ITouchRecoveryStampStore _stamps;
    private readonly Func<DateTime> _utcNow;
    private readonly TouchRecoveryTracker _tracker = new(Settle, PostRestartDelay);

    public TouchDigitizerRecovery(IHidEnumerator hid, ITouchDigitizerDevnodeRestarter restarter)
        : this(hid.Find, ReadProblemCode, restarter, new FileTouchRecoveryStampStore(), () => DateTime.UtcNow)
    {
    }

    internal TouchDigitizerRecovery(
        Func<int, int, IReadOnlyList<HidDeviceInfo>> findHid,
        Func<string, int?> readProblemCode,
        ITouchDigitizerDevnodeRestarter restarter,
        ITouchRecoveryStampStore stamps,
        Func<DateTime> utcNow)
    {
        _findHid = findHid;
        _readProblemCode = readProblemCode;
        _restarter = restarter;
        _stamps = stamps;
        _utcNow = utcNow;
    }

    private static int? ReadProblemCode(string instanceId)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { return Nexus.Service.Platform.Windows.WindowsDevnodes.ReadProblemCode(instanceId); }
        catch { return null; }
    }

    public void Reset() => _tracker.Observe(_utcNow(), DigitizerHealth.Unknown, null, capBlocked: true);

    /// <summary>Feeds one guard pass. Returns the delay for a bounded follow-up pass, or null when none is needed.</summary>
    public TimeSpan? Observe(TouchMapSnapshot snapshot, TouchMappingOutcome outcome)
    {
        var now = _utcNow();
        var (health, hidPath) = TouchDigitizerRecoveryGate.Assess(snapshot, outcome, _findHid, _readProblemCode);
        var last = _stamps.LastRestartUtc();
        var capBlocked = last is { } l && (l > now || now - l < PersistedCap);
        var step = _tracker.Observe(now, health, hidPath, capBlocked);
        switch (step)
        {
            case TouchRecoveryStep.FirstObserved:
                Log($"touch HID collection present but Windows has no pointer device for it; waiting {Settle.TotalSeconds:0}s to confirm");
                break;
            case TouchRecoveryStep.Restart:
                Log("digitizer absence confirmed; restarting the touch devnode once");
                if (!_stamps.Record(now))
                {
                    // No durable cap means no restart: fail closed.
                    _tracker.RestartFailed();
                    Log("could not persist the restart cap; not restarting");
                    break;
                }
                if (!_restarter.Restart(hidPath!))
                {
                    _tracker.RestartFailed();
                    Log("devnode restart could not be issued; not retrying");
                }
                break;
            case TouchRecoveryStep.Recovered:
                Log("digitizer recovered after devnode restart");
                break;
            case TouchRecoveryStep.GaveUp:
                Log("digitizer still absent after devnode restart; giving up until the next service run");
                break;
        }
        return _tracker.NeedsFollowUp ? FollowUpInterval : null;
    }

    private static void Log(string message) => ServiceLog.Info($"[touch-map] {message}");
}
