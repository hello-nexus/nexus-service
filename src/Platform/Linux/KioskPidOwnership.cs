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
        /// <summary>No kiosk is known yet; the caller asks again on its next signal.</summary>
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

    /// <summary>The wire form of a verdict in the script's Claim reply.</summary>
    internal static string Wire(Verdict verdict) => verdict switch
    {
        Verdict.Ours => "1",
        Verdict.Unknown => "2",
        _ => "0",
    };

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
}
