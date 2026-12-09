using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Peripherals.Tryx.Panorama;

/// <summary>
/// Whether the signed-in Windows user's own short time pattern is 12 hour. The service runs
/// as LocalSystem under invariant globalization, so neither CurrentCulture nor HKCU is the
/// user's; the pattern is read from the console user's hive through ConsoleUserSid. The read
/// runs off the caller's thread and the last answer is served meanwhile, so the heartbeat
/// never waits on the registry. Non-Windows, no console user or an unreadable value is 24 hour.
/// </summary>
internal static class TryxUserClockFormat
{
    private const long RefreshMs = 60_000;

    private static long _readAtMs = long.MinValue / 2;
    private static int _refreshing;
    /// <summary>One field so a reader never sees a mixed read: null unread, else the hour cycle.</summary>
    private static volatile StrongBox<bool?> _state = new(null);

    /// <summary>Starts the first read so the first overlay frame is already correct.</summary>
    public static void Warm() => SystemUses12Hour();

    public static bool SystemUses12Hour()
    {
        var now = Environment.TickCount64;
        if (now - Volatile.Read(ref _readAtMs) >= RefreshMs
            && Interlocked.CompareExchange(ref _refreshing, 1, 0) == 0)
        {
            Task.Run(Refresh);
        }
        return _state.Value == true;
    }

    /// <summary>As <see cref="SystemUses12Hour"/>, but null until a pattern has been read, and whenever none can be.</summary>
    public static bool? SystemUses12HourOrNull()
    {
        SystemUses12Hour();
        return _state.Value;
    }

    /// <summary>Null without a pattern, else whether it is 12 hour.</summary>
    internal static bool? Uses12HourOrNull(string? shortTimePattern) =>
        shortTimePattern is null ? null : ParseUses12Hour(shortTimePattern);

    private static void Refresh()
    {
        try
        {
            _state = new StrongBox<bool?>(Uses12HourOrNull(TryReadShortTime()));
        }
        catch
        {
            _state = new StrongBox<bool?>(null);
        }
        finally
        {
            Volatile.Write(ref _readAtMs, Environment.TickCount64);
            Volatile.Write(ref _refreshing, 0);
        }
    }

    /// <summary>Maps a Windows sShortTime pattern: an AM/PM marker or a lowercase hour field is
    /// 12 hour, an uppercase hour field is 24 hour, anything else is 24 hour.</summary>
    internal static bool ParseUses12Hour(string? shortTimePattern)
    {
        if (string.IsNullOrEmpty(shortTimePattern))
        {
            return false;
        }
        shortTimePattern = StripQuotedLiterals(shortTimePattern);
        if (shortTimePattern.Contains('t'))
        {
            return true;
        }
        if (shortTimePattern.Contains('H'))
        {
            return false;
        }
        return shortTimePattern.Contains('h');
    }

    // Single-quoted segments are literal text (for example 'h' as a unit suffix), never fields.
    private static string StripQuotedLiterals(string pattern)
    {
        var sb = new System.Text.StringBuilder(pattern.Length);
        var quoted = false;
        foreach (var c in pattern)
        {
            if (c == '\'')
            {
                quoted = !quoted;
            }
            else if (!quoted)
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private static string? TryReadShortTime()
    {
#if WINDOWS
        const string International = @"Control Panel\International";
        var sid = Nexus.Service.Lifecycle.ConsoleUserSid.Resolve(International, quietIfHiveMissing: true);
        if (sid is null)
        {
            return null;
        }
        using var key = Microsoft.Win32.Registry.Users.OpenSubKey($@"{sid}\{International}");
        return key?.GetValue("sShortTime") as string;
#else
        return null;
#endif
    }
}
