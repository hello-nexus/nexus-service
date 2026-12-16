using System;
using System.IO;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.Battery;

/// <summary>
/// The battery readers' own log, <c>peripheral-battery.log</c> in the logs directory, so a support bundle carries
/// what each reader matched, read, rejected and backed off from. Lines name a device by its model and slot, never
/// by serial or path. One file, truncated to its newest half at a size cap.
/// </summary>
public sealed class PeripheralBatteryLog
{
    public const string FileName = "peripheral-battery.log";
    public const long MaxFileBytes = 2 * 1024 * 1024;

    private readonly Func<string> _directory;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _lock = new();

    public PeripheralBatteryLog()
        : this(() => ServiceLog.LogsDirectory, () => DateTimeOffset.UtcNow)
    {
    }

    internal PeripheralBatteryLog(Func<string> directory, Func<DateTimeOffset> now)
    {
        _directory = directory;
        _now = now;
    }

    public void Write(string source, string message)
    {
        var line = $"{_now().UtcDateTime:yyyy-MM-dd HH:mm:ss}Z [{source}] {message}";
        lock (_lock)
        {
            try
            {
                var dir = _directory();
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, FileName);
                Trim(path);
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch (Exception)
            {
                // A log that cannot be written must never take a reader down.
            }
        }
    }

    private static void Trim(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length <= MaxFileBytes)
        {
            return;
        }
        var lines = File.ReadAllLines(path);
        var keep = lines.AsSpan(lines.Length / 2).ToArray();
        File.WriteAllLines(path, keep);
    }
}
