using System.IO;
using System.Runtime.InteropServices;

namespace Nexus.Service.Platform;

/// <summary>
/// Routes Console.Out and Console.Error through a TextWriter that also writes
/// to a rotating nexus-service.log file under per-platform LocalAppData. Captures
/// the existing 170+ Console.Error.WriteLine call sites without touching them, so
/// crash context survives off the user's machine without provider-by-provider
/// migration to ILogger&lt;T&gt;.
///
/// Each fresh log opens with a "Nexus &lt;version&gt;" header line.
///
/// Rotation: on every service start the previous run's nexus-service.log is
/// archived to nexus-service-&lt;timestamp&gt;.log and a fresh nexus-service.log is
/// begun, so each run has its own log instead of accumulating across restarts. Archives are
/// kept by age and total size (see <see cref="PruneRotated"/>). Best effort, not audit logging.
/// </summary>
public static class ServiceLog
{
    /// <summary>Rotated logs always kept regardless of age or size, so a crash loop of short runs cannot erase the run before it.</summary>
    public const int MinRotatedLogs = 3;

    public static readonly TimeSpan MaxRotatedAge = TimeSpan.FromDays(7);

    /// <summary>Most rotated logs kept; a crash loop of tiny runs stays under the byte cap but would otherwise leave a thousand files.</summary>
    public const int MaxRotatedFiles = 100;

    /// <summary>Cap on the rotated logs plus the current one.</summary>
    public const long MaxTotalLogBytes = 50L * 1024 * 1024;

    private static readonly object Lock = new();
    private static StreamWriter? _writer;
    private static string? _path;

    // The real console streams, captured before the tee is installed. Explicit
    // Info/Warn/Error writes go here directly (not through the tee) so the file
    // line carries the intended level instead of the tee's stream-derived one.
    private static TextWriter? _originalOut;
    private static TextWriter? _originalError;

    public static string? LogFilePath => _path;

    /// <summary>Lines kept for <see cref="RecentLines"/>.</summary>
    internal const int RecentLineCount = 30;

    // Ring of the last full lines written, oldest overwritten; guarded by Lock.
    private static readonly string?[] s_recent = new string?[RecentLineCount];
    private static int s_recentNext;

    /// <summary>
    /// Directory holding nexus-service.log (and nexus-overlay.log on Windows). Resolves
    /// even before <see cref="Initialize"/> runs, so the open-logs endpoint works
    /// regardless of init order.
    /// </summary>
    public static string LogsDirectory =>
        _path is not null ? Path.GetDirectoryName(_path)! : ResolveLogsDir();

    /// <summary>
    /// Per-user fallback for user-session writers (helper, tray) whose %ProgramData% log file is
    /// not writable for them. Resolved against the calling user's LocalAppData.
    /// </summary>
    internal static string UserFallbackLogsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nexus", "logs");

    // File names whose shared-dir write failed this process: later lines go straight to the fallback.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> s_userLogPrimaryFailed = new();

    /// <summary>Appends to a user-session log under the shared logs dir, falling back to the per-user dir when that is not writable.</summary>
    internal static void AppendUserSessionLog(string fileName, byte[] bytes)
    {
        if (!s_userLogPrimaryFailed.ContainsKey(fileName))
        {
            try
            {
                var dir = LogsDirectory;
                Directory.CreateDirectory(dir);
                using var fs = new FileStream(Path.Combine(dir, fileName), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                fs.Write(bytes, 0, bytes.Length);
                return;
            }
            catch { s_userLogPrimaryFailed[fileName] = true; }
        }
        var fallback = UserFallbackLogsDirectory;
        Directory.CreateDirectory(fallback);
        using var ffs = new FileStream(Path.Combine(fallback, fileName), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        ffs.Write(bytes, 0, bytes.Length);
    }

    public static void Initialize()
    {
        // Re-entry would tee the tee: each call captures the current Console.Out
        // as its primary, so N calls cost N locked file writes per console write.
        if (_writer is not null)
            return;

        try
        {
            var dir = ResolveLogsDir();
            Directory.CreateDirectory(dir);
            _path = Path.Combine(dir, "nexus-service.log");
            RotatePreviousRun(_path);
            _writer = new StreamWriter(new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                AutoFlush = true,
            };
            // First line of every fresh log records the build, so a shipped log
            // is self-identifying without cross-referencing the install.
            _writer.WriteLine($"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} INF Nexus {BuildInfo.Version}");

            _originalOut = Console.Out;
            _originalError = Console.Error;
            Console.SetOut(new TeeTextWriter(Console.Out, isError: false));
            Console.SetError(new TeeTextWriter(Console.Error, isError: true));
            Console.Out.WriteLine($"[service-log] writing to {_path}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[service-log] init failed: {ex.Message}");
        }
    }

    /// <summary>Uninstalls the Console tee and closes the log, so a test exercising Initialize does not leave it installed for the rest of the process.</summary>
    internal static void ResetForTests()
    {
        StreamWriter? doomed;
        lock (Lock)
        {
            if (_originalOut is not null) Console.SetOut(_originalOut);
            if (_originalError is not null) Console.SetError(_originalError);
            // Clear the field under the lock before disposing: a tee still held
            // by another thread resolves the writer through this field on every
            // write, so nulling it first closes the use-after-dispose window.
            doomed = _writer;
            _writer = null;
            _originalOut = null;
            _originalError = null;
            _path = null;
        }
        doomed?.Dispose();
    }

    /// <summary>Appends to the log if one is open. Resolves the writer under the lock so a concurrent reset cannot leave a caller holding a disposed one.</summary>
    private static void WriteToFile(string text, bool newLine)
    {
        lock (Lock)
        {
            if (newLine && text.Length > 0)
            {
                s_recent[s_recentNext] = text;
                s_recentNext = (s_recentNext + 1) % RecentLineCount;
            }
            if (_writer is null)
                return;
            if (newLine) _writer.WriteLine(text);
            else _writer.Write(text);
        }
    }

    /// <summary>The last <see cref="RecentLineCount"/> log lines, oldest first; empty when the log lock is held elsewhere, since this runs while the process dies.</summary>
    public static string RecentLines()
    {
        if (!System.Threading.Monitor.TryEnter(Lock, 100))
            return string.Empty;
        try
        {
            var sb = new System.Text.StringBuilder();
            for (var i = 0; i < RecentLineCount; i++)
            {
                var line = s_recent[(s_recentNext + i) % RecentLineCount];
                if (line is not null)
                    sb.Append(line).Append('\n');
            }
            return sb.ToString();
        }
        finally
        {
            System.Threading.Monitor.Exit(Lock);
        }
    }

    /// <summary>Verbose diagnostic trace - logged at DBG.</summary>
    public static void Debug(string message) => Write("DBG", message, isError: false);

    /// <summary>Routine status (lifecycle, connect, discovery) - logged at INF.</summary>
    public static void Info(string message) => Write("INF", message, isError: false);

    /// <summary>A handled anomaly worth surfacing but not a failure - logged at WRN.</summary>
    public static void Warn(string message) => Write("WRN", message, isError: false);

    /// <summary>A real failure - logged at ERR (same destination as Console.Error).</summary>
    public static void Error(string message) => Write("ERR", message, isError: true);

    private static void Write(string level, string message, bool isError)
    {
        // Mirror to the ORIGINAL console stream (not the tee), then write the file
        // line ourselves with the explicit level - otherwise the tee would re-stamp
        // it from the stream and double-prefix. Before Initialize, fall back to the
        // current Console (no file yet).
        var console = isError ? _originalError ?? Console.Error : _originalOut ?? Console.Out;
        if (isError)
        {
            console.WriteLine(message);
        }
        else
        {
            // Unix ConsolePal locks Console.Out (the tee) around every console
            // write, so the mirror must take it before the original writer or
            // it deadlocks against a Console.Out.WriteLine in flight. The error
            // path already orders its own writer before Console.Out.
            lock (Console.Out)
            {
                console.WriteLine(message);
            }
        }

        WriteToFile($"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} {level} {message}", newLine: true);
        LineWritten?.Invoke(message);
    }

    /// <summary>Every message written, for tests that count their own lines; the recent-lines ring is too small for that while other tests log.</summary>
    internal static event Action<string>? LineWritten;

    private static string ResolveLogsDir()
    {
        // Root system daemon: logs under the machine root, like %ProgramData%
        // on Windows. The per-user path would follow HOME, which is root's
        // before login and the user's after - two log trees for one daemon.
        if (Persistence.NexusDataPaths.SystemDaemonRoot is { } daemonRoot)
            return Path.Combine(daemonRoot, "logs");
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            var home = Environment.GetEnvironmentVariable("HOME") ?? "/tmp";
            return Path.Combine(home, "Library", "Logs", "Nexus");
        }
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            var home = Environment.GetEnvironmentVariable("HOME") ?? "/tmp";
            return Path.Combine(home, ".local", "state", "nexus", "logs");
        }
        // Windows: machine-scope logs under %ProgramData% so the LocalSystem
        // service can write them and an admin can inspect them post-incident.
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        return Path.Combine(programData, "Nexus", "logs");
    }

    private static void RotatePreviousRun(string path)
    {
        try
        {
            if (!File.Exists(path))
                return;
            // Skip an empty file (e.g. a crash-restart that never logged) so we
            // don't spend an archive slot on nothing.
            if (new FileInfo(path).Length == 0)
                return;

            // Archive the previous run to nexus-service-<localtimestamp>.log so each
            // run gets its own log; names sort chronologically.
            var dir = Path.GetDirectoryName(path)!;
            var rotated = Path.Combine(dir, $"nexus-service-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            if (File.Exists(rotated))
                File.Delete(rotated);
            File.Move(path, rotated);
            PruneOldRotations(dir);
        }
        catch { /* best effort */ }
    }

    private static void PruneOldRotations(string dir)
    {
        try
        {
            PruneRotated(dir, DateTime.Now, MaxRotatedAge, MaxTotalLogBytes, MinRotatedLogs);
        }
        catch { /* best effort */ }
    }

    /// <summary>Deletes rotated logs older than <paramref name="maxAge"/>, then the oldest until the count is within <paramref name="maxFiles"/> and the total (current log included) fits <paramref name="maxTotalBytes"/>; the newest <paramref name="minKeep"/> always stay.</summary>
    internal static void PruneRotated(string dir, DateTime now, TimeSpan maxAge, long maxTotalBytes, int minKeep, int maxFiles = MaxRotatedFiles)
    {
        // The yyyyMMdd-HHmmss stamp makes names sort oldest-first by ordinal.
        var rotated = Directory.GetFiles(dir, "nexus-service-*.log");
        Array.Sort(rotated, StringComparer.Ordinal);
        var total = 0L;
        var sizes = new long[rotated.Length];
        for (var i = 0; i < rotated.Length; i++)
        {
            sizes[i] = new FileInfo(rotated[i]).Length;
            total += sizes[i];
        }
        var current = Path.Combine(dir, "nexus-service.log");
        if (File.Exists(current))
        {
            total += new FileInfo(current).Length;
        }
        for (var i = 0; i < rotated.Length - minKeep; i++)
        {
            var tooOld = now - File.GetLastWriteTime(rotated[i]) > maxAge;
            var tooMany = rotated.Length - i > maxFiles;
            if (!tooOld && !tooMany && total <= maxTotalBytes)
            {
                continue;
            }
            File.Delete(rotated[i]);
            total -= sizes[i];
        }
    }

    /// <summary>
    /// Marks an identity-bearing value (game, process, app, url, user, path) at the log source (PLAN Section 11 R1).
    /// Flattens CR/LF to a single space so every marked span is guaranteed single-line on disk, and normalizes
    /// <paramref name="kind"/> to [a-z0-9_-]. Local user-saved bundles unwrap the marker; Remote Assist session
    /// downloads and off-machine crash uploads replace it with &lt;redacted-kind&gt;.
    /// </summary>
    public static string Redactable(string kind, string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        var cleanKind = SanitizeMarkerKind(kind);
        var cleanValue = SanitizeMarkerValue(value);
        return $"«r1:{cleanKind}|{cleanValue}»";
    }

    /// <summary>
    /// Formats an exception on an identity-bearing log line so local bundles retain the full message
    /// while Remote Assist session downloads and off-machine crash uploads reduce it to exception type
    /// and HResult only (PLAN Section 11 R1). Flattens CR/LF so the marker never splits across lines.
    /// </summary>
    public static string RedactableException(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        var msg = ex.Message;
        if (string.IsNullOrEmpty(msg))
            return $"{ex.GetType().Name} (0x{ex.HResult:X8})";
        var cleanMsg = SanitizeMarkerValue(msg);
        return $"{ex.GetType().Name} (0x{ex.HResult:X8}): «r1:detail|{cleanMsg}»";
    }

    private static string SanitizeMarkerKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
            return "value";
        var sb = new System.Text.StringBuilder(kind.Length);
        foreach (var ch in kind.Trim())
        {
            var lower = char.ToLowerInvariant(ch);
            if ((lower >= 'a' && lower <= 'z') || (lower >= '0' && lower <= '9') || lower is '_' or '-')
                sb.Append(lower);
        }
        return sb.Length > 0 ? sb.ToString() : "value";
    }

    private static string SanitizeMarkerValue(string value)
    {
        var sb = new System.Text.StringBuilder(value.Length);
        var prevSpace = false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c is '\r' or '\n')
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }
            prevSpace = false;
            sb.Append(c switch
            {
                '«' => '<',
                '»' => '>',
                _ => c,
            });
        }
        return sb.ToString();
    }

    // Resolves the log writer through ServiceLog on each write rather than
    // capturing it, so a reset that closes the log cannot strand this writer
    // holding a disposed one.
    private sealed class TeeTextWriter : TextWriter
    {
        private readonly TextWriter _primary;
        private readonly bool _isError;

        public TeeTextWriter(TextWriter primary, bool isError)
        {
            _primary = primary;
            _isError = isError;
        }

        public override System.Text.Encoding Encoding => _primary.Encoding;

        public override void Write(char value)
        {
            _primary.Write(value);
            WriteToFile(value.ToString(), newLine: false);
        }

        public override void Write(string? value)
        {
            _primary.Write(value);
            WriteToFile(value ?? string.Empty, newLine: false);
        }

        public override void WriteLine(string? value)
        {
            _primary.WriteLine(value);
            var prefix = $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} {(_isError ? "ERR" : "INF")} ";
            WriteToFile(prefix + (value ?? string.Empty), newLine: true);
        }

        public override void WriteLine()
        {
            _primary.WriteLine();
            WriteToFile(string.Empty, newLine: true);
        }
    }
}
