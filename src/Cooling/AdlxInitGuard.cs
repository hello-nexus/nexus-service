using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Nexus.Service.Cooling;

/// <summary>Diagnostic snapshot of an active ADLX crash-guard latch, including the operation in flight on the crashed run.</summary>
public sealed record AdlxCrashGuardInfo(
    string Latch,
    int Strikes,
    string? DriverKey,
    string? Boot,
    string? LastOperation,
    bool? LhmGpuPollInFlight = null,
    DateTime? LastOperationUtc = null,
    long? LastOperationAgeMs = null);

/// <summary>
/// Marks every ADLX call on disk: amdadlx64.dll can abort the process inside ADLXInitialize or a later call, so a
/// start that finds the mark keeps ADLX off instead of dying on every restart. The first death latches one boot, a second
/// under the same driver key latches until the key changes, and a clean stop of a run that had ADLX enabled clears a first strike.
/// </summary>
internal static class AdlxInitGuard
{
    private const string MarkFile = "adlx-init-crashguard";
    private const string LatchFile = "adlx-init-latched";

    internal enum Latch { None, ThisBoot, UntilDriverUpdate }

    private readonly record struct State(
        string Key,
        int Strikes,
        string Boot,
        string Operation,
        bool? LhmGpuPollInFlight = null,
        long? TimestampUtcMs = null);

    private static volatile AdlxCrashGuardInfo? _lastDiagnostics;

    /// <summary>Non-null when ADLX was latched off on this run; exposes the crashed call breadcrumb for diagnostics and support bundles.</summary>
    public static AdlxCrashGuardInfo? CurrentDiagnostics() => _lastDiagnostics;

    internal static string LatchName(Latch latch) => latch switch
    {
        Latch.ThisBoot => "this-boot",
        Latch.UntilDriverUpdate => "until-driver-update",
        _ => "none",
    };

    /// <summary>
    /// Driver key: the ADLX file version plus the highest AMD DXGI user-mode driver version (the highest, so a ghost or disabled adapter does not
    /// move it), so a driver update changes it even when the ADLX build does not. Null when either part is unavailable, which limits latching to the current boot.
    /// </summary>
    internal static string? BuildKey(string? fileVersion, IEnumerable<long> umdVersions)
    {
        var umd = umdVersions.Where(v => v != 0).DefaultIfEmpty(0).Max();
        if (string.IsNullOrWhiteSpace(fileVersion) || umd == 0) return null;
        return $"{fileVersion}#{umd}";
    }

    /// <summary>
    /// Two strikes. A run that died inside ADLX (its mark is still on disk) is a first strike: ADLX stays off for that
    /// boot only, since power loss or another crash can look the same. A second death under the same driver key keeps ADLX off until
    /// the key changes. A null <paramref name="key"/> never starts a persistent latch, never overwrites a keyed record, and never lifts a persistent one.
    /// </summary>
    public static Latch Latched(string dir, string? key, string boot)
    {
        var mark = Path.Combine(dir, MarkFile);
        var latch = Path.Combine(dir, LatchFile);
        // A death this boot keeps ADLX off this boot even when it is not recorded (unreadable key beside a keyed record) or the record write fails.
        var diedThisBoot = false;
        State? deadState = null;
        State? state = null;
        try
        {
            state = Read(latch, key);
            if (File.Exists(mark))
            {
                var dead = EnrichFromBreadcrumb(ReadMark(File.ReadAllText(mark), key), AdlxBreadcrumb.TryRead(dir));
                deadState = dead;
                diedThisBoot = dead is { } m && m.Boot == boot;
                if (dead is { } d && (d.Key.Length > 0 || state is null || state.Value.Key.Length == 0))
                {
                    // Strike one latches the rest of its boot, so a same-boot record is this death read again after a failed mark delete.
                    var strikes = d.Key.Length > 0 && state is { } s && s.Key == d.Key ? (s.Boot == d.Boot ? s.Strikes : s.Strikes + 1) : 1;
                    state = new State(d.Key, strikes, d.Boot, d.Operation, d.LhmGpuPollInFlight, d.TimestampUtcMs);
                    WriteAtomic(latch, FormatLatchLine(state.Value));
                }
                // Only after the latch is on disk, so a failed write leaves the mark for the next start.
                try { File.Delete(mark); }
                catch (Exception) { }
            }
            var result = Decide(state, key, boot, latch);
            var effective = result == Latch.None && diedThisBoot ? Latch.ThisBoot : result;
            var diagState = result == Latch.None && diedThisBoot ? deadState : (state ?? deadState);
            RecordDiagnostics(effective, diagState);
            return effective;
        }
        catch (Exception)
        {
            var effective = diedThisBoot ? Latch.ThisBoot : Latch.None;
            RecordDiagnostics(effective, deadState ?? state);
            return effective;
        }
    }

    private static State? EnrichFromBreadcrumb(State? dead, AdlxBreadcrumbSnapshot? crumb)
    {
        if (dead is not { } d || crumb is not { } c || !c.Active)
        {
            return dead;
        }
        var expectedBootHash = AdlxBreadcrumb.ComputeBootHash(d.Boot);
        if (c.BootHash != 0 && expectedBootHash != 0 && c.BootHash != expectedBootHash)
        {
            return dead;
        }
        var op = !string.IsNullOrEmpty(c.Operation) ? c.Operation : d.Operation;
        long? ts = c.TimestampUtcMs > 0 ? c.TimestampUtcMs : null;
        return new State(d.Key, d.Strikes, d.Boot, op, c.LhmGpuPollInFlight, ts);
    }

    private static string FormatLatchLine(State s)
    {
        if (s.LhmGpuPollInFlight is not null || s.TimestampUtcMs is not null)
        {
            var poll = s.LhmGpuPollInFlight switch { true => "1", false => "0", null => "" };
            var ts = s.TimestampUtcMs is long t ? t.ToString(CultureInfo.InvariantCulture) : "";
            return $"{s.Key}\t{s.Strikes}\t{s.Boot}\t{s.Operation}\t{poll}\t{ts}";
        }
        return s.Operation.Length > 0
            ? $"{s.Key}\t{s.Strikes}\t{s.Boot}\t{s.Operation}"
            : $"{s.Key}\t{s.Strikes}\t{s.Boot}";
    }

    private static void RecordDiagnostics(Latch latch, State? state)
    {
        if (latch == Latch.None)
        {
            _lastDiagnostics = null;
            return;
        }
        DateTime? lastOpUtc = null;
        long? ageMs = null;
        if (state?.TimestampUtcMs is long ts && ts > 0)
        {
            lastOpUtc = DateTimeOffset.FromUnixTimeMilliseconds(ts).UtcDateTime;
            ageMs = Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ts);
        }
        _lastDiagnostics = new AdlxCrashGuardInfo(
            LatchName(latch),
            state?.Strikes ?? 1,
            string.IsNullOrEmpty(state?.Key) ? null : state.Value.Key,
            string.IsNullOrEmpty(state?.Boot) ? null : state.Value.Boot,
            string.IsNullOrEmpty(state?.Operation) ? null : state.Value.Operation,
            state?.LhmGpuPollInFlight,
            lastOpUtc,
            ageMs);
    }

    private static Latch Decide(State? state, string? key, string boot, string latch)
    {
        if (state is not { } cur) return Clear(latch);
        if (key is null)
        {
            if (cur.Key.Length > 0 && cur.Strikes >= 2) return Latch.UntilDriverUpdate;
            return cur.Boot == boot ? Latch.ThisBoot : Latch.None;
        }
        if (cur.Key.Length > 0 && cur.Key != key) return Clear(latch);
        if (cur.Strikes >= 2) return Latch.UntilDriverUpdate;
        return cur.Boot == boot ? Latch.ThisBoot : Latch.None;
    }

    // Temp file then move, so a process death mid-write never leaves a torn latch.
    private static void WriteAtomic(string path, string text)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }

    private static Latch Clear(string latch)
    {
        File.Delete(latch);
        return Latch.None;
    }

    // Files from before the two-strike format hold "<fileVersion>@<boot>". One whose version still matches is the first strike, recorded on that earlier boot; otherwise the driver moved on.
    private static State? Legacy(string text, string? key)
    {
        var at = text.LastIndexOf('@');
        if (at < 0) return null;
        var version = text[..at];
        if (key is null) return new State("", 1, text[(at + 1)..], "");
        return key.Split('#')[0] == version ? new State(key, 1, text[(at + 1)..], "") : null;
    }

    private static State? Read(string latch, string? key)
    {
        if (!File.Exists(latch)) return null;
        var text = File.ReadAllText(latch).TrimEnd('\r', '\n');
        var parts = text.Split('\t');
        if (parts.Length is 3 or 4 or 6 && int.TryParse(parts[1], out var strikes))
        {
            var op = parts.Length >= 4 ? parts[3] : "";
            bool? lhmInFlight = parts.Length == 6
                ? parts[4] switch { "1" => true, "0" => false, _ => null }
                : null;
            long? ts = parts.Length == 6 && long.TryParse(parts[5], CultureInfo.InvariantCulture, out var parsedTs)
                ? parsedTs
                : null;
            return new State(parts[0], strikes, parts[2], op, lhmInFlight, ts);
        }
        return Legacy(text, key);
    }

    private static State? ReadMark(string text, string? key)
    {
        text = text.TrimEnd();
        var parts = text.Split('\t');
        if (parts.Length is 2 or 3)
        {
            return new State(parts[0], 1, parts[1], parts.Length == 3 ? parts[2] : "");
        }
        return Legacy(text, key);
    }

    private static volatile bool _stopped;

    /// <summary>Service stop: a stop that lands inside ADLX init, or a retry during teardown, must not read as ADLX killing the process.</summary>
    public static void Stop(string dir)
    {
        _stopped = true;
        AdlxBreadcrumb.ExitScope();
        Disarm(dir);
    }

    /// <summary>
    /// Called once teardown finished, fan handback included: a run that had ADLX enabled and stopped cleanly proves a first strike
    /// was not ADLX. A run latched off this boot never enabled it, and a run under an unreadable key never clears a keyed record.
    /// </summary>
    public static void ClearFirstStrike(string dir)
    {
        if (!_enabled || _releaseSkipped) return;
        try
        {
            var latch = Path.Combine(dir, LatchFile);
            if (Read(latch, _scopeKey) is { Strikes: < 2 } s && (s.Key.Length == 0 || s.Key == _scopeKey)) File.Delete(latch);
        }
        catch (Exception) { }
    }

    private static bool _enabled;

    private static volatile bool _releaseSkipped;

    /// <summary>A fan handback skipped because ADLX was busy: the run never proved the handback safe, so its first strike stays.</summary>
    public static void NoteSkippedRelease() => _releaseSkipped = true;

    private static string? _dirReady;

    public static void Arm(string dir, string? key, string boot, string? operation = null)
    {
        if (_stopped) return;
        try
        {
            // Armed per ADLX call, so the directory is created once, not on every write.
            if (_dirReady != dir)
            {
                Directory.CreateDirectory(dir);
                _dirReady = dir;
            }
            // A torn mark reads as no strike, the right answer for a power loss, so it skips the temp-file write.
            var content = string.IsNullOrEmpty(operation) ? $"{key}\t{boot}" : $"{key}\t{boot}\t{operation}";
            File.WriteAllText(Path.Combine(dir, MarkFile), content);
        }
        catch (Exception)
        {
            _dirReady = null;
        }
    }

    public static void Disarm(string dir)
    {
        try { File.Delete(Path.Combine(dir, MarkFile)); }
        catch (Exception) { }
    }

    private static string? _scopeDir;
    private static string? _scopeKey;
    private static string _scopeBoot = "";
    private static int _scopeDepth;

    private static Latch? _latchedOnce;

    /// <summary>
    /// <see cref="Latched"/> once per process. A later call would find the live mark of a running scope and
    /// turn it into a latch, so rediscovery reuses the first answer.
    /// </summary>
    public static Latch LatchedOnce(string dir, string? key, string boot) => _latchedOnce ??= Latched(dir, key, boot);

    /// <summary>Callers hold <c>AdlxGpuFans.Sync</c>, like every <see cref="Scope"/>.</summary>
    public static void Configure(string dir, string? key, string boot)
    {
        _scopeDir = dir;
        _scopeKey = key ?? "";
        _scopeBoot = boot;
        _enabled = true;
        AdlxBreadcrumb.Configure(dir, boot);
    }

    /// <summary>Records the ADLX operation currently in flight inside an active <see cref="Scope"/>. Caller holds <c>AdlxGpuFans.Sync</c>.</summary>
    public static void Mark(string operation)
    {
        if (_scopeDir is null || _scopeKey is null || _scopeDepth <= 0) return;
        AdlxBreadcrumb.WriteOp(operation);
        Arm(_scopeDir, _scopeKey, _scopeBoot, operation);
    }

    /// <summary>
    /// Marks every ADLX call after init the way init is marked: a C++ exception escaping amdadlx64.dll aborts
    /// the process, so the next start finds the mark and keeps ADLX off. Every caller holds <c>AdlxGpuFans.Sync</c>, which
    /// guards the depth counter and the configuration; nested scopes keep the outer mark until the outermost one ends.
    /// </summary>
    public static MarkScope Scope(string? operation = null) => new(operation);

    public readonly struct MarkScope : IDisposable
    {
        public MarkScope(string? operation)
        {
            if (_scopeDir is null || _scopeKey is null) return;
            AdlxBreadcrumb.EnterScope(operation);
            if (_scopeDepth++ == 0 || !string.IsNullOrEmpty(operation))
            {
                Arm(_scopeDir, _scopeKey, _scopeBoot, operation);
            }
        }

        public void Dispose()
        {
            if (_scopeDir is null || _scopeKey is null) return;
            if (--_scopeDepth == 0)
            {
                AdlxBreadcrumb.ExitScope();
                Disarm(_scopeDir);
            }
        }
    }

    /// <summary>Test seam: a simulated death leaves static state behind, which a real death resets with the process.</summary>
    internal static void ResetScopes()
    {
        _scopeDepth = 0;
        _scopeDir = null;
        _scopeKey = null;
        _scopeBoot = "";
        _enabled = false;
        _releaseSkipped = false;
        _stopped = false;
        _latchedOnce = null;
        _dirReady = null;
        _lastDiagnostics = null;
        AdlxBreadcrumb.Reset();
    }
}
