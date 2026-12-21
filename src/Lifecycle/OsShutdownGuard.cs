using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nexus.Service.Serialization;

namespace Nexus.Service.Lifecycle;

/// <summary>Written by the service when the SCM tells it the OS is shutting down.</summary>
public sealed class OsShutdownRecord
{
    [JsonPropertyName("utcTicks")] public long UtcTicks { get; set; }
    [JsonPropertyName("uptimeMs")] public long UptimeMs { get; set; }
}

/// <summary>
/// Whether the OS is shutting down, for the one decision that must never be made then: launching
/// the OTA installer. The installer replaces files and writes registry keys and shortcuts; late in
/// a shutdown the volume and the registry go read-only ("media is write protected") and an install
/// that started earlier fails after copying everything.
///
/// A service can be started again while the machine is still going down, so its own in-process flag
/// (<see cref="HostShutdown.IsOsShutdown"/>) is not enough: the new process has not seen the
/// control. The preshutdown/shutdown handler therefore also leaves a small record; a start that
/// finds a recent record from the same boot is inside that shutdown.
/// </summary>
public static class OsShutdownGuard
{
    public const string FileName = "os-shutdown.json";

    /// <summary>How long after a shutdown signal a start still counts as part of it. It bounds how long a stale record can defer an update.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    // Wall-clock elapsed and uptime elapsed agree within this when both timestamps are from one boot.
    private const double SameBootSkewMs = 15_000;

    /// <summary>True when <paramref name="record"/> was written within <paramref name="window"/> by the boot that is now running.</summary>
    public static bool IsInsideShutdown(OsShutdownRecord? record, DateTime nowUtc, long uptimeMs, TimeSpan window)
    {
        // A corrupt record must fail open (no deferral), not throw out of the caller.
        if (record is null || record.UtcTicks < DateTime.MinValue.Ticks || record.UtcTicks > DateTime.MaxValue.Ticks)
        {
            return false;
        }
        var wallMs = (nowUtc - new DateTime(record.UtcTicks, DateTimeKind.Utc)).TotalMilliseconds;
        var uptimeDeltaMs = uptimeMs - record.UptimeMs;
        if (wallMs < 0 || wallMs > window.TotalMilliseconds || uptimeDeltaMs < 0)
        {
            return false;
        }
        return Math.Abs(wallMs - uptimeDeltaMs) <= SameBootSkewMs;
    }

    /// <summary>Called from the SCM control handler on preshutdown or shutdown. Never throws.</summary>
    public static void Record(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var record = new OsShutdownRecord { UtcTicks = DateTime.UtcNow.Ticks, UptimeMs = Environment.TickCount64 };
            File.WriteAllBytes(Path.Combine(directory, FileName),
                JsonSerializer.SerializeToUtf8Bytes(record, AppJsonContext.Default.OsShutdownRecord));
        }
        catch
        {
            // Best effort inside a control handler; the in-process flag and the session check remain.
        }
    }

    /// <summary>Removes the record when a Linux shutdown is cancelled. Never throws.</summary>
    public static void Clear(string directory)
    {
        try { File.Delete(Path.Combine(directory, FileName)); }
        catch { }
    }

    public static OsShutdownRecord? Read(string directory)
    {
        try
        {
            var path = Path.Combine(directory, FileName);
            return File.Exists(path)
                ? JsonSerializer.Deserialize(File.ReadAllBytes(path), AppJsonContext.Default.OsShutdownRecord)
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// True when an installer must not be launched now, with the reason for the log. Three signals,
    /// any one enough: this process received the shutdown control; a record from this boot says it
    /// did within the window (covers a service started mid-shutdown); the session reports shutting down.
    /// </summary>
    public static bool IsShuttingDown(string directory, out string reason)
    {
        if (HostShutdown.IsOsShutdown)
        {
            reason = "this service received the OS shutdown control";
            return true;
        }
        if (IsInsideShutdown(Read(directory), DateTime.UtcNow, Environment.TickCount64, Window))
        {
            reason = "an OS shutdown signal was recorded earlier in this boot";
            return true;
        }
#if WINDOWS
        if (SessionIsShuttingDown())
        {
            reason = "the session reports it is shutting down";
            return true;
        }
#endif
        reason = "";
        return false;
    }

#if WINDOWS
    private const int SM_SHUTTINGDOWN = 0x2000;

    /// <summary>Whether the calling process's own session is shutting down.</summary>
    internal static bool SessionIsShuttingDown() => GetSystemMetrics(SM_SHUTTINGDOWN) != 0;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
#endif
}
