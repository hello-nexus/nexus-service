using System;
using System.Globalization;
using System.IO;

namespace Nexus.Service.Platform.Linux;

/// <summary>
/// Decides whether a window belongs to the kiosk Nexus spawned, by process ancestry.
/// A Flatpak browser reports its Flatpak app id for every window, so the class cannot
/// tell the kiosk from the user's own windows; the window's client pid can, because the
/// sandboxed browser stays a descendant of the process the service started.
/// </summary>
internal static class KioskPidOwnership
{
    internal enum Verdict
    {
        /// <summary>The pid is not part of the kiosk; its window must never be moved.</summary>
        NotOurs,
        /// <summary>The pid is the kiosk process or one of its descendants.</summary>
        Ours,
        /// <summary>No kiosk is running, so nothing can be claimed.</summary>
        Unknown,
    }

    // Bounds the walk on a malformed or cyclic parent chain; real chains are far shorter.
    private const int MaxDepth = 64;

    internal static Verdict Decide(int pid, int? kioskPid, Func<int, int?> parentOf)
    {
        if (pid <= 1)
            return Verdict.NotOurs;
        if (kioskPid is not { } root || root <= 1)
            return Verdict.Unknown;
        var current = pid;
        for (var depth = 0; depth < MaxDepth; depth++)
        {
            if (current == root)
                return Verdict.Ours;
            if (parentOf(current) is not { } parent || parent <= 1 || parent == current)
                return Verdict.NotOurs;
            current = parent;
        }
        return Verdict.NotOurs;
    }

    /// <summary>The wire form of a verdict in the script's Claim reply: only an owned window is "1".</summary>
    internal static string Wire(Verdict verdict) => verdict == Verdict.Ours ? "1" : "0";

    /// <summary>Parent pid from a <c>/proc/&lt;pid&gt;/stat</c> line. The command name is parenthesised and may itself hold spaces and parentheses, so fields are read after the last one.</summary>
    internal static int? ParseParentPid(string stat)
    {
        var close = stat.LastIndexOf(')');
        if (close < 0 || close + 2 >= stat.Length)
            return null;
        var fields = stat[(close + 2)..].Split(' ', 3);
        return fields.Length >= 2 && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ppid)
            ? ppid
            : null;
    }

    internal static int? ReadParentPid(int pid)
    {
        try
        {
            return ParseParentPid(File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/stat"));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Splits the script's "pid|window id" claim text; null when it is not that shape.</summary>
    internal static (int Pid, string WindowId)? ParseClaim(string text)
    {
        var bar = text.IndexOf('|');
        if (bar <= 0 || bar == text.Length - 1 || text.Length - bar > 80)
            return null;
        return int.TryParse(text.AsSpan(0, bar), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
            ? (pid, text[(bar + 1)..])
            : null;
    }
}

/// <summary>
/// Lets one window per kiosk spawn be placed. The kiosk's page opens further browser
/// windows (links with a new-tab target, a default browser started by xdg-open), and moving
/// those onto the Y70 would cover the panel. The kiosk's own app window is created at launch,
/// before any page interaction, so the first window of a spawn to be claimed by ancestry, or to
/// match by class (<see cref="Adopt"/>), holds the latch. It is never handed on, not even when
/// that window closes. Only ancestry-placed windows are affected: one recreated in the same
/// process stays unplaced, which is better than covering the panel. A class-matched window is
/// always placed, latch or not. <see cref="Begin"/> on each spawn starts over, so a reused pid cannot
/// inherit a previous kiosk's state. Limitation: a window that maps before the app window and is
/// not class-matched would take the latch.
/// </summary>
internal sealed class KioskWindowLatch
{
    private readonly object _lock = new();
    private int _kioskPid;
    private bool _taken;
    private string? _window;

    /// <summary>Starts over for a freshly spawned kiosk process.</summary>
    internal void Begin(int kioskPid)
    {
        lock (_lock)
        {
            _kioskPid = kioskPid;
            _taken = false;
            _window = null;
        }
    }

    /// <summary>Ours only when the pid descends from the current spawn and this window holds the latch (or the latch is free).</summary>
    internal KioskPidOwnership.Verdict Claim(string windowId, int pid, int? kioskPid, Func<int, int?> parentOf)
    {
        var verdict = KioskPidOwnership.Decide(pid, kioskPid, parentOf);
        if (verdict != KioskPidOwnership.Verdict.Ours || kioskPid is not { } root)
            return KioskPidOwnership.Verdict.NotOurs;
        lock (_lock)
        {
            if (_kioskPid != root)
                return KioskPidOwnership.Verdict.NotOurs;
            if (!_taken)
            {
                _taken = true;
                _window = windowId;
            }
            return _window == windowId ? KioskPidOwnership.Verdict.Ours : KioskPidOwnership.Verdict.NotOurs;
        }
    }

    /// <summary>A class-matched window of the current spawn takes the latch if it is free, so a later descendant cannot. A latch held by another window is never replaced.</summary>
    internal void Adopt(string windowId, int pid, int? kioskPid, Func<int, int?> parentOf)
    {
        if (KioskPidOwnership.Decide(pid, kioskPid, parentOf) != KioskPidOwnership.Verdict.Ours || kioskPid is not { } root)
            return;
        lock (_lock)
        {
            if (_kioskPid != root || (_taken && _window != windowId))
                return;
            _taken = true;
            _window = windowId;
        }
    }
}
